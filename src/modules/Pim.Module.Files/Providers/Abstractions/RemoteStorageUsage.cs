using System.Globalization;
using System.Text.Json;

namespace Pim.Module.Files.Providers.Abstractions;

/// <summary>Provider-specific quota reads are independent of directory sync and root discovery.</summary>
public interface IStorageUsageProvider
{
    Task<RemoteStorageUsage> ReadStorageAsync(FileProviderContext context, CancellationToken ct);
}

public sealed record RemoteStorageUsage(string MeasurementScope, long? UsedBytes, long? QuotaBytes,
    long? RemainingBytes, long? TrashBytes, long? DriveBytes = null, string? QuotaState = null)
{
    // Drive v3 serializes int64 as strings. Missing data is unknown, malformed data is a failed refresh.
    public static long? ReadBytes(JsonElement quota, string name)
    {
        if (quota.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        if (quota.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Invalid storage quota");
        if (!quota.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) && number >= 0)
            return number;
        if (value.ValueKind == JsonValueKind.String &&
            long.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) &&
            parsed >= 0)
            return parsed;
        throw new InvalidDataException("Invalid storage quota value");
    }
}
