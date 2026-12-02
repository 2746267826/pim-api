using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Pim.Api.Infrastructure;

/// <summary>
/// 已打开文件对象的原生身份（设备 + 文件 ID / inode）。
/// 路径可能被符号链接、硬链接或校验后替换，只有句柄身份可以证明
/// “正在读取的就是私有启动日志本身”。
/// </summary>
public readonly record struct FileObjectIdentity(ulong Device, ulong FileId);

/// <summary>身份读取结果；<see cref="Available"/> 为 false 时调用方必须 fail-closed。</summary>
public readonly record struct FileIdentityResult(
    bool Available, FileObjectIdentity Identity)
{
    public static FileIdentityResult Unavailable => new(false, default);
    public static FileIdentityResult Ok(FileObjectIdentity identity)
        => new(true, identity);
}

/// <summary>
/// 从已打开的 <see cref="FileStream"/> 读取原生文件身份：
/// Windows 使用 GetFileInformationByHandle（卷序列号 + 文件索引）；
/// Linux 使用 statx 读取 /proc/self/fd/&lt;fd&gt;（设备号 + inode）；
/// macOS 使用 fstat（st_dev + st_ino）。其它平台/任何失败均返回不可用。
/// </summary>
public static class FileObjectIdentityReader
{
    public static FileIdentityResult TryGet(FileStream stream)
    {
        if (stream is null || !stream.CanRead)
            return FileIdentityResult.Unavailable;

        var handle = stream.SafeFileHandle;
        if (handle.IsInvalid || handle.IsClosed)
            return FileIdentityResult.Unavailable;

        var added = false;
        try
        {
            handle.DangerousAddRef(ref added);
            if (OperatingSystem.IsWindows())
                return TryGetWindows(handle);
            if (OperatingSystem.IsLinux())
                return TryGetLinux(handle);
            if (OperatingSystem.IsMacOS())
                return TryGetDarwin(handle);
            return FileIdentityResult.Unavailable;
        }
        catch
        {
            return FileIdentityResult.Unavailable;
        }
        finally
        {
            if (added)
                handle.DangerousRelease();
        }
    }

    // ── Windows ───────────────────────────────────────────────────────

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeFileTime
    {
        public uint LowDateTime;
        public uint HighDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public NativeFileTime CreationTime;
        public NativeFileTime LastAccessTime;
        public NativeFileTime LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle hFile, out ByHandleFileInformation lpFileInformation);

    private static FileIdentityResult TryGetWindows(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var info))
            return FileIdentityResult.Unavailable;
        var fileId = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
        if (fileId == 0)
            return FileIdentityResult.Unavailable;
        return FileIdentityResult.Ok(
            new FileObjectIdentity(info.VolumeSerialNumber, fileId));
    }

    // ── Linux statx ───────────────────────────────────────────────────

    [StructLayout(LayoutKind.Sequential)]
    private struct StatxTimestamp
    {
        public long Seconds;
        public uint NanoSeconds;
        public int Reserved;
    }

    // Linux statx ABI 固定 256 字节；只声明需要的字段，Size 保证内核写满缓冲区。
    [StructLayout(LayoutKind.Sequential, Size = 256)]
    private struct StatxBuffer
    {
        public uint Mask;
        public uint BlockSize;
        public ulong Attributes;
        public uint LinkCount;
        public uint UserId;
        public uint GroupId;
        public ushort Mode;
        public ushort Spare0;
        public ulong Inode;
        public ulong Size;
        public ulong Blocks;
        public ulong AttributesMask;
        public StatxTimestamp AccessTime;
        public StatxTimestamp BirthTime;
        public StatxTimestamp ChangeTime;
        public StatxTimestamp ModifyTime;
        public uint RdevMajor;
        public uint RdevMinor;
        public uint DevMajor;
        public uint DevMinor;
        public ulong MountId;
        public uint DirectIoMemoryAlign;
        public uint DirectIoOffsetAlign;
    }

    private const int AtFdCwd = -100;
    private const uint StatxIno = 0x00000100;

    [DllImport("libc", SetLastError = true, EntryPoint = "statx")]
    private static extern int Statx(
        int dirfd,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string pathname,
        int flags,
        uint mask,
        out StatxBuffer statxbuf);

    private static FileIdentityResult TryGetLinux(SafeFileHandle handle)
    {
        var fd = (int)handle.DangerousGetHandle();
        if (fd < 0)
            return FileIdentityResult.Unavailable;

        // /proc/self/fd 的 magic link 指向已打开的文件对象，再用 statx 读 inode；
        // 不用重新 open(pathname)，避免把句柄身份校验退化成路径校验。
        var result = Statx(
            AtFdCwd, $"/proc/self/fd/{fd}", 0, StatxIno, out var statx);
        if (result != 0 || (statx.Mask & StatxIno) == 0 || statx.Inode == 0)
            return FileIdentityResult.Unavailable;
        var device = ((ulong)statx.DevMajor << 32) | statx.DevMinor;
        return FileIdentityResult.Ok(
            new FileObjectIdentity(device, statx.Inode));
    }

    // ── macOS fstat ───────────────────────────────────────────────────

    // macOS struct stat 前四个字段在 x64/arm64 上布局一致：dev(4) mode(2)
    // nlink(2) ino(8)。Size=144 覆盖 fstat 会写入的完整结构。
    [StructLayout(LayoutKind.Sequential, Size = 144)]
    private struct DarwinStat
    {
        public int Device;
        public ushort Mode;
        public ushort LinkCount;
        public ulong Inode;
    }

    [DllImport("libc", SetLastError = true, EntryPoint = "fstat")]
    private static extern int DarwinFstat(int fd, out DarwinStat stat);

    private static FileIdentityResult TryGetDarwin(SafeFileHandle handle)
    {
        var fd = (int)handle.DangerousGetHandle();
        if (fd < 0 || DarwinFstat(fd, out var stat) != 0 || stat.Inode == 0)
            return FileIdentityResult.Unavailable;
        var device = unchecked((ulong)(uint)stat.Device);
        return FileIdentityResult.Ok(
            new FileObjectIdentity(device, stat.Inode));
    }
}
