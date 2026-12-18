using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pim.Api.Middleware;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Xunit;

namespace Pim.UnitTests.Api;

/// <summary>
/// Q01 / e377：初始化关闭必须优先于正文绑定。
///
/// <para>
/// 真实 HTTP 用例只能覆盖「请求开始前库已非空」；这里用受控的 next 委托把
/// 「空库初查 → 另一个进程完成初始化 → 正文绑定失败」的时序固定下来，
/// 证明异常复查会以最终库状态返回 404，而不是 40010 或 500。
/// </para>
/// </summary>
public sealed class FirstAdminSetupMiddlewareTests
{
    [Fact]
    public async Task BindingFailure_AfterOtherProcessInitialized_ReturnsClosed()
    {
        using var provider = NewProvider();
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        var nextCalled = false;

        var middleware = new FirstAdminSetupMiddleware(async _ =>
        {
            nextCalled = true;
            // 模拟另一个共享同库的进程在中间件初查空库之后建出首个管理员。
            db.Users.Add(NewUser("other-process-admin"));
            await db.SaveChangesAsync();
            throw new BadHttpRequestException("malformed body");
        });

        var context = NewContext(scope.ServiceProvider);
        await middleware.InvokeAsync(context);

        Assert.True(nextCalled);
        Assert.Equal(StatusCodes.Status404NotFound, context.Response.StatusCode);
        Assert.Equal(1, await db.Users.IgnoreQueryFilters().CountAsync());
    }

    [Fact]
    public async Task NonEmptyDatabase_ShortCircuitsBeforeNext()
    {
        using var provider = NewProvider();
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        db.Users.Add(NewUser("already-initialized"));
        await db.SaveChangesAsync();

        var nextCalled = false;
        var middleware = new FirstAdminSetupMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });

        var context = NewContext(scope.ServiceProvider);
        await middleware.InvokeAsync(context);

        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status404NotFound, context.Response.StatusCode);
    }

    private static ServiceProvider NewProvider()
    {
        var services = new ServiceCollection();
        services.AddDbContext<PimDbContext>(
            options => options.UseInMemoryDatabase(
                "setup-middleware-" + Guid.NewGuid().ToString("N")));
        return services.BuildServiceProvider();
    }

    private static DefaultHttpContext NewContext(IServiceProvider services)
    {
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = "/api/setup/initialize";
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static UserEntity NewUser(string username) => new()
    {
        Username = username,
        Email = $"{username}@example.invalid",
        PasswordHash = "not-used",
        DisplayName = username,
        Role = AdminBootstrap.AdminRole,
        IsActive = true
    };
}
