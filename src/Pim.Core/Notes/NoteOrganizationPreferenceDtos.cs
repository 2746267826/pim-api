using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace Pim.Core.Notes;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum NoteOrganizationMode
{
    Auto,
    Class,
    Meeting,
    General
}

public sealed record NoteOrganizationPreferencesDto(
    Guid Revision,
    NoteOrganizationMode Mode,
    string Instruction);

public sealed record SaveNoteOrganizationPreferencesRequest(
    Guid ExpectedRevision,
    NoteOrganizationMode Mode,
    [property: Required, MaxLength(20000)] string Instruction);
