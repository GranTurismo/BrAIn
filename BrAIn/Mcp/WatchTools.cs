using System.ComponentModel;
using System.Text;
using BrAIn.Browser;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace BrAIn.Mcp;

/// <summary>
/// browser_watch: the agent's side of "Watch this" (see <see cref="Watches"/>). The agent adds a watch by page address and CSS
/// selector instead of a right-click; the user sees it in about:watches, marked "added by AI", and gets the same change card.
/// Readings are page text and reach the agent like any page text (the activity log's PageText flag applies to them).
/// </summary>
[McpServerToolType]
public sealed class WatchTools(BrowserController browser)
{
    [McpServerTool(Name = "browser_watch"), Description(
        "Watch part of a web page for changes (a price, a stock label, a score, a status). BrAIn checks it in the background with the " +
        "user's sign-ins (a hidden page: no tab, no history) and shows the user a card when it changes; the user manages everything in " +
        "about:watches. add: 'selector' (CSS) on 'url' (default: the page in the active tab); BrAIn reads it once right away and answers " +
        "with what it found. list: everything watched, with the current and previous value. check: read 'id' now and say whether it " +
        "changed. remove: stop watching 'id'.")]
    public async Task<string> Watch(
        [Description("list | add | check | remove")] string action = "list",
        [Description("add: page address (http/https). Default: the active tab's page")] string? url = null,
        [Description("add: CSS selector of the element whose text to watch, e.g. '#price' or '[data-testid=\"stock\"]'")] string? selector = null,
        [Description("add: how often to check, in minutes: 5, 15, 60, 360 or 1440 (default 60)")] int every_minutes = 60,
        [Description("check / remove: the watch id from list or add")] string? id = null,
        CancellationToken ct = default)
    {
        switch (action.Trim().ToLowerInvariant())
        {
            case "list":
                {
                    var all = Watches.List();
                    if (all.Count == 0) return "Nothing is watched. Add one with action=add, or the user right-clicks a value and picks Watch this for changes.";
                    var sb = new StringBuilder($"{all.Count} watched:\n");
                    foreach (var w in all) sb.Append(Line(w)).Append('\n');
                    return sb.ToString().TrimEnd();
                }
            case "add":
                {
                    if (!WatchView.Supported) throw new McpException("Watching pages isn't available on this system yet (macOS and Linux only).");
                    if (string.IsNullOrWhiteSpace(selector)) throw new McpException("add needs 'selector': the CSS selector of the element to watch.");
                    var tab = browser.Tabs.Active;
                    var page = string.IsNullOrWhiteSpace(url) ? tab?.LastUrl : url.Trim();
                    if (!Watches.IsWebUrl(page)) throw new McpException("add needs an http(s) page: pass 'url', or open the page in the active tab.");
                    var fromTab = tab is not null && tab.LastUrl == page && !tab.IsPrivate;
                    var (w, err, existed) = Watches.Add(page!, selector, null, "", fromTab ? tab!.LastTitle : null, fromTab ? tab!.LastIcon : null, every_minutes, "agent");
                    if (w is null) throw new McpException(err ?? "Could not add the watch.");
                    var (now, _) = await browser.CheckWatchNowAsync(w.Id, quiet: true, ct);
                    now ??= w;
                    if (!existed && now.Err?.StartsWith("The selector isn't valid CSS", StringComparison.Ordinal) == true)
                    {
                        Watches.Remove(now.Id);
                        throw new McpException(now.Err + ". Nothing was added.");
                    }
                    var state = now.Status == "ok" && now.Text.Length > 0
                        ? $"It reads: \"{now.Text}\"."
                        : $"BrAIn could not read it yet ({now.Err ?? "the selector matched nothing with text"}); check the selector, or remove it with id {now.Id}.";
                    return $"{(existed ? "Already watched; updated" : "Watching")} {now.Id} on {page}, every {Every(now.Every)}. {state}";
                }
            case "check":
                {
                    if (string.IsNullOrWhiteSpace(id)) throw new McpException("check needs 'id'.");
                    var (w, change) = await browser.CheckWatchNowAsync(id.Trim(), quiet: false, ct);
                    if (w is null) throw new McpException($"No watch with id '{id}'.");
                    if (change is not null) return $"Changed: \"{change.From}\" → \"{change.To}\". The user was shown it.\n{Line(w)}";
                    return (w.Status == "ok" ? "No change. " : "") + Line(w);
                }
            case "remove":
                {
                    if (string.IsNullOrWhiteSpace(id)) throw new McpException("remove needs 'id'.");
                    return Watches.Remove(id.Trim()) ? $"Stopped watching {id}." : $"No watch with id '{id}'.";
                }
            default:
                throw new McpException("action must be list, add, check or remove.");
        }
    }

    private static string Every(int m) => m switch { 5 => "5 minutes", 15 => "15 minutes", 60 => "hour", 360 => "6 hours", 1440 => "day", _ => m + " minutes" };

    private static string Line(Watches.Watch w)
    {
        var sb = new StringBuilder();
        sb.Append(w.Id).Append("  ").Append(string.IsNullOrEmpty(w.Title) ? "(untitled)" : w.Title).Append("  <").Append(w.Url).Append('>');
        sb.Append("\n    now: ").Append(w.Text.Length > 0 ? "\"" + w.Text + "\"" : "(not read yet)");
        if (w.Prev is not null) sb.Append("  before: \"").Append(w.Prev).Append('"');
        sb.Append("  status: ").Append(w.Status).Append(w.Paused ? " (paused)" : "").Append("  every ").Append(Every(w.Every));
        if (w.Changed > 0) sb.Append("  changed ").Append(DateTimeOffset.FromUnixTimeSeconds(w.Changed).LocalDateTime.ToString("yyyy-MM-dd HH:mm"));
        if (w.Unseen) sb.Append("  (the user hasn't looked yet)");
        if (!string.IsNullOrEmpty(w.Err)) sb.Append("\n    note: ").Append(w.Err);
        sb.Append("\n    selector: ").Append(w.Sel).Append("  added by ").Append(w.By == "agent" ? "an AI agent" : "the user");
        return sb.ToString();
    }
}
