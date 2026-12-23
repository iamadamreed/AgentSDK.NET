using System.Globalization;

namespace AgentSdk.Abstractions.Errors;

/// <summary>
/// Raised when a run or session reaches its configured spending cap.
/// </summary>
/// <param name="spentUsd">Total spent amount in USD.</param>
/// <param name="limitUsd">Configured budget limit in USD.</param>
public sealed class BudgetExceededException(decimal spentUsd, decimal limitUsd)
    : AgentSdkException(
        AgentErrorCode.BudgetExceeded,
        isTransient: false,
        string.Format(
            CultureInfo.InvariantCulture,
            "Budget exceeded: spent ${0:F4} of ${1:F4} limit.",
            spentUsd,
            limitUsd))
{
    /// <summary>Gets the total amount spent in USD.</summary>
    public decimal SpentUsd { get; } = spentUsd;

    /// <summary>Gets the configured USD budget limit.</summary>
    public decimal LimitUsd { get; } = limitUsd;
}
