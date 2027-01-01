using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi.Any;
using Microsoft.OpenApi.Models;
using Pim.Infrastructure.Data;
using Swashbuckle.AspNetCore.Swagger;
using Xunit;

namespace Pim.UnitTests.Contract;

/// <summary>
/// 契约形状回归（工单《pim-api 契约一致性与校验修正》→ issue #417 / #418 / #419）。
///
/// 契约（<c>contract/openapi.json</c>）由 <c>src/Pim.Api/Program.cs</c> 的 SwaggerGen 配置生成，
/// 这里用**同一套配置**在进程内生成文档并断言形状：CI 的契约硬校验保证「快照 == 生成物」，
/// 本文件保证「生成物的口径」不再退化（readOnly 不进 required、信封有 required、
/// 整数枚举带成员名、import-ics 有 requestBody……）。
/// </summary>
public sealed class OpenApiContractShapeTests
{
    private static readonly Lazy<OpenApiDocument> LazyDocument =
        new(BuildDocument, LazyThreadSafetyMode.ExecutionAndPublication);

    private static OpenApiDocument Document => LazyDocument.Value;

    private static OpenApiDocument BuildDocument()
    {
        // 与 CI 导出契约同源：同一个 Program 装配（含 Program.cs 注册的 SchemaFilter 链）。
        // 只把数据库换成隔离内存库 —— 文档生成不应依赖真库，避免用例在无库环境里假失败。
        var databaseName = $"openapi-shape-{Guid.NewGuid():N}";
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("DisableHangfire", "true").UseSetting("Database:Migrations:FailFast", "false");
            b.UseSetting("GitHub:Repo", "invalid/invalid-test-repo-xyz");
            b.ConfigureServices(services =>
            {
                var descriptor = services.SingleOrDefault(d => d.ServiceType == typeof(DbContextOptions<PimDbContext>));
                if (descriptor is not null) services.Remove(descriptor);
                services.AddDbContext<PimDbContext>(o => o.UseInMemoryDatabase(databaseName));
            });
        });

        return factory.Services.GetRequiredService<ISwaggerProvider>().GetSwagger("v1");
    }

    private static OpenApiSchema Schema(string name)
    {
        Assert.True(Document.Components.Schemas.TryGetValue(name, out var schema), $"契约里没有 schema：{name}");
        return schema!;
    }

    private static ICollection<string> RequiredOf(OpenApiSchema schema)
        => schema.Required ?? new HashSet<string>();

    private static OpenApiSchema Resolve(OpenApiSchema schema)
        => schema.Reference is null ? schema : Schema(schema.Reference.Id);


    [Fact]
    public void SwaggerOperationSetMatchesExportedContract()
    {
        var contract = new DirectoryInfo(AppContext.BaseDirectory);
        while (contract is not null && !File.Exists(Path.Combine(contract.FullName, "Pim.sln")))
            contract = contract.Parent;
        Assert.NotNull(contract);
        var directory = Path.Combine(contract!.FullName, "contract");
        var moduleFiles = Path.Combine(directory, "modules");
        var files = Directory.Exists(moduleFiles)
            ? Directory.EnumerateFiles(moduleFiles, "*.json").Append(Path.Combine(directory, "fallback.json"))
            : new[] { Path.Combine(directory, "openapi.json") };
        var methods = Enum.GetNames<OperationType>().Select(method => method.ToLowerInvariant()).ToHashSet();
        var expected = files.SelectMany(file =>
        {
            using var snapshot = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file));
            return snapshot.RootElement.GetProperty("paths").EnumerateObject()
                .SelectMany(path => path.Value.EnumerateObject().Where(op => methods.Contains(op.Name))
                    .Select(op => $"{op.Name.ToUpperInvariant()} {path.Name}")).ToArray();
        });
        var actual = Document.Paths.SelectMany(path => path.Value.Operations.Keys
            .Select(method => $"{method.ToString().ToUpperInvariant()} {path.Key}"));
        Assert.Equal(expected.Order(StringComparer.Ordinal), actual.Order(StringComparer.Ordinal));
    }

    // ===== C1：readOnly 的字段不得进 required =====

    [Fact]
    public void NoSchemaDeclaresAPropertyBothReadOnlyAndRequired()
    {
        var offenders = new List<string>();
        foreach (var (schemaName, schema) in Document.Components.Schemas)
        {
            foreach (var (propertyName, property) in schema.Properties ?? new Dictionary<string, OpenApiSchema>())
            {
                if (property.ReadOnly && RequiredOf(schema).Contains(propertyName))
                    offenders.Add($"{schemaName}.{propertyName}");
            }
        }

        Assert.Empty(offenders);
    }

    [Fact]
    public void TransportSecurityGateIsDocumentedOnProtectedOperations()
    {
        var operation = Document.Paths["/api/v1/auth/login"].Operations[OperationType.Post];

        Assert.True(operation.Responses.TryGetValue("426", out var response));
        Assert.Equal(
            "#/components/responses/PimHttpsRequired",
            response!.Reference?.ReferenceV3);
        var shared = Document.Components.Responses["PimHttpsRequired"];
        Assert.Equal(
            "#/components/schemas/StringApiResponse",
            shared.Content["application/json"].Schema.Reference?.ReferenceV3);
        Assert.True(shared.Headers.ContainsKey("X-Pim-Transport"));
        Assert.Equal(
            "#/components/headers/X-Pim-Transport",
            shared.Headers["X-Pim-Transport"].Reference?.ReferenceV3);
        var transportValues = Document.Components.Headers["X-Pim-Transport"].Schema.Enum
            .OfType<OpenApiString>()
            .Select(item => item.Value)
            .ToList();
        Assert.Contains("cleartext", transportValues);
        Assert.Contains("https-required", transportValues);
        Assert.True(shared.Headers.ContainsKey("X-Pim-Request-Scheme"));
        Assert.True(shared.Headers.ContainsKey("Upgrade"));
        Assert.True(shared.Headers.ContainsKey("Cache-Control"));
        var example = Assert.IsType<OpenApiObject>(
            shared.Content["application/json"].Example);
        Assert.Equal(42600, Assert.IsType<OpenApiInteger>(example["code"]).Value);
    }

    [Fact]
    public void TransportSecurityGlobalMetadataCoversHeadersAndExemptions()
    {
        Assert.True(Document.Extensions.TryGetValue(
            "x-pim-transport-security",
            out var raw));
        var metadata = Assert.IsType<OpenApiObject>(raw);
        var rejection = Assert.IsType<OpenApiObject>(metadata["rejection"]);
        Assert.Equal(426, Assert.IsType<OpenApiInteger>(rejection["status"]).Value);
        Assert.Equal(42600, Assert.IsType<OpenApiInteger>(rejection["bodyCode"]).Value);
        var exempt = Assert.IsType<OpenApiArray>(metadata["exemptPaths"])
            .OfType<OpenApiString>()
            .Select(item => item.Value)
            .ToList();
        Assert.Contains("/health", exempt);
        Assert.Contains("/metrics", exempt);
        Assert.DoesNotContain("/api/v1/auth/login", exempt);
        Assert.True(Document.Components.Headers.ContainsKey("X-Pim-Request-Scheme"));
        Assert.True(Document.Components.Headers.ContainsKey("X-Pim-Transport"));
        Assert.True(Document.Components.Headers.ContainsKey("Strict-Transport-Security"));
    }

    [Fact]
    public void BeginNoteMaterialUploadDocumentsFolderNotFound()
    {
        var operation = Document.Paths["/api/v1/native-notes/versions"].Operations[OperationType.Post];

        Assert.True(operation.Responses.TryGetValue("404", out var response));
        Assert.Equal(
            "#/components/schemas/StringApiResponse",
            response!.Content["application/json"].Schema.Reference?.ReferenceV3);
    }

    [Theory]
    [InlineData("/health")]
    [InlineData("/api/version")]
    public void TransportSecurityGateIsNotDocumentedOnExemptOperations(string path)
    {
        var operation = Document.Paths[path].Operations[OperationType.Get];

        Assert.False(operation.Responses.ContainsKey("426"));
    }

    [Fact]
    public void NoteAsrBatchMimeContractExportsEveryTypedMultipartField()
    {
        var operation = Document.Paths["/api/v1/native-notes/asr-routing/batches"].Operations[OperationType.Post];
        Assert.NotNull(operation.RequestBody);
        Assert.True(operation.RequestBody!.Content.TryGetValue("multipart/form-data", out var content));
        var schema = Resolve(content!.Schema);
        foreach (var property in new[]
                 {
                     "taskId", "attemptId", "modelId", "consentRef", "batchScopeConfirmed",
                     "completionWindow", "file"
                 })
            Assert.True(schema.Properties.ContainsKey(property), $"Batch multipart 缺字段：{property}");
        Assert.Equal("string", Resolve(schema.Properties["file"]).Type);
        Assert.Equal("binary", Resolve(schema.Properties["file"]).Format);
    }

    [Fact]
    public void SyncBatchSummaryStatusIsDocumentedWithoutAClosedEnum()
    {
        // #569：abandoned 成为一等终态，但响应字段只写 description —— 库里存在值域收敛前的历史值，
        // 声明 enum 会让严格生成的客户端反序列化失败。
        var schema = Schema("MobileSyncBatchSummaryDto");
        var status = Resolve(schema.Properties["status"]);

        Assert.Equal("string", status.Type);
        // 不声明闭合 enum：Swashbuckle 给的是空集合而不是 null，两种都算"没有机器约束"。
        Assert.True(status.Enum is null || status.Enum.Count == 0, "status 不应声明 enum");
        Assert.False(string.IsNullOrWhiteSpace(status.Description), "status 必须有 description");
        foreach (var value in new[] { "pending", "completed", "failed", "completed-with-errors", "abandoned" })
        {
            Assert.Contains(value, status.Description, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void EndpointHeartbeatCarriesTheLastWakeBlockReason()
    {
        // #569：客户端在心跳里上报"最近一次唤醒未上传原因"，服务端原样保存，只在 description 里写取值口径。
        var request = Schema("EndpointHeartbeatRequest").Properties["lastWakeBlockReason"];
        var documented = Resolve(request);
        Assert.Equal("string", documented.Type);
        Assert.True(documented.Enum is null || documented.Enum.Count == 0);
        Assert.Contains("deferred-not-before", documented.Description, StringComparison.Ordinal);
        Assert.Contains("skipped-busy", documented.Description, StringComparison.Ordinal);

        var response = Schema("EndpointStatusDto").Properties["lastWakeBlockReason"];
        var responseSchema = Resolve(response);
        Assert.Equal("string", responseSchema.Type);
        Assert.False(string.IsNullOrWhiteSpace(responseSchema.Description));
    }

    [Fact]
    public void NoteAsrSegmentContentUsesHeadersAndDocumentsImmutableIdentityMetadata()
    {
        var operation = Document.Paths[
            "/api/v1/native-notes/asr-routing/leases/{leaseId}/segments/{segmentIndex}/content"]
            .Operations[OperationType.Get];
        var leaseToken = Assert.Single(operation.Parameters.Where(x => x.Name == "X-Pim-Lease-Token"));
        Assert.Equal(ParameterLocation.Header, leaseToken.In);
        Assert.True(leaseToken.Required);
        var fencingToken = Assert.Single(operation.Parameters.Where(x => x.Name == "X-Pim-Fencing-Token"));
        Assert.Equal(ParameterLocation.Header, fencingToken.In);
        Assert.True(fencingToken.Required);
        Assert.DoesNotContain(operation.Parameters,
            x => x.In == ParameterLocation.Query && x.Name is "leaseToken" or "fencingToken");

        var response = operation.Responses["200"];
        Assert.True(response.Content.TryGetValue("audio/wav", out var audio));
        Assert.Equal("string", audio!.Schema.Type);
        Assert.Equal("binary", audio.Schema.Format);
        foreach (var name in new[]
                 {
                     "X-Content-SHA256", "X-Pim-Source-SHA256", "X-Pim-Owner-Id", "X-Pim-Node-Id",
                     "X-Pim-Lease-Id", "X-Pim-Attempt-Id", "X-Pim-Version-Id", "X-Pim-Fencing-Token",
                     "X-Pim-Segment-Index", "X-Pim-Source-File-Index", "X-Pim-Source-Offset-Samples",
                     "X-Pim-Samples"
                 })
            Assert.True(response.Headers.ContainsKey(name), $"segment response header 未导出：{name}");
    }

    [Fact]
    public void NoteMaterialFileContentIsBinaryWithIntegrityAndSafeDownloadHeaders()
    {
        var operation = Document.Paths[
            "/api/v1/native-notes/versions/{versionId}/files/{fileIndex}"]
            .Operations[OperationType.Get];
        Assert.NotEmpty(operation.Security);
        var response = operation.Responses["200"];
        var expectedContentTypes = new[]
        {
            "application/json", "application/octet-stream", "audio/ogg", "audio/wav",
            "image/jpeg", "image/png", "image/webp", "text/markdown; charset=utf-8"
        };
        Assert.Equal(expectedContentTypes.Order(), response.Content.Keys.Order());
        Assert.All(response.Content.Values, content =>
        {
            Assert.Equal("string", content.Schema.Type);
            Assert.Equal("binary", content.Schema.Format);
            Assert.Null(content.Schema.Reference);
        });
        Assert.Equal("string", response.Headers["X-Content-SHA256"].Schema.Type);
        Assert.Equal("^[0-9a-f]{64}$", response.Headers["X-Content-SHA256"].Schema.Pattern);
        Assert.Equal("string", response.Headers["X-Content-Type-Options"].Schema.Type);
        Assert.Equal("string", response.Headers["Cache-Control"].Schema.Type);
        Assert.Equal("string", response.Headers["Content-Disposition"].Schema.Type);
    }

    [Fact]
    public void NativeNoteMcpPackageDocumentsRangeResponsesAndBindingHeaders()
    {
        var operation = Document.Paths[
            "/api/v1/native-notes/mcp/notes/{noteId}/package"]
            .Operations[OperationType.Get];
        Assert.NotEmpty(operation.Security);

        foreach (var status in new[] { "200", "206" })
        {
            var response = operation.Responses[status];
            var content = Assert.Single(response.Content);
            Assert.Equal("application/zip", content.Key);
            Assert.Equal("string", content.Value.Schema.Type);
            Assert.Equal("binary", content.Value.Schema.Format);
            foreach (var header in new[]
                     {
                         "Accept-Ranges", "Content-Disposition", "Cache-Control",
                         "X-PIM-Note-Id", "X-PIM-Version-Id", "X-PIM-Package-Sha256",
                         "X-PIM-Package-Byte-Length",
                     })
                Assert.True(response.Headers.ContainsKey(header),
                    $"{status} package response header missing: {header}");
            Assert.Equal("^[0-9a-f]{64}$",
                response.Headers["X-PIM-Package-Sha256"].Schema.Pattern);
            Assert.Equal("int64",
                response.Headers["X-PIM-Package-Byte-Length"].Schema.Format);
            if (status == "206")
                Assert.True(response.Headers.ContainsKey("Content-Range"));
        }

        var unsatisfiable = operation.Responses["416"];
        Assert.True(unsatisfiable.Headers.ContainsKey("Content-Range"));
        foreach (var header in new[]
                 {
                     "Accept-Ranges", "Content-Disposition", "Cache-Control",
                     "X-PIM-Note-Id", "X-PIM-Version-Id", "X-PIM-Package-Sha256",
                     "X-PIM-Package-Byte-Length",
                 })
            Assert.True(unsatisfiable.Headers.ContainsKey(header),
                $"416 package response header missing: {header}");
    }

    [Fact]
    public void UrlTranscriptionEndpointsExposeTypedCreateReadAndReplayShapes()
    {
        var create = Document.Paths["/api/v1/ai/asr-url-calls"].Operations[OperationType.Post];
        Assert.NotNull(create.RequestBody);
        Assert.True(create.RequestBody!.Required);
        Assert.True(create.RequestBody.Content.TryGetValue("application/json", out var createContent));
        Assert.Equal(
            "#/components/schemas/AiAsrUrlCallRequest",
            createContent!.Schema.Reference?.ReferenceV3);

        var read = Document.Paths["/api/v1/ai/asr-url-calls/{clientRequestId}"]
            .Operations[OperationType.Get];
        var clientRequestId = Assert.Single(read.Parameters);
        Assert.Equal("clientRequestId", clientRequestId.Name);
        Assert.Equal(ParameterLocation.Path, clientRequestId.In);
        Assert.True(clientRequestId.Required);
        Assert.Equal("string", clientRequestId.Schema.Type);
        Assert.Equal("uuid", clientRequestId.Schema.Format);
        Assert.Equal(
            "#/components/schemas/AiAsrUrlCallResultDtoApiResponse",
            read.Responses["200"].Content["application/json"].Schema.Reference?.ReferenceV3);

        var request = Schema("AiAsrUrlCallRequest");
        Assert.Equal(
            new[] { "audio", "clientRequestId", "consent", "expectedUserId" },
            RequiredOf(request).OrderBy(x => x, StringComparer.Ordinal));
        foreach (var optional in new[] { "language", "modelId", "prompt" })
            Assert.DoesNotContain(optional, RequiredOf(request));
        Assert.True(request.Properties["modelId"].Nullable);
        Assert.Equal(
            "#/components/schemas/AiAsrUrlAudioRequest",
            request.Properties["audio"].Reference?.ReferenceV3);
        Assert.Equal(
            "#/components/schemas/AiAsrDestinationConsent",
            request.Properties["consent"].Reference?.ReferenceV3);
        Assert.Equal(
            "#/components/schemas/AiAsrPromptSnapshot",
            request.Properties["prompt"].Reference?.ReferenceV3);

        var audio = Schema("AiAsrUrlAudioRequest");
        Assert.Equal(
            new[] { "format", "name", "providerFetchConfirmed", "sourceConfirmed", "url" },
            RequiredOf(audio).OrderBy(x => x, StringComparer.Ordinal));
        Assert.DoesNotContain("expectedSha256", RequiredOf(audio));
        Assert.True(audio.Properties["expectedSha256"].Nullable);
        Assert.Equal("boolean", audio.Properties["providerFetchConfirmed"].Type);
        Assert.Equal("boolean", audio.Properties["sourceConfirmed"].Type);

        var result = Schema("AiAsrUrlCallResultDto");
        Assert.Equal(
            new[] { "logId", "preflightVerified", "providerFetchVerified", "replayed", "status", "warning" },
            RequiredOf(result).OrderBy(x => x, StringComparer.Ordinal));
        foreach (var optional in new[]
                 {
                     "errorMessage", "preflightSha256", "responseText", "sourceOrigin"
                 })
        {
            Assert.DoesNotContain(optional, RequiredOf(result));
            Assert.True(result.Properties[optional].Nullable, $"{optional} must remain nullable");
        }
    }

    [Theory]
    // issue #417 逐条点名的 6 处（服务端都是 C# record 里的只读计算属性）
    [InlineData("MobileDeviceDto", "apiLevel")]
    [InlineData("MobileDeviceRegisterRequest", "apiLevel")]
    [InlineData("MobileLocationPointRequest", "isMock")]
    [InlineData("MobileUsageEventsUploadRequest", "windowStartUtc")]
    [InlineData("MobileUsageEventsUploadRequest", "windowEndUtc")]
    [InlineData("MobileUsageSummaryDto", "totalTimeVisibleMs")]
    public void ReadOnlyComputedPropertyIsNotRequired(string schemaName, string propertyName)
    {
        var schema = Schema(schemaName);
        Assert.True(schema.Properties.ContainsKey(propertyName), $"{schemaName} 上找不到 {propertyName}");
        Assert.True(schema.Properties[propertyName].ReadOnly, $"{schemaName}.{propertyName} 应当是 readOnly");
        Assert.DoesNotContain(propertyName, RequiredOf(schema));
    }

    // ===== C2-2：ApiResponse 信封必须有 required =====

    [Fact]
    public void EveryApiResponseEnvelopeDeclaresItsAlwaysPresentMembers()
    {
        var envelopes = Document.Components.Schemas
            .Where(entry => entry.Key.EndsWith("ApiResponse", StringComparison.Ordinal))
            .ToList();

        Assert.NotEmpty(envelopes);
        foreach (var (name, schema) in envelopes)
        {
            var required = RequiredOf(schema);
            Assert.True(required.Contains("code"), $"{name} 的 required 缺 code");
            Assert.True(required.Contains("message"), $"{name} 的 required 缺 message");
            Assert.True(required.Contains("timestamp"), $"{name} 的 required 缺 timestamp");

            // data 的 required 必须与它自己的可空标记自洽：可空载荷（nullable:true，或
            // $ref 到某个 schema —— OpenAPI 3.0 的 $ref 无法携带兄弟关键字）不得进 required；
            // 值类型载荷（ApiResponse<bool> / ApiResponse<int>，JSON 里永远有值）必须进 required。
            var dataSchema = schema.Properties["data"];
            var nonNullablePayload = dataSchema.Nullable != true && dataSchema.Reference is null;
            Assert.True(
                nonNullablePayload == required.Contains("data"),
                $"{name} 的 data：nullable={dataSchema.Nullable} ref={dataSchema.Reference?.Id} 与 required={required.Contains("data")} 不自洽");
        }
    }

    // ===== C2-3：整数枚举必须带成员名（且线上格式仍是整数）=====

    [Fact]
    public void EveryIntegerEnumCarriesMemberNames()
    {
        var integerEnums = Document.Components.Schemas
            .Where(entry => entry.Value.Type == "integer" && entry.Value.Enum?.Count > 0)
            .ToList();

        Assert.NotEmpty(integerEnums);
        foreach (var (name, schema) in integerEnums)
        {
            var names = EnumVarNames(schema);
            Assert.True(names is not null, $"{name} 没有成员名（x-enum-varnames）");
            Assert.Equal(schema.Enum.Count, names!.Count);
            Assert.All(names, value => Assert.False(string.IsNullOrWhiteSpace(value)));
        }
    }

    [Fact]
    public void PimHealthStatusKeepsIntegerWireFormatAndGainsNames()
    {
        var schema = Schema("PimHealthStatus");
        Assert.Equal("integer", schema.Type);
        Assert.Equal(
            new[] { "Unknown", "Healthy", "Warning", "Critical" },
            EnumVarNames(schema));
    }

    // ===== C2-1：import-ics 有 requestBody =====

    [Fact]
    public void ImportIcsDeclaresItsMultipartRequestBody()
    {
        var operation = Document.Paths["/api/v1/calendar/import-ics"].Operations[OperationType.Post];

        Assert.NotNull(operation.RequestBody);
        Assert.True(
            operation.RequestBody!.Content.ContainsKey("multipart/form-data"),
            "import-ics 的 requestBody 必须是 multipart/form-data");
        Assert.True(operation.RequestBody.Required, "import-ics 的 requestBody 应当是必填的");

        var schema = Resolve(operation.RequestBody.Content["multipart/form-data"].Schema);
        Assert.True(schema.Properties.ContainsKey("file"), "import-ics 的 requestBody 必须声明 file 字段");
        Assert.Equal("binary", schema.Properties["file"].Format);
        Assert.Contains("file", RequiredOf(schema));
    }

    // ===== A2：两个 keystats 端点字段名一致（小写 peakKps / peakCps）=====

    [Fact]
    public void KeystatsPeakFieldNamesAreUnifiedAndCamelCase()
    {
        foreach (var schemaName in new[] { "KeystatsUploadRequest", "KeystatsSampleUploadRequest" })
        {
            var schema = Schema(schemaName);
            Assert.True(schema.Properties.ContainsKey("peakKps"), $"{schemaName} 应当用 peakKps");
            Assert.True(schema.Properties.ContainsKey("peakCps"), $"{schemaName} 应当用 peakCps");
            Assert.False(schema.Properties.ContainsKey("peakKPS"), $"{schemaName} 不应再有 peakKPS");
            Assert.False(schema.Properties.ContainsKey("peakCPS"), $"{schemaName} 不应再有 peakCPS");
        }
    }

    // ===== A1：校验清单必须与契约的 required 逐字一致（防止契约说必填、服务端不查）=====

    [Fact]
    public void KeystatsUploadRequiredListMatchesTheValidator()
    {
        Assert.Equal(
            RequiredOf(Schema("KeystatsUploadRequest")).OrderBy(x => x, StringComparer.Ordinal),
            Pim.Module.PcTracker.DTOs.KeystatsRequiredFields.Upload.OrderBy(x => x, StringComparer.Ordinal));
    }

    [Fact]
    public void KeystatsSampleRequiredListMatchesTheValidator()
    {
        Assert.Equal(
            RequiredOf(Schema("KeystatsSampleUploadRequest")).OrderBy(x => x, StringComparer.Ordinal),
            Pim.Module.PcTracker.DTOs.KeystatsRequiredFields.Sample.OrderBy(x => x, StringComparer.Ordinal));
    }

    // ===== A1：请求体文档与请求 DTO 仍然对得上（改用 Accepts 后不得丢 requestBody）=====

    [Theory]
    [InlineData("/api/v1/pc/keystats/upload", "KeystatsUploadRequest")]
    [InlineData("/api/v1/pc/keystats/samples", "KeystatsSampleUploadRequest")]
    public void KeystatsOperationsStillDeclareTheirJsonRequestBody(string path, string schemaName)
    {
        var operation = Document.Paths[path].Operations[OperationType.Post];

        Assert.NotNull(operation.RequestBody);
        Assert.True(operation.RequestBody!.Required);
        Assert.True(operation.RequestBody.Content.ContainsKey("application/json"));
        Assert.Equal(
            $"#/components/schemas/{schemaName}",
            operation.RequestBody.Content["application/json"].Schema.Reference?.ReferenceV3);
    }

    // ===== C4：任务状态 enum（工单 03 D1.2 / AC-2）=====

    private static readonly string[] ExpectedTaskStatuses =
        ["NEEDS-ACTION", "IN-PROCESS", "COMPLETED", "CANCELLED"];

    [Fact]
    public void TaskUpdateSchemaDistinguishesOmissionFromNull()
    {
        var schema = Schema("UpdateTaskRequest");
        Assert.Empty(RequiredOf(schema));
        Assert.DoesNotContain("providedFields", schema.Properties.Keys);
        Assert.Contains("omitted", schema.Description);
        foreach (var name in new[] { "title", "priority", "percentComplete" })
            Assert.False(schema.Properties[name].Nullable);
        foreach (var name in new[] { "description", "calendarId", "taskBookId", "due", "dtStart", "plannedEnd", "estimatedDuration", "minimumSegment" })
            Assert.True(schema.Properties[name].Nullable);
    }

    /// <summary>
    /// 请求侧：三个任务状态写入口（新建 / 更新 / 批量更新）都必须标出 enum，
    /// 且与服务端真实白名单（<c>TaskStatuses.All</c>）逐字一致。
    /// </summary>
    [Theory]
    [InlineData("CreateTaskRequest")]
    [InlineData("UpdateTaskRequest")]
    [InlineData("BatchTaskUpdateRequest")]
    public void TaskStatusRequestSchemasDeclareTheEnum(string schemaName)
    {
        var status = Schema(schemaName).Properties["status"];

        Assert.Null(status.Reference);
        Assert.Equal("string", status.Type);
        Assert.Equal(
            ExpectedTaskStatuses,
            status.Enum.OfType<OpenApiString>().Select(v => v.Value));
    }

    /// <summary>
    /// 响应侧：<c>TaskResponse.status</c> **故意不声明闭合 enum**（与维护者确认的口径）。
    /// 请求侧的四值是真校验；响应侧的值来自库里既有数据，而工单 D1.3 不迁移收紧前的历史值，
    /// 标闭合 enum 就等于替历史行做契约上不成立的承诺（严格生成的客户端会反序列化失败）。
    /// 取而代之：把「当前写入侧只产生哪四个值」与「历史行可能是别的字符串」写进 description。
    /// </summary>
    [Fact]
    public void TaskResponseStatusIsDocumentedInsteadOfClosedEnum()
    {
        var status = Schema("TaskResponse").Properties["status"];

        Assert.Equal("string", status.Type);
        // Swashbuckle 把未标注的 enum 初始化成空列表，而不是 null
        Assert.True(status.Enum is null || status.Enum.Count == 0, $"响应侧不应声明闭合 enum，实际：{string.Join(",", status.Enum ?? [])}");
        Assert.False(string.IsNullOrWhiteSpace(status.Description));
        foreach (var value in ExpectedTaskStatuses)
            Assert.Contains(value, status.Description);
        Assert.Contains("历史", status.Description);
    }

    /// <summary>累计时长口径（含「不代表任务成功完成」）必须出现在契约里，供客户端与报告侧阅读。</summary>
    [Fact]
    public void TaskTimerStateDocumentsTheAccumulatedDurationRule()
    {
        var schema = Schema("TaskTimerStateResponse");
        Assert.Contains("accumulatedSeconds", RequiredOf(schema));
        var description = schema.Properties["accumulatedSeconds"].Description;
        Assert.False(string.IsNullOrWhiteSpace(description));
        Assert.Contains("planned", description);
        Assert.Contains("不代表任务成功完成", description);
    }

    /// <summary>请求侧 enum 必须与运行时白名单同源，防止「契约写了、校验没写」或反过来。</summary>
    [Fact]
    public void TaskStatusEnumMatchesTheServerSideWhitelist()
        => Assert.Equal(Pim.Module.Calendar.Entities.TaskStatuses.All, ExpectedTaskStatuses);

    // ===== C3：displayName 契约改成可空 =====

    [Fact]
    public void UserInfoDisplayNameIsOptionalAndNullable()
    {
        var schema = Schema("UserInfo");
        Assert.DoesNotContain("displayName", RequiredOf(schema));
        Assert.True(schema.Properties["displayName"].Nullable, "displayName 必须允许 null");
        // 其余字段仍然必填，不能顺手改松。
        Assert.Contains("id", RequiredOf(schema));
        Assert.Contains("username", RequiredOf(schema));
        Assert.Contains("role", RequiredOf(schema));
    }

    [Fact]
    public void AiRequestDetailPrivateFieldsAreOptionalWithoutChangingTheirTypes()
    {
        var schema = Schema("AiRequestLogDetailDto");
        var expectedTypes = new Dictionary<string, (string? Type, string? Format, string? Reference)>
        {
            ["attemptNumber"] = ("integer", "int32", null),
            ["correlationId"] = ("string", null, null),
            ["id"] = ("string", "uuid", null),
            ["maxAttempts"] = ("integer", "int32", null),
            ["metadataJson"] = ("string", null, null),
            ["model"] = ("string", null, null),
            ["module"] = ("string", null, null),
            ["provider"] = ("string", null, null),
            ["purpose"] = ("string", null, null),
            ["requestMessagesJson"] = ("string", null, null),
            ["requestPayloadJson"] = ("string", null, null),
            ["responseRawJson"] = ("string", null, null),
            ["schemaValidationErrorsJson"] = ("string", null, null),
            ["sourceObjectId"] = ("string", null, null),
            ["sourceObjectType"] = ("string", null, null),
            ["startedAt"] = ("string", "date-time", null),
            ["status"] = (null, null, "AiRequestStatus"),
            ["usage"] = (null, null, "AiTokenUsage")
        };
        string[] ownerOnlyFields =
        [
            "attemptNumber", "correlationId", "maxAttempts", "metadataJson", "module", "provider",
            "requestMessagesJson", "requestPayloadJson", "responseRawJson",
            "schemaValidationErrorsJson", "sourceObjectId", "sourceObjectType"
        ];
        string[] diagnosticFields = ["id", "model", "purpose", "startedAt", "status", "usage"];

        Assert.Equal(
            diagnosticFields.Order(StringComparer.Ordinal),
            RequiredOf(schema).Order(StringComparer.Ordinal));
        foreach (var (field, expected) in expectedTypes)
        {
            Assert.True(schema.Properties.TryGetValue(field, out var property), $"契约缺少字段：{field}");
            Assert.Equal(expected.Type, property!.Type);
            Assert.Equal(expected.Format, property.Format);
            Assert.Equal(expected.Reference, property.Reference?.Id);
            Assert.False(property.Nullable, $"{field} 只允许省略，不能改成 nullable");
        }
        foreach (var field in ownerOnlyFields)
            Assert.DoesNotContain(field, RequiredOf(schema));
        Assert.False(schema.AdditionalPropertiesAllowed,
            "J03 单 DTO 仍必须拒绝白名单外的属性");
    }

    [Fact]
    public void AiRequestDetailCompleteAndOmittedEnvelopesPassTheExportedContract()
    {
        using var complete = JsonDocument.Parse(J03CompleteResponseJson);
        using var omitted = JsonDocument.Parse(J03OmittedResponseJson);
        Assert.Empty(ValidateJ03Response(complete.RootElement));
        Assert.Empty(ValidateJ03Response(omitted.RootElement));

        string[] ownerOnlyFields =
        [
            "attemptNumber", "correlationId", "maxAttempts", "metadataJson", "module", "provider",
            "requestMessagesJson", "requestPayloadJson", "responseRawJson",
            "schemaValidationErrorsJson", "sourceObjectId", "sourceObjectType"
        ];
        string[] diagnosticFields = ["id", "model", "purpose", "startedAt", "status", "usage"];
        var completeFields = complete.RootElement.GetProperty("data").EnumerateObject()
            .Select(property => property.Name).Order(StringComparer.Ordinal).ToArray();
        var omittedFields = omitted.RootElement.GetProperty("data").EnumerateObject()
            .Select(property => property.Name).Order(StringComparer.Ordinal).ToArray();

        Assert.Equal(ownerOnlyFields.Concat(diagnosticFields).Order(StringComparer.Ordinal), completeFields);
        Assert.Equal(diagnosticFields.Order(StringComparer.Ordinal), omittedFields);
        Assert.All(omitted.RootElement.GetProperty("data").EnumerateObject(),
            property => Assert.NotEqual(JsonValueKind.Null, property.Value.ValueKind));
    }

    private static List<string> ValidateJ03Response(JsonElement envelope)
    {
        var errors = new List<string>();
        ValidateSchemaValue(envelope, Schema("AiRequestLogDetailDtoApiResponse"), "$", errors);
        return errors;
    }

    private static void ValidateSchemaValue(JsonElement value, OpenApiSchema schema, string path, List<string> errors)
    {
        schema = Resolve(schema);
        if (value.ValueKind == JsonValueKind.Null)
        {
            if (!schema.Nullable) errors.Add($"{path}: null 不被契约允许");
            return;
        }

        switch (schema.Type)
        {
            case "object":
                if (value.ValueKind != JsonValueKind.Object)
                {
                    errors.Add($"{path}: 应为 object，实际为 {value.ValueKind}");
                    return;
                }
                foreach (var required in schema.Required ?? new HashSet<string>())
                    if (!value.TryGetProperty(required, out _))
                        errors.Add($"{path}.{required}: 缺少 required 属性");
                foreach (var property in value.EnumerateObject())
                {
                    if (schema.Properties.TryGetValue(property.Name, out var propertySchema))
                        ValidateSchemaValue(property.Value, propertySchema, $"{path}.{property.Name}", errors);
                    else if (!schema.AdditionalPropertiesAllowed)
                        errors.Add($"{path}.{property.Name}: additionalProperties=false");
                }
                return;
            case "array":
                if (value.ValueKind != JsonValueKind.Array)
                {
                    errors.Add($"{path}: 应为 array，实际为 {value.ValueKind}");
                    return;
                }
                var index = 0;
                foreach (var item in value.EnumerateArray())
                    ValidateSchemaValue(item, schema.Items, $"{path}[{index++}]", errors);
                return;
            case "string":
                if (value.ValueKind != JsonValueKind.String)
                {
                    errors.Add($"{path}: 应为 string，实际为 {value.ValueKind}");
                    return;
                }
                var text = value.GetString() ?? string.Empty;
                if (schema.Format == "uuid" && !Guid.TryParse(text, out _))
                    errors.Add($"{path}: 不是合法 uuid");
                if (schema.Format == "date-time" &&
                    !DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _))
                    errors.Add($"{path}: 不是合法 date-time");
                var allowed = schema.Enum.OfType<OpenApiString>().Select(item => item.Value).ToHashSet(StringComparer.Ordinal);
                if (allowed.Count > 0 && !allowed.Contains(text))
                    errors.Add($"{path}: {text} 不在固定枚举内");
                return;
            case "integer":
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var integer))
                {
                    errors.Add($"{path}: 应为 integer，实际为 {value.ValueKind}");
                    return;
                }
                if (schema.Format == "int32" && (integer < int.MinValue || integer > int.MaxValue))
                    errors.Add($"{path}: 超出 int32 范围");
                return;
            case "number":
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetDecimal(out _))
                    errors.Add($"{path}: 应为 number，实际为 {value.ValueKind}");
                return;
            case "boolean":
                if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    errors.Add($"{path}: 应为 boolean，实际为 {value.ValueKind}");
                return;
            default:
                errors.Add($"{path}: 契约未声明可校验的类型");
                return;
        }
    }

    private const string J03CompleteResponseJson = """
        {
          "code": 0,
          "message": "success",
          "data": {
            "id": "11111111-1111-4111-8111-111111111111",
            "model": "synthetic-model",
            "purpose": "ai.text-call",
            "startedAt": "2026-12-11T05:00:00+00:00",
            "status": "Succeeded",
            "usage": {
              "promptTokens": 7,
              "completionTokens": 11,
              "totalTokens": 18,
              "estimatedCost": 0.000123,
              "currency": "USD"
            },
            "attemptNumber": 1,
            "correlationId": "j03-correlation",
            "maxAttempts": 3,
            "metadataJson": "{\"synthetic\":true}",
            "module": "system",
            "provider": "fixture-provider",
            "requestMessagesJson": "[{\"role\":\"user\",\"content\":\"synthetic\"}]",
            "requestPayloadJson": "{\"model\":\"synthetic-model\"}",
            "responseRawJson": "{\"ok\":true}",
            "schemaValidationErrorsJson": "[]",
            "sourceObjectId": "synthetic-note",
            "sourceObjectType": "note"
          },
          "timestamp": "2026-12-11T05:00:00+00:00"
        }
        """;

    private const string J03OmittedResponseJson = """
        {
          "code": 0,
          "message": "success",
          "data": {
            "id": "11111111-1111-4111-8111-111111111111",
            "model": "synthetic-model",
            "purpose": "ai.text-call",
            "startedAt": "2026-12-11T05:00:00+00:00",
            "status": "Succeeded",
            "usage": {
              "promptTokens": 7,
              "completionTokens": 11,
              "totalTokens": 18,
              "estimatedCost": 0.000123,
              "currency": "USD"
            }
          },
          "timestamp": "2026-12-11T05:00:00+00:00"
        }
        """;

    [Fact]
    public void LocalOnlyAsrDestinationsAreOptionalAndNullableWithoutWeakeningOtherProperties()
    {
        var start = Schema("StartNoteAsrRequest");
        Assert.DoesNotContain("consent", RequiredOf(start));
        AssertNullableConsentWrapper(start.Properties["consent"], "Start.Consent");
        Assert.Contains("taskId", RequiredOf(start));

        var retry = Schema("RetryNoteAsrRequest");
        Assert.DoesNotContain("consent", RequiredOf(retry));
        AssertNullableConsentWrapper(retry.Properties["consent"], "Retry.Consent");
        Assert.Contains("acknowledgePossibleDuplicateCharge", RequiredOf(retry));

        var task = Schema("NoteAsrTaskDto");
        Assert.DoesNotContain("destination", RequiredOf(task));
        AssertNullableConsentWrapper(task.Properties["destination"], "Task.Destination");
        Assert.Contains("taskId", RequiredOf(task));

        var reprocess = Schema("ReprocessNoteAsrRequest");
        Assert.DoesNotContain("consent", RequiredOf(reprocess));
        AssertNullableConsentWrapper(reprocess.Properties["consent"], "ReprocessNoteAsrRequest.Consent");
    }

    [Fact]
    public void OtherReferencesToAiAsrDestinationConsentStayNonNullable()
    {
        foreach (var (schemaName, schema) in Document.Components.Schemas)
            foreach (var (propertyName, property) in schema.Properties ?? new Dictionary<string, OpenApiSchema>())
            {
                var target = property.Reference?.Id ?? (property.AllOf?.Count == 1
                    ? property.AllOf[0].Reference?.Id : null);
                if (target != "AiAsrDestinationConsent") continue;
                if (schemaName == "StartNoteAsrRequest" && propertyName == "consent") continue;
                if (schemaName == "RetryNoteAsrRequest" && propertyName == "consent") continue;
                if (schemaName == "NoteAsrTaskDto" && propertyName == "destination") continue;
                if (schemaName == "ReprocessNoteAsrRequest" && propertyName == "consent") continue;
                Assert.False(property.Nullable,
                    $"{schemaName}.{propertyName} 不在真实ASR可空范围，不能被全局放宽");
            }
    }

    [Fact]
    public void NoteProcessingPlanAndConsentCaptureTheVisibleAuthorizationSnapshot()
    {
        var operation = Document.Paths["/api/v1/native-notes/processing/plan"]
            .Operations[OperationType.Get];
        Assert.NotEmpty(operation.Security);
        Assert.Equal(2, operation.Parameters.Count(parameter =>
            parameter.In == ParameterLocation.Query && parameter.Required &&
            parameter.Name is "noteId" or "versionId"));

        var plan = Schema("NoteProcessingPlanDto");
        foreach (var property in new[]
                 {
                     "purpose", "purposeText", "materialScope", "materialScopeText", "costNotice",
                     "possibleCharge", "authorizationRevision", "standingAuthorizationValid",
                     "asrRequired", "targets"
                 })
            Assert.Contains(property, RequiredOf(plan));
        Assert.DoesNotContain("standingAuthorizationRevision", RequiredOf(plan));

        var start = Schema("StartNoteProcessingRequest");
        Assert.Contains("noteId", RequiredOf(start));
        Assert.Contains("versionId", RequiredOf(start));
        Assert.Contains("consent", RequiredOf(start));
        var consent = start.Properties["consent"];
        Assert.Equal("NoteProcessingConsent", consent.Reference?.Id);
        Assert.False(consent.Nullable);

        var consentSchema = Schema("NoteProcessingConsent");
        foreach (var property in new[]
                 {
                     "purpose", "materialScope", "costNotice", "possibleChargeAcknowledged",
                     "confirmed", "authorizationRevision"
                 })
            Assert.Contains(property, RequiredOf(consentSchema));
        Assert.DoesNotContain("standingAuthorizationRevision", RequiredOf(consentSchema));

        var targetSchema = Schema("NoteProcessingTargetDto");
        Assert.Contains("routeConfigRevision", targetSchema.Properties.Keys);
        Assert.Contains("routeConsentVersion", targetSchema.Properties.Keys);
        Assert.DoesNotContain("routeConfigRevision", RequiredOf(targetSchema));
        Assert.DoesNotContain("routeConsentVersion", RequiredOf(targetSchema));
        Assert.True(targetSchema.Properties["routeConfigRevision"].Nullable);
        Assert.True(targetSchema.Properties["routeConsentVersion"].Nullable);

        var status = Schema("NoteProcessingStatusDto");
        Assert.DoesNotContain("authorization", RequiredOf(status));
        var authorization = status.Properties["authorization"];
        Assert.Equal("NoteProcessingAuthorizationDto",
            Assert.Single(authorization.AllOf).Reference?.Id);
        Assert.True(authorization.Nullable);
        Assert.Contains("authorizationRevision", RequiredOf(
            Schema("NoteProcessingAuthorizationDto")));

        var preferences = Schema("NoteProcessingPreferencesDto");
        Assert.Contains("currentDefaultTargetRevision", RequiredOf(preferences));
        Assert.Contains("defaultTargets", RequiredOf(preferences));
        Assert.DoesNotContain("standingAuthorizationTargetRevision",
            RequiredOf(preferences));

        Assert.Contains("isCanonicalInitial", RequiredOf(Schema("NoteAsrTaskDto")));
        Assert.DoesNotContain("canonicalInitialTaskId", RequiredOf(Schema("NoteAsrTaskDto")));
        Assert.Contains("isCanonicalInitial", RequiredOf(Schema("NoteDerivedTaskDto")));
        Assert.DoesNotContain("canonicalInitialTaskId", RequiredOf(Schema("NoteDerivedTaskDto")));
    }

    private static void AssertNullableConsentWrapper(OpenApiSchema property, string label)
    {
        var wrapped = Assert.Single(property.AllOf);
        Assert.Equal("AiAsrDestinationConsent", wrapped.Reference?.Id);
        Assert.True(property.Nullable, $"{label} 必须允许 null");
    }

    // ===== B：REST 资源完整 =====

    [Fact]
    public void FlatAppCategoryRuleResourceSupportsDelete()
    {
        Assert.True(Document.Paths.ContainsKey("/api/v1/pc/app-category-rules"));
        Assert.True(
            Document.Paths["/api/v1/pc/app-category-rules"].Operations.ContainsKey(OperationType.Post),
            "扁平规则资源应当有 POST");

        var deletePath = Document.Paths
            .FirstOrDefault(entry => entry.Key.StartsWith("/api/v1/pc/app-category-rules/", StringComparison.Ordinal));
        Assert.False(string.IsNullOrEmpty(deletePath.Key), "扁平规则资源缺少 DELETE 子路径");
        Assert.True(deletePath.Value.Operations.ContainsKey(OperationType.Delete));
    }

    [Fact]
    public void TreeCategoryResourceStillSupportsDelete()
    {
        var operation = Document.Paths["/api/v1/pc/categories/{id}"].Operations;
        Assert.True(operation.ContainsKey(OperationType.Delete), "树形分类删除入口不能被删掉");
    }

    private static IList<string>? EnumVarNames(OpenApiSchema schema)
    {
        if (!schema.Extensions.TryGetValue("x-enum-varnames", out var raw) || raw is not OpenApiArray array)
            return null;

        return array.OfType<OpenApiString>().Select(value => value.Value).ToList();
    }

    // ===== issue #539：mobile usage/events 处理响应协议 =====

    private const string MobileUsageEventsPath = "/api/v1/mobile/usage/events";
    private static readonly string[] ProcessingProtocolFields =
        ["processingState", "retryAfterSeconds", "leaseUntilUtc", "retryAtUtc"];

    [Fact]
    public void MobileUsageIngestResultDeclaresExactlyTheFourOptionalProcessingFields()
    {
        var schema = Schema("MobileUsageIngestResult");
        foreach (var field in ProcessingProtocolFields)
        {
            Assert.True(schema.Properties.ContainsKey(field), $"{field} 必须在契约里");
            Assert.DoesNotContain(field, RequiredOf(schema));
            Assert.True(
                schema.Properties[field].Nullable == true,
                $"{field} 必须 optional/nullable（旧客户端持久化 JSON 不能因 required 退化）");
        }
        // 终态 200 里绝不出现这些字段；契约侧保持它们非 required 即可表达。
        Assert.Equal(4, schema.Properties.Keys.Count(ProcessingProtocolFields.Contains));
    }

    [Fact]
    public void MobileProcessingStateIsConstrainedToTheTwoWireValues()
    {
        var state = Schema("MobileUsageIngestResult").Properties["processingState"];
        Assert.Equal("string", state.Type);
        var values = state.Enum?.OfType<OpenApiString>().Select(value => value.Value).ToList();
        Assert.Equal(["in-flight", "retry-scheduled"], values);
    }

    [Fact]
    public void MobileUsageEventsUploadDeclares202WithMatchingRetryAfterHeader()
    {
        var operation = Document.Paths[MobileUsageEventsPath].Operations[OperationType.Post];
        Assert.True(operation.Responses.ContainsKey("200"), "终态回放仍是 200");
        Assert.True(operation.Responses.ContainsKey("202"), "处理响应必须是 202");

        var accepted = operation.Responses["202"];
        Assert.True(
            accepted.Headers.TryGetValue("Retry-After", out var retryAfter),
            "202 必须声明 Retry-After 头");
        Assert.Equal("integer", retryAfter!.Schema.Type);
        Assert.Equal(1m, retryAfter.Schema.Minimum!.Value);
    }

    [Fact]
    public void CalendarEventQueryKeepsRequiredWindowAndDocumentsItsTimezoneSemantics()
    {
        var operation = Document.Paths["/api/v1/calendar/events"].Operations[OperationType.Get];
        foreach (var name in new[] { "start", "end" })
        {
            var parameter = Assert.Single(operation.Parameters.Where(x => x.In == ParameterLocation.Query && x.Name == name));
            Assert.True(parameter.Required, $"{name} 必须保持 required");
            Assert.Equal("string", parameter.Schema.Type);
            Assert.Contains("显式偏移", parameter.Description, StringComparison.Ordinal);
            Assert.Contains("UTC", parameter.Description, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void EventWriteContracts_RequireInstantsAndDocumentNullTimezoneAndDateOnlyFields()
    {
        foreach (var name in new[] { "CreateEventRequest", "UpdateEventRequest" })
        {
            var schema = Schema(name);
            Assert.Contains("dtStart", RequiredOf(schema));
            Assert.Contains("dtEnd", RequiredOf(schema));
            Assert.Contains("缺失", Resolve(schema.Properties["dtStart"]).Description, StringComparison.Ordinal);
            Assert.Contains("缺失", Resolve(schema.Properties["dtEnd"]).Description, StringComparison.Ordinal);

            var allDayStart = Resolve(schema.Properties["allDayStartDate"]);
            var allDayEnd = Resolve(schema.Properties["allDayEndDateExclusive"]);
            Assert.Equal("date", allDayStart.Format);
            Assert.Equal("date", allDayEnd.Format);
            Assert.Contains("全天", allDayStart.Description, StringComparison.Ordinal);
            Assert.Contains("全天", allDayEnd.Description, StringComparison.Ordinal);

            var recurrenceId = Resolve(schema.Properties["recurrenceId"]);
            Assert.Equal("string", recurrenceId.Type);
            Assert.True(recurrenceId.Nullable);
            Assert.Null(recurrenceId.Format);
            Assert.Contains("原始发生", recurrenceId.Description, StringComparison.Ordinal);
        }

        var updateTimeZone = Resolve(Schema("UpdateEventRequest").Properties["timeZoneId"]);
        Assert.Equal("string", updateTimeZone.Type);
        Assert.True(updateTimeZone.Nullable);
        Assert.Contains("省略", updateTimeZone.Description, StringComparison.Ordinal);
        Assert.Contains("显式 null", updateTimeZone.Description, StringComparison.Ordinal);
        Assert.Contains("unknown", updateTimeZone.Description, StringComparison.Ordinal);

        var createTimeZone = Resolve(Schema("CreateEventRequest").Properties["timeZoneId"]);
        Assert.Contains("省略或显式 null", createTimeZone.Description, StringComparison.Ordinal);
    }

    [Fact]
    public void CalendarEventPatch_UsesSparseObjectBodyWithOptionalFields()
    {
        var operation = Document.Paths["/api/v1/calendar/events/{id}"].Operations[OperationType.Patch];
        Assert.NotNull(operation.RequestBody);
        Assert.True(operation.RequestBody!.Content.TryGetValue("application/json", out var content));

        var schema = content!.Schema;
        Assert.Equal("object", schema.Type);
        Assert.Empty(RequiredOf(schema));
        foreach (var name in new[] { "title", "isMuted", "organizer", "onlineMeetingUrl", "externalLink" })
            Assert.Contains(name, schema.Properties.Keys);
        Assert.True(schema.Properties["isMuted"].Nullable);
        Assert.Contains("未提交字段保持原值", schema.Description, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/api/v1/calendar/events", OperationType.Post)]
    [InlineData("/api/v1/calendar/events/{id}", OperationType.Put)]
    [InlineData("/api/v1/calendar/events/{id}", OperationType.Delete)]
    [InlineData("/api/v1/calendar/outlook/events/writeback", OperationType.Post)]
    [InlineData(
        "/api/v1/calendar/outlook/events/{clientOperationId}/undo",
        OperationType.Post)]
    public void OutlookWriteback400_UsesOutlookWriteResultSchema(
        string path, OperationType method)
    {
        var operation = Document.Paths[path].Operations[method];
        Assert.True(
            operation.Responses.TryGetValue("400", out var badRequest),
            $"{method} {path} 必须声明 400");
        Assert.NotNull(badRequest!.Content);
        Assert.True(badRequest.Content!.TryGetValue("application/json", out var content));
        Assert.Equal("OutlookWriteResultApiResponse", content!.Schema.Reference?.Id);
    }

    [Theory]
    [InlineData("/api/v1/calendar/events/{id}", OperationType.Put)]
    [InlineData("/api/v1/calendar/events/{id}", OperationType.Delete)]
    [InlineData("/api/v1/calendar/outlook/events/writeback", OperationType.Post)]
    [InlineData(
        "/api/v1/calendar/outlook/events/{clientOperationId}/undo",
        OperationType.Post)]
    public void OutlookWritebackPreflightThrottleAndTimeout_UseOutlookWriteResultSchema(
        string path, OperationType method)
    {
        var operation = Document.Paths[path].Operations[method];
        foreach (var status in new[] { "429", "504" })
        {
            Assert.True(
                operation.Responses.TryGetValue(status, out var response),
                $"{method} {path} 必须声明 {status}");
            Assert.NotNull(response!.Content);
            Assert.True(
                response.Content!.TryGetValue("application/json", out var content));
            Assert.Equal(
                "OutlookWriteResultApiResponse", content!.Schema.Reference?.Id);
        }
    }
}
