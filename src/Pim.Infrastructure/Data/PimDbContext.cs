using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;
using Pim.Core.Data;
using Pim.Core.Operations;
using Pim.Infrastructure.Audit;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data.Entities;
using Pim.Infrastructure.Endpoints;
using Pim.Infrastructure.Notifications;

namespace Pim.Infrastructure.Data;

public class PimDbContext : DbContext
{
    private static readonly List<Assembly> _moduleAssemblies = new();
    private static readonly object _moduleAssembliesLock = new();

    public static void RegisterModuleAssembly(Assembly assembly)
    {
        lock (_moduleAssembliesLock)
        {
            if (!_moduleAssemblies.Any(a => a.FullName == assembly.FullName))
            {
                _moduleAssemblies.Add(assembly);
            }
        }
    }

    internal static string ModuleAssemblySignature
    {
        get
        {
            lock (_moduleAssembliesLock)
            {
                return string.Join(
                    "|",
                    _moduleAssemblies
                        .Select(a => a.FullName)
                        .OrderBy(n => n, StringComparer.Ordinal));
            }
        }
    }

    private readonly ICurrentUserService? _currentUser;

    /// <summary>
    /// 当前用户 Id。null 表示系统上下文（后台任务、启动引导、集成测试手工构造），
    /// 此时按用户隔离的全局查询过滤器自动不生效。
    /// </summary>
    public Guid? CurrentUserId => _currentUser?.UserId;

    public PimDbContext(DbContextOptions<PimDbContext> options, ICurrentUserService? currentUser = null)
        : base(options)
    {
        _currentUser = currentUser;
    }

    public DbSet<UserEntity> Users => Set<UserEntity>();
    public DbSet<FirstAdminBootstrapTokenEntity> FirstAdminBootstrapTokens => Set<FirstAdminBootstrapTokenEntity>();
    public DbSet<RefreshTokenEntity> RefreshTokens => Set<RefreshTokenEntity>();
    public DbSet<LoginAttemptEntity> LoginAttempts => Set<LoginAttemptEntity>();
    public DbSet<AuditLogEntity> AuditLogs => Set<AuditLogEntity>();
    public DbSet<AuditVersionEntity> AuditVersions => Set<AuditVersionEntity>();
    public DbSet<OperationConfirmationEntity> OperationConfirmations => Set<OperationConfirmationEntity>();
    public DbSet<DaemonHeartbeatEntity> DaemonHeartbeats => Set<DaemonHeartbeatEntity>();
    public DbSet<EndpointStatusEntity> EndpointStatuses => Set<EndpointStatusEntity>();
    public DbSet<EndpointNotificationActionEntity> EndpointNotificationActions => Set<EndpointNotificationActionEntity>();
    public DbSet<AiProviderSettingEntity> AiProviderSettings => Set<AiProviderSettingEntity>();
    public DbSet<AiRequestLogEntity> AiRequestLogs => Set<AiRequestLogEntity>();
    public DbSet<AiCallImageEntity> AiCallImages => Set<AiCallImageEntity>();
    public DbSet<AiCallAudioEntity> AiCallAudio => Set<AiCallAudioEntity>();
    public DbSet<AiAsrJobEntity> AiAsrJobs => Set<AiAsrJobEntity>();
    public DbSet<AiAsrTransportObservationEntity> AiAsrTransportObservations =>
        Set<AiAsrTransportObservationEntity>();
    public DbSet<AiModelProfileEntity> AiModelProfiles => Set<AiModelProfileEntity>();
    public DbSet<AiModelRuntimeEntity> AiModelRuntime => Set<AiModelRuntimeEntity>();
    public DbSet<AiProviderConnectionEntity> AiProviderConnections => Set<AiProviderConnectionEntity>();
    public DbSet<AiModelPricingEntity> AiModelPricing => Set<AiModelPricingEntity>();
    public DbSet<AiUsageLimitRuleEntity> AiUsageLimitRules => Set<AiUsageLimitRuleEntity>();
    public DbSet<AiUsageLimitLeaseEntity> AiUsageLimitLeases => Set<AiUsageLimitLeaseEntity>();
    public DbSet<AiProviderDispatchLeaseEntity> AiProviderDispatchLeases => Set<AiProviderDispatchLeaseEntity>();
    public DbSet<AiUsageReminderEventEntity> AiUsageReminderEvents => Set<AiUsageReminderEventEntity>();
    public DbSet<AiUsageReminderEventReadEntity> AiUsageReminderEventReads => Set<AiUsageReminderEventReadEntity>();
    public DbSet<NoteAsrRouteConfigEntity> NoteAsrRouteConfigs => Set<NoteAsrRouteConfigEntity>();
    public DbSet<NoteProcessingPreferenceEntity> NoteProcessingPreferences => Set<NoteProcessingPreferenceEntity>();
    public DbSet<NoteAsrNodeEntity> NoteAsrNodes => Set<NoteAsrNodeEntity>();
    public DbSet<NoteAsrResourceDecisionEntity> NoteAsrResourceDecisions => Set<NoteAsrResourceDecisionEntity>();
    public DbSet<NoteAsrAttemptEntity> NoteAsrAttempts => Set<NoteAsrAttemptEntity>();
    public DbSet<NoteAsrLeaseEntity> NoteAsrLeases => Set<NoteAsrLeaseEntity>();
    public DbSet<NoteAsrAckReceiptEntity> NoteAsrAckReceipts => Set<NoteAsrAckReceiptEntity>();
    public DbSet<NoteAsrSegmentEvidenceEntity> NoteAsrSegmentEvidence => Set<NoteAsrSegmentEvidenceEntity>();
    public DbSet<NoteAsrBatchJobEntity> NoteAsrBatchJobs => Set<NoteAsrBatchJobEntity>();
    public DbSet<NotificationPreferenceEntity> NotificationPreferences => Set<NotificationPreferenceEntity>();
    public DbSet<NotificationDevicePreferenceEntity> NotificationDevicePreferences => Set<NotificationDevicePreferenceEntity>();
    public DbSet<NotificationCategoryPreferenceEntity> NotificationCategoryPreferences => Set<NotificationCategoryPreferenceEntity>();
    public DbSet<NotificationSubscriptionEntity> NotificationSubscriptions => Set<NotificationSubscriptionEntity>();
    public DbSet<NotificationEventEntity> NotificationEvents => Set<NotificationEventEntity>();
    public DbSet<NotificationEventDeviceStateEntity> NotificationEventDeviceStates => Set<NotificationEventDeviceStateEntity>();
    public DbSet<NotificationDeliveryEntity> NotificationDeliveries => Set<NotificationDeliveryEntity>();
    public DbSet<NoteMcpOperationEntity> NoteMcpOperations => Set<NoteMcpOperationEntity>();
    public DbSet<NoteMcpUsagePublishPendingEntity> NoteMcpUsagePublishPending =>
        Set<NoteMcpUsagePublishPendingEntity>();
    public DbSet<RecycleBinOperationEntity> RecycleBinOperations => Set<RecycleBinOperationEntity>();
    public DbSet<RecycleBinPurgeIntentEntity> RecycleBinPurgeIntents =>
        Set<RecycleBinPurgeIntentEntity>();
    public DbSet<SearchIndexStateEntity> SearchIndexStates => Set<SearchIndexStateEntity>();
    public DbSet<SearchIndexDocumentEntity> SearchIndexDocuments => Set<SearchIndexDocumentEntity>();
    public DbSet<SearchIndexRunEntity> SearchIndexRuns => Set<SearchIndexRunEntity>();
    public DbSet<SearchResultSnapshotEntity> SearchResultSnapshots => Set<SearchResultSnapshotEntity>();

    public override int SaveChanges()
    {
        RefreshAiProviderSettingUpdatedAt();
        return base.SaveChanges();
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        RefreshAiProviderSettingUpdatedAt();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        RefreshAiProviderSettingUpdatedAt();
        return base.SaveChangesAsync(cancellationToken);
    }

    public override Task<int> SaveChangesAsync(
        bool acceptAllChangesOnSuccess,
        CancellationToken cancellationToken = default)
    {
        RefreshAiProviderSettingUpdatedAt();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<UserEntity>(e =>
        {
            e.HasIndex(u => u.Username).IsUnique();
            e.HasIndex(u => u.Email).IsUnique();
            e.HasQueryFilter(u => u.DeletedAt == null);
        });

        modelBuilder.Entity<FirstAdminBootstrapTokenEntity>(e =>
        {
            e.Property(t => t.Id).ValueGeneratedNever();
        });

        modelBuilder.Entity<RefreshTokenEntity>(e =>
        {
            e.HasIndex(r => r.TokenHash);
            e.HasOne(r => r.User).WithMany().HasForeignKey(r => r.UserId);
        });

        modelBuilder.Entity<LoginAttemptEntity>(e =>
        {
            e.HasIndex(l => new { l.IpAddress, l.AttemptedAt });
        });

        modelBuilder.Entity<AuditLogEntity>(e =>
        {
            e.Property(a => a.MetadataJson).HasDefaultValue("{}");
            e.Property(a => a.CreatedAt).HasDefaultValueSql("now()");
            e.HasIndex(a => a.UserId);
            e.HasIndex(a => a.Action);
            e.HasIndex(a => a.ResourceType);
            e.HasIndex(a => a.CorrelationId);
            e.HasIndex(a => a.CreatedAt);
        });

        modelBuilder.Entity<AuditVersionEntity>(e =>
        {
            e.Property(a => a.BeforeJson).HasDefaultValue("{}");
            e.Property(a => a.AfterJson).HasDefaultValue("{}");
            e.Property(a => a.ChangedFieldsJson).HasDefaultValue("[]");
            e.Property(a => a.CreatedAt).HasDefaultValueSql("now()");
            e.HasIndex(a => new { a.ObjectType, a.ObjectId, a.CreatedAt });
            e.HasIndex(a => a.ConfirmationId);
        });

        modelBuilder.Entity<OperationConfirmationEntity>(e =>
        {
            e.Property(o => o.PayloadJson).HasDefaultValue("{}");
            e.Property(o => o.PreviewJson).HasDefaultValue("{}");
            e.Property(o => o.Status).HasDefaultValue(OperationConfirmationStatus.Pending.ToString());
            e.Property(o => o.CreatedAt).HasDefaultValueSql("now()");
            e.HasIndex(o => o.RequestedByUserId);
            e.HasIndex(o => o.OperationType);
            e.HasIndex(o => o.Status);
            e.HasIndex(o => o.ExpiresAt);
        });

        modelBuilder.Entity<DaemonHeartbeatEntity>(e =>
        {
            e.Property(d => d.DaemonKind).HasDefaultValue("windows");
            e.Property(d => d.ActivityWatchState).HasDefaultValue(DaemonSourceState.Unknown.ToString());
            e.Property(d => d.KeyStatsState).HasDefaultValue(DaemonSourceState.Unknown.ToString());
            e.Property(d => d.StatusJson).HasDefaultValue("{}");
            e.Property(d => d.ReceivedAt).HasDefaultValueSql("now()");
            e.HasIndex(d => new { d.DeviceId, d.DaemonKind }).IsUnique();
            e.HasIndex(d => d.ReceivedAt);
        });

        modelBuilder.Entity<EndpointStatusEntity>(e =>
        {
            e.Property(s => s.Platform).HasDefaultValue("windows");
            e.Property(s => s.UploadStatus).HasDefaultValue("Unknown");
            e.Property(s => s.CreatedAt).HasDefaultValueSql("now()");
            e.Property(s => s.UpdatedAt).HasDefaultValueSql("now()");
            e.HasIndex(s => new { s.UserId, s.DeviceId }).IsUnique();
            e.HasIndex(s => s.LastHeartbeatAt);
        });

        modelBuilder.Entity<EndpointNotificationActionEntity>(e =>
        {
            e.Property(a => a.CreatedAt).HasDefaultValueSql("now()");
            e.HasIndex(a => a.UserId);
            e.HasIndex(a => a.DeviceId);
            e.HasIndex(a => a.CreatedAt);
            e.HasIndex(a => a.ConfirmationId);
        });

        modelBuilder.Entity<NotificationDevicePreferenceEntity>(e =>
        {
            e.HasIndex(x => new { x.UserId, x.DeviceId }).IsUnique();
            e.HasIndex(x => new { x.UserId, x.UpdatedAt });
            e.Property(x => x.DndScheduleJson).HasDefaultValue("[]");
            e.Property(x => x.TimeZoneId).HasDefaultValue("UTC");
            e.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
            e.Property(x => x.UpdatedAt).HasDefaultValueSql("now()");
        });

        modelBuilder.Entity<NotificationPreferenceEntity>(e =>
        {
            e.Property(x => x.DeviceOverridesJson).HasDefaultValue("{}");
            e.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
            e.Property(x => x.UpdatedAt).HasDefaultValueSql("now()");
        });

        modelBuilder.Entity<NotificationSubscriptionEntity>(e =>
        {
            e.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
            e.Property(x => x.UpdatedAt).HasDefaultValueSql("now()");
            e.HasIndex(x => new { x.Channel, x.EndpointHash }).IsUnique();
            e.HasIndex(x => new { x.UserId, x.Status });
        });

        modelBuilder.Entity<NotificationEventEntity>(e =>
        {
            e.Property(x => x.Sequence).UseIdentityAlwaysColumn();
            e.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
            e.Property(x => x.UpdatedAt).HasDefaultValueSql("now()");
            e.HasIndex(x => x.Sequence).IsUnique();
            e.HasIndex(x => new { x.FanoutStatus, x.NextFanoutAt });
            e.HasIndex(x => new { x.UserId, x.CreatedAt });
            e.HasIndex(x => new { x.UserId, x.DedupeKey }).IsUnique();
        });

        modelBuilder.Entity<NotificationDeliveryEntity>(e =>
        {
            e.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
            e.Property(x => x.UpdatedAt).HasDefaultValueSql("now()");
            e.HasIndex(x => new { x.EventId, x.SubscriptionId }).IsUnique();
            e.HasIndex(x => new { x.Status, x.NextAttemptAt });
            e.HasIndex(x => x.SubscriptionId);
            e.HasIndex(x => new { x.UserId, x.CreatedAt });
            e.HasOne(x => x.Event).WithMany().HasForeignKey(x => x.EventId)
                .OnDelete(DeleteBehavior.Cascade);
            e.HasOne<NotificationSubscriptionEntity>().WithMany()
                .HasForeignKey(x => x.SubscriptionId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<NotificationCategoryPreferenceEntity>(e =>
        {
            e.HasIndex(x => new { x.UserId, x.DeviceId, x.CategoryKey }).IsUnique();
            e.HasIndex(x => new { x.UserId, x.DeviceId });
            e.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
            e.Property(x => x.UpdatedAt).HasDefaultValueSql("now()");
        });

        modelBuilder.Entity<NotificationEventDeviceStateEntity>(e =>
        {
            e.HasIndex(x => new { x.EventId, x.DeviceId }).IsUnique();
            e.HasIndex(x => new { x.UserId, x.DeviceId, x.UpdatedAt });
            e.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
            e.Property(x => x.UpdatedAt).HasDefaultValueSql("now()");
            e.HasOne<NotificationEventEntity>()
                .WithMany()
                .HasForeignKey(x => x.EventId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AiProviderSettingEntity>(e =>
        {
            e.Property(a => a.Provider).HasDefaultValue("litellm");
            e.Property(a => a.Status).HasDefaultValue("disabled");
            e.Property(a => a.CreatedAt).HasDefaultValueSql("now()");
            e.Property(a => a.UpdatedAt).HasDefaultValueSql("now()");
            e.HasIndex(a => a.Provider).IsUnique();
            e.HasIndex(a => a.Status);
        });

        modelBuilder.Entity<AiRequestLogEntity>(e =>
        {
            e.HasIndex(a => new { a.UserId, a.ClientRequestId }).IsUnique()
                .HasFilter("client_request_id IS NOT NULL");
            e.HasIndex(a => new { a.Status, a.ExecutionExpiresAt });
            e.Property(a => a.Provider).HasDefaultValue("litellm");
            e.Property(a => a.RequestMessagesJson).HasDefaultValue("[]");
            e.Property(a => a.RequestPayloadJson).HasDefaultValue("{}");
            e.Property(a => a.ResponseRawJson).HasDefaultValue("{}");
            e.Property(a => a.SchemaValidationErrorsJson).HasDefaultValue("[]");
            e.Property(a => a.MetadataJson).HasDefaultValue("{}");
            e.Property(a => a.EstimatedCost).HasPrecision(18, 8);
            e.HasIndex(a => a.UserId);
            e.HasIndex(a => a.Module);
            e.HasIndex(a => a.Purpose);
            e.HasIndex(a => a.Model);
            e.HasIndex(a => a.Status);
            e.HasIndex(a => a.StartedAt);
            e.HasIndex(a => new { a.ProviderConnectionId, a.InitiatedAt });
            e.HasIndex(a => new { a.ProviderConnectionId, a.StartedAt });
            e.HasIndex(a => a.ReminderPendingId).HasFilter("reminder_pending_id IS NOT NULL");
            e.HasIndex(a => new { a.SourceObjectType, a.SourceObjectId });
            e.HasIndex(a => a.CorrelationId);
            e.HasOne<AiProviderConnectionEntity>().WithMany()
                .HasForeignKey(a => a.ProviderConnectionId).OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<AiCallImageEntity>(e =>
        {
            e.HasIndex(x => new { x.LogId, x.Index }).IsUnique();
            e.HasOne<AiRequestLogEntity>().WithMany().HasForeignKey(x => x.LogId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<AiCallAudioEntity>(e =>
        {
            e.HasIndex(x => x.LogId).IsUnique();
            e.HasOne<AiRequestLogEntity>().WithMany().HasForeignKey(x => x.LogId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<AiAsrJobEntity>(e =>
        {
            e.HasIndex(x => new { x.OwnerId, x.ClientRequestId }).IsUnique();
            e.HasIndex(x => new { x.Status, x.ExecutionExpiresAt });
            e.HasOne<AiRequestLogEntity>().WithMany().HasForeignKey(x => x.LogId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<AiAsrTransportObservationEntity>(e =>
        {
            e.HasIndex(x => new { x.OwnerId, x.ClientRequestId, x.TransportKind, x.Source })
                .HasDatabaseName("IX_ai_asr_transport_observations_owner_kind_source")
                .IsUnique();
            e.HasIndex(x => x.LogId);
            e.HasOne<AiRequestLogEntity>().WithMany().HasForeignKey(x => x.LogId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AiModelProfileEntity>(e =>
        {
            e.HasIndex(a => a.NormalizedName).IsUnique();
            e.Property(a => a.Revision).IsConcurrencyToken();
            e.HasOne<AiProviderConnectionEntity>().WithMany()
                .HasForeignKey(a => a.ProviderConnectionId).OnDelete(DeleteBehavior.SetNull);
        });
        modelBuilder.Entity<AiModelPricingEntity>(e =>
        {
            e.Property(x => x.Revision).IsConcurrencyToken();
            e.HasOne<AiModelProfileEntity>().WithOne()
                .HasForeignKey<AiModelPricingEntity>(x => x.ModelId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<AiProviderConnectionEntity>(e =>
        {
            e.HasIndex(x => x.NormalizedName).IsUnique();
            e.Property(x => x.Revision).IsConcurrencyToken();
            e.Property(x => x.SchedulingRevision).IsConcurrencyToken();
            e.HasCheckConstraint("CK_ai_provider_connections_standard_concurrency_limit_positive",
                "standard_concurrency_limit > 0");
            e.HasCheckConstraint("CK_ai_provider_connections_batch_concurrency_limit_positive",
                "batch_concurrency_limit > 0");
        });
        modelBuilder.Entity<AiProviderDispatchLeaseEntity>(e =>
        {
            e.HasIndex(x => new { x.ConnectionId, x.RequestKey }).IsUnique();
            e.HasIndex(x => new { x.ConnectionId, x.Kind, x.Status, x.CreatedAt, x.Id });
            e.HasIndex(x => new { x.Status, x.LeaseExpiresAt });
            e.HasOne<AiProviderConnectionEntity>().WithMany()
                .HasForeignKey(x => x.ConnectionId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<AiRequestLogEntity>().WithMany()
                .HasForeignKey(x => x.RequestLogId).OnDelete(DeleteBehavior.SetNull);
        });
        modelBuilder.Entity<AiUsageLimitRuleEntity>(e =>
        {
            e.Property(x => x.Revision).IsConcurrencyToken();
            e.Property(x => x.CostLimit).HasPrecision(18, 8);
            e.HasOne<AiProviderConnectionEntity>().WithOne()
                .HasForeignKey<AiUsageLimitRuleEntity>(x => x.ConnectionId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<AiUsageLimitLeaseEntity>(e =>
        {
            e.HasIndex(x => new { x.ConnectionId, x.RequestKey }).IsUnique();
            e.HasIndex(x => new { x.ConnectionId, x.ExpiresAt });
            e.HasOne<AiProviderConnectionEntity>().WithMany()
                .HasForeignKey(x => x.ConnectionId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<AiUsageReminderEventEntity>(e =>
        {
            e.HasIndex(x => new { x.ConnectionId, x.Period, x.CycleKey, x.Level }).IsUnique();
            e.HasOne<AiProviderConnectionEntity>().WithMany()
                .HasForeignKey(x => x.ConnectionId).OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<AiUsageReminderEventReadEntity>(e =>
        {
            e.HasIndex(x => new { x.EventId, x.UserId }).IsUnique();
            e.HasOne<AiUsageReminderEventEntity>().WithMany()
                .HasForeignKey(x => x.EventId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<AiModelRuntimeEntity>(e =>
        {
            e.Property(a => a.Revision).IsConcurrencyToken();
            e.Property(a => a.CallContentRetentionDays).HasDefaultValue(30);
            e.HasOne<AiModelProfileEntity>().WithMany().HasForeignKey(a => a.TextModelId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<AiModelProfileEntity>().WithMany().HasForeignKey(a => a.VisionModelId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<AiModelProfileEntity>().WithMany().HasForeignKey(a => a.TranscriptionModelId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<AiModelProfileEntity>().WithMany().HasForeignKey(a => a.NoteOrganizationModelId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<AiModelProfileEntity>().WithMany().HasForeignKey(a => a.NoteTodoModelId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<AiModelProfileEntity>().WithMany().HasForeignKey(a => a.CalendarPlanningModelId).OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<NoteAsrRouteConfigEntity>(e => e.Property(x => x.Revision).IsConcurrencyToken());
        modelBuilder.Entity<NoteProcessingPreferenceEntity>(e =>
        {
            e.HasKey(x => x.OwnerId);
            e.Property(x => x.Revision).IsConcurrencyToken();
            e.Property(x => x.AutoNoteProcessingEnabled).HasDefaultValue(false);
            e.Property(x => x.StandingAuthorizationTargetRevision);
            e.Property(x => x.StandingAuthorizationPossibleChargeAcknowledged)
                .HasDefaultValue(false);
        });
        modelBuilder.Entity<NoteMcpOperationEntity>(e =>
        {
            // The identity row is permanent: response bodies may be purged, but
            // (owner_id, request_id) and the bound fingerprint must survive every cleanup.
            e.HasKey(x => new { x.OwnerId, x.RequestId });
            e.Property(x => x.Operation).HasMaxLength(128);
            e.Property(x => x.OperationId).HasMaxLength(64);
            e.Property(x => x.Fingerprint).HasMaxLength(64);
            e.Property(x => x.State).HasMaxLength(16);
            e.Property(x => x.ReceiptStatus).HasMaxLength(16);
            e.Property(x => x.Message).HasMaxLength(500);
            e.Property(x => x.ErrorMessage).HasMaxLength(500);
            e.HasIndex(x => new { x.OwnerId, x.State, x.CompletedAt });
        });

        modelBuilder.Entity<NoteMcpUsagePublishPendingEntity>(e =>
        {
            e.HasKey(x => x.OwnerId);
            e.ToTable("note_mcp_usage_publish_pending");
        });

        modelBuilder.Entity<NoteAsrNodeEntity>(e =>
        {
            e.HasIndex(x => new { x.OwnerId, x.NodeId }).IsUnique();
            e.HasIndex(x => new { x.OwnerId, x.LastHeartbeatAt });
        });
        modelBuilder.Entity<NoteAsrResourceDecisionEntity>(e =>
        {
            e.HasIndex(x => new { x.OwnerId, x.NodeId, x.ClaimKey }).IsUnique();
            e.HasIndex(x => new { x.OwnerId, x.NodeId, x.CreatedAt });
            e.HasOne<NoteAsrNodeEntity>().WithMany().HasForeignKey(x => x.NodeId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<NoteAsrAttemptEntity>(e =>
        {
            e.HasIndex(x => new { x.OwnerId, x.TaskId }).IsUnique();
            e.HasIndex(x => new { x.OwnerId, x.State, x.CreatedAt });
            e.Property(x => x.FencingToken).IsConcurrencyToken();
        });
        modelBuilder.Entity<NoteAsrLeaseEntity>(e =>
        {
            e.HasIndex(x => new { x.OwnerId, x.Status, x.ExpiresAt });
            e.HasIndex(x => new { x.OwnerId, x.AttemptId, x.FencingToken });
            // A relational database, not application locking, is the single-winner authority.
            e.HasIndex(x => x.AttemptId).IsUnique().HasFilter("\"status\" = 'Active'");
            e.HasIndex(x => new { x.OwnerId, x.NodeId }).IsUnique().HasFilter("\"status\" = 'Active'");
            e.HasOne<NoteAsrAttemptEntity>().WithMany().HasForeignKey(x => x.AttemptId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<NoteAsrAckReceiptEntity>(e =>
        {
            e.HasIndex(x => new { x.OwnerId, x.AttemptId, x.FencingToken });
            e.HasIndex(x => new { x.OwnerId, x.Kind, x.ProviderHandle });
            e.HasIndex(x => new { x.OwnerId, x.ProviderHandle }).IsUnique().HasFilter("\"kind\" = 'claim'");
            e.HasIndex(x => new { x.AttemptId, x.FencingToken, x.Kind }).IsUnique()
                .HasFilter("\"kind\" IN ('complete', 'fail')");
            e.HasIndex(x => new { x.AttemptId, x.FencingToken, x.SegmentIndex }).IsUnique()
                .HasFilter("\"kind\" = 'segment'");
        });
        modelBuilder.Entity<NoteAsrSegmentEvidenceEntity>(e =>
        {
            e.HasIndex(x => new { x.OwnerId, x.TaskId, x.VersionId });
            e.HasIndex(x => new { x.OwnerId, x.AttemptId, x.FencingToken, x.SegmentIndex, x.ReceiptKind })
                .IsUnique();
            e.HasOne<NoteAsrAttemptEntity>().WithMany().HasForeignKey(x => x.AttemptId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<NoteAsrBatchJobEntity>(e =>
        {
            e.Property(x => x.Revision).IsConcurrencyToken();
            e.HasIndex(x => new { x.OwnerId, x.TaskId }).IsUnique();
            e.HasIndex(x => new { x.OwnerId, x.Status, x.UpdatedAt });
            e.HasIndex(x => x.BatchId).IsUnique().HasFilter("\"batch_id\" IS NOT NULL");
        });
        modelBuilder.Entity<RecycleBinOperationEntity>(e =>
        {
            e.HasIndex(x => new { x.UserId, x.OperationId }).IsUnique();
            e.HasIndex(x => new { x.UserId, x.Status, x.LeaseExpiresAt });
            e.Property(x => x.ProcessingToken).IsConcurrencyToken();
            e.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
            e.Property(x => x.UpdatedAt).HasDefaultValueSql("now()");
        });
        modelBuilder.Entity<RecycleBinPurgeIntentEntity>(e =>
        {
            e.HasIndex(x => new { x.UserId, x.Domain, x.ItemId, x.Generation }).IsUnique();
            e.HasIndex(x => new { x.UserId, x.Phase, x.LeaseExpiresAt });
            e.Property(x => x.LeaseToken).IsConcurrencyToken();
            e.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
            e.Property(x => x.UpdatedAt).HasDefaultValueSql("now()");
        });
        modelBuilder.Entity<SearchIndexStateEntity>(e =>
        {
            e.ToTable("search_index_states");
            e.HasKey(x => new { x.OwnerId, x.Domain });
            e.Property(x => x.OwnerId).HasColumnName("owner_id");
            e.Property(x => x.Domain).HasColumnName("domain").HasMaxLength(16);
            e.Property(x => x.ActiveSearchIndexId).HasColumnName("active_search_index_id");
            e.Property(x => x.RunningSearchIndexId).HasColumnName("running_search_index_id");
            e.Property(x => x.Mode).HasColumnName("mode").HasMaxLength(16);
            e.Property(x => x.Attempt).HasColumnName("attempt").HasDefaultValue(0);
            e.Property(x => x.RequestId).HasColumnName("request_id").HasMaxLength(128);
            e.Property(x => x.CorrelationId).HasColumnName("correlation_id").HasMaxLength(128);
            e.Property(x => x.StartedAt).HasColumnName("started_at");
            e.Property(x => x.LastSucceededAt).HasColumnName("last_succeeded_at");
            e.Property(x => x.LastFailedAt).HasColumnName("last_failed_at");
            e.Property(x => x.ErrorCode).HasColumnName("error_code").HasMaxLength(32);
            e.Property(x => x.ErrorMessage).HasColumnName("error_message");
            e.Property(x => x.AffectedCount).HasColumnName("affected_count").HasDefaultValue(0);
            e.Property(x => x.ContentRevision).HasColumnName("content_revision").HasDefaultValue(0);
            e.Property(x => x.Revision).HasColumnName("revision").IsConcurrencyToken();
        });
        modelBuilder.Entity<SearchIndexDocumentEntity>(e =>
        {
            e.ToTable("search_index_documents");
            e.HasKey(x => new { x.OwnerId, x.Domain, x.SearchIndexId, x.DocumentId });
            e.Property(x => x.OwnerId).HasColumnName("owner_id");
            e.Property(x => x.Domain).HasColumnName("domain").HasMaxLength(16);
            e.Property(x => x.SearchIndexId).HasColumnName("search_index_id");
            e.Property(x => x.DocumentId).HasColumnName("document_id").HasMaxLength(512);
            e.Property(x => x.PayloadJson).HasColumnName("payload_json").HasColumnType("jsonb");
            e.Property(x => x.ContentHash).HasColumnName("content_hash").HasMaxLength(64);
            e.Property(x => x.IndexedAt).HasColumnName("indexed_at").HasDefaultValueSql("now()");
            e.HasIndex(x => new { x.OwnerId, x.Domain, x.SearchIndexId });
        });
        modelBuilder.Entity<SearchIndexRunEntity>(e =>
        {
            e.ToTable("search_index_runs");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.OwnerId).HasColumnName("owner_id");
            e.Property(x => x.Domain).HasColumnName("domain").HasMaxLength(16);
            e.Property(x => x.SearchIndexId).HasColumnName("search_index_id");
            e.Property(x => x.Mode).HasColumnName("mode").HasMaxLength(16);
            e.Property(x => x.Attempt).HasColumnName("attempt");
            e.Property(x => x.RequestId).HasColumnName("request_id").HasMaxLength(128);
            e.Property(x => x.CorrelationId).HasColumnName("correlation_id").HasMaxLength(128);
            e.Property(x => x.ErrorCode).HasColumnName("error_code").HasMaxLength(32);
            e.Property(x => x.ErrorMessage).HasColumnName("error_message");
            e.Property(x => x.StartedAt).HasColumnName("started_at");
            e.Property(x => x.CompletedAt).HasColumnName("completed_at");
            e.Property(x => x.AffectedCount).HasColumnName("affected_count").HasDefaultValue(0);
            e.HasIndex(x => new { x.OwnerId, x.Domain, x.StartedAt });
            e.HasIndex(x => x.CorrelationId);
        });
        modelBuilder.Entity<SearchResultSnapshotEntity>(e =>
        {
            e.ToTable("search_result_snapshots");
            e.HasKey(x => x.Revision);
            e.Property(x => x.Revision).HasColumnName("revision").HasMaxLength(64);
            e.Property(x => x.OwnerId).HasColumnName("owner_id");
            e.Property(x => x.RequestHash).HasColumnName("request_hash").HasMaxLength(64);
            e.Property(x => x.PayloadJson).HasColumnName("payload_json").HasColumnType("jsonb");
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("now()");
            e.Property(x => x.ExpiresAt).HasColumnName("expires_at");
            e.HasIndex(x => new { x.OwnerId, x.ExpiresAt });
        });

        Assembly[] moduleAssemblies;
        lock (_moduleAssembliesLock)
        {
            moduleAssemblies = _moduleAssemblies.ToArray();
        }

        foreach (var assembly in moduleAssemblies)
        {
            modelBuilder.ApplyConfigurationsFromAssembly(assembly);
        }

        ApplyUserIsolationFilters(modelBuilder);
    }

    /// <summary>
    /// 为所有实现 <see cref="IUserOwnedEntity"/> 的实体追加按用户隔离的全局查询过滤器：
    /// <c>e =&gt; CurrentUserId == null || e.UserId == CurrentUserId</c>。
    /// 与实体已有的软删等过滤器以 AND 组合，而非覆盖。
    ///
    /// <para>
    /// <c>protected internal</c>：测试用的派生上下文要复用**同一份**实现，而不是照抄一份
    /// （照抄会漂移 —— 隔离口径一旦变化，跨用户回归断言会静默失去鉴别力）。
    /// </para>
    /// </summary>
    protected internal void ApplyUserIsolationFilters(ModelBuilder modelBuilder)
    {
        foreach (var entityType in modelBuilder.Model.GetEntityTypes())
        {
            var clrType = entityType.ClrType;
            if (!typeof(IUserOwnedEntity).IsAssignableFrom(clrType)) continue;

            var parameter = System.Linq.Expressions.Expression.Parameter(clrType, "e");
            var userId = System.Linq.Expressions.Expression.Property(parameter, nameof(IUserOwnedEntity.UserId));
            var currentUserId = System.Linq.Expressions.Expression.Property(
                System.Linq.Expressions.Expression.Constant(this), nameof(CurrentUserId));
            // e => CurrentUserId == null || (Guid?)e.UserId == CurrentUserId
            // 注意：比较在 Guid? 侧进行，避免 InMemory 提供程序对 (Guid)null 求值抛 "Nullable object must have a value"
            var noUser = System.Linq.Expressions.Expression.Equal(
                currentUserId, System.Linq.Expressions.Expression.Constant(null, typeof(Guid?)));
            var match = System.Linq.Expressions.Expression.Equal(
                System.Linq.Expressions.Expression.Convert(userId, typeof(Guid?)), currentUserId);
            var isolation = (System.Linq.Expressions.LambdaExpression)System.Linq.Expressions.Expression.Lambda(
                System.Linq.Expressions.Expression.OrElse(noUser, match), parameter);

            var existing = entityType.GetQueryFilter();
            entityType.SetQueryFilter(existing is null ? isolation : CombineFilters(existing, isolation));
        }
    }

    private static System.Linq.Expressions.LambdaExpression CombineFilters(
        System.Linq.Expressions.LambdaExpression first,
        System.Linq.Expressions.LambdaExpression second)
    {
        var parameter = System.Linq.Expressions.Expression.Parameter(first.Parameters[0].Type, "e");
        var firstBody = new ParameterReplacer(first.Parameters[0], parameter).Visit(first.Body);
        var secondBody = new ParameterReplacer(second.Parameters[0], parameter).Visit(second.Body);
        return System.Linq.Expressions.Expression.Lambda(
            System.Linq.Expressions.Expression.AndAlso(firstBody!, secondBody!), parameter);
    }

    private sealed class ParameterReplacer(
        System.Linq.Expressions.ParameterExpression from,
        System.Linq.Expressions.ParameterExpression to) : System.Linq.Expressions.ExpressionVisitor
    {
        protected override System.Linq.Expressions.Expression VisitParameter(
            System.Linq.Expressions.ParameterExpression node) => node == from ? to : node;
    }

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        optionsBuilder.ReplaceService<IModelCacheKeyFactory, PimDbContextModelCacheKeyFactory>();
    }

    private void RefreshAiProviderSettingUpdatedAt()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var entry in ChangeTracker.Entries<AiProviderSettingEntity>())
        {
            if (entry.State == EntityState.Modified)
            {
                entry.Entity.UpdatedAt = now;
            }
        }
    }
}
