using Pim.Core.Notes;
using Pim.Infrastructure.Notes;

namespace Pim.Module.NoteTaskSuggestions.Services;

internal sealed record NoteTaskSuggestionSource(
    Guid NoteId,
    Guid ArtifactId,
    Guid ArtifactVersionId,
    string ContentMarkdown,
    string ContentSha256,
    string InputSha256,
    string ManifestSha256,
    Guid? GenerationTaskId)
{
    public NoteDerivedArtifactKind ArtifactKind { get; init; }
    public NoteDerivedVersionAuthor Author { get; init; }
    public Guid? AiCallLogId { get; init; }
    public Guid? ModelProfileId { get; init; }
    public Guid? ModelRevision { get; init; }
    public string? ModelEndpoint { get; init; }
    public string PromptVersion { get; init; } = string.Empty;
    public IReadOnlyList<NoteDerivedTaskSuggestionDraft>? Recommendations { get; init; }
    public string SourceReferenceCorpus { get; init; } = string.Empty;
}

internal interface INoteTaskSuggestionSourceReader
{
    Task<NoteTaskSuggestionSource> ReadAsync(Guid artifactId, Guid versionId, CancellationToken ct);
}

internal sealed class DerivedNoteTaskSuggestionSourceReader(NoteDerivedService derived)
    : INoteTaskSuggestionSourceReader
{
    public async Task<NoteTaskSuggestionSource> ReadAsync(
        Guid artifactId, Guid versionId, CancellationToken ct)
    {
        var version = await derived.GetVersionAsync(artifactId, versionId, ct);
        var artifact = await derived.GetArtifactAsync(artifactId, ct);
        var sourceReferenceCorpus = await derived.GetSourceReferenceCorpusAsync(artifactId, versionId, ct);
        return new(
            artifact.NoteId,
            version.ArtifactId,
            version.VersionId,
            version.ContentMarkdown,
            version.ContentSha256,
            version.InputSha256,
            version.ManifestSha256,
            version.GenerationTaskId)
        {
            ArtifactKind = version.Kind,
            Author = version.Author,
            AiCallLogId = version.AiCallLogId,
            ModelProfileId = version.ModelProfileId,
            ModelRevision = version.ModelRevision,
            ModelEndpoint = version.ModelEndpoint,
            PromptVersion = version.PromptVersion,
            Recommendations = version.Recommendations,
            SourceReferenceCorpus = sourceReferenceCorpus
        };
    }
}
