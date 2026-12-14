using System.Runtime.InteropServices;

namespace BrAIn.Cli;

/// <summary>The few libc calls the command line needs on macOS and Linux (terminal modes and size, the native environment,
/// sessions). .NET's own <see cref="Environment.SetEnvironmentVariable(string, string)"/> only changes the managed copy of
/// the environment on Unix: GTK, Xlib and the WebKit helper processes read the native one, so it is set here as well.</summary>
internal static partial class Posix
{
    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int setenv(string name, string value, int overwrite);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int unsetenv(string name);

    [LibraryImport("libc", SetLastError = true)] internal static partial int setsid();
    [LibraryImport("libc")] internal static partial uint geteuid();
    [LibraryImport("libc")] internal static partial int isatty(int fd);
    [LibraryImport("libc", SetLastError = true)] private static partial int tcgetattr(int fd, byte[] termios);
    [LibraryImport("libc", SetLastError = true)] private static partial int tcsetattr(int fd, int when, byte[] termios);
    [LibraryImport("libc")] private static partial void cfmakeraw(byte[] termios);
    [LibraryImport("libc", SetLastError = true)] private static partial int ioctl(int fd, nuint request, ref WinSize ws);

    // ioctl is variadic. Apple's arm64 convention passes variadic arguments on the stack, not in registers, so a plain
    // three-argument call hands it garbage (and it writes the size somewhere random). Filling the eight argument registers
    // first puts the pointer exactly where ioctl reads its first variadic argument.
    [LibraryImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static partial int ioctl_AppleArm64(int fd, nuint request, nint r2, nint r3, nint r4, nint r5, nint r6, nint r7, ref WinSize ws);
    [LibraryImport("libc", SetLastError = true)] internal static partial int kill(int pid, int sig);
    [LibraryImport("libc", SetLastError = true)] private static partial nuint confstr(int name, byte[]? buf, nuint len);
    [LibraryImport("libc", SetLastError = true)] private static partial int getpeereid(int fd, out uint euid, out uint egid);

    // The owner and type of a path WITHOUT following a link. struct stat differs between systems, so: macOS' 64-bit-inode stat
    // (plain lstat on arm64, lstat$INODE64 on Intel) and Linux' statx, whose struct is the same on every architecture.
    [LibraryImport("libc", EntryPoint = "lstat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int lstat_mac_arm64(string path, byte[] buf);
    [LibraryImport("libc", EntryPoint = "lstat$INODE64", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int lstat_mac_x64(string path, byte[] buf);
    [LibraryImport("libc", EntryPoint = "statx", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int statx(int dirfd, string path, int flags, uint mask, byte[] buf);

    private const UnixFileMode PrivateDirMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode PrivateFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    // ---------------------------------------------------------------- private temp files

    /// <summary>macOS: the user's own temporary folder (/var/folders/…/T/, 0700, made on first use) — what TMPDIR is in a
    /// normal login, null when it cannot be told.</summary>
    internal static string? DarwinUserTempDir()
    {
        try
        {
            const int CsDarwinUserTempDir = 65537; // _CS_DARWIN_USER_TEMP_DIR
            var n = confstr(CsDarwinUserTempDir, null, 0);
            if (n is 0 or > 4096) return null;
            var buf = new byte[n];
            if (confstr(CsDarwinUserTempDir, buf, n) == 0) return null;
            var dir = System.Text.Encoding.UTF8.GetString(buf, 0, Array.IndexOf(buf, (byte)0) is var z and >= 0 ? z : buf.Length);
            return dir.StartsWith('/') && Directory.Exists(dir) ? dir : null;
        }
        catch { return null; }
    }

    /// <summary>macOS: a process started without TMPDIR (by an AI app, which passes only HOME/PATH/SHELL/…, over ssh, by
    /// launchd) would get the shared /tmp from <see cref="Path.GetTempPath"/>, where other accounts can read what is put there or
    /// plant a link at a name they can guess. This points TMPDIR — for this process and everything it starts — at the user's
    /// private temporary folder instead, before anything uses it.</summary>
    internal static void UsePrivateTempDir()
    {
        if (!OperatingSystem.IsMacOS() || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TMPDIR"))) return;
        if (DarwinUserTempDir() is { } dir) SetEnv("TMPDIR", dir.EndsWith('/') ? dir : dir + "/");
    }

    /// <summary>Opens a NEW file that only this user can read (0600 on macOS/Linux); fails if anything — a file, a link — is
    /// already at <paramref name="path"/>.</summary>
    internal static FileStream CreatePrivateFile(string path)
    {
        var o = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) o.UnixCreateMode = PrivateFileMode;
        return new FileStream(path, o);
    }

    internal static void WritePrivateFile(string path, ReadOnlySpan<byte> bytes)
    {
        using var f = CreatePrivateFile(path);
        f.Write(bytes);
    }

    /// <summary>The owner, permission bits and type of <paramref name="path"/> itself (a link is not followed); null when it
    /// cannot be told (no such file, or a system without the call).</summary>
    internal static (uint Uid, int Mode, bool IsLink, bool IsDir)? LStat(string path)
    {
        try
        {
            var b = new byte[256];
            int mode; uint uid;
            if (OperatingSystem.IsMacOS())
            {
                var rc = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? lstat_mac_arm64(path, b) : lstat_mac_x64(path, b);
                if (rc != 0) return null;
                mode = BitConverter.ToUInt16(b, 4);   // st_dev int32, st_mode uint16, st_nlink uint16, st_ino uint64, st_uid uint32
                uid = BitConverter.ToUInt32(b, 16);
            }
            else if (OperatingSystem.IsLinux())
            {
                // AT_FDCWD, AT_SYMLINK_NOFOLLOW; STATX_TYPE | STATX_MODE | STATX_UID
                if (statx(-100, path, 0x100, 0x1 | 0x2 | 0x8, b) != 0) return null;
                if ((BitConverter.ToUInt32(b, 0) & 0xB) != 0xB) return null;   // stx_mask: what was filled in
                uid = BitConverter.ToUInt32(b, 20);   // stx_uid
                mode = BitConverter.ToUInt16(b, 28);  // stx_mode
            }
            else return null;
            var type = mode & 0xF000;
            return (uid, mode & 0xFFF, type == 0xA000, type == 0x4000);
        }
        catch { return null; }   // EntryPointNotFound on an old C library: the caller falls back
    }

    /// <summary>
    /// Makes <paramref name="dir"/> — a folder in a place other accounts can write to, like /tmp — this user's private folder:
    /// made 0700 when it is missing. Refused (false, <paramref name="why"/> says why) when it is a link, is not a folder, belongs
    /// to another account or cannot be made 0700: someone else may have made it first, to read or swap what goes in.
    /// </summary>
    internal static bool EnsurePrivateDir(string dir, out string why)
    {
        why = "";
        if (OperatingSystem.IsWindows()) { why = "not on Windows"; return false; }
        try { Directory.CreateDirectory(dir, PrivateDirMode); }
        catch (Exception ex) { why = "it cannot be created (" + ex.Message + ")"; return false; }
        try
        {
            var st = LStat(dir);
            if (st is null)
            {
                // no lstat here: a link is still recognised, and only the owner (or root) may chmod, so a successful
                // chmod proves the folder is ours
                if (new DirectoryInfo(dir).LinkTarget is not null) { why = "it is a symbolic link"; return false; }
                File.SetUnixFileMode(dir, PrivateDirMode);
                if (File.GetUnixFileMode(dir) != PrivateDirMode) { why = "it cannot be made private (0700)"; return false; }
                return true;
            }
            if (st.Value.IsLink) { why = "it is a symbolic link"; return false; }
            if (!st.Value.IsDir) { why = "it is not a folder"; return false; }
            if (st.Value.Uid != geteuid()) { why = $"it belongs to another account (uid {st.Value.Uid})"; return false; }
            if (st.Value.Mode != (int)PrivateDirMode)
            {
                File.SetUnixFileMode(dir, PrivateDirMode);
                if (LStat(dir) is not { IsLink: false, IsDir: true } again || again.Uid != geteuid() || again.Mode != (int)PrivateDirMode)
                {
                    why = "it cannot be made private (0700)";
                    return false;
                }
            }
            return true;
        }
        catch (UnauthorizedAccessException) { why = "it belongs to another account"; return false; }
        catch (Exception ex) { why = ex.Message; return false; }
    }

    /// <summary>The user id of the process at the other end of a connected Unix socket (macOS getpeereid, Linux SO_PEERCRED;
    /// for the connecting side that is the process that listens). Null when it cannot be told.</summary>
    internal static uint? PeerUid(System.Net.Sockets.Socket s)
    {
        try
        {
            if (OperatingSystem.IsMacOS())
                return getpeereid((int)s.Handle, out var uid, out _) == 0 ? uid : null;
            if (OperatingSystem.IsLinux())
            {
                var cred = new byte[12]; // struct ucred { pid_t pid; uid_t uid; gid_t gid; }
                var n = s.GetRawSocketOption(1 /* SOL_SOCKET */, 17 /* SO_PEERCRED */, cred);
                return n >= 8 ? BitConverter.ToUInt32(cred, 4) : null;
            }
        }
        catch { }
        return null;
    }

    /// <summary>Sets a variable in BOTH the managed and the native environment (null removes it).</summary>
    internal static void SetEnv(string name, string? value)
    {
        Environment.SetEnvironmentVariable(name, value);
        try
        {
            if (value is null) unsetenv(name);
            else setenv(name, value, 1);
        }
        catch { /* no libc (cannot happen on macOS/Linux) */ }
    }

    internal static bool IsTty(int fd)
    {
        try { return isatty(fd) == 1; } catch { return false; }
    }

    internal static bool Alive(int pid)
    {
        if (pid <= 0) return false;
        try { return kill(pid, 0) == 0 || Marshal.GetLastPInvokeError() == 1 /* EPERM: exists, not ours */; }
        catch { return false; }
    }

    // ---------------------------------------------------------------- terminal

    [StructLayout(LayoutKind.Sequential)]
    internal struct WinSize { public ushort Rows, Cols, XPixel, YPixel; }

    /// <summary>The terminal's size in cells and (when the terminal tells) in pixels. False when fd is not a terminal.</summary>
    internal static bool TermSize(int fd, out WinSize ws)
    {
        ws = default;
        try
        {
            nuint req = OperatingSystem.IsMacOS() ? 0x40087468u : 0x5413u; // TIOCGWINSZ
            var rc = OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                ? ioctl_AppleArm64(fd, req, 0, 0, 0, 0, 0, 0, ref ws)
                : ioctl(fd, req, ref ws);
            return rc == 0 && ws.Cols > 0 && ws.Rows > 0;
        }
        catch { return false; }
    }

    /// <summary>Puts the terminal into raw mode (no echo, no line editing, no signals from keys, no output translation) and
    /// returns the previous settings for <see cref="RestoreTerm"/>. The struct differs between macOS and Linux, so it is
    /// handled as opaque bytes and cfmakeraw does the flag work.</summary>
    internal static byte[]? RawTerm(int fd)
    {
        try
        {
            var saved = new byte[256];
            if (tcgetattr(fd, saved) != 0) return null;
            var raw = (byte[])saved.Clone();
            cfmakeraw(raw);
            return tcsetattr(fd, 0 /* TCSANOW */, raw) == 0 ? saved : null;
        }
        catch { return null; }
    }

    internal static void RestoreTerm(int fd, byte[]? saved)
    {
        if (saved is null) return;
        try { tcsetattr(fd, 0, saved); } catch { }
    }
}
