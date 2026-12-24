using System.Runtime.InteropServices;

namespace BrAIn.Cli;

/// <summary>
/// Windows: whether this process runs inside an app package (MSIX). It does when an AI app that is installed as one (Claude
/// Desktop) started it: the app's MCP servers, and whatever those start, get the package's identity and its own view of
/// %LOCALAPPDATA%. Only used to say so in the log: a BrAIn or a bridge that cannot reach the other is far easier to explain
/// when the log shows which side of that line each one is on.
/// </summary>
internal static class WinPackage
{
    private static string? _name;
    private static bool _asked;

    /// <summary>The package's full name, or null outside a package (and on every other system).</summary>
    internal static string? Name()
    {
        if (!OperatingSystem.IsWindows()) return null;
        if (_asked) return _name;
        try
        {
            var length = 0;
            // 122 = ERROR_INSUFFICIENT_BUFFER: there is a name; 15700 = APPMODEL_ERROR_NO_PACKAGE
            if (GetCurrentPackageFullName(ref length, null) == 122 && length > 1)
            {
                var buffer = new char[length];
                if (GetCurrentPackageFullName(ref length, buffer) == 0)
                    _name = new string(buffer, 0, Math.Max(0, length - 1));
            }
        }
        catch { /* an older Windows without the call: not packaged */ }
        _asked = true;
        return _name;
    }

    /// <summary>"inside the app package X" or "not inside an app package", for a log line.</summary>
    internal static string Describe() => Name() is { } n ? "inside the app package " + n : "not inside an app package";

    [DllImport("kernel32", CharSet = CharSet.Unicode)]
    private static extern int GetCurrentPackageFullName(ref int packageFullNameLength, [Out] char[]? packageFullName);
}
