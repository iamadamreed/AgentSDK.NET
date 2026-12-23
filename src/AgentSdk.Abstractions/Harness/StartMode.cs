namespace AgentSdk.Abstractions.Harness;

/// <summary>
/// Specifies how a harness session process should be opened.
/// </summary>
public enum StartMode
{
    /// <summary>Unspecified start mode.</summary>
    Unspecified = 0,
    /// <summary>Create a brand-new vendor session.</summary>
    New = 1,
    /// <summary>Resume an existing vendor session from its persisted checkpoint.</summary>
    Resume = 2,
    /// <summary>Fork a new vendor session from an existing parent vendor session.</summary>
    Fork = 3,
}
