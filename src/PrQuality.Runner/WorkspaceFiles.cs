using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PrQuality.Runner;

/// <summary>Runner-side file operations anchored to directory descriptors. Never follow links from workspace code.</summary>
internal static class WorkspaceFiles
{
    private const int DirectoryOnly = 0x10000;
    private const int NoFollow = 0x20000;
    private const int CloseOnExec = 0x80000;
    private const int NonBlocking = 0x800;
    private const int CreateExclusive = 0xc0;
    private const int Missing = 2;
    private const int Exists = 17;
    private const int NotDirectory = 20;
    private const int LinkLoop = 40;

    public static string PathFor(SafeFileHandle directory, string name) =>
        $"/proc/{Environment.ProcessId}/fd/{directory.DangerousGetHandle()}/{name}";

    public static SafeFileHandle? OpenDirectory(string root, IEnumerable<string> segments, bool create)
    {
        var rootFd = open(root, DirectoryOnly | NoFollow | CloseOnExec);
        if (rootFd < 0) throw Error(root, Marshal.GetLastPInvokeError());
        var current = Handle(rootFd);
        try
        {
            foreach (var part in segments)
            {
                if (create && mkdirat(current, part, Convert.ToUInt32("755", 8)) != 0)
                {
                    var error = Marshal.GetLastPInvokeError();
                    if (error != Exists) throw Error(part, error);
                }

                var fd = openat(current, part, DirectoryOnly | NoFollow | CloseOnExec, 0);
                if (fd < 0)
                {
                    var error = Marshal.GetLastPInvokeError();
                    if (error == Missing && !create) return null;
                    throw Error(part, error);
                }
                current.Dispose();
                current = Handle(fd);
            }

            var result = current;
            current = null!;
            return result;
        }
        finally { current?.Dispose(); }
    }

    public static Stream? OpenRead(string root, string relative)
    {
        var parts = relative.Split('/');
        using var directory = OpenDirectory(root, parts[..^1], false);
        if (directory is null) return null;
        var fd = openat(directory, parts[^1], NoFollow | CloseOnExec | NonBlocking, 0);
        if (fd < 0)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == Missing) return null;
            throw Error(relative, error);
        }

        var file = Handle(fd);
        try
        {
            if (statx(file, "", 0x1000, 1, out var stat) != 0)
                throw Error(relative, Marshal.GetLastPInvokeError());
            if ((stat.Mode & 0xf000) != 0x8000)
                throw new ArgumentException($"Not a regular file: {relative}");
            return new FileStream(file, FileAccess.Read);
        }
        catch { file.Dispose(); throw; }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public static void SetExecutable(string root, string relative)
    {
        using var stream = (FileStream?)OpenRead(root, relative) ?? throw new FileNotFoundException(relative);
        File.SetUnixFileMode(stream.SafeFileHandle, UnixFileMode.UserRead | UnixFileMode.UserWrite |
            UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
    }

    public static Task WriteAsync(string root, string relative, string? content, CancellationToken ct) =>
        WriteBytesAsync(root, relative, content is null ? null : System.Text.Encoding.UTF8.GetBytes(content), ct);

    public static async Task WriteBytesAsync(string root, string relative, byte[]? content, CancellationToken ct)
    {
        var parts = relative.Split('/');
        var name = parts[^1];
        using var directory = OpenDirectory(root, parts[..^1], content is not null);
        if (directory is null) return;

        // Replace directory entries atomically. A symlink or hard link at the destination is never opened.
        if (content is null)
        {
            if (unlinkat(directory, name, 0) != 0 && Marshal.GetLastPInvokeError() != Missing)
                throw Error(relative, Marshal.GetLastPInvokeError());
            return;
        }

        var temp = $".prq-write-{Guid.NewGuid():N}";
        var fd = openat(directory, temp, 1 | CreateExclusive | NoFollow | CloseOnExec, Convert.ToUInt32("644", 8));
        if (fd < 0) throw Error(relative, Marshal.GetLastPInvokeError());
        try
        {
            await using (var stream = new FileStream(Handle(fd), FileAccess.Write))
                await stream.WriteAsync(content.AsMemory(), ct);
            if (renameat(directory, temp, directory, name) != 0)
                throw Error(relative, Marshal.GetLastPInvokeError());
        }
        finally { unlinkat(directory, temp, 0); }
    }

    public static void Move(SafeFileHandle source, string name, SafeFileHandle target, string destination, bool allowMissing = false)
    {
        if (renameat(source, name, target, destination) == 0) return;
        var error = Marshal.GetLastPInvokeError();
        if (!allowMissing || error != Missing) throw Error(name, error);
    }

    private static SafeFileHandle Handle(int fd) => new(new IntPtr(fd), ownsHandle: true);

    private static Exception Error(string path, int error) => error is NotDirectory or LinkLoop
        ? new ArgumentException($"Workspace path crosses a symlink or non-directory: {path}")
        : new IOException($"Workspace file operation failed for {path} (errno {error}).");

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct FileStat { [FieldOffset(28)] public ushort Mode; }

    [DllImport("libc", SetLastError = true)] private static extern int open(string path, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int openat(SafeFileHandle dir, string path, int flags, uint mode);
    [DllImport("libc", SetLastError = true)] private static extern int mkdirat(SafeFileHandle dir, string path, uint mode);
    [DllImport("libc", SetLastError = true)] private static extern int unlinkat(SafeFileHandle dir, string path, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int renameat(SafeFileHandle from, string source, SafeFileHandle to, string target);
    [DllImport("libc", SetLastError = true)] private static extern int statx(SafeFileHandle dir, string path, int flags, uint mask, out FileStat stat);
}
