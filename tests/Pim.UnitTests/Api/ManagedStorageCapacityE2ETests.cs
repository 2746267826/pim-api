using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Pim.Core.Common;
using Pim.Infrastructure.Storage;
using Pim.Module.Files.DTOs;
using Pim.UnitTests.Harness.RealDb;
using Xunit;

namespace Pim.UnitTests.Api;

/// <summary>
/// HTTP boundary coverage for the deliberately limited built-in capacity slice.
/// The test writes synthetic blob bytes into an isolated storage root and never
/// treats this result as a complete K04 storage accounting report.
/// </summary>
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
