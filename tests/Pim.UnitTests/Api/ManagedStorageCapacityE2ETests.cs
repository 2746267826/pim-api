using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Pim.Core.Common;
using Pim.Infrastructure.Storage;
using Pim.Module.Files.DTOs;
using Pim.Module.Files.Providers.Local;
using Pim.Module.Files.Services;
using Pim.UnitTests.Harness.RealDb;
using Xunit;

namespace Pim.UnitTests.Api;

/// <summary>HTTP boundary coverage for compatibility and unified K04 storage APIs.</summary>
[Collection("files-e2e")]
public sealed class ManagedStorageCapacityE2ETests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pim-managed-capacity-http", Guid.NewGuid().ToString("N"));
    private readonly WebApplicationFactory<Program> _factory;

    public ManagedStorageCapacityE2ETests()
    {
        _factory = AuthRegistrationTestHost.Create(AuthRegistrationTestHost.NewDbName("managed-capacity"))
            .WithWebHostBuilder(builder => builder
                .UseEnvironment("Test")
                .UseSetting("ManagedStorage:Root", Path.Combine(_root, "storage"))
                .UseSetting("ManagedStorage:MaxUserBytes", "4")
                .UseSetting("ManagedStorage:MaxUserObjects", "1")
                .UseSetting("NativeNotes:StorageRoot", Path.Combine(_root, "notes"))
                .UseSetting("DataProtection:KeysPath", Path.Combine(_root, "keys")));
    }

    [Fact]
    public async Task CapacityEndpointExposesManagedBlobScopeAndPreservesMeasuredOverQuotaValue()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "managed-capacity-owner");
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var providers = await Data<IReadOnlyList<FileProviderDto>>(await client.GetAsync("/api/v1/files/providers"));
        var local = Assert.Single(providers, provider => provider.Provider == "local");

        var store = _factory.Services.GetRequiredService<ManagedBinaryStore>();
        var path = store.ObjectPath(owner.UserId, ManagedBinaryStore.Files, Guid.NewGuid(), new string('a', 64));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, [1, 2, 3, 4, 5]);

        var capacity = await Data<ManagedStorageCapacityDto>(
            await client.GetAsync($"/api/v1/files/providers/{local.Id}/capacity"));

        Assert.Equal(local.Id, capacity.ProviderId);
        Assert.Equal(ManagedBinaryUsage.ManagedBlobObjectsScope, capacity.MeasurementScope);
        Assert.Equal(5, capacity.UsedBytes);
        Assert.Equal(4, capacity.QuotaBytes);
        Assert.Equal(0, capacity.QuotaRemainingBytes);
        Assert.Equal(1, capacity.ObjectCount);
        Assert.Equal(1, capacity.ObjectQuota);
        Assert.Equal(0, capacity.ObjectQuotaRemaining);
        Assert.Equal(
            [
                "legacy-note-parts",
                "unreceived-reservations",
                "directory-and-database-metadata",
                "server-share-copies",
                "physical-volume-availability",
            ],
            capacity.ExcludedScopes);
    }

    [Fact]
    public async Task CapacityEndpointDoesNotReadAnotherUsersBuiltinProvider()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "managed-capacity-owner-a");
        var stranger = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "managed-capacity-owner-b");
        using var ownerClient = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        using var strangerClient = AuthRegistrationTestHost.Authed(_factory, stranger.AccessToken);
        var providers = await Data<IReadOnlyList<FileProviderDto>>(await ownerClient.GetAsync("/api/v1/files/providers"));
        var ownerLocal = Assert.Single(providers, provider => provider.Provider == "local");

        using var response = await strangerClient.GetAsync($"/api/v1/files/providers/{ownerLocal.Id}/capacity");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);

        using var nonManagedProvider = await ownerClient.GetAsync($"/api/v1/files/providers/{Guid.NewGuid()}/capacity");

        Assert.Equal(HttpStatusCode.NotFound, nonManagedProvider.StatusCode);
    }

    [Fact]
    public async Task CapacityEndpointRequiresAuthentication()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "managed-capacity-auth");
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var providers = await Data<IReadOnlyList<FileProviderDto>>(await client.GetAsync("/api/v1/files/providers"));
        var local = Assert.Single(providers, provider => provider.Provider == "local");
        using var anonymous = _factory.CreateClient();

        using var response = await anonymous.GetAsync($"/api/v1/files/providers/{local.Id}/capacity");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task StorageEndpointReturnsUnifiedAccountSnapshotAndAdminQuotaChangesRequireImpactConfirmation()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "managed-storage-owner");
        var administrator = await AuthRegistrationTestHost.SeedAndLoginAsync(
            _factory, "managed-storage-admin", role: "admin");
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        using var adminClient = AuthRegistrationTestHost.Authed(_factory, administrator.AccessToken);
        var providers = await Data<IReadOnlyList<FileProviderDto>>(await client.GetAsync("/api/v1/files/providers"));
        var local = Assert.Single(providers, provider => provider.Provider == "local");
        var storage = await Data<StorageSnapshotDto>(
            await client.GetAsync($"/api/v1/files/providers/{local.Id}/storage"));

        Assert.Equal("pim-server-account", storage.MeasurementScope);
        Assert.Equal(0, storage.UsedBytes);
        Assert.Equal(4, storage.QuotaBytes);
        Assert.Equal(4, storage.RemainingBytes);
        Assert.Equal(0, storage.ReservedBytes);
        Assert.Equal(4, storage.AllocatableBytes);
        Assert.Equal("connected", storage.State);
        Assert.NotNull(storage.RefreshedAt);

        var store = _factory.Services.GetRequiredService<ManagedBinaryStore>();
        await using (var bytes = new MemoryStream([1, 2, 3]))
            await store.PutAsync(owner.UserId, ManagedBinaryStore.Files, local.Id, bytes, 3);
        var admin = await Data<AccountStorageAdminDto>(
            await adminClient.GetAsync($"/api/v1/admin/users/{owner.UserId}/storage"));
        Assert.Equal(3, admin.Usage.UsedBytes);
        var operationId = Guid.NewGuid();
        var rejected = await adminClient.PutAsJsonAsync($"/api/v1/admin/users/{owner.UserId}/storage",
            new StorageQuotaChange(operationId, admin.Usage.Revision, admin.Usage.QuotaBytes,
                admin.Usage.UsedBytes, admin.Usage.ReservedBytes, admin.Usage.ObjectCount,
                admin.Usage.ObjectQuota, 2, false, false));
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);

        var savedResponse = await adminClient.PutAsJsonAsync($"/api/v1/admin/users/{owner.UserId}/storage",
            new StorageQuotaChange(operationId, admin.Usage.Revision, admin.Usage.QuotaBytes,
                admin.Usage.UsedBytes, admin.Usage.ReservedBytes, admin.Usage.ObjectCount,
                admin.Usage.ObjectQuota, 2, false, true));
        Assert.Equal(HttpStatusCode.OK, savedResponse.StatusCode);

        var saved = await Data<StorageQuotaOperationDto>(savedResponse);
        Assert.True(saved.OperationApplied);
        Assert.Equal(2, saved.Usage.QuotaBytes);
        var replay = await Data<StorageQuotaOperationDto>(await adminClient.GetAsync(
            $"/api/v1/admin/users/{owner.UserId}/storage/operations/{operationId}"));
        Assert.True(replay.OperationApplied);
        Assert.Equal(2, replay.Usage.QuotaBytes);

        var unlimitedId = Guid.NewGuid();
        var unlimitedResponse = await adminClient.PutAsJsonAsync($"/api/v1/admin/users/{owner.UserId}/storage",
            new StorageQuotaChange(unlimitedId, replay.Usage.Revision, replay.Usage.QuotaBytes,
                replay.Usage.UsedBytes, replay.Usage.ReservedBytes, replay.Usage.ObjectCount,
                replay.Usage.ObjectQuota, null, true, false));
        var unlimited = await Data<StorageQuotaOperationDto>(unlimitedResponse);
        Assert.True(unlimited.OperationApplied);
        Assert.Null(unlimited.Usage.QuotaBytes);

        var userView = await Data<StorageSnapshotDto>(
            await client.GetAsync($"/api/v1/files/providers/{local.Id}/storage"));
        Assert.Equal(3, userView.UsedBytes);
        Assert.Null(userView.QuotaBytes);
        Assert.Null(userView.RemainingBytes);
        Assert.Null(userView.AllocatableBytes);
    }

    [Fact]
    public async Task StorageCountsOneSharedPhysicalFileOnceAndMovesItToRecycleBreakdown()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "managed-storage-shared");
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var providers = await Data<IReadOnlyList<FileProviderDto>>(await client.GetAsync("/api/v1/files/providers"));
        var local = Assert.Single(providers, provider => provider.Provider == "local");
        var files = _factory.Services.GetRequiredService<LocalFileStore>();
        var content = new byte[] { 7, 8, 9, 10 };
        var first = await files.CreateAsync(owner.UserId, local.Id, LocalFileStore.RootId, "/",
            "first.bin", false, new MemoryStream(content), "application/octet-stream", content.Length);
        var second = await files.CreateAsync(owner.UserId, local.Id, LocalFileStore.RootId, "/",
            "second.bin", false, new MemoryStream(content), "application/octet-stream", content.Length);

        var shared = await Data<StorageSnapshotDto>(
            await client.GetAsync($"/api/v1/files/providers/{local.Id}/storage"));
        Assert.Equal(content.Length, shared.UsedBytes);
        Assert.Equal(content.Length, shared.Breakdown!.SharedBytes);
        Assert.Equal(0, shared.Breakdown.FileBytes);

        await files.SetTrashedAsync(owner.UserId, local.Id, first.Id, true);
        await files.SetTrashedAsync(owner.UserId, local.Id, second.Id, true);
        var recycled = await Data<StorageSnapshotDto>(
            await client.GetAsync($"/api/v1/files/providers/{local.Id}/storage"));
        Assert.Equal(content.Length, recycled.UsedBytes);
        Assert.Equal(content.Length, recycled.Breakdown!.RecycledBytes);
        Assert.Equal(0, recycled.Breakdown.SharedBytes);
    }

    [Fact]
    public async Task StorageEndpointKeepsLastCompleteSnapshotWhenLegacyMaterialsBecomeUnverifiable()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "managed-storage-stale");
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var providers = await Data<IReadOnlyList<FileProviderDto>>(await client.GetAsync("/api/v1/files/providers"));
        var local = Assert.Single(providers, provider => provider.Provider == "local");
        var confirmed = await Data<StorageSnapshotDto>(
            await client.GetAsync($"/api/v1/files/providers/{local.Id}/storage"));
        var path = Path.Combine(_root, "notes", owner.UserId.ToString("D"), "ledger.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "invalid");

        var snapshot = await Data<StorageSnapshotDto>(
            await client.GetAsync($"/api/v1/files/providers/{local.Id}/storage"));

        Assert.Equal("stale", snapshot.State);
        Assert.Equal(confirmed.UsedBytes, snapshot.UsedBytes);
        Assert.NotNull(snapshot.VerificationIssue);
        Assert.Null(snapshot.RemainingBytes);
        Assert.Null(snapshot.AllocatableBytes);
    }

    private static async Task<T> Data<T>(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<ApiResponse<T>>())!.Data!;
    }

    public void Dispose()
    {
        _factory.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
