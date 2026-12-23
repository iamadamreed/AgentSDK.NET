using AgentSdk.Abstractions.Harness;

namespace AgentSdk.Session.Permissions;

/// <summary>
/// Runtime tool-permission policy evaluated consistently across all harness drivers.
/// </summary>
public interface IPermissionPolicy : IRuntimePermissionCallback
{
}
