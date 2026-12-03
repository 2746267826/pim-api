using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Pim.Core.Common;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Pim.Api.DTOs;

namespace Pim.Api.Endpoints;

public static class AuthEndpoints
{
    public static void MapAuthEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/auth");

        group.MapPost("/login", async (
            LoginRequest request,
            PimDbContext db,
            JwtService jwt,
            HttpContext httpContext,
            ILogger<Program> logger,
            CancellationToken ct) =>
        {
            var totalSw = Stopwatch.StartNew();
            var ipAddress = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";

            // Rate limiting check
            var stepSw = Stopwatch.StartNew();
            var recentFailures = await db.LoginAttempts.CountAsync(
                la => la.IpAddress == ipAddress && !la.Success &&
                      la.AttemptedAt > DateTimeOffset.UtcNow.AddMinutes(-15), ct);
            var rateLimitMs = stepSw.ElapsedMilliseconds;

            if (recentFailures >= 5)
            {
                httpContext.Response.Headers.RetryAfter = "900";
                return Results.StatusCode(429);
            }

            stepSw.Restart();
            var user = await db.Users.FirstOrDefaultAsync(
                u => u.Username == request.Username || u.Email == request.Username, ct);
            var userLookupMs = stepSw.ElapsedMilliseconds;

            stepSw.Restart();
            var passwordValid = user is not null && PasswordHasher.Verify(request.Password, user.PasswordHash);
            var bcryptMs = stepSw.ElapsedMilliseconds;

            if (passwordValid && user is not null && !user.IsActive)
            {
                logger.LogInformation("Login blocked for disabled account '{User}'", request.Username);
                return Results.Json(ApiResponse<string>.Error(40030, "账号已停用，请联系管理员"), statusCode: 403);
            }

            if (!passwordValid || user is null)
            {
                db.LoginAttempts.Add(new LoginAttemptEntity
                {
                    IpAddress = ipAddress,
                    Success = false
                });
                await db.SaveChangesAsync(ct);
                logger.LogInformation("Login failed for '{User}': bcrypt={BcryptMs}ms, userLookup={UserLookupMs}ms, rateLimit={RateLimitMs}ms, total={TotalMs}ms",
                    request.Username, bcryptMs, userLookupMs, rateLimitMs, totalSw.ElapsedMilliseconds);
                return Results.Unauthorized();
            }

            /*
             * 发会话前在该用户的会话锁内**复核**：口令校验通过之后、插入会话之前若发生
             * 改密 / 管理员重置，这条新会话会逃过撤销（攻击者持旧口令也能留住一个会话）。
             * 锁内重读用户并比对「我们实际校验过的那个哈希」即可挡住这种交错。
             * bcrypt 校验本身留在锁外：它耗时约百毫秒，不该占着用户锁。
             */
            var verifiedHash = user.PasswordHash;
            // 计时按原语义分别测「签发」与「落库」（都发生在锁内）；锁等待只体现在 total
            var jwtMs = 0L;
            var dbSaveMs = 0L;
            var issued = await UserSessionLock.RunAsync(db, user.Id, async () =>
            {
                var fresh = await db.Users.FirstOrDefaultAsync(u => u.Id == user.Id, ct);
                if (fresh is null || !fresh.IsActive || fresh.PasswordHash != verifiedHash)
                    return (AuthResponse?)null;

                db.LoginAttempts.Add(new LoginAttemptEntity
                {
                    UserId = fresh.Id,
                    IpAddress = ipAddress,
                    Success = true
                });

                stepSw.Restart();
                var accessToken = jwt.GenerateAccessToken(fresh.Id, fresh.Username, fresh.Role);
                var refreshToken = jwt.GenerateRefreshToken();
                jwtMs = stepSw.ElapsedMilliseconds;

                db.RefreshTokens.Add(new RefreshTokenEntity
                {
                    UserId = fresh.Id,
                    TokenHash = RefreshTokenSessions.HashSecret(refreshToken),
                    ExpiresAt = DateTimeOffset.UtcNow.AddDays(7)
                });
                stepSw.Restart();
                await db.SaveChangesAsync(ct);
                dbSaveMs = stepSw.ElapsedMilliseconds;

                return new AuthResponse(
                    accessToken,
                    refreshToken,
                    DateTimeOffset.UtcNow.AddMinutes(15),
                    new UserInfo(fresh.Id, fresh.Username, fresh.DisplayName, fresh.Role));
            }, ct);

            if (issued is null)
            {
                // 校验通过后账号被改（口令已变）或停用：这条会话不得发出
                logger.LogInformation("Login rejected for '{User}': account changed during login", request.Username);
                return Results.Unauthorized();
            }

            logger.LogInformation("Login succeeded for '{User}': bcrypt={BcryptMs}ms, userLookup={UserLookupMs}ms, rateLimit={RateLimitMs}ms, jwt={JwtMs}ms, dbSave={DbSaveMs}ms, total={TotalMs}ms",
                request.Username, bcryptMs, userLookupMs, rateLimitMs, jwtMs, dbSaveMs, totalSw.ElapsedMilliseconds);

            return Results.Ok(ApiResponse<AuthResponse>.Ok(issued));
        })
        .Produces<ApiResponse<AuthResponse>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(403)
        .Produces(429)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/refresh", async (
            RefreshRequest request,
            PimDbContext db,
            JwtService jwt,
            CancellationToken ct) =>
        {
            var tokenHash = RefreshTokenSessions.HashSecret(request.RefreshToken);

            // 锁必须按用户取，所以先只读定位令牌归属（认领人是谁与并发无关）
            // 只认「未撤销且未过期」的令牌：早已失效的令牌在锁外直接 401，
            // 否则重放死令牌的请求会去抢合法用户的排他锁（无谓争用）。
            var now = DateTimeOffset.UtcNow;
            var ownerId = await db.RefreshTokens.IgnoreQueryFilters().AsNoTracking()
                .Where(rt => rt.TokenHash == tokenHash && rt.RevokedAt == null && rt.ExpiresAt > now)
                .Select(rt => (Guid?)rt.UserId)
                .FirstOrDefaultAsync(ct);
            if (ownerId is not Guid ownerUserId)
                return Results.Unauthorized();

            /*
             * 轮换必须与「撤销该用户其它会话」互斥：否则在"读到有效令牌"与"插入新令牌"之间，
             * 改密 / 管理员重置把全部会话撤销并提交，这次轮换仍会插入一条**从未被撤销**的新令牌，
             * 被踢的设备保留登录态（REQ-6 落空）。锁内重读后这种交错不可能发生：
             * 撤销一旦提交，这里就读不到未撤销的令牌 → 401。
             */
            var issued = await UserSessionLock.RunAsync(db, ownerUserId, async () =>
            {
                var stored = await db.RefreshTokens.IgnoreQueryFilters().FirstOrDefaultAsync(
                    rt => rt.TokenHash == tokenHash && rt.UserId == ownerUserId && rt.RevokedAt == null, ct);

                if (stored is null || stored.ExpiresAt < DateTimeOffset.UtcNow)
                    return (AuthResponse?)null;

                // Revoke old token
                stored.RevokedAt = DateTimeOffset.UtcNow;

                var user = await db.Users.FindAsync(new object[] { stored.UserId }, ct);
                if (user is null || !user.IsActive) return (AuthResponse?)null;

                var accessToken = jwt.GenerateAccessToken(user.Id, user.Username, user.Role);
                var newRefreshToken = jwt.GenerateRefreshToken();

                db.RefreshTokens.Add(new RefreshTokenEntity
                {
                    UserId = user.Id,
                    TokenHash = RefreshTokenSessions.HashSecret(newRefreshToken),
                    ExpiresAt = DateTimeOffset.UtcNow.AddDays(7)
                });
                await db.SaveChangesAsync(ct);

                return new AuthResponse(
                    accessToken,
                    newRefreshToken,
                    DateTimeOffset.UtcNow.AddMinutes(15),
                    new UserInfo(user.Id, user.Username, user.DisplayName, user.Role));
            }, ct);

            return issued is null
                ? Results.Unauthorized()
                : Results.Ok(ApiResponse<AuthResponse>.Ok(issued));
        })
        .Produces<ApiResponse<AuthResponse>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        // REQ-5 / REQ-6：用户修改自己密码。
        // 只踢其它设备——请求携带的 refreshToken 即「当前设备」，那条会话保留（决策记录 §3.3）。
        group.MapPost("/password", async (
            ChangePasswordRequest request,
            ICurrentUserService currentUser,
            IUserPasswordService passwordService,
            CancellationToken ct) =>
        {
            if (currentUser.UserId is not Guid userId)
                return Results.Unauthorized();

            // 纯入参校验先行：新密码 8–100，沿用注册的既有码
            if (UserCredentialsValidator.ValidatePassword(request.NewPassword) is { } error)
                return Results.BadRequest(ApiResponse<string>.Error(error.Code, error.Message));

            var status = await passwordService.ChangeOwnPasswordAsync(
                userId, request.CurrentPassword, request.NewPassword, request.RefreshToken, ct);

            IResult response = status switch
            {
                ChangeOwnPasswordStatus.Ok =>
                    Results.Ok(ApiResponse<string>.Ok("密码已修改")),
                // 端点已先行拦下长度不合规的新密码，这里是纵深防御（同一批错误码）
                ChangeOwnPasswordStatus.InvalidNewPassword =>
                    Results.BadRequest(ApiResponse<string>.Error(
                        UserCredentialsValidator.PasswordTooShortCode,
                        UserCredentialsValidator.PasswordTooShortMessage)),
                ChangeOwnPasswordStatus.UserNotFound => Results.Unauthorized(),
                ChangeOwnPasswordStatus.InvalidSessionToken =>
                    Results.BadRequest(ApiResponse<string>.Error(
                        PasswordChangeErrors.InvalidSessionCode, PasswordChangeErrors.InvalidSessionMessage)),
                ChangeOwnPasswordStatus.WrongCurrentPassword =>
                    Results.BadRequest(ApiResponse<string>.Error(
                        PasswordChangeErrors.WrongCurrentPasswordCode, PasswordChangeErrors.WrongCurrentPasswordMessage)),
                ChangeOwnPasswordStatus.SameAsCurrentPassword =>
                    Results.BadRequest(ApiResponse<string>.Error(
                        PasswordChangeErrors.SameAsCurrentCode, PasswordChangeErrors.SameAsCurrentMessage)),
                _ => Results.BadRequest(ApiResponse<string>.Error(
                    PasswordChangeErrors.InvalidSessionCode, PasswordChangeErrors.InvalidSessionMessage))
            };
            return response;
        })
        .RequireAuthorization()
        .Produces<ApiResponse<string>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        // 当前登录用户信息（前端刷新页面后恢复用户名与角色）
        group.MapGet("/me", async (
            PimDbContext db,
            ICurrentUserService currentUser,
            CancellationToken ct) =>
        {
            if (currentUser.UserId is not Guid userId)
                return Results.Unauthorized();

            var user = await db.Users.FindAsync(new object[] { userId }, ct);
            if (user is null || !user.IsActive) return Results.Unauthorized();

            return Results.Ok(ApiResponse<UserInfo>.Ok(
                new UserInfo(user.Id, user.Username, user.DisplayName, user.Role)));
        }).RequireAuthorization()
        .Produces<ApiResponse<UserInfo>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(500);
    }
}
