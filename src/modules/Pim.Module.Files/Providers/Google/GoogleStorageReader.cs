using Microsoft.Extensions.DependencyInjection;
using Pim.Module.Files.Providers.Abstractions;

namespace Pim.Module.Files.Providers.Google;

public sealed class GoogleStorageReader(IServiceProvider services, FileProviderContext context) : IStorageUsageProvider
{
    public async Task<RemoteStorageUsage> ReadStorageAsync(FileProviderContext _, CancellationToken ct)
    {
        var token = await context.AccessToken(ct);
        var about = await services.GetRequiredService<GoogleDriveClient>().GetAboutStorageAsync(token, ct);
        return new("google-account", about.UsedBytes, about.QuotaBytes, about.RemainingBytes,
            about.TrashBytes, about.DriveBytes);
    }
}
