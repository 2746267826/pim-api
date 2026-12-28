using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Pim.Core.Ai;
using Pim.Core.Exceptions;
using Pim.Infrastructure.Ai;
using Pim.Infrastructure.Ai.Asr;
using Pim.Infrastructure.Ai.Asr.Mimo;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Secrets;
using Xunit;

namespace Pim.UnitTests.Ai;

public sealed class J07ApiKeySecretBoundaryTests : IDisposable
{
    private const string InitialKey = "j07-old-synthetic-credential-4e9a";
    private const string RotatedKey = "j07-new-synthetic-credential-b83f";
    private const string InitialEndpoint = "https://j07-initial.invalid/v1";
    private const string RotatedEndpoint = "https://j07-rotated.invalid/v1";
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private readonly PimDbContext _db;
    private readonly ISecretProtector _protector;
    private readonly AiModelSettingsService _settings;

    public J07ApiKeySecretBoundaryTests()
    {
        var options = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase("j07-secret-boundary-" + Guid.NewGuid().ToString("N"))
            .Options;
        _db = new PimDbContext(options);
        _protector = new DataProtectionSecretProtector(new EphemeralDataProtectionProvider());
        _settings = new AiModelSettingsService(_db, _protector);
    }

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task EncryptsAtRestAndNeverSerializesPlaintextOrCiphertext()
    {
        var request = CreateRequest();
        var saved = await _settings.SaveAsync(null, request, default);

        var row = await SnapshotAsync();
        Assert.True(saved.HasApiKey);
        Assert.NotEqual(InitialKey, row.Secret);
        Assert.NotEqual(string.Empty, row.Secret);
        Assert.DoesNotContain(InitialKey, row.Secret, StringComparison.Ordinal);
        Assert.Equal(InitialKey, _protector.Unprotect(row.Secret));

        var savedJson = JsonSerializer.Serialize(saved, WebJson);
        var listJson = JsonSerializer.Serialize(await _settings.ListAsync(default), WebJson);
        Assert.Contains("\"hasApiKey\":true", savedJson, StringComparison.Ordinal);
        Assert.Contains("\"hasApiKey\":true", listJson, StringComparison.Ordinal);
        foreach (var payload in new[] { savedJson, listJson })
        {
            Assert.DoesNotContain(InitialKey, payload, StringComparison.Ordinal);
            Assert.DoesNotContain(row.Secret, payload, StringComparison.Ordinal);
            Assert.DoesNotContain("\"apiKey\":", payload, StringComparison.Ordinal);
            Assert.DoesNotContain("\"apiKeySecret\":", payload, StringComparison.Ordinal);
        }

        var requestText = request.ToString();
        Assert.DoesNotContain(InitialKey, requestText, StringComparison.Ordinal);
        Assert.Contains("ApiKey = [protected]", requestText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BlankKeyAtUnchangedEndpointKeepsStoredSecretAndAdvancesRevision()
    {
        var created = await _settings.SaveAsync(null, CreateRequest(), default);
        var original = await SnapshotAsync();

        var updated = await _settings.SaveAsync(created.Id,
            UpdateRequest(created, key: null, name: "J07 改名模型"), default);

        var after = await SnapshotAsync();
        Assert.True(updated.HasApiKey);
        Assert.NotEqual(created.Revision, updated.Revision);
        Assert.NotEqual(created.Revision, after.Revision);
        Assert.Equal(updated.Revision, after.Revision);
        Assert.Equal(created.BaseUrl, updated.BaseUrl);
        Assert.Equal(original.Secret, after.Secret);
        Assert.Equal(InitialKey, _protector.Unprotect(after.Secret));
    }

    [Fact]
    public async Task BlankKeyAtChangedEndpointIsRejectedBeforePersistence()
    {
        var created = await _settings.SaveAsync(null, CreateRequest(), default);
        var before = await SnapshotAsync();

        var error = await Assert.ThrowsAsync<DomainException>(() => _settings.SaveAsync(created.Id,
            UpdateRequest(created, key: null, endpoint: RotatedEndpoint, name: "J07 不应落库"), default));

        Assert.Equal(40001, error.ErrorCode);
        Assert.Contains("API地址已变化", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(InitialKey, error.Message, StringComparison.Ordinal);
        Assert.Equal(before, await SnapshotAsync());
    }

    [Fact]
    public async Task StaleExpectedRevisionIsRejectedWithoutChangingStoredState()
    {
        var created = await _settings.SaveAsync(null, CreateRequest(), default);
        var latest = await _settings.SaveAsync(created.Id,
            UpdateRequest(created, key: null, name: "J07 当前版本"), default);
        var before = await SnapshotAsync();

        var error = await Assert.ThrowsAsync<DomainException>(() => _settings.SaveAsync(created.Id,
            UpdateRequest(latest, key: null, revision: created.Revision, name: "J07 过期草稿"), default));

        Assert.Equal(40901, error.ErrorCode);
        var after = await SnapshotAsync();
        Assert.Equal(before, after);
        Assert.NotEqual(created.Revision, after.Revision);
        Assert.Equal(InitialKey, _protector.Unprotect(after.Secret));
    }

    [Fact]
    public async Task NewKeyAtChangedEndpointRotatesAndRetiresTheOldSecret()
    {
        var created = await _settings.SaveAsync(null, CreateRequest(), default);
        var original = await SnapshotAsync();
        Assert.Equal(InitialKey, _protector.Unprotect(original.Secret));

        var rotationRequest = UpdateRequest(created, RotatedKey, RotatedEndpoint);
        var rotated = await _settings.SaveAsync(created.Id, rotationRequest, default);

        var after = await SnapshotAsync();
        Assert.True(rotated.HasApiKey);
        Assert.NotEqual(created.Revision, rotated.Revision);
        Assert.NotEqual(created.Revision, after.Revision);
        Assert.Equal(rotated.Revision, after.Revision);
        Assert.Equal(RotatedEndpoint + "/", rotated.BaseUrl);
        Assert.Equal(RotatedEndpoint + "/", after.BaseUrl);
        Assert.NotEqual(original.Secret, after.Secret);
        Assert.Equal(RotatedKey, _protector.Unprotect(after.Secret));
        Assert.NotEqual(InitialKey, _protector.Unprotect(after.Secret));
        Assert.DoesNotContain(InitialKey, after.Secret, StringComparison.Ordinal);
        Assert.DoesNotContain(RotatedKey, after.Secret, StringComparison.Ordinal);

        var rotatedJson = JsonSerializer.Serialize(rotated, WebJson);
        var rotatedListJson = JsonSerializer.Serialize(await _settings.ListAsync(default), WebJson);
        foreach (var payload in new[] { rotatedJson, rotatedListJson })
        {
            Assert.Contains("\"hasApiKey\":true", payload, StringComparison.Ordinal);
            Assert.DoesNotContain(RotatedKey, payload, StringComparison.Ordinal);
            Assert.DoesNotContain(after.Secret, payload, StringComparison.Ordinal);
            Assert.DoesNotContain("\"apiKey\":", payload, StringComparison.Ordinal);
            Assert.DoesNotContain("\"apiKeySecret\":", payload, StringComparison.Ordinal);
        }

        var rotationRequestText = rotationRequest.ToString();
        Assert.DoesNotContain(RotatedKey, rotationRequestText, StringComparison.Ordinal);
        Assert.Contains("ApiKey = [protected]", rotationRequestText, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("j07-invalid\ncredential-value")]
    [InlineData("j07-invalid-中文-credential")]
    public async Task InvalidKeysDoNotEchoTheSubmittedValue(string key)
    {
        var request = CreateRequest(key);

        var error = await Assert.ThrowsAsync<DomainException>(() => _settings.SaveAsync(null, request, default));

        Assert.Equal(40001, error.ErrorCode);
        Assert.DoesNotContain(key, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(key, request.ToString(), StringComparison.Ordinal);
        Assert.Empty(await _db.AiModelProfiles.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task OversizedKeyIsRejectedWithoutEchoingTheInput()
    {
        var key = "j07-oversized-" + new string('x', 4100);
        var request = CreateRequest(key);

        var error = await Assert.ThrowsAsync<DomainException>(() => _settings.SaveAsync(null, request, default));

        Assert.Equal(40001, error.ErrorCode);
        Assert.DoesNotContain(key, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(key, request.ToString(), StringComparison.Ordinal);
        Assert.Empty(await _db.AiModelProfiles.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task RemoteModelDestinationsRequireHttpsWhileLoopbackHttpRemainsAvailable()
    {
        var insecure = await Assert.ThrowsAsync<DomainException>(() =>
            _settings.SaveAsync(null, CreateRequest(endpoint: "http://provider.invalid/v1"), default));
        Assert.Equal(40001, insecure.ErrorCode);
        Assert.Contains("HTTPS", insecure.Message, StringComparison.Ordinal);

        var loopback = await _settings.SaveAsync(null,
            CreateRequest(endpoint: "http://127.0.0.1:5858/v1", name: "J07 本机合成服务"), default);
        Assert.Equal("http://127.0.0.1:5858/v1/", loopback.BaseUrl);
    }

    [Fact]
    public async Task BatchDestinationMustBeTrustedAndChangingOrRemovingItRequiresAKey()
    {
        var settings = MimoSettings();
        var untrusted = await Assert.ThrowsAsync<DomainException>(() => settings.SaveAsync(null,
            CreateMultimodalRequest("https://batch-api-cn.attacker.invalid/v1"), default));
        Assert.Equal(40001, untrusted.ErrorCode);
        Assert.Empty(await _db.AiModelProfiles.AsNoTracking().ToListAsync());

        var created = await settings.SaveAsync(null,
            CreateMultimodalRequest("https://batch-api-cn.xiaomimimo.com/v1"), default);
        var before = await SnapshotAsync();
        var movedWithoutKey = await Assert.ThrowsAsync<DomainException>(() => settings.SaveAsync(created.Id,
            CreateMultimodalRequest("https://batch-api-us.xiaomimimo.com/v1", key: null,
                revision: created.Revision), default));
        Assert.Contains("Batch地址已变化", movedWithoutKey.Message, StringComparison.Ordinal);
        Assert.Equal(before, await SnapshotAsync());

        var moved = await settings.SaveAsync(created.Id,
            CreateMultimodalRequest("https://batch-api-us.xiaomimimo.com/v1", RotatedKey,
                created.Revision), default);
        Assert.Equal("https://batch-api-us.xiaomimimo.com/v1/", moved.AsrBatchBaseUrl);
        Assert.Equal(RotatedKey, _protector.Unprotect((await SnapshotAsync()).Secret));

        var removedWithoutKey = await Assert.ThrowsAsync<DomainException>(() => settings.SaveAsync(moved.Id,
            CreateMultimodalRequest(null, key: null, revision: moved.Revision), default));
        Assert.Contains("Batch地址已变化", removedWithoutKey.Message, StringComparison.Ordinal);

        var removed = await settings.SaveAsync(moved.Id,
            CreateMultimodalRequest(null, RotatedKey, moved.Revision), default);
        Assert.Null(removed.AsrBatchBaseUrl);
    }

    [Fact]
    public async Task ApiAndBatchAddressesRejectCurrentOrPreviousCredentials()
    {
        var apiLeak = await Assert.ThrowsAsync<DomainException>(() =>
            _settings.SaveAsync(null, CreateRequest(endpoint: InitialEndpoint + "/" + InitialKey), default));
        Assert.Contains("不能夹带密钥", apiLeak.Message, StringComparison.Ordinal);

        var settings = MimoSettings();
        var created = await settings.SaveAsync(null,
            CreateMultimodalRequest("https://batch-api-cn.xiaomimimo.com/v1"), default);
        var batchLeak = await Assert.ThrowsAsync<DomainException>(() => settings.SaveAsync(created.Id,
            CreateMultimodalRequest("https://batch-api-us.xiaomimimo.com/v1/" + InitialKey,
                RotatedKey, created.Revision), default));
        Assert.Contains("不能夹带密钥", batchLeak.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(InitialKey, batchLeak.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(RotatedKey, batchLeak.Message, StringComparison.Ordinal);
        Assert.Equal(created.AsrBatchBaseUrl, (await SnapshotAsync()).BatchBaseUrl);
    }

    private static SaveAiModelRequest CreateRequest(string key = InitialKey,
        string endpoint = InitialEndpoint, string? name = null) =>
        new(name ?? "J07 合成模型", endpoint, "j07-synthetic-model", true,
            [AiModelCapability.Text], 60, 1024, key);

    private static SaveAiModelRequest CreateMultimodalRequest(string? batchBaseUrl,
        string? key = InitialKey, Guid? revision = null) =>
        new("J07 MiMo 合成模型", "https://api.xiaomimimo.com/v1/", MimoMultimodalPreset.FlashModel,
            true, [AiModelCapability.Transcription], 60, 1024, key, revision,
            MimoMultimodalPreset.PresetId, batchBaseUrl);

    private AiModelSettingsService MimoSettings() => new(_db, _protector,
        new AiAsrPresetRegistry([new MimoMultimodalPreset(_ =>
            throw new InvalidOperationException("J07 合成测试不会发送服务商请求"))]));

    private static SaveAiModelRequest UpdateRequest(AiModelDto model, string? key,
        string? endpoint = null, Guid? revision = null, string? name = null) =>
        new(name ?? model.Name, endpoint ?? model.BaseUrl, model.Model, model.Enabled,
            model.Capabilities, model.TimeoutSeconds, model.MaxOutputTokens, key,
            revision ?? model.Revision);

    private async Task<StoredRow> SnapshotAsync()
    {
        _db.ChangeTracker.Clear();
        var row = await _db.AiModelProfiles.AsNoTracking().SingleAsync();
        return new StoredRow(row.Name, row.BaseUrl, row.ApiKeySecret, row.Revision, row.AsrBatchBaseUrl);
    }

    private sealed record StoredRow(string Name, string BaseUrl, string Secret, Guid Revision, string? BatchBaseUrl);
}
