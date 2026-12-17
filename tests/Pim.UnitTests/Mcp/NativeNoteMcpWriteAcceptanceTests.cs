using System.IO.Compression;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pim.Api.Endpoints;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Notes;
using Pim.Module.Mcp.Services;
using Pim.Module.NoteTaskSuggestions.Services;
using Pim.UnitTests.Api;
using Pim.UnitTests.Harness.RealDb;
using Pim.UnitTests.Notes;
using Xunit;
using Xunit.Sdk;

namespace Pim.UnitTests.Mcp;

[Collection("NativeNoteMcpWriteAcceptanceIsolated")]
public sealed class NativeNoteMcpWriteAcceptanceTests
{
    private const string NoteMcpRoot = "/api/v1/native-notes/mcp/notes";

    [Fact]
    public void NativeNoteCatalogAndEndpoints_KeepBodyCreateAndUpdateGapExplicit()
    {
        var expectedWriteTools = new HashSet<string>(StringComparer.Ordinal)
        {
            "upload_native_note_package",
            "promote_native_note_version",
            "cancel_native_note_upload",
            "restore_native_note",
            "delete_native_note",
            "start_native_note_processing",
            "retry_native_note_processing",
            "adopt_native_note_result",
            "extract_native_note_suggestions",
            "confirm_native_note_suggestion",
            "dismiss_native_note_suggestion",
        };
        var catalogWrites = McpToolCatalog.WriteTools
            .Where(tool => tool.Group == "native-notes")
            .Select(tool => tool.Name)
            .ToHashSet(StringComparer.Ordinal);
        var tableWrites = McpToolTable.All.Values
            .Where(tool => tool.Route.StartsWith(NoteMcpRoot, StringComparison.Ordinal)
                && tool.Method != "GET")
            .Select(tool => tool.Name)
            .ToHashSet(StringComparer.Ordinal);
        var contractWrites = McpToolExecutor.ToolContract
            .Where(tool => expectedWriteTools.Contains(tool.Name))
            .Select(tool => tool.Name)
            .ToHashSet(StringComparer.Ordinal);
        var contractNames = McpToolExecutor.ToolContract
            .Select(tool => tool.Name)
            .ToHashSet(StringComparer.Ordinal);
        var catalogNames = McpToolCatalog.ReadTools.Concat(McpToolCatalog.WriteTools)
            .Select(tool => tool.Name)
            .ToHashSet(StringComparer.Ordinal);
        var routes = RegisteredNativeNoteMcpRoutes();

        Assert.True(expectedWriteTools.SetEquals(catalogWrites));
        Assert.True(expectedWriteTools.SetEquals(tableWrites));
        Assert.True(expectedWriteTools.SetEquals(contractWrites));
        Assert.DoesNotContain("create_native_note", catalogNames);
        Assert.DoesNotContain("update_native_note", catalogNames);
        Assert.False(McpToolTable.All.ContainsKey("create_native_note"));
        Assert.False(McpToolTable.All.ContainsKey("update_native_note"));
        Assert.DoesNotContain("create_native_note", contractNames);
        Assert.DoesNotContain("update_native_note", contractNames);
        Assert.Contains("upload_native_note_package", catalogWrites);
        Assert.Contains(("POST", $"{NoteMcpRoot}/{{noteId:guid}}/package"), routes);
        Assert.DoesNotContain(("POST", NoteMcpRoot), routes);
        Assert.DoesNotContain(routes, route => route.Method == "PUT"
            && route.Route.StartsWith(NoteMcpRoot + "/", StringComparison.Ordinal));
        Assert.DoesNotContain(routes, route => route.Method == "PATCH"
            && route.Route.StartsWith(NoteMcpRoot + "/", StringComparison.Ordinal));
    }

    [Fact]
    public void FaultControl_UnregisteredCreateAndBodyUpdateOraclesFail()
    {
        var nativeWrites = McpToolCatalog.WriteTools
            .Where(tool => tool.Group == "native-notes")
            .Select(tool => tool.Name)
            .ToArray();
        var routes = RegisteredNativeNoteMcpRoutes();

        Assert.True(AssertionFails(() => Assert.Contains("create_native_note", nativeWrites)));
        Assert.True(AssertionFails(() => Assert.Contains("update_native_note", nativeWrites)));
        Assert.True(AssertionFails(() => Assert.Contains(("POST", NoteMcpRoot), routes)));
        Assert.True(AssertionFails(() => Assert.Contains(routes,
            route => route.Method == "PUT"
                && route.Route.StartsWith(NoteMcpRoot + "/", StringComparison.Ordinal))));
        Assert.True(AssertionFails(() => Assert.Contains(routes,
            route => route.Method == "PATCH"
                && route.Route.StartsWith(NoteMcpRoot + "/", StringComparison.Ordinal))));
    }

    [SkippableFact]
    public async Task PackageUploadPromotionReplayAndOwnerBoundaries_RunThroughRealMcpHttp()
    {
        await using var host = await McpHost.CreateAsync();
        var noteId = Guid.NewGuid();
        var initial = NoteMaterialUploadStoreTests.Fixture.Create(audioSamples: 16, noteId: noteId);
        var initialArgs = new
        {
            noteId,
            requestId = Guid.NewGuid(),
            packageBase64 = Convert.ToBase64String(Package(initial)),
            promote = true,
        };

        var firstUpload = await host.CallAsync(host.McpAWrite, "upload_native_note_package", initialArgs);
        Assert.False(firstUpload.IsError, firstUpload.Payload.GetRawText());
        var firstReceipt = firstUpload.Payload.GetProperty("data").GetProperty("receipt");
        Assert.Equal("applied", firstReceipt.GetProperty("status").GetString());
        Assert.False(firstReceipt.GetProperty("replayed").GetBoolean());
        var firstResult = firstUpload.Payload.GetProperty("data").GetProperty("result");
        var firstVersionId = firstResult.GetProperty("upload").GetProperty("versionId").GetGuid();
        Assert.Equal(firstVersionId, firstResult.GetProperty("currentVersionId").GetGuid());

        var initialVersions = await host.CallAsync(host.McpARead, "get_native_note_versions",
            new { noteId });
        Assert.False(initialVersions.IsError, initialVersions.Payload.GetRawText());
        var initialSnapshot = initialVersions.Payload.GetProperty("data");
        Assert.Equal(1, initialSnapshot.GetProperty("total").GetInt32());
        Assert.Equal(firstVersionId,
            initialSnapshot.GetProperty("currentVersionId").GetGuid());

        var downloadedPackage = await host.CallAsync(host.McpARead,
            "get_native_note_package", new { noteId });
        Assert.False(downloadedPackage.IsError, downloadedPackage.Payload.GetRawText());
        var packageData = downloadedPackage.Payload.GetProperty("data");
        var downloadedBytes = Convert.FromBase64String(
            packageData.GetProperty("contentBase64").GetString()!);
        Assert.Equal(downloadedBytes.LongLength,
            packageData.GetProperty("byteLength").GetInt64());
        Assert.Equal(Sha256(downloadedBytes),
            packageData.GetProperty("contentSha256").GetString());
        var downloadedFiles = ReadZip(downloadedBytes);
        using (var manifest = JsonDocument.Parse(initial.Request.ManifestJson))
        {
            var index = 0;
            foreach (var file in manifest.RootElement.GetProperty("files").EnumerateArray())
                Assert.Equal(initial.Content[index++],
                    downloadedFiles[file.GetProperty("path").GetString()!]);
        }

        var next = NoteMaterialUploadStoreTests.Fixture.Create(audioSamples: 8, noteId: noteId);
        var nextArgs = new
        {
            noteId,
            requestId = Guid.NewGuid(),
            packageBase64 = Convert.ToBase64String(Package(next)),
            expectedCurrentVersionId = firstVersionId,
            expectedRevision = initialSnapshot.GetProperty("revision").GetGuid(),
            promote = false,
        };
        var secondUpload = await host.CallAsync(host.McpAWrite,
            "upload_native_note_package", nextArgs);
        Assert.False(secondUpload.IsError, secondUpload.Payload.GetRawText());
        var secondResult = secondUpload.Payload.GetProperty("data").GetProperty("result");
        var secondVersionId = secondResult.GetProperty("upload").GetProperty("versionId").GetGuid();
        Assert.NotEqual(firstVersionId, secondVersionId);
        Assert.Equal(firstVersionId, secondResult.GetProperty("currentVersionId").GetGuid());

        var beforePromote = await host.CallAsync(host.McpARead, "get_native_note_versions",
            new { noteId });
        Assert.False(beforePromote.IsError, beforePromote.Payload.GetRawText());
        var beforePromoteSnapshot = beforePromote.Payload.GetProperty("data");
        Assert.Equal(2, beforePromoteSnapshot.GetProperty("total").GetInt32());

        var promoted = await host.CallAsync(host.McpAWrite, "promote_native_note_version", new
        {
            noteId,
            requestId = Guid.NewGuid(),
            versionId = secondVersionId,
            expectedCurrentVersionId = firstVersionId,
            expectedRevision = beforePromoteSnapshot.GetProperty("revision").GetGuid(),
        });
        Assert.False(promoted.IsError, promoted.Payload.GetRawText());
        Assert.Equal(secondVersionId,
            promoted.Payload.GetProperty("data").GetProperty("result")
                .GetProperty("currentVersionId").GetGuid());

        var replay = await host.CallAsync(host.McpAWrite, "upload_native_note_package", nextArgs);
        Assert.False(replay.IsError, replay.Payload.GetRawText());
        Assert.True(replay.Payload.GetProperty("data").GetProperty("receipt")
            .GetProperty("replayed").GetBoolean());
        Assert.Equal(secondVersionId,
            replay.Payload.GetProperty("data").GetProperty("result")
                .GetProperty("upload").GetProperty("versionId").GetGuid());

        var finalVersions = await host.CallAsync(host.McpARead, "get_native_note_versions",
            new { noteId });
        Assert.False(finalVersions.IsError, finalVersions.Payload.GetRawText());
        var finalSnapshot = finalVersions.Payload.GetProperty("data");
        Assert.Equal(2, finalSnapshot.GetProperty("total").GetInt32());
        Assert.Equal(secondVersionId, finalSnapshot.GetProperty("currentVersionId").GetGuid());
        Assert.True(AssertionFails(() => Assert.Equal(3,
            finalSnapshot.GetProperty("total").GetInt32())),
            "A replay-as-new-version oracle must fail when only two versions are persisted.");

        var deniedWrite = await host.CallAsync(host.McpAReadOnly,
            "get_native_note_versions", new { noteId });
        Assert.False(deniedWrite.IsError, deniedWrite.Payload.GetRawText());
        deniedWrite = await host.CallAsync(host.McpAReadOnly,
            "upload_native_note_package", new
            {
                noteId,
                requestId = Guid.NewGuid(),
                packageBase64 = Convert.ToBase64String(Package(next)),
                promote = true,
            });
        Assert.True(deniedWrite.IsError, deniedWrite.Payload.GetRawText());
        Assert.Equal(403, deniedWrite.Payload.GetProperty("code").GetInt32());
        Assert.True(AssertionFails(() => Assert.False(deniedWrite.IsError)),
            "A read-only-ticket success oracle must fail against the real MCP response.");
        var afterDenied = await host.CallAsync(host.McpARead, "get_native_note_versions",
            new { noteId });
        Assert.Equal(2, afterDenied.Payload.GetProperty("data").GetProperty("total").GetInt32());

        var otherOwnerWrite = await host.CallAsync(host.McpBWrite, "delete_native_note", new
        {
            noteId,
            requestId = Guid.NewGuid(),
        });
        var missingNoteId = Guid.NewGuid();
        var missingNoteWrite = await host.CallAsync(host.McpBWrite, "delete_native_note", new
        {
            noteId = missingNoteId,
            requestId = Guid.NewGuid(),
        });
        Assert.True(otherOwnerWrite.IsError, otherOwnerWrite.Payload.GetRawText());
        Assert.True(missingNoteWrite.IsError, missingNoteWrite.Payload.GetRawText());
        Assert.Equal(404, otherOwnerWrite.Payload.GetProperty("code").GetInt32());
        Assert.Equal(404, missingNoteWrite.Payload.GetProperty("code").GetInt32());
        Assert.Equal(40401, otherOwnerWrite.Payload.GetProperty("details")
            .GetProperty("code").GetInt32());
        Assert.Equal(40401, missingNoteWrite.Payload.GetProperty("details")
            .GetProperty("code").GetInt32());
        Assert.Equal(otherOwnerWrite.Payload.GetProperty("details").GetProperty("message").GetString(),
            missingNoteWrite.Payload.GetProperty("details").GetProperty("message").GetString());
        Assert.True(AssertionFails(() => Assert.False(otherOwnerWrite.IsError)),
            "A cross-owner write-success oracle must fail against the real HTTP pipeline.");
    }

    private static HashSet<(string Method, string Route)> RegisteredNativeNoteMcpRoutes()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddAuthorization();
        builder.Services.AddScoped<NativeNoteMcpService>();
        builder.Services.AddScoped<NoteTaskSuggestionService>();
        builder.Services.AddScoped<NoteMcpOperationStore>();
        builder.Services.AddScoped<ICurrentUserService>(_ =>
            throw new InvalidOperationException("Route inventory does not resolve services."));
        using var app = builder.Build();
        app.MapNoteMcpEndpoints();

        return ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.RoutePattern.RawText?.StartsWith(NoteMcpRoot,
                StringComparison.Ordinal) == true)
            .SelectMany(endpoint => endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?
                .HttpMethods.Select(method => (method,
                    endpoint.RoutePattern.RawText ?? string.Empty)) ?? [])
            .ToHashSet();
    }

    private static bool AssertionFails(Action assertion)
    {
        try
        {
            assertion();
            return false;
        }
        catch (XunitException)
        {
            return true;
        }
    }

    private static byte[] Package(NoteMaterialUploadStoreTests.Fixture fixture)
    {
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            AddEntry(archive, "material-version.json", Encoding.UTF8.GetBytes(fixture.Request.InputJson));
            AddEntry(archive, "materials.json", Encoding.UTF8.GetBytes(fixture.Request.ManifestJson));
            using var manifest = JsonDocument.Parse(fixture.Request.ManifestJson);
            var index = 0;
            foreach (var file in manifest.RootElement.GetProperty("files").EnumerateArray())
                AddEntry(archive, file.GetProperty("path").GetString()!, fixture.Content[index++]);
        }
        return output.ToArray();
    }

    private static void AddEntry(ZipArchive archive, string path, byte[] content)
    {
        var entry = archive.CreateEntry(path);
        using var stream = entry.Open();
        stream.Write(content);
    }

    private static Dictionary<string, byte[]> ReadZip(byte[] zipBytes)
    {
        using var archive = new ZipArchive(new MemoryStream(zipBytes), ZipArchiveMode.Read);
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var entry in archive.Entries)
        {
            using var stream = entry.Open();
            using var output = new MemoryStream();
            stream.CopyTo(output);
            result[entry.FullName] = output.ToArray();
        }
        return result;
    }

    private static string Sha256(byte[] bytes)
        => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private sealed class McpHost : IAsyncDisposable
    {
        private readonly TempMigrationDatabase _database;
        private readonly string _root;

        private McpHost(TempMigrationDatabase database, WebApplicationFactory<Program> factory,
            string root, HttpClient restA, HttpClient restB, HttpClient mcpARead,
            HttpClient mcpAReadOnly, HttpClient mcpAWrite, HttpClient mcpBWrite)
        {
            _database = database;
            Factory = factory;
            _root = root;
            RestA = restA;
            RestB = restB;
            McpARead = mcpARead;
            McpAReadOnly = mcpAReadOnly;
            McpAWrite = mcpAWrite;
            McpBWrite = mcpBWrite;
        }

        public WebApplicationFactory<Program> Factory { get; }
        public HttpClient RestA { get; }
        public HttpClient RestB { get; }
        public HttpClient McpARead { get; }
        public HttpClient McpAReadOnly { get; }
        public HttpClient McpAWrite { get; }
        public HttpClient McpBWrite { get; }

        public static async Task<McpHost> CreateAsync()
        {
            var database = await TempMigrationDatabase.CreateAsync("test_native_note_mcp_write");
            await database.MigrateAsync();
            var root = Path.Combine(Path.GetTempPath(), "pim-native-note-mcp-write",
                Guid.NewGuid().ToString("N"));
            var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("DisableHangfire", "true");
                builder.UseSetting("Database:Migrations:FailFast", "false");
                builder.UseSetting("GitHub:Repo", "invalid/invalid-test-repo-xyz");
                builder.UseSetting("ConnectionStrings:DefaultConnection", database.ConnectionString);
                builder.UseSetting("NativeNotes:StorageRoot", Path.Combine(root, "materials"));
                builder.UseSetting("ManagedStorage:Root", Path.Combine(root, "binary"));
                builder.UseSetting("DataProtection:KeysPath", Path.Combine(root, "keys"));
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<DbContextOptions<PimDbContext>>();
                    services.AddDbContext<PimDbContext>(options =>
                        options.UseNpgsql(database.ConnectionString));
                });
            });

            try
            {
                var userA = await AuthRegistrationTestHost.SeedAndLoginAsync(factory,
                    "r05-mcp-a-" + Guid.NewGuid().ToString("N"), "admin");
                var userB = await AuthRegistrationTestHost.SeedAndLoginAsync(factory,
                    "r05-mcp-b-" + Guid.NewGuid().ToString("N"));
                var restA = AuthRegistrationTestHost.Authed(factory, userA.AccessToken);
                var restB = AuthRegistrationTestHost.Authed(factory, userB.AccessToken);
                var mcpARead = await CreateMcpClientAsync(restA, factory,
                    "native-note-write-a-read", writes: false, nativeReads: true);
                var mcpAReadOnly = await CreateMcpClientAsync(restA, factory,
                    "native-note-write-a-read-only", writes: false, nativeReads: true);
                var mcpAWrite = await CreateMcpClientAsync(restA, factory,
                    "native-note-write-a-write", writes: true, nativeReads: true);
                var mcpBWrite = await CreateMcpClientAsync(restB, factory,
                    "native-note-write-b-write", writes: true, nativeReads: false);
                return new McpHost(database, factory, root, restA, restB,
                    mcpARead, mcpAReadOnly, mcpAWrite, mcpBWrite);
            }
            catch
            {
                await factory.DisposeAsync();
                await database.DisposeAsync();
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
                throw;
            }
        }

        public async Task<ToolCall> CallAsync(HttpClient client, string name, object arguments)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    id = 1,
                    method = "tools/call",
                    @params = new { name, arguments },
                }), Encoding.UTF8, "application/json"),
            };
            request.Headers.Accept.ParseAdd("application/json, text/event-stream");
            using var response = await client.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}: {text}");
            var data = text.Split('\n').Select(line => line.Trim())
                .FirstOrDefault(line => line.StartsWith("data:", StringComparison.Ordinal));
            using var document = JsonDocument.Parse(data is null ? text : data[5..].Trim());
            var rpc = document.RootElement;
            Assert.False(rpc.TryGetProperty("error", out _), rpc.GetRawText());
            var result = rpc.GetProperty("result");
            var isError = result.TryGetProperty("isError", out var flag) && flag.GetBoolean();
            var payloadText = result.GetProperty("content").EnumerateArray()
                .First(item => item.GetProperty("type").GetString() == "text")
                .GetProperty("text").GetString();
            using var payload = JsonDocument.Parse(payloadText!);
            return new ToolCall(isError, payload.RootElement.Clone());
        }

        public async ValueTask DisposeAsync()
        {
            McpARead.Dispose();
            McpAReadOnly.Dispose();
            McpAWrite.Dispose();
            McpBWrite.Dispose();
            RestA.Dispose();
            RestB.Dispose();
            await Factory.DisposeAsync();
            await _database.DisposeAsync();
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }

        private static async Task<HttpClient> CreateMcpClientAsync(HttpClient rest,
            WebApplicationFactory<Program> factory, string name, bool writes, bool nativeReads)
        {
            using var createdResponse = await rest.PostAsJsonAsync("/api/v1/mcp/clients", new { name });
            var created = await SuccessAsync(createdResponse);
            var clientId = created.GetProperty("client").GetProperty("id").GetGuid();
            var token = created.GetProperty("token").GetString()!;
            var permissions = McpToolCatalog.DefaultPermissions();
            if (nativeReads)
            {
                permissions["read"]["get_native_note_versions"] = true;
                permissions["read"]["get_native_note_package"] = true;
            }
            if (writes)
                permissions["write"] = permissions["write"]
                    .ToDictionary(item => item.Key, _ => true, StringComparer.Ordinal);
            using var updatedResponse = await rest.PutAsJsonAsync(
                $"/api/v1/mcp/clients/{clientId:D}", new { permissions });
            _ = await SuccessAsync(updatedResponse);

            var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return client;
        }

        private static async Task<JsonElement> SuccessAsync(HttpResponseMessage response)
        {
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}: {text}");
            using var document = JsonDocument.Parse(text);
            Assert.Equal(0, document.RootElement.GetProperty("code").GetInt32());
            return document.RootElement.GetProperty("data").Clone();
        }
    }

    private sealed record ToolCall(bool IsError, JsonElement Payload);
}

[CollectionDefinition("NativeNoteMcpWriteAcceptanceIsolated", DisableParallelization = true)]
public sealed class NativeNoteMcpWriteAcceptanceIsolatedCollection
{
}
