using Microsoft.Web.WebView2.Core;

namespace BrAIn.Browser.Win;

/// <summary>
/// Downloads of the per-tab views on Windows. WebView2 asks before a download gets its first byte on the disk, so one that came of a
/// helper ("Get help") is stopped there; the others go into the shared list (<see cref="Downloads"/>) under a name of their own. UI thread.
/// </summary>
internal static class WinDownloads
{
    private static readonly HashSet<CoreWebView2DownloadOperation> _live = new(); // what isn't held here stops reporting

    internal static void Starting(CoreWebView2DownloadStartingEventArgs e, Downloads list, Action<Action> ui, bool stop)
    {
        e.Handled = true; // not the engine's own list
        if (stop) { e.Cancel = true; return; }
        var op = e.DownloadOperation;
        var it = list.Begin(op.Uri);
        var path = list.DestinationFor(it, Path.GetFileName(e.ResultFilePath));
        Directory.CreateDirectory(list.Dir);
        e.ResultFilePath = path;
        if (op.TotalBytesToReceive is { } size and > 0) list.SetTotal(it, (long)size);
        it.Stop = () => ui(() => { try { op.Cancel(); } catch { /* it has just ended */ } });
        _live.Add(op);
        op.BytesReceivedChanged += (_, _) => list.Progress(it, op.BytesReceived, (long)(op.TotalBytesToReceive ?? 0));
        op.StateChanged += (_, _) =>
        {
            if (op.State == CoreWebView2DownloadState.InProgress) return;
            _live.Remove(op);
            if (op.State == CoreWebView2DownloadState.Completed) list.Finish(it, op.ResultFilePath);
            else if (op.InterruptReason == CoreWebView2DownloadInterruptReason.UserCanceled) list.Cancel(it.Id);
            else list.Fail(it, Why(op.InterruptReason));
        };
    }

    private static string Why(CoreWebView2DownloadInterruptReason r) => r.ToString() switch
    {
        var s when s.StartsWith("Network", StringComparison.Ordinal) => "the connection was lost",
        var s when s.StartsWith("Server", StringComparison.Ordinal) => "the website didn't send the file",
        "FileNoSpace" => "there is no space left on the disk",
        "FileAccessDenied" => "Windows didn't allow the file to be saved",
        "FileMalicious" or "FileBlockedByPolicy" or "FileSecurityCheckFailed" => "Windows blocked the file as unsafe",
        _ => "download failed",
    };
}
