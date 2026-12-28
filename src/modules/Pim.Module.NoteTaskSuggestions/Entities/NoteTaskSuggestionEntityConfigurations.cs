using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Pim.Module.NoteTaskSuggestions.Entities;

public sealed class NoteTaskSuggestionExtractionEntityConfiguration
    : IEntityTypeConfiguration<NoteTaskSuggestionExtractionEntity>
{
    public void Configure(EntityTypeBuilder<NoteTaskSuggestionExtractionEntity> builder)
    {
        builder.Property(x => x.Revision).IsConcurrencyToken();
        builder.Property(x => x.SourceKind).HasDefaultValue(NoteTaskSuggestionSourceKinds.TextModel);
        builder.HasIndex(x => new { x.UserId, x.RequestId }).IsUnique();
        builder.HasIndex(x => new { x.UserId, x.Status, x.UpdatedAt });
        builder.HasIndex(x => new { x.UserId, x.NoteId, x.CreatedAt });
        builder.HasIndex(x => x.AiCallLogId);
    }
}

public sealed class NoteTaskSuggestionEntityConfiguration
    : IEntityTypeConfiguration<NoteTaskSuggestionEntity>
{
    public void Configure(EntityTypeBuilder<NoteTaskSuggestionEntity> builder)
    {
        builder.Property(x => x.Revision).IsConcurrencyToken();
        builder.Property(x => x.Kind).HasDefaultValue(NoteTaskSuggestionKinds.Task);
        builder.HasIndex(x => new { x.UserId, x.ExtractionId, x.Ordinal }).IsUnique();
        builder.HasIndex(x => new { x.UserId, x.NoteId, x.Status, x.UpdatedAt });
        builder.HasIndex(x => new { x.UserId, x.ConfirmRequestId }).IsUnique()
            .HasFilter("\"confirm_request_id\" IS NOT NULL");
        builder.HasIndex(x => x.TaskId);
        builder.HasIndex(x => x.EventId);
        builder.HasIndex(x => new { x.UserId, x.NoteId, x.StableItemKey, x.CreatedAt });
        builder.HasIndex(x => new { x.UserId, x.ArtifactVersionId, x.RecommendationIndex })
            .IsUnique()
            .HasFilter("\"recommendation_index\" IS NOT NULL");
        builder.HasIndex(x => new { x.UserId, x.NoteId, x.ItemFingerprint }).IsUnique()
            .HasDatabaseName("IX_note_task_suggestions_note_fingerprint_confirmed")
            .HasFilter("\"status\" = 'Confirmed' AND \"item_fingerprint\" IS NOT NULL");
        builder.HasOne(x => x.Extraction)
            .WithMany()
            .HasForeignKey(x => x.ExtractionId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class NoteTaskSuggestionLinkEntityConfiguration
    : IEntityTypeConfiguration<NoteTaskSuggestionLinkEntity>
{
    public void Configure(EntityTypeBuilder<NoteTaskSuggestionLinkEntity> builder)
    {
        builder.HasIndex(x => x.SuggestionId)
            .IsUnique()
            .HasFilter("\"is_current\" = TRUE");
        builder.HasIndex(x => new { x.UserId, x.NoteId, x.TargetId });
        builder.HasOne(x => x.Suggestion)
            .WithMany(x => x.Links)
            .HasForeignKey(x => x.SuggestionId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
