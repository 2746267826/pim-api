using System.ComponentModel.DataAnnotations;

namespace Pim.Core.Notes;

public sealed record FailNoteMaterialUploadRequest(
    [property: MaxLength(2048)] string? Reason = null);
