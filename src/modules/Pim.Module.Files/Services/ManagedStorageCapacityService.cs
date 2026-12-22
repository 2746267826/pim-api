using Microsoft.Extensions.Logging;
using Pim.Core.Exceptions;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Storage;
using Pim.Module.Files.DTOs;
using Pim.Module.Files.Providers.Local;

namespace Pim.Module.Files.Services;

/// <summary>
/// Reads the current user's built-in storage snapshot.
///
/// The service intentionally has no cloud-provider fallback. The route exposes
/// the existing ManagedBinaryStore measurement with its fixed scope label and
/// does not turn a different provider's capacity into a local-looking value.
/// </summary>
public sealed class ManagedStorageCapacityService(
    PimDbContext db,
    ICurrentUserService currentUser,
    ManagedBinaryStore binaries,
    ILogger<ManagedStorageCapacityService> logger)
{
    public async Task<ManagedStorageCapacityDto> GetAsync(Guid providerId, CancellationToken ct = default)
    {
        var userId = currentUser.UserId ?? throw new DomainException(1002, "未登录");

        // The built-in provider ID is deterministic per user. Checking it before
        // provisioning avoids disclosing whether a foreign provider row exists.
        if (providerId != LocalFileProvider.IdFor(userId))
            throw new DomainException(5104, "文件来源不存在");

        var phase = "provider-account";
        try
        {
            await BuiltinLocalAccount.EnsureAsync(db, userId, ct);
            phase = "managed-blob-scan";
            return ManagedStorageCapacityDto.From(providerId, await binaries.GetUsageAsync(userId, ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (DomainException exception)
        {
            logger.LogWarning(
                "Managed capacity query failed at {Phase} for user {UserId} and provider {ProviderId} with error code {ErrorCode}",
                phase,
                userId,
                providerId,
                exception.ErrorCode);
            throw;
        }
        catch (Exception exception)
        {
            logger.LogError(
                "Managed capacity query failed at {Phase} for user {UserId} and provider {ProviderId} with failure type {FailureType}",
                phase,
                userId,
                providerId,
                exception.GetType().Name);
            throw;
        }
    }
}
