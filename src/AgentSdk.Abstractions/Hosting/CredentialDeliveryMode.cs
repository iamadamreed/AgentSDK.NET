namespace AgentSdk.Abstractions.Hosting;

/// <summary>
/// Defines how secret material is delivered to a child process without exposing it in command-line arguments.
/// </summary>
public enum CredentialDeliveryMode
{
    /// <summary>Preferred Unix delivery via inherited read-only file descriptor.</summary>
    FileDescriptor = 1,
    /// <summary>Fallback delivery via a restricted <c>0600</c> file inside the isolated session directory.</summary>
    RestrictedFile = 2,
    /// <summary>Fallback delivery directly through a child-process environment variable value.</summary>
    EnvironmentValue = 3,
}
