namespace Pim.Module.Files.Services;

/// <summary>
/// Provider-scoped advisory key for file restores and local sync, trash, file purge
/// and note-attachment purge. Acquire it before files.lock and hold it through the
/// index commit so old catalog snapshots cannot revive retired handles.
/// </summary>
public static class FileRecycleLock
{
    public static long KeyFor(Guid userId, Guid providerId)
    {
        var userBytes = userId.ToByteArray();
        var providerBytes = providerId.ToByteArray();
        return BitConverter.ToInt64(userBytes, 0)
            ^ BitConverter.ToInt64(userBytes, 8)
            ^ BitConverter.ToInt64(providerBytes, 0)
            ^ BitConverter.ToInt64(providerBytes, 8);
    }
}
