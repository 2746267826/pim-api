using System.ComponentModel.DataAnnotations;

namespace Pim.Core.Notes;

public static class NoteExportSections
{
    public const string Original = "original";
    public const string Summary = "summary";
    public const string Overview = "overview";
    public const string Transcript = "transcript";

    public static IReadOnlyList<string> Ordered { get; } =
        [Original, Summary, Overview, Transcript];
}

public sealed record NoteExportRequest(
    [property: Required, MinLength(64), MaxLength(64)] string SnapshotId,
    [property: Required, MinLength(1), MaxLength(4)] IReadOnlyList<string> Sections,
    [property: Required, MaxLength(16)] string Format);

public sealed record NoteExportSectionOptionDto(
    string Section,
    bool Available,
    string? UnavailableReason,
    Guid? VersionId,
    bool Partial,
    int ItemCount,
    int CompletedItems,
    int TotalItems);

public sealed record NoteExportOptionsDto(
    Guid NoteId,
    string Title,
    Guid SourceVersionId,
    string SnapshotId,
    IReadOnlyList<NoteExportSectionOptionDto> Sections);
