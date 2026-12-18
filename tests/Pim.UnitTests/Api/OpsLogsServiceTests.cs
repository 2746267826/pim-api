using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Pim.Api.Services;
using Pim.Core.Exceptions;
using Xunit;

namespace Pim.UnitTests.Api;

public class OpsLogsServiceTests
{
    [Fact]
    public async Task Tail_RespectsLimit500_AndMaxBytes5MB()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "pim-logs-test-" + System.Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var svc = new OpsLogsService(tempDir);
            var ex = await Assert.ThrowsAsync<DomainException>(() => svc.QueryAsync(new OpsLogsQuery { File = "pim-api-20260821.jsonl", Limit = 501 }));
            Assert.Equal(40003, ex.ErrorCode);
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task Tail_FileTraversal_Rejected()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "pim-logs-test-" + System.Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var svc = new OpsLogsService(tempDir);
        await Assert.ThrowsAsync<DomainException>(() => svc.TailAsync("../etc/passwd", 10, null, null));
        Directory.Delete(tempDir, true);
    }

    [Fact]
    public async Task Tail_InvalidLimit_Rejected()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "pim-logs-test-" + System.Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var svc = new OpsLogsService(tempDir);
        await Assert.ThrowsAsync<DomainException>(() => svc.TailAsync("pim-api-20260821.jsonl", 0, null, null));
        await Assert.ThrowsAsync<DomainException>(() => svc.TailAsync("pim-api-20260821.jsonl", 501, null, null));
        Directory.Delete(tempDir, true);
    }

    [Fact]
    public async Task Tail_InvalidFileName_Rejected()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "pim-logs-test-" + System.Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var svc = new OpsLogsService(tempDir);
        await Assert.ThrowsAsync<DomainException>(() => svc.TailAsync("bad/name.jsonl", 10, null, null));
        await Assert.ThrowsAsync<DomainException>(() => svc.TailAsync("bad*.jsonl", 10, null, null));
        Directory.Delete(tempDir, true);
    }

    [Fact]
    public async Task Tail_FileNotFound_Rejected()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "pim-logs-test-" + System.Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var svc = new OpsLogsService(tempDir);
        var ex = await Assert.ThrowsAsync<DomainException>(() => svc.TailAsync("pim-api-20260821.jsonl", 10, null, null));
        Assert.Equal(40401, ex.ErrorCode);
        Directory.Delete(tempDir, true);
    }

    [Fact]
    public async Task Tail_ReturnsLines_WithLevelAndKeywordFilter()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "pim-logs-test-" + System.Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var file = Path.Combine(tempDir, "pim-api-20260821.jsonl");
            var lines = new[]
            {
                """{"@t":"2026-08-21T00:00:00Z","@l":"Information","@m":"hello world"}""",
                """{"@t":"2026-08-21T00:01:00Z","@l":"Error","@m":"something failed"}""",
                """{"@t":"2026-08-21T00:02:00Z","@l":"Information","@m":"keyword match here"}""",
            };
            await File.WriteAllLinesAsync(file, lines);
            var svc = new OpsLogsService(tempDir);
            var r = await svc.TailAsync("pim-api-20260821.jsonl", 10, "Error", null);
            Assert.Single(r.Lines);
            Assert.Contains("something failed", r.Lines[0]);
            var r2 = await svc.TailAsync("pim-api-20260821.jsonl", 10, null, "keyword");
            Assert.Single(r2.Lines);
        }
        finally { Directory.Delete(tempDir, true); }
    }

    [Fact]
    public async Task TailAndQuery_RedactBootstrapToken_ButKeepNormalLines()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "pim-logs-test-" + System.Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var token = new string('A', 43);
            var file = Path.Combine(tempDir, "pim-api-20260821.jsonl");
            await File.WriteAllLinesAsync(file, new[]
            {
                """{"@t":"2026-08-21T00:00:00Z","@l":"Information","@m":"normal ops line"}""",
                $$"""{"@t":"2026-08-21T00:01:00Z","@l":"Warning","@mt":"PIM_BOOTSTRAP_TOKEN={BootstrapToken}","BootstrapToken":"{{token}}","Service":"pim-api"}"""
            });
            var svc = new OpsLogsService(tempDir);

            var tail = await svc.TailAsync("pim-api-20260821.jsonl", 10, null, null);
            var tailText = string.Join("\n", tail.Lines);
            Assert.Contains("normal ops line", tailText);
            Assert.Contains("[REDACTED_BOOTSTRAP_TOKEN]", tailText);
            Assert.DoesNotContain(token, tailText);

            var query = await svc.QueryAsync(new OpsLogsQuery
            {
                File = "pim-api-20260821.jsonl",
                Limit = 10,
                Keyword = "PIM_BOOTSTRAP_TOKEN"
            });
            var queryText = string.Join("\n", query.Lines);
            Assert.Single(query.Lines);
            Assert.Contains("[REDACTED_BOOTSTRAP_TOKEN]", queryText);
            Assert.DoesNotContain(token, queryText);

            // 直接拿令牌值当关键字检索也不能把它回传出去。
            var byValue = await svc.QueryAsync(new OpsLogsQuery
            {
                File = "pim-api-20260821.jsonl",
                Limit = 10,
                Keyword = token
            });
            // 匹配也使用脱敏后的文本：拿原值检索不应命中，更不能回传原值。
            var byValueText = string.Join("\n", byValue.Lines);
            Assert.Empty(byValue.Lines);
            Assert.DoesNotContain(token, byValueText);
        }
        finally { Directory.Delete(tempDir, true); }
    }

    [Fact]
    public async Task Query_PaginatesCompleteRecords_WithRedactedOutput_AndBoundaryCursors()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "pim-logs-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var token = "synthetic-" + new string('C', 32);
            var file = Path.Combine(tempDir, "pim-api-20260821.jsonl");
            var records = new[]
            {
                """{"@t":"2026-08-21T00:00:00Z","@l":"Information","@m":"normal-0"}""",
                """{"@t":"2026-08-21T00:01:00Z","@l":"Information","@m":"normal-1"}""",
                $$"""{"@t":"2026-08-21T00:02:00Z","@l":"Warning","@mt":"PIM_BOOTSTRAP_TOKEN={BootstrapToken}","BootstrapToken":"{{token}}","Service":"pim-api"}""",
                """{"@t":"2026-08-21T00:03:00Z","@l":"Information","@m":"normal-3"}""",
                """{"@t":"2026-08-21T00:04:00Z","@l":"Information","@m":"normal-4"}""",
                """{"@t":"2026-08-21T00:05:00Z","@l":"Information","@m":"normal-5"}""",
            };
            await File.WriteAllLinesAsync(file, records);
            var svc = new OpsLogsService(tempDir);

            var collected = new List<string>();
            string? cursor = null;
            for (var page = 0; page < 10; page++)
            {
                var r = await svc.QueryAsync(new OpsLogsQuery
                {
                    File = "pim-api-20260821.jsonl",
                    Limit = 2,
                    Cursor = cursor
                });
                collected.AddRange(r.Lines);
                if (r.NextCursor is null) break;
                AssertCursorBoundary(file, r.NextCursor);
                cursor = r.NextCursor;
            }

            Assert.Equal(records.Length, collected.Count);
            Assert.Equal(records.Length, collected.Distinct().Count());
            var text = string.Join("\n", collected);
            Assert.Contains("normal-0", text);
            Assert.Contains("normal-5", text);
            Assert.Contains("[REDACTED_BOOTSTRAP_TOKEN]", text);
            Assert.DoesNotContain(token, text);
        }
        finally { Directory.Delete(tempDir, true); }
    }

    [Fact]
    public async Task Query_IgnoresPartialTrailingRecord_AndRejectsInvalidCursors()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "pim-logs-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var token = "synthetic-" + new string('D', 32);
            var file = Path.Combine(tempDir, "pim-api-20260821.jsonl");
            var complete = """{"@t":"2026-08-21T00:00:00Z","@l":"Information","@m":"complete"}""" + "\n";
            var partial = $$"""{"@t":"2026-08-21T00:01:00Z","@l":"Warning","BootstrapToken":"{{token}}""";
            await File.WriteAllTextAsync(file, complete + partial);
            var svc = new OpsLogsService(tempDir);
            var fileLength = new FileInfo(file).Length;

            var r = await svc.QueryAsync(new OpsLogsQuery
            {
                File = "pim-api-20260821.jsonl",
                Limit = 10
            });
            var text = string.Join("\n", r.Lines);
            Assert.Single(r.Lines);
            Assert.Contains("complete", text);
            Assert.DoesNotContain(token, text);

            var invalidCursors = new[]
            {
                "not-base64",
                EncodeCursor("pim-api-20260821.jsonl", 1),
                EncodeCursor("pim-api-20260821.jsonl", fileLength),
                EncodeCursor("pim-api-20260821.jsonl", fileLength + 100),
                EncodeCursor("other.jsonl", 0),
                Convert.ToBase64String(Encoding.UTF8.GetBytes("pim-api-20260821.jsonl:abc")),
            };
            foreach (var invalid in invalidCursors)
            {
                var ex = await Assert.ThrowsAsync<DomainException>(() => svc.QueryAsync(new OpsLogsQuery
                {
                    File = "pim-api-20260821.jsonl",
                    Limit = 10,
                    Cursor = invalid
                }));
                Assert.Equal(40002, ex.ErrorCode);
            }
        }
        finally { Directory.Delete(tempDir, true); }
    }

    [Fact]
    public async Task Tail_IgnoresPartialTrailingRecord()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "pim-logs-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var token = "synthetic-" + new string('E', 32);
            var file = Path.Combine(tempDir, "pim-api-20260821.jsonl");
            await File.WriteAllTextAsync(
                file,
                """{"@t":"2026-08-21T00:00:00Z","@m":"normal"}""" + "\n"
                + $$"""{"@t":"2026-08-21T00:01:00Z","BootstrapToken":"{{token}}""");
            var svc = new OpsLogsService(tempDir);

            var r = await svc.TailAsync("pim-api-20260821.jsonl", 10, null, null);
            var text = string.Join("\n", r.Lines);
            Assert.Single(r.Lines);
            Assert.Contains("normal", text);
            Assert.DoesNotContain(token, text);
        }
        finally { Directory.Delete(tempDir, true); }
    }

    private static string EncodeCursor(string file, long offset)
        => Convert.ToBase64String(Encoding.UTF8.GetBytes($"{file}:{offset}"));

    private static void AssertCursorBoundary(string filePath, string cursor)
    {
        var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(cursor));
        var parts = decoded.Split(':');
        Assert.Equal(6, parts.Length);
        Assert.Equal("v2", parts[0]);
        Assert.Equal(Path.GetFileName(filePath), parts[1]);
        var offset = long.Parse(parts[2], System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(ulong.Parse(parts[3], System.Globalization.CultureInfo.InvariantCulture) > 0);
        Assert.True(ulong.Parse(parts[4], System.Globalization.CultureInfo.InvariantCulture) > 0);
        Assert.True(long.Parse(parts[5], System.Globalization.CultureInfo.InvariantCulture) >= offset);
        var bytes = File.ReadAllBytes(filePath);
        Assert.InRange(offset, 0L, (long)bytes.Length);
        if (offset == 0) return;
        if (offset == bytes.Length)
        {
            Assert.Equal((byte)'\n', bytes[^1]);
            return;
        }
        Assert.Equal((byte)'\n', bytes[offset - 1]);
    }

    [Fact]
    public async Task Tail_Truncates_WhenExceeds5MB()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "pim-logs-test-" + System.Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var file = Path.Combine(tempDir, "pim-api-20260821.jsonl");
            // each line ~ 1KB, 6000 lines => ~6MB >5MB
            var bigLine = new string('a', 11 * 1024);
            var lines = Enumerable.Range(0, 6000).Select(i => $"{{\"@t\":\"2026-08-21T00:00:00Z\",\"@m\":\"{bigLine}{i}\"}}");
            await File.WriteAllLinesAsync(file, lines);
            var svc = new OpsLogsService(tempDir);
            var r = await svc.TailAsync("pim-api-20260821.jsonl", 500, null, null);
            Assert.True(r.Truncated);
        }
        finally { Directory.Delete(tempDir, true); }
    }

    [Fact]
    public async Task ListFiles_ReturnsSorted()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "pim-logs-test-" + System.Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var f1 = Path.Combine(tempDir, "pim-api-20260820.jsonl");
            var f2 = Path.Combine(tempDir, "pim-api-20260821.jsonl");
            await File.WriteAllTextAsync(f1, "{}");
            await Task.Delay(10);
            await File.WriteAllTextAsync(f2, "{}");
            var svc = new OpsLogsService(tempDir);
            var files = await svc.ListFilesAsync(CancellationToken.None);
            Assert.Equal(2, files.Count);
            Assert.Equal("pim-api-20260821.jsonl", files[0].Name);
        }
        finally { Directory.Delete(tempDir, true); }
    }

    [Fact]
    public async Task Query_FiltersByFromTo_AndCursor()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "pim-logs-test-" + System.Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var file = Path.Combine(tempDir, "pim-api-20260821.jsonl");
            var lines = new[]
            {
                """{"@t":"2026-08-21T00:00:00Z","@m":"first"}""",
                """{"@t":"2026-08-21T01:00:00Z","@m":"second"}""",
                """{"@t":"2026-08-21T02:00:00Z","@m":"third"}""",
            };
            await File.WriteAllLinesAsync(file, lines);
            var svc = new OpsLogsService(tempDir);
            var r = await svc.QueryAsync(new OpsLogsQuery { File = "pim-api-20260821.jsonl", Limit = 10, From = "2026-08-21T00:30:00Z", To = "2026-08-21T01:30:00Z" });
            Assert.Single(r.Lines);
            Assert.Contains("second", r.Lines[0]);
        }
        finally { Directory.Delete(tempDir, true); }
    }

    [Fact]
    public async Task ListAndQuery_SupportsRolledFileSegments()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "pim-logs-test-" + System.Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var f1 = Path.Combine(tempDir, "pim-api-20260913.jsonl");
            var f2 = Path.Combine(tempDir, "pim-api-20260913_001.jsonl");
            await File.WriteAllLinesAsync(f1, new[] { """{"@t":"2026-09-13T08:00:00Z","@m":"morning log"}""" });
            await Task.Delay(10);
            await File.WriteAllLinesAsync(f2, new[] { """{"@t":"2026-09-13T10:00:00Z","@m":"rolled segment log"}""" });

            var svc = new OpsLogsService(tempDir);

            // 1. ListFiles recognizes both and sorts newest-write-first
            var files = await svc.ListFilesAsync(CancellationToken.None);
            Assert.Equal(2, files.Count);
            Assert.Equal("pim-api-20260913_001.jsonl", files[0].Name);
            Assert.Equal("pim-api-20260913.jsonl", files[1].Name);

            // 2. TailAsync works on rolled file
            var tailRes = await svc.TailAsync("pim-api-20260913_001.jsonl", 10, null, null);
            Assert.Single(tailRes.Lines);
            Assert.Contains("rolled segment log", tailRes.Lines[0]);

            // 3. QueryAsync across files scans in chronological order
            var queryRes = await svc.QueryAsync(new OpsLogsQuery { Limit = 10 });
            Assert.Equal(2, queryRes.Lines.Count);
            Assert.Contains("morning log", queryRes.Lines[0]);
            Assert.Contains("rolled segment log", queryRes.Lines[1]);
        }
        finally { Directory.Delete(tempDir, true); }
    }
}
