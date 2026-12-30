namespace Pim.Core.Notes;

public sealed record NoteDerivedTaskSuggestionDraft(
    string Kind,
    string Title,
    string? Description,
    int Priority,
    string? Due,
    string? Start,
    string? End,
    string? TimeZoneId,
    string? SourceReference,
    string? ActionReference = null);
