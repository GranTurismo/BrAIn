using Microsoft.Extensions.DependencyInjection;

namespace BrAIn.Mcp;

internal static class ToolSet
{
    /// <summary>Every built-in tool: one list for the running browser and for <c>brain mcp</c> while none is open, so the two
    /// can't drift apart.</summary>
    internal static IMcpServerBuilder WithBrainTools(this IMcpServerBuilder mcp) => mcp
        .WithTools<BrowserTools>()
        .WithTools<ProfileTools>()
        .WithTools<FlowTools>()
        .WithTools<UserScriptTools>()
        .WithTools<ApiTools>()
        .WithTools<WatchTools>();

    /// <summary>What an AI app is told when it connects (the MCP handshake's instructions): that this is the person's own browser,
    /// with their tabs and sign-ins, and how to work in it without taking over the tab they are looking at.</summary>
    internal const string Instructions =
        "BrAIn is the user's own browser, shared with you: the tabs they opened and the sites they are signed in to are all here.\n" +
        "- Start with browser_tabs to see what is open. Every tool takes a `tab` id, so you can read or act on any tab, " +
        "including the ones the user opened, without switching to it.\n" +
        "- For work of your own, open a tab with browser_new_tab rather than navigating the tab the user is looking at. " +
        "It is already signed in wherever the user is. Close the tabs you opened when you are done; leave the user's tabs open.\n" +
        "- The usual loop: browser_snapshot (interactive elements get refs like e5), then browser_click / browser_type on a ref, " +
        "then browser_snapshot or browser_state to check. browser_markdown reads a page as text; browser_screenshot shows it.\n" +
        "- When only the user can do a step (a password, a CAPTCHA, a sign-in code), call browser_ask_human and wait for them.";

    /// <summary>For <c>AddMcpServer</c>, in the running browser and in the bridge alike.</summary>
    internal static void Configure(ModelContextProtocol.Server.McpServerOptions o) => o.ServerInstructions = Instructions;
}
