using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Pim.Api.Services;
using Pim.Core.Common;
using Pim.Infrastructure.Data;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Pim.Api.Endpoints;

public sealed record ApiVersionResponse(
    string Version,
    IReadOnlyList<string> Capabilities,
    string? LatestVersion,
    DateTimeOffset? CheckedAt,
    string? Error,
    string? WindowsVersion = null,
    string? AndroidVersion = null,
    string? ShellWindowsVersion = null,
    string? ShellAndroidVersion = null,
    // 尾部追加（可空、向后兼容）：本镜像内嵌的前端是哪一版。
    // 数据来源是镜像内 wwwroot/web-version.json，原样透传；文件缺失或不可读时
    // 返回哨兵值 "unknown"（见 WebVersionProvider.UnknownValue），既不假装有值也不 500。
    string? WebVersion = null,
    string? WebSha = null,
    string? WebBuiltAt = null);

public static class VersionEndpoints
{
    public const string MobileItemResultsV1 = "mobileItemResultsV1";
    public const string AndroidEmbedV1 = "androidEmbedV1";
    public const string B10EnvironmentHeader = "X-PIM-B10-Environment";
    public const string B10DatabaseHeader = "X-PIM-B10-Database";
    public static IReadOnlyList<string> Capabilities { get; } = [MobileItemResultsV1, AndroidEmbedV1];

    public static IEndpointRouteBuilder MapVersionEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/version", async (HttpContext context, IHostEnvironment environment,
            IConfiguration configuration, GitHubReleaseService gh, WebVersionProvider web,
            CancellationToken cancellationToken) =>
        {
            await AddB10TestDiagnosticsAsync(context, environment, configuration, cancellationToken);
            var version = typeof(Program).Assembly
                .GetCustomAttributes(false)
                .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
                .FirstOrDefault()?.InformationalVersion ?? "0.0.0(unknown)";
            var snap = gh.Snapshot;
            return Results.Ok(new ApiVersionResponse(
                version,
                Capabilities,
                // 最新版 = 本服务自身的版本（程序集版本）；客户端版本走 snap 的各组件字段
                version,
                snap.CheckedAt,
                snap.Error,
                snap.WindowsUrl != null ? (snap.WindowsVersion ?? snap.LatestVersion) : null,
                snap.AndroidUrl != null ? (snap.AndroidVersion ?? snap.LatestVersion) : null,
                snap.ShellWindowsUrl != null ? (snap.ShellWindowsVersion ?? snap.LatestVersion) : null,
                snap.ShellAndroidUrl != null ? (snap.ShellAndroidVersion ?? snap.LatestVersion) : null,
                web.Current.Version,
                web.Current.GitSha,
                web.Current.BuiltAt));
        }).AllowAnonymous()
        .Produces<ApiVersionResponse>(200)
        .Produces<ApiResponse<string>>(500);
        return endpoints;
    }

    private static async Task AddB10TestDiagnosticsAsync(
        HttpContext context,
        IHostEnvironment environment,
        IConfiguration configuration,
        CancellationToken cancellationToken)
    {
        if (!environment.IsEnvironment("Test") ||
            !bool.TryParse(configuration["PIM_B10_QA_DIAGNOSTICS"], out var enabled) || !enabled)
            return;

        try
        {
            var connection = context.RequestServices.GetService<DbConnection>() ??
                context.RequestServices.GetService<PimDbContext>()?.Database.GetDbConnection();
            if (connection is null) return;

            var databaseName = await ReadCurrentDatabaseAsync(connection, cancellationToken);
            if (string.IsNullOrWhiteSpace(databaseName)) return;

            context.Response.Headers[B10EnvironmentHeader] = environment.EnvironmentName;
            context.Response.Headers[B10DatabaseHeader] = databaseName;
        }
        catch
        {
            return;
        }
    }

    private static async Task<string?> ReadCurrentDatabaseAsync(
        DbConnection connection,
        CancellationToken cancellationToken)
    {
        var openedHere = connection.State != ConnectionState.Open;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            if (openedHere) await connection.OpenAsync(timeout.Token);
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT current_database()";
            command.CommandTimeout = 3;
            return await command.ExecuteScalarAsync(timeout.Token) as string;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (openedHere)
            {
                try
                {
                    await connection.CloseAsync();
                }
                catch
                {
                    // Diagnostics are best-effort; a close failure must not turn /api/version into 500.
                }
            }
        }
    }
}
