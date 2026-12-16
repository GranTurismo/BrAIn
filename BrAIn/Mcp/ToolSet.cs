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
}
