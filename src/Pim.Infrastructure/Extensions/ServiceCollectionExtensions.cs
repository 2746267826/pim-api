using Pim.Core.Invariants;
using Hangfire;
using Hangfire.PostgreSql;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Pim.Core.Ai;
using Pim.Core.Operations;
using Pim.Infrastructure.Ai;
using Pim.Infrastructure.Ai.Asr;
using Pim.Infrastructure.Audit;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Endpoints;
using Pim.Infrastructure.Operations;
using Pim.Infrastructure.Secrets;
using Pim.Infrastructure.Storage;
using Pim.Infrastructure.TextExtraction;

namespace Pim.Infrastructure.Extensions;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddPimInfrastructure(
        this IServiceCollection services, IConfiguration configuration)
    {
        // EF Core
        services.AddDbContext<PimDbContext>(options =>
            options.UseNpgsql(
                configuration.GetConnectionString("DefaultConnection"),
                npgsql => npgsql.EnableRetryOnFailure(3))
            // #352：Npgsql 对 timestamptz 只接受 offset 0。在数据库边界统一归一化，
            // 使「外部传入带偏移的时间参数 → 500」这类缺陷在结构上不可能再出现
            // （#313 修在调用点、#352 又漏出六个端点，散点修复会持续漏）。
            .AddInterceptors(new UtcDateTimeOffsetParameterInterceptor()));
        // Native-note MCP request-id identities are shared through PostgreSQL, not a
        // process-local file, so concurrent API instances and restarts agree on replay/conflict.
        services.AddOptions<Pim.Infrastructure.Notes.NoteMcpOperationOptions>()
            .Bind(configuration.GetSection("NativeNotes:McpIdempotency"))
            .Validate(options => options.IsValid(),
                "NativeNotes MCP idempotency capacity configuration is invalid")
            .ValidateOnStart();
        services.AddScoped<Pim.Infrastructure.Notes.INoteMcpOperationLedger>(sp =>
            new Pim.Infrastructure.Notes.PostgresNoteMcpOperationLedger(
                sp.GetRequiredService<DbContextOptions<PimDbContext>>(),
                sp.GetRequiredService<IOptions<Pim.Infrastructure.Notes.NoteMcpOperationOptions>>()
                    .Value));
        services.AddScoped(sp => Pim.Infrastructure.Notes.NoteMcpOperationStore.Create(sp));
        services.AddHostedService<Pim.Infrastructure.Notes.NoteMcpOperationRetentionSweeper>();
        services.AddScoped<PimMigrationAdoptionService>();
        services.AddScoped<IAuditLogService, AuditLogService>();
        services.AddScoped<AuditVersionService>();
        services.AddScoped<IOperationConfirmationService, OperationConfirmationService>();
        services.AddScoped<IDaemonHeartbeatService, DaemonHeartbeatService>();
        services.AddScoped<EndpointStatusService>();
        services.AddScoped<ISystemStatusService, SystemStatusService>();
        services.AddScoped<IAiUsageService, AiUsageService>();
        services.AddScoped<AiModelSettingsService>();
        services.AddSingleton<IAiModelInputCapabilityResolver, AiModelInputCapabilityResolver>();
        services.AddScoped<AiRequestContentService>();
        services.AddHostedService<AiRequestContentRetentionSweeper>();
        services.AddScoped<AiPricingService>();
        services.AddScoped<AiUsageLimitService>(sp => new AiUsageLimitService(
            sp.GetRequiredService<PimDbContext>(),
            sp.GetRequiredService<ICurrentUserService>(),
            sp.GetService<TimeProvider>(),
            sp.GetRequiredService<DbContextOptions<PimDbContext>>(),
            sp.GetService<ILogger<AiUsageLimitService>>()));
        services.AddSingleton<IAiAsrPreset, MimoAsrPreset>();
        services.AddSingleton<IAiAsrPreset>(sp => new Pim.Infrastructure.Ai.Asr.Mimo.MimoMultimodalPreset(
            _ => sp.GetRequiredService<IHttpClientFactory>().CreateClient(AiProfileChatClientFactory.ClientName)));
        services.AddSingleton<AiAsrPresetRegistry>();
        services.AddScoped<AiTextCallService>();
        services.AddScoped<AiProviderDispatchScheduler>();
        services.AddHostedService<AiProviderRequestRecoveryWorker>();
        services.AddScoped<IAiPurposeTextCallService>(sp => sp.GetRequiredService<AiTextCallService>());
        services.AddScoped<AiVisionMaterialService>();
        services.AddScoped<AiAsrMaterialService>();
        services.AddScoped<AiAsrCallService>();
        services.AddScoped<AiAsrJobService>();
        services.AddScoped<AiAsrTransportObservationService>();
        services.AddSingleton<IRemoteAudioFetcher, SecureRemoteAudioFetcher>();
        services.AddSingleton<AiTextCallGate>();
        services.AddSingleton<AiProviderCircuitBreaker>(sp =>
            new AiProviderCircuitBreaker(sp.GetService<TimeProvider>()));
        services.AddScoped<IAiConnectionTestService, AiConnectionTestService>();
        services.AddSingleton<IAiProfileChatClientFactory, AiProfileChatClientFactory>();
        services.AddTransient<AiProviderCircuitBreakerHandler>();
        services.AddTransient<AiTextResponseLimitHandler>();
        services.AddHttpClient(AiProfileChatClientFactory.ClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false,
                AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate | System.Net.DecompressionMethods.Brotli })
            .AddHttpMessageHandler<AiProviderCircuitBreakerHandler>()
            .AddHttpMessageHandler<AiTextResponseLimitHandler>();
        var conn = configuration.GetConnectionString("DefaultConnection");
        var disableHangfire = bool.TryParse(configuration["DisableHangfire"], out var d) && d;
        if (disableHangfire)
        {
            using var lf = LoggerFactory.Create(builder => { });
            var logger = lf.CreateLogger("Hangfire");
            logger.LogWarning("Hangfire disabled explicitly via DisableHangfire=true");
            services.AddScoped<IHangfireMonitoringClient, NoopHangfireMonitoringClient>();
            services.AddScoped<IAsrJobDispatcher, UnavailableAsrJobDispatcher>();
        }
        else if (string.IsNullOrWhiteSpace(conn))
        {
            using var lf = LoggerFactory.Create(builder => { });
            var logger = lf.CreateLogger("Hangfire");
            logger.LogWarning("Hangfire disabled: connection string not configured or empty");
            services.AddScoped<IHangfireMonitoringClient, NoopHangfireMonitoringClient>();
            services.AddScoped<IAsrJobDispatcher, UnavailableAsrJobDispatcher>();
        }
        else
        {
            services.AddHangfire(config =>
                config.UsePostgreSqlStorage(options =>
                    options.UseNpgsqlConnection(conn)));
            services.AddHangfireServer();
            services.AddScoped<Pim.Infrastructure.Notes.NoteAsrDispatchJob>();
            services.AddScoped<AiAsrJob>();
            services.AddScoped<AiAsrJobDispatchJob>();
            services.AddScoped<AiUsageReminderJob>();
            services.AddScoped<IAsrJobDispatcher, HangfireAsrJobDispatcher>();
            services.AddScoped<IHangfireMonitoringClient, HangfireMonitoringClient>();
        }
        services.AddScoped<IBackgroundJobStatusService, HangfireJobStatusService>();
        services.AddScoped<HeartbeatFreshnessInspector>();
        services.AddScoped<IDataQualityInspector, HeartbeatFreshnessInspector>();
        services.AddScoped<AiGatewayQualityInspector>();
        services.AddScoped<IDataQualityInspector, AiGatewayQualityInspector>();
        services.Configure<InvariantOptions>(configuration.GetSection("Invariants"));

        // 进程启动时刻（考核账本起点，REQ-1）：**传实例**而不是传工厂 ——
        // 单例是懒加载的，用工厂的话"第一次体检"才会构造它，账本起点会晚于真实启动时刻。
        // 这里在宿主启动（容器构建）时就把它定下来，且只在内存持有、不落库（AC-1.5）。
        services.AddSingleton<IProcessStartTimeProvider>(new ProcessStartTimeProvider());
        services.AddScoped<DataReliabilityQualityInspector>();
        services.AddScoped<IDataQualityInspector>(sp => sp.GetRequiredService<DataReliabilityQualityInspector>());
        services.AddScoped<IDataReliabilityReportInspector>(sp => sp.GetRequiredService<DataReliabilityQualityInspector>());
        services.AddScoped<IDataReliabilityViolationExporter>(sp => sp.GetRequiredService<DataReliabilityQualityInspector>());
        services.AddSingleton<IDataReliabilityInspectionStore, InMemoryDataReliabilityInspectionStore>();
        services.AddSingleton<IDataReliabilityInspectionRunner, DataReliabilityInspectionRunner>();
        services.AddSingleton<IDataReliabilityGate, DataReliabilityGate>();
        services.AddScoped<HeartbeatStaleInspectionJob>();
        services.AddScoped<Stage0DiagnosticJob>();
        var dataProtectionKeysPath = configuration["DataProtection:KeysPath"]
            ?? "/data/keys/data-protection";
        Directory.CreateDirectory(dataProtectionKeysPath);
        services.AddDataProtection()
            .PersistKeysToFileSystem(new DirectoryInfo(dataProtectionKeysPath))
            .SetApplicationName("Pim");
        services.AddSingleton<ISecretProtector, DataProtectionSecretProtector>();

        // Auth
        services.AddSingleton<JwtService>();
        services.AddHttpContextAccessor();
        services.AddScoped<ICurrentUserService, CurrentUserService>();
        services.AddScoped<IAdminUserService, AdminUserService>();
        services.AddScoped<IUserPasswordService, UserPasswordService>();
        services.AddSingleton<IFirstAdminBootstrapStartupLog, NullFirstAdminBootstrapStartupLog>();
        services.AddScoped<IFirstAdminBootstrapTokenStore, FirstAdminBootstrapTokenStore>();
        services.AddScoped<IFirstAdminSetupService, FirstAdminSetupService>();

        // Storage：MinIO 随 P4 退役（文件与附件线均改走 OneDrive），不再注册
        services.AddSingleton(sp => new KopiaService(
            configuration["Kopia:RepositoryPath"]!,
            configuration["Kopia:Password"]!));

        // Tika (optional — when BaseUrl empty, extraction will fallback with clear error)
        var tikaBaseUrl = configuration["Tika:BaseUrl"];
        services.AddHttpClient<TikaClient>(client =>
        {
            if (!string.IsNullOrWhiteSpace(tikaBaseUrl) && Uri.TryCreate(tikaBaseUrl, UriKind.Absolute, out var uri))
                client.BaseAddress = uri;
            else
                client.BaseAddress = new Uri("http://tika:9998");
        });

        return services;
    }
}
