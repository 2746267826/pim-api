using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Pim.Core.Exceptions;
using Pim.Core.Notes;

namespace Pim.Infrastructure.Notes;

public sealed partial class NativeNoteMcpService
{
    private static readonly JsonSerializerOptions EditJson = new(JsonSerializerDefaults.Web);

    public Task<NativeNoteMcpOperationResultDto<NativeNoteMcpPackageUploadDto>>
        CreateNoteAsync(NativeNoteMcpCreateRequest request, CancellationToken ct)
    {
        var owner = Owner;
        var noteId = StableIdentity(owner, request.RequestId, "create-native-note-id");
        return operations.RunAsync(owner, request.RequestId, noteId, "create_note",
            request, async lockedCt =>
            {
                var title = NormalizeTitle(request.Title);
                ValidateMarkdownSize(request.Markdown);
                var tags = ValidateTags(request.Tags);
                var versionId = StableIdentity(owner, request.RequestId, "create-native-note-version");
                var now = _clock.GetUtcNow();
                var content = CreateInitialVersion(noteId, versionId, title,
                    request.Markdown ?? string.Empty, tags, now);
                var publication = new NativeNoteMcpPublication(null, null,
                    SetFolder: true, FolderId: request.FolderId, SetTags: true, Tags: tags);
                var uploaded = await PublishEditAsync(owner, noteId, versionId, null,
                    content, publication, lockedCt);
                return PackageResult(owner, noteId, request.RequestId, "create_note",
                    uploaded, "笔记已创建并成为当前版本；处理任务未启动");
            }, ct);
    }

    public Task<NativeNoteMcpOperationResultDto<NativeNoteMcpPackageUploadDto>>
        UpdateNoteAsync(Guid noteId, NativeNoteMcpUpdateRequest request, CancellationToken ct)
    {
        var owner = Owner;
        return operations.RunAsync(owner, request.RequestId, noteId, "update_note",
            request, async lockedCt =>
            {
                if (request.ExpectedRevision == Guid.Empty || request.ExpectedCurrentVersionId == Guid.Empty)
                    throw new DomainException(40001, "expectedRevision 和 expectedCurrentVersionId 不能为空");
                if (request.ClearFolder && request.FolderId is not null)
                    throw new DomainException(40001, "clearFolder 不能与 folderId 同时指定");
                if (request.Title is null && request.Markdown is null &&
                    request.Tags is null && request.FolderId is null && !request.ClearFolder)
                    throw new DomainException(40001, "请至少提交标题、正文、文件夹或标签中的一项修改");

                var snapshot = await materials.GetMcpSnapshotAsync(owner, noteId, 1, lockedCt);
                EnsureActive(snapshot, "更新笔记");
                CheckRevision(snapshot, request.ExpectedRevision);
                if (snapshot.CurrentVersionId != request.ExpectedCurrentVersionId)
                    throw new DomainException(40901, "当前材料版本已变化，请刷新后重试");
                var source = await materials.GetForMcpAsync(owner,
                    request.ExpectedCurrentVersionId, lockedCt);
                if (source.Upload.NoteId != noteId || source.Upload.Phase != "Uploaded")
                    throw new DomainException(40401, "当前材料版本不存在或不属于当前笔记");

                var currentTags = await materials.GetNoteTagsAsync(owner, noteId, lockedCt);
                var tags = request.Tags is null ? currentTags.Tags.Select(tag => tag.Name).ToArray()
                    : ValidateTags(request.Tags);
                var versionId = StableIdentity(owner, request.RequestId,
                    "update-native-note-version:" + noteId.ToString("D"));
                var content = await BuildUpdatedVersionAsync(owner, noteId,
                    source, versionId, request.Title,
                    request.Markdown, tags, lockedCt);
                var setFolder = request.FolderId is not null || request.ClearFolder;
                var publication = new NativeNoteMcpPublication(request.ExpectedRevision,
                    request.ExpectedCurrentVersionId, SetFolder: setFolder,
                    FolderId: request.ClearFolder ? null : request.FolderId,
                    SetTags: true, Tags: tags);
                var uploaded = await PublishEditAsync(owner, noteId, versionId,
                    request.ExpectedCurrentVersionId, content, publication, lockedCt);
                var message = uploaded.Upload.Phase == "Conflict"
                    ? "正文已保存为完整冲突候选；当前版本、未修改材料和标签文件夹均保留"
                    : "笔记正文已更新为新材料版本；未修改的照片、手写与录音材料已保留，处理任务未启动";
                return PackageResult(owner, noteId, request.RequestId, "update_note",
                    uploaded, message);
            }, ct);
    }

    private async Task<NativeNoteMcpPackageUploadDto> PublishEditAsync(Guid owner,
        Guid noteId, Guid versionId, Guid? baseVersionId, EditVersionContent content,
        NativeNoteMcpPublication publication, CancellationToken ct)
    {
        var request = new BeginNoteMaterialUploadRequest(versionId, noteId, baseVersionId,
            content.InputJson, content.ManifestJson, StorageConsent: true,
            publication.SetFolder ? publication.FolderId : null);
        NoteMaterialUploadDto begun;
        if (baseVersionId is { } sourceVersionId)
        {
            begun = await materials.CloneAsync(owner, sourceVersionId,
                new CloneNoteMaterialVersionRequest(sourceVersionId, request), ct);
        }
        else
        {
            begun = await materials.BeginAsync(owner, request, ct);
        }

        try
        {
            foreach (var file in begun.Files)
            {
                if (!content.Files.TryGetValue(file.Path, out var bytes))
                {
                    if (file.UploadedParts.Count != file.PartCount)
                        throw new DomainException(40901,
                            "续写材料中存在未能从当前版本保全的文件分块，原笔记保持不变");
                    continue;
                }

                for (var part = 0; part < file.PartCount; part++)
                {
                    if (file.UploadedParts.Contains(part)) continue;
                    var offset = part * begun.Limits.PartSizeBytes;
                    var length = Math.Min(begun.Limits.PartSizeBytes, bytes.Length - offset);
                    if (length < 0)
                        throw new DomainException(40001, "生成的正文材料与清单长度不一致");
                    var chunk = bytes.AsMemory(offset, length).ToArray();
                    await materials.UploadPartAsync(owner, versionId, file.Index, part,
                        Hash(chunk), new MemoryStream(chunk, writable: false), ct);
                }
            }

            var completed = await materials.CompleteCoreAsync(owner, versionId,
                makeCurrent: true, publication, ct);
            var snapshot = await materials.GetMcpSnapshotAsync(owner, noteId, 100, ct);
            var conflict = completed.Phase == "Conflict";
            return new NativeNoteMcpPackageUploadDto(MapMaterialVersion(completed),
                snapshot.CurrentVersionId, snapshot.Revision, conflict,
                snapshot.ConflictCandidates.Select(candidate => MapMaterialVersion(candidate)).ToArray());
        }
        catch
        {
            try
            {
                await materials.CancelAsync(owner, versionId, CancellationToken.None);
            }
            catch (DomainException)
            {
                // A completed or conflicted version is immutable and must be reconciled by read.
            }
            throw;
        }
    }

    private async Task<EditVersionContent> BuildUpdatedVersionAsync(Guid owner,
        Guid noteId, NoteMaterialVersionDto source, Guid versionId,
        string? title, string? markdown, IReadOnlyList<string> tags, CancellationToken ct)
    {
        var inputRoot = JsonNode.Parse(source.InputJson)?.AsObject()
            ?? throw new DomainException(40001, "当前材料原稿格式无效");
        var note = inputRoot["note"]?.AsObject()
            ?? throw new DomainException(40001, "当前材料原稿缺少笔记正文");
        if (title is not null) note["title"] = NormalizeTitle(title);
        if (markdown is not null) ReplaceMarkdown(note, markdown);
        note["tags"] = new JsonArray(tags.Select(tag => (JsonNode?)JsonValue.Create(tag)).ToArray());
        var previousRevision = note["revision"]?.GetValue<long>() ?? 0;
        if (previousRevision == long.MaxValue)
            throw new DomainException(40901, "笔记修订号已达上限，无法安全更新");
        note["revision"] = previousRevision + 1;
        note["updatedAtMillis"] = _clock.GetUtcNow().ToUnixTimeMilliseconds();

        var noteJson = JsonSerializer.Serialize(note, EditJson);
        var inputJson = RewriteInput(source.InputJson, noteJson, versionId);
        var manifest = JsonNode.Parse(source.ManifestJson)?.AsObject()
            ?? throw new DomainException(40001, "当前材料清单格式无效");
        manifest["versionId"] = versionId.ToString("D");
        manifest["noteId"] = noteId.ToString("D");
        manifest["revision"] = previousRevision + 1;
        manifest["inputSha256"] = Hash(Encoding.UTF8.GetBytes(inputJson));

        var noteBytes = Encoding.UTF8.GetBytes(noteJson);
        UpdateManifestFile(manifest, "note.json", "Document", noteBytes);
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["note.json"] = noteBytes,
        };
        if (markdown is not null)
        {
            var markdownBytes = Encoding.UTF8.GetBytes(BuildDocumentMarkdown(noteJson));
            UpdateManifestFile(manifest, "document.md", "Markdown", markdownBytes);
            files["document.md"] = markdownBytes;
        }
        return new EditVersionContent(inputJson, manifest.ToJsonString(EditJson), files);
    }

    private static EditVersionContent CreateInitialVersion(Guid noteId, Guid versionId,
        string title, string markdown, IReadOnlyList<string>? tags, DateTimeOffset now)
    {
        var millis = now.ToUnixTimeMilliseconds();
        var note = new JsonObject
        {
            ["schemaVersion"] = 1,
            ["id"] = noteId.ToString("D"),
            ["title"] = title,
            ["revision"] = 1,
            ["createdAtMillis"] = millis,
            ["updatedAtMillis"] = millis,
            ["blocks"] = new JsonArray(new JsonObject
            {
                ["id"] = Guid.NewGuid().ToString("D"),
                ["kind"] = "markdown",
                ["text"] = markdown,
            }),
            ["recordings"] = new JsonArray(),
        };
        if (tags is { Count: > 0 })
            note["tags"] = new JsonArray(tags.Select(tag => (JsonNode?)JsonValue.Create(tag)).ToArray());

        var noteJson = JsonSerializer.Serialize(note, EditJson);
        var input = new JsonObject
        {
            ["schemaVersion"] = 1,
            ["id"] = versionId.ToString("D"),
            ["createdAtMillis"] = millis,
            ["note"] = JsonNode.Parse(noteJson),
            ["recordings"] = new JsonArray(),
        };
        var inputJson = input.ToJsonString(EditJson);
        var noteBytes = Encoding.UTF8.GetBytes(noteJson);
        var markdownBytes = Encoding.UTF8.GetBytes(markdown);
        var manifest = new JsonObject
        {
            ["schemaVersion"] = 1,
            ["versionId"] = versionId.ToString("D"),
            ["noteId"] = noteId.ToString("D"),
            ["revision"] = 1,
            ["inputSha256"] = Hash(Encoding.UTF8.GetBytes(inputJson)),
            ["files"] = new JsonArray(
                ManifestFile("note.json", "Document", noteBytes),
                ManifestFile("document.md", "Markdown", markdownBytes)),
        };
        return new EditVersionContent(inputJson, manifest.ToJsonString(EditJson),
            new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["note.json"] = noteBytes,
                ["document.md"] = markdownBytes,
            });
    }

    private static void ReplaceMarkdown(JsonObject note, string markdown)
    {
        ValidateMarkdownSize(markdown);
        var blocks = note["blocks"] as JsonArray
            ?? throw new DomainException(40001, "当前笔记内容块格式无效");
        var firstMarkdown = -1;
        for (var index = 0; index < blocks.Count; index++)
        {
            if (blocks[index] is not JsonObject block ||
                !string.Equals(block["kind"]?.GetValue<string>(), "markdown", StringComparison.Ordinal))
                continue;
            if (firstMarkdown < 0)
            {
                firstMarkdown = index;
                block["text"] = markdown;
            }
            else
            {
                blocks.RemoveAt(index--);
            }
        }
        if (firstMarkdown < 0)
            blocks.Insert(0, new JsonObject
            {
                ["id"] = Guid.NewGuid().ToString("D"),
                ["kind"] = "markdown",
                ["text"] = markdown,
            });
    }

    private static void ValidateMarkdownSize(string? markdown)
    {
        if (markdown is null)
            throw new DomainException(40001, "Markdown 正文不能为空");
        if (Encoding.UTF8.GetByteCount(markdown) > 8_388_608)
            throw new DomainException(41301, "Markdown 正文超过8 MB上限");
    }

    private static string BuildDocumentMarkdown(string noteJson)
    {
        using var document = JsonDocument.Parse(noteJson);
        var parts = new List<string>();
        foreach (var block in document.RootElement.GetProperty("blocks").EnumerateArray())
        {
            var kind = block.GetProperty("kind").GetString();
            if (kind == "markdown")
            {
                parts.Add(block.GetProperty("text").GetString() ?? string.Empty);
            }
            else if (kind == "photo")
            {
                if (block.TryGetProperty("placement", out var placement) &&
                    placement.GetString() == "materialOnly") continue;
                var extension = block.GetProperty("mimeType").GetString() switch
                {
                    "image/jpeg" => "jpg",
                    "image/png" => "png",
                    "image/webp" => "webp",
                    _ => throw new DomainException(40001, "照片格式不受支持"),
                };
                parts.Add($"![照片](assets/{block.GetProperty("assetId").GetGuid():D}.{extension})");
            }
            else if (kind == "audio")
            {
                parts.Add($"<!-- audio-block:{block.GetProperty("id").GetGuid():D}:{block.GetProperty("recordingId").GetGuid():D} -->");
            }
            else if (kind == "ink")
            {
                var ink = block.GetProperty("ink");
                var hash = Hash(Encoding.UTF8.GetBytes(ink.GetRawText()));
                parts.Add($"![手写卡片](assets/{block.GetProperty("id").GetGuid():D}-{hash}.png)\n<!-- 可编辑笔迹、身份和尺寸保存在同包 note.json 中 -->");
            }
        }
        return string.Join("\n\n", parts);
    }

    private static string RewriteInput(string inputJson, string noteJson, Guid versionId)
    {
        using var document = JsonDocument.Parse(inputJson);
        using var output = new MemoryStream();
        using (var writer = new Utf8JsonWriter(output))
        {
            writer.WriteStartObject();
            var wroteId = false;
            var wroteNote = false;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                writer.WritePropertyName(property.Name);
                if (property.NameEquals("id"))
                {
                    writer.WriteStringValue(versionId.ToString("D"));
                    wroteId = true;
                }
                else if (property.NameEquals("note"))
                {
                    writer.WriteRawValue(noteJson, skipInputValidation: false);
                    wroteNote = true;
                }
                else
                {
                    writer.WriteRawValue(property.Value.GetRawText(), skipInputValidation: false);
                }
            }
            if (!wroteId)
            {
                writer.WritePropertyName("id");
                writer.WriteStringValue(versionId.ToString("D"));
            }
            if (!wroteNote) throw new DomainException(40001, "当前材料原稿缺少笔记正文");
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(output.ToArray());
    }

    private static JsonObject ManifestFile(string path, string kind, byte[] bytes) => new()
    {
        ["path"] = path,
        ["kind"] = kind,
        ["sha256"] = Hash(bytes),
        ["sizeBytes"] = bytes.LongLength,
    };

    private static void UpdateManifestFile(JsonObject manifest, string path,
        string kind, byte[] bytes)
    {
        var files = manifest["files"] as JsonArray
            ?? throw new DomainException(40001, "当前材料清单缺少文件列表");
        var file = files.OfType<JsonObject>().SingleOrDefault(item =>
            string.Equals(item["path"]?.GetValue<string>(), path, StringComparison.Ordinal));
        if (file is null)
            throw new DomainException(40001, $"当前材料清单缺少 {path}");
        file["kind"] = kind;
        file["sha256"] = Hash(bytes);
        file["sizeBytes"] = bytes.LongLength;
    }

    private static string NormalizeTitle(string? title)
    {
        var value = (title ?? string.Empty).Trim();
        if (value.Length is 0 or > 500)
            throw new DomainException(40001, "标题不能为空且不能超过500个字符");
        return value;
    }

    private static IReadOnlyList<string> ValidateTags(IReadOnlyList<string>? tags)
    {
        var normalized = (tags ?? []).Select(tag => (tag ?? string.Empty).Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (normalized.Length > 50 || normalized.Any(tag => tag.Length is 0 or > 100))
            throw new DomainException(40001, "标签最多50个，每个名称为1至100个字符");
        return normalized;
    }

    public static Guid StableIdentity(Guid owner, Guid requestId, string purpose)
    {
        if (requestId == Guid.Empty)
            throw new DomainException(40001, "requestId 不能为空");
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{owner:D}:{requestId:D}:{purpose}"));
        var identity = bytes.AsSpan(0, 16).ToArray();
        identity[6] = (byte)((identity[6] & 0x0f) | 0x50);
        identity[8] = (byte)((identity[8] & 0x3f) | 0x80);
        return new Guid(identity);
    }

    private NativeNoteMcpOperationResultDto<NativeNoteMcpPackageUploadDto> PackageResult(
        Guid owner, Guid noteId, Guid requestId, string operation,
        NativeNoteMcpPackageUploadDto uploaded, string message)
    {
        var conflict = uploaded.HasConflict;
        return new NativeNoteMcpOperationResultDto<NativeNoteMcpPackageUploadDto>(
            new NativeNoteMcpReceiptDto(
                NoteMcpOperationStore.BuildOperationId(owner, operation, requestId),
                operation, noteId, uploaded.Revision,
                conflict ? "conflict" : "applied", false, _clock.GetUtcNow(), message),
            uploaded);
    }

    private sealed record EditVersionContent(string InputJson, string ManifestJson,
        IReadOnlyDictionary<string, byte[]> Files);
}
