using System.Globalization;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Mcp;

namespace AgentSdk.AotSmoke;

[GeneratedMcpToolPack]
internal sealed partial class AotSmokeMcpToolPack
{
    [McpTool("echo_count", "Echoes text a bounded number of times.")]
    public static Task<McpToolCallResult> EchoCountAsync(
        SessionId sessionId,
        string text,
        [McpToolParam(Description = "Number of times to repeat text.", Minimum = 1, Maximum = 5)] int count,
        CancellationToken ct)
    {
        _ = sessionId;
        _ = ct;
        string repeated = string.Join(' ', Enumerable.Repeat(text, count));
        return Task.FromResult(McpToolCallResult.Text($"{count.ToString(CultureInfo.InvariantCulture)}:{repeated}"));
    }
}
