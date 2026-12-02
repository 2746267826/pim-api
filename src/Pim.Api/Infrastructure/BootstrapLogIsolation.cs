namespace Pim.Api.Infrastructure;

/// <summary>
/// 私有启动日志真实文件系统隔离校验结果。只含路径与原因，不含令牌或日志正文。
/// </summary>
public sealed record BootstrapLogIsolationResult(
    bool IsIsolated,
    string Code,
    string Detail,
    string? RealBootstrapPath = null,
    string? RealLogDirectory = null)
{
    public static BootstrapLogIsolationResult Ok(
        string realBootstrapPath, string realLogDirectory)
        => new(true, "ok", "私有启动日志与 OpsLogs 目录真实路径已分离",
            realBootstrapPath, realLogDirectory);

    public static BootstrapLogIsolationResult Fail(string code, string detail)
        => new(false, code, detail);
}

/// <summary>
/// Q01 / e377：一次性 bootstrap token 的私有启动日志必须与 OpsLogsService 可读目录
/// 有真实文件系统边界，而不只是字符串路径不相等。这里同时做：
/// 1. 逐级解析符号链接/重解析点后的真实路径包含关系；
/// 2. 在私有目录创建唯一探针文件，确认 OpsLogs 目录枚举看不到它
///    （覆盖目录联接、绑定挂载等“路径不同但实际同一目录”的别名）；
/// 3. 任一解析/探针失败都 fail-closed。
/// </summary>
public static class BootstrapLogIsolation
{
    public const string ProbePrefix = ".bootstrap-isolation-probe-";

    public static BootstrapLogIsolationResult Validate(
        string bootstrapFilePath, string logDirectory)
    {
        if (string.IsNullOrWhiteSpace(bootstrapFilePath)
            || string.IsNullOrWhiteSpace(logDirectory))
        {
            return BootstrapLogIsolationResult.Fail(
                "empty-path", "PIM_BOOTSTRAP_LOG_PATH 与 PIM_LOG_DIR 都必须非空");
        }

        if (!LoggingConfig.TryResolveRealPath(bootstrapFilePath, out var realBootstrap))
        {
            return BootstrapLogIsolationResult.Fail(
                "bootstrap-path-unresolvable", "私有启动日志路径无法解析为真实文件系统路径");
        }
        if (!LoggingConfig.TryResolveRealPath(logDirectory, out var realLogDirectory))
        {
            return BootstrapLogIsolationResult.Fail(
                "opslogs-path-unresolvable", "OpsLogs 目录无法解析为真实文件系统路径");
        }

        // 写入位置是“字面父目录 + 文件名”：FileFirstAdminBootstrapStartupLog 用
        // temp file + File.Move 覆盖目标，最终组件的符号链接会被替换，而不是跟随。
        // 因此必须同时校验字面父目录的真实路径，不能只校验现有目标的真实路径。
        var writeDirectory = Path.GetDirectoryName(Path.GetFullPath(bootstrapFilePath));
        if (writeDirectory is null)
        {
            return BootstrapLogIsolationResult.Fail(
                "bootstrap-write-directory-unresolvable",
                "私有启动日志写入目录无法解析为真实文件系统路径");
        }
        if (!LoggingConfig.TryResolveRealPath(
            writeDirectory, out var realWriteDirectory))
        {
            return BootstrapLogIsolationResult.Fail(
                "bootstrap-write-directory-unresolvable",
                "私有启动日志写入目录无法解析为真实文件系统路径");
        }
        if (LoggingConfig.IsPathWithinDirectory(realBootstrap, realLogDirectory)
            || LoggingConfig.IsPathWithinDirectory(
                realWriteDirectory, realLogDirectory))
        {
            return BootstrapLogIsolationResult.Fail(
                "bootstrap-inside-opslogs",
                "私有启动日志真实路径或写入目录位于 OpsLogs 可读目录内");
        }

        try
        {
            Directory.CreateDirectory(writeDirectory);
        }
        catch (Exception ex) when (ex is IOException
            or UnauthorizedAccessException
            or PlatformNotSupportedException)
        {
            return BootstrapLogIsolationResult.Fail(
                "bootstrap-directory-unavailable", "私有启动日志目录不可创建或不可访问");
        }

        // 创建目录后再解析一次：防止创建过程中经由链接落到 OpsLogs 目录。
        if (!LoggingConfig.TryResolveRealPath(bootstrapFilePath, out realBootstrap)
            || !LoggingConfig.TryResolveRealPath(
                writeDirectory, out realWriteDirectory)
            || !LoggingConfig.TryResolveRealPath(logDirectory, out realLogDirectory))
        {
            return BootstrapLogIsolationResult.Fail(
                "path-revalidation-failed", "创建私有目录后真实路径重新解析失败");
        }
        if (LoggingConfig.IsPathWithinDirectory(realBootstrap, realLogDirectory)
            || LoggingConfig.IsPathWithinDirectory(
                realWriteDirectory, realLogDirectory))
        {
            return BootstrapLogIsolationResult.Fail(
                "bootstrap-inside-opslogs",
                "私有启动日志真实路径或写入目录位于 OpsLogs 可读目录内");
        }

        var probeName = ProbePrefix + Guid.NewGuid().ToString("N") + ".jsonl";
        var probePath = Path.Combine(realWriteDirectory, probeName);
        try
        {
            using (var probe = new FileStream(
                probePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                probe.WriteByte((byte)'\n');
                probe.Flush(flushToDisk: true);
            }
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(
                    probePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            if (Directory.Exists(realLogDirectory))
            {
                foreach (var file in Directory.GetFiles(realLogDirectory, "*.jsonl"))
                {
                    if (string.Equals(
                        Path.GetFileName(file), probeName, StringComparison.Ordinal))
                    {
                        return BootstrapLogIsolationResult.Fail(
                            "bootstrap-directory-visible-to-opslogs",
                            "私有目录与 OpsLogs 目录实际为同一目录（隔离探针可见）");
                    }

                    // 即使目录写法不同（例如绑定挂载别名），只要 OpsLogs 目录里
                    // 出现私有文件名，就按 fail-closed 处理。
                    if (string.Equals(
                        Path.GetFileName(file),
                        Path.GetFileName(realBootstrap),
                        StringComparison.Ordinal))
                    {
                        return BootstrapLogIsolationResult.Fail(
                            "bootstrap-file-name-visible-to-opslogs",
                            "OpsLogs 目录枚举到了私有启动日志文件名");
                    }

                    // 已有私有文件经日志目录内的链接别名暴露时也要拒绝。
                    if (LoggingConfig.TryResolveRealPath(file, out var realLogFile)
                        && string.Equals(
                            realLogFile, realBootstrap, LoggingConfig.PathComparison))
                    {
                        return BootstrapLogIsolationResult.Fail(
                            "bootstrap-file-visible-to-opslogs",
                            "私有启动日志可经 OpsLogs 目录内的链接别名读取");
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException
            or UnauthorizedAccessException
            or PlatformNotSupportedException)
        {
            return BootstrapLogIsolationResult.Fail(
                "isolation-probe-failed", "无法完成真实文件系统隔离探针");
        }
        finally
        {
            try
            {
                if (File.Exists(probePath))
                    File.Delete(probePath);
            }
            catch
            {
                // 清理失败不影响已经得出的隔离判断；探针文件名随机且内容为空行。
            }
        }

        return BootstrapLogIsolationResult.Ok(realBootstrap, realLogDirectory);
    }
}
