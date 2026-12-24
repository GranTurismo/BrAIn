using System.Runtime.InteropServices;

namespace BrAIn.Browser.Win;

/// <summary>
/// Signing in with the Windows account on a company's PC. Companies can let their Microsoft 365 apps open only on PCs joined
/// to them (Conditional Access). The sign-in page then needs the PC's identity, which Windows gives to a browser together
/// with the Windows account; without it the user reads "You can't get there from here" (error 53001, "Device identifier:
/// Not available"). WebView2 passes it on only when its environment is created with AllowSingleSignOnUsingOSPrimaryAccount.
///
/// It is on only where Windows itself says the PC is joined to a company (its domain, or Entra ID). A home PC, and a personal
/// PC that merely has a work account added, stay as they were. BRAIN_WORK_SIGNIN=0 turns it off, =1 on.
/// </summary>
internal static class WorkSignIn
{
    /// <summary>The decision, apart from Windows: the user's override first, then whether the PC is joined.</summary>
    internal static bool Decide(string? setting, Func<bool> joined) => setting?.Trim() switch
    {
        "0" or "false" => false,
        "1" or "true" => true,
        _ => joined(),
    };

    internal static bool Wanted(Action<string> log)
    {
        var on = Decide(Environment.GetEnvironmentVariable("BRAIN_WORK_SIGNIN"), () => DeviceJoined(log));
        if (on) log("work sign-in: Microsoft sites may use the Windows account of this PC");
        return on;
    }

    private const int DomainMember = 3; // NetSetupDomainName
    private const int DeviceJoin = 1;   // DSREG_DEVICE_JOIN; 2 = DSREG_WORKPLACE_JOIN, a personal PC with a work account added

    private static bool DeviceJoined(Action<string> log)
    {
        IntPtr name = IntPtr.Zero, info = IntPtr.Zero;
        try
        {
            if (NetGetJoinInformation(null, out name, out var status) == 0 && status == DomainMember) return true;
            // no information = not joined; joinType is the first field of DSREG_JOIN_INFO
            return NetGetAadJoinInformation(null, out info) == 0 && info != IntPtr.Zero && Marshal.ReadInt32(info) == DeviceJoin;
        }
        catch (Exception ex)
        {
            log("work sign-in: can't tell whether this PC is joined to a company: " + ex.Message);
            return false;
        }
        finally
        {
            if (name != IntPtr.Zero) NetApiBufferFree(name);
            if (info != IntPtr.Zero) NetFreeAadJoinInformation(info);
        }
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetGetJoinInformation(string? server, out IntPtr name, out int status);

    [DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(IntPtr buffer);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetGetAadJoinInformation(string? tenantId, out IntPtr joinInfo);

    [DllImport("netapi32.dll")]
    private static extern void NetFreeAadJoinInformation(IntPtr joinInfo);
}
