using System.Runtime.InteropServices;

namespace AgentSdk.Abstractions.Harness;

/// <summary>
/// Deterministic result of evaluating a runtime tool permission request.
/// </summary>
/// <param name="Allowed">Whether tool execution is permitted.</param>
/// <param name="Reason">Optional explanation when denied.</param>
/// <param name="ModifiedInputJson">Optional rewritten tool input JSON.</param>
[StructLayout(LayoutKind.Auto)]
public readonly record struct ToolPermissionDecision(
    bool Allowed,
    string? Reason = null,
    string? ModifiedInputJson = null);
