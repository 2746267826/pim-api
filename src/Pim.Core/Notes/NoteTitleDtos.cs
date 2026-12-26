using System.ComponentModel.DataAnnotations;

namespace Pim.Core.Notes;

public sealed record NoteTitleDto(
    Guid Revision,
    string Title,
    bool IsModelModified,
    string? SuggestedTitle = null,
    Guid? SuggestedSourceVersionId = null);

public sealed record SaveNoteTitleRequest(
    Guid ExpectedRevision,
    [property: Required, MaxLength(500)] string Title);

public sealed record ApplyNoteTitleSuggestionRequest(
    Guid ExpectedRevision,
    Guid SourceVersionId,
    [property: Required, MaxLength(500)] string Title);

public sealed record NoteTitleMutationDto(NoteTitleDto Current, bool Applied);
