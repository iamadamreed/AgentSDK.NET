using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Prompts;

namespace AgentSdk.Testing;

/// <summary>
/// Reusable in-memory <see cref="IHarnessConnection"/> for testing session runtime logic without raw wire JSON-RPC plumbing.
/// </summary>
/// <remarks>
/// <para>
/// Attach delegates to <see cref="LineHandler"/>, <see cref="SendPromptHandler"/>,
/// <see cref="ProcessExitHandler"/>, <see cref="CancelHandler"/>, and <see cref="CloseHandler"/>
/// to script provider behavior for a session. Unset <see cref="LineHandler"/> and
/// <see cref="ProcessExitHandler"/> return empty event arrays; unset async handlers complete
/// immediately.
/// </para>
/// <para>
/// Quiet-state tracking mirrors typical multi-turn harnesses: a new connection starts with
/// <see cref="IsQuiet"/> set to <see langword="true"/>; <see cref="SendPromptAsync"/> records the
/// prompt in <see cref="SentPrompts"/> and sets <see cref="IsQuiet"/> to <see langword="false"/>;
/// <see cref="OnProcessExit"/>, <see cref="CancelTurnAsync"/>, and <see cref="CloseAsync"/> reset
/// <see cref="IsQuiet"/> to <see langword="true"/>. Use <see cref="SetQuiet"/> to override this state
/// directly in multi-step scripts. <see cref="VendorSessionId"/> defaults to
/// <c>inmem-{spec.SessionId.Value}</c> and is mutable for resume/fork tests.
/// </para>
/// </remarks>
public sealed class InMemoryHarnessConnection : IHarnessConnection
{
    private readonly List<PromptInput> _sentPrompts = [];
    private readonly Lock _gate = new();
    private int _cancelCount;
    private int _closeCount;
    private bool _isQuiet = true;

    /// <summary>
    /// Initializes a new instance of <see cref="InMemoryHarnessConnection"/>.
    /// </summary>
    /// <param name="spec">The session start specification.</param>
    /// <param name="capabilities">Negotiated capabilities exposed by this connection.</param>
    /// <param name="vendorSessionId">Optional provider-native session identifier.</param>
    public InMemoryHarnessConnection(
        HarnessStartSpec spec,
        AgentCapabilities capabilities,
        string? vendorSessionId = null)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(capabilities);

        Spec = spec;
        NegotiatedCapabilities = capabilities;
        VendorSessionId = vendorSessionId ?? $"inmem-{spec.SessionId.Value}";
    }

    /// <summary>Gets the session start specification used to open this connection.</summary>
    public HarnessStartSpec Spec { get; }

    /// <inheritdoc />
    public AgentCapabilities NegotiatedCapabilities { get; }

    /// <inheritdoc />
    public string VendorSessionId { get; set; }

    /// <inheritdoc />
    public bool IsQuiet => Volatile.Read(ref _isQuiet);

    /// <summary>Gets the number of <see cref="CancelTurnAsync"/> calls received.</summary>
    public int CancelCount => Volatile.Read(ref _cancelCount);

    /// <summary>Gets the number of <see cref="CloseAsync"/> calls received.</summary>
    public int CloseCount => Volatile.Read(ref _closeCount);

    /// <summary>Gets a snapshot of all prompts dispatched through <see cref="SendPromptAsync"/>.</summary>
    public IReadOnlyList<PromptInput> SentPrompts
    {
        get
        {
            lock (_gate)
            {
                return [.. _sentPrompts];
            }
        }
    }

    /// <summary>Gets or sets an optional handler invoked by <see cref="OnLineAsync"/>.</summary>
    public Func<ulong, ReadOnlyMemory<byte>, DateTimeOffset, CancellationToken, ValueTask<IReadOnlyList<AgentEvent>>>? LineHandler { get; set; }

    /// <summary>Gets or sets an optional handler invoked by <see cref="SendPromptAsync"/>.</summary>
    public Func<PromptInput, string, CancellationToken, ValueTask>? SendPromptHandler { get; set; }

    /// <summary>Gets or sets an optional handler invoked by <see cref="OnProcessExit"/>.</summary>
    public Func<ProcessExitInfo, IReadOnlyList<AgentEvent>>? ProcessExitHandler { get; set; }

    /// <summary>Gets or sets an optional handler invoked by <see cref="CancelTurnAsync"/>.</summary>
    public Func<CancellationToken, ValueTask>? CancelHandler { get; set; }

    /// <summary>Gets or sets an optional handler invoked by <see cref="CloseAsync"/>.</summary>
    public Func<CancellationToken, ValueTask>? CloseHandler { get; set; }

    /// <summary>Sets the <see cref="IsQuiet"/> indicator for scripted multi-step tests.</summary>
    /// <param name="isQuiet">The new quiet state.</param>
    public void SetQuiet(bool isQuiet) => Volatile.Write(ref _isQuiet, isQuiet);

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<AgentEvent>> OnLineAsync(
        ulong lineNumber,
        ReadOnlyMemory<byte> line,
        DateTimeOffset readAtUtc,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return LineHandler is not null
            ? LineHandler(lineNumber, line, readAtUtc, ct)
            : ValueTask.FromResult<IReadOnlyList<AgentEvent>>([]);
    }

    /// <inheritdoc />
    public IReadOnlyList<AgentEvent> OnProcessExit(ProcessExitInfo exitInfo)
    {
        Volatile.Write(ref _isQuiet, true);
        if (ProcessExitHandler is not null)
        {
            return ProcessExitHandler(exitInfo);
        }

        return [];
    }

    /// <inheritdoc />
    public ValueTask SendPromptAsync(PromptInput prompt, string sendKey, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            _sentPrompts.Add(prompt);
        }

        Volatile.Write(ref _isQuiet, false);
        return SendPromptHandler is not null
            ? SendPromptHandler(prompt, sendKey, ct)
            : ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask CancelTurnAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _cancelCount);
        Volatile.Write(ref _isQuiet, true);
        return CancelHandler is not null
            ? CancelHandler(ct)
            : ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask CloseAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _closeCount);
        Volatile.Write(ref _isQuiet, true);
        return CloseHandler is not null
            ? CloseHandler(ct)
            : ValueTask.CompletedTask;
    }
}
