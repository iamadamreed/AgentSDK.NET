using System.Collections.Frozen;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using AgentSdk.Abstractions.Diagnostics;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Pricing;
using AgentSdk.Abstractions.Prompts;
using AgentSdk.Abstractions.Sessions;

namespace AgentSdk.Session.Runtime;

/// <summary>
/// Tracks active turn execution state, usage/cost normalization, OpenTelemetry turn/token metrics,
/// bounded idempotent turn result caching, and bounded resolved interaction tracking.
/// </summary>
internal sealed class SessionTurnCoordinator(
    SessionRuntimeOptions options,
    SessionId sessionId,
    AgentProviderId provider,
    TimeProvider timeProvider,
    decimal? initialLastCumulativeProcessCostUsd)
{
    private const int DefaultMaxTurnOutputBytes = 8 * 1024 * 1024;
    private const int MaxRetainedResponseBuilderChars = 32 * 1024; // 64 KB UTF-16
    private const int ResolveKeyStackLimit = 128;

    private readonly Lock _cacheLock = new();
    private readonly Dictionary<string, TurnResult> _cachedTurnResults = new(StringComparer.Ordinal);
    private readonly Queue<string> _cachedTurnOrder = new();
    private readonly HashSet<string> _resolvedInteractionIds = new(StringComparer.Ordinal);
    private readonly Queue<string> _resolvedInteractionOrder = new();
    private StringBuilder? _reusableResponseBuilder;
    private decimal? _lastCumulativeProcessCostUsd = initialLastCumulativeProcessCostUsd;

    public ActiveTurnState? ActiveTurn { get; private set; }

    public ActiveTurnState? ActiveAutonomousTurn { get; private set; }

    public PendingUserSend? PendingSend { get; private set; }

    public bool HasAnyActiveTurn => ActiveTurn is not null || ActiveAutonomousTurn is not null;

    public TurnOutcome? LastTurnOutcome { get; set; }

    public void ResetCumulativeProcessCost()
    {
        _lastCumulativeProcessCostUsd = null;
    }

    public ActiveTurnState StartTurn(
        string turnId,
        string sendKey,
        PromptInput prompt,
        SendOptions? sendOptions,
        TaskCompletionSource<TurnResult>? completion,
        ChannelWriter<AgentEvent>? streamSink,
        bool checkCacheMissOnResume,
        string? agentSlug)
    {
        Activity? activity = StartTurnActivity(agentSlug);
        StringBuilder responseBuilder = Interlocked.Exchange(ref _reusableResponseBuilder, null) ?? new StringBuilder();
        responseBuilder.Clear();
        ActiveTurnState turnState = new(
            turnId,
            sendKey,
            completion,
            streamSink,
            activity,
            checkCacheMissOnResume,
            timeProvider.GetTimestamp(),
            timeProvider.GetUtcNow(),
            responseBuilder)
        {
            LastPrompt = prompt,
            LastSendOptions = sendOptions,
        };
        ActiveTurn = turnState;
        return turnState;
    }

    public ActiveTurnState StartAutonomousTurn(string turnId, string? agentSlug)
    {
        Activity? activity = StartTurnActivity(agentSlug);
        ActiveTurnState turnState = new(
            turnId,
            sendKey: turnId,
            completion: null,
            streamSink: null,
            activity,
            checkCacheMissOnResume: false,
            timeProvider.GetTimestamp(),
            timeProvider.GetUtcNow(),
            new StringBuilder())
        {
            Origin = TurnOrigin.Autonomous,
        };
        ActiveAutonomousTurn = turnState;
        return turnState;
    }

    public void DetachAutonomousTurn(ActiveTurnState turn)
    {
        if (ReferenceEquals(ActiveAutonomousTurn, turn))
        {
            ActiveAutonomousTurn = null;
        }

        turn.Activity?.Dispose();
    }

    public ActiveTurnState? FindActiveTurn(string? turnId)
    {
        if (string.IsNullOrEmpty(turnId))
        {
            return null;
        }

        if (ActiveTurn is { } user && string.Equals(user.TurnId, turnId, StringComparison.Ordinal))
        {
            return user;
        }

        if (ActiveAutonomousTurn is { } auto && string.Equals(auto.TurnId, turnId, StringComparison.Ordinal))
        {
            return auto;
        }

        return null;
    }

    public void ParkUserSend(PendingUserSend send)
    {
        PendingSend = send;
    }

    public bool TryTakePendingUserSend([NotNullWhen(true)] out PendingUserSend? send)
    {
        if (PendingSend is { } pending)
        {
            PendingSend = null;
            send = pending;
            return true;
        }

        send = null;
        return false;
    }

    public bool TryCancelPendingUserSend(TaskCompletionSource<TurnResult> targetCompletion)
    {
        if (PendingSend is not { } pending || !ReferenceEquals(pending.Completion, targetCompletion))
        {
            return false;
        }

        PendingSend = null;
        OperationCanceledException cancelEx = new("Turn cancelled by caller.");
        pending.StreamSink?.TryComplete(cancelEx);
        pending.Completion.TrySetException(cancelEx);
        return true;
    }

    public void FailPendingUserSend(Exception ex)
    {
        if (PendingSend is not { } pending)
        {
            return;
        }

        PendingSend = null;
        pending.StreamSink?.TryComplete(ex);
        pending.Completion.TrySetException(ex);
    }

    public void CompleteActiveTurn(ActiveTurnState turn, TurnResult result, Exception? exception)
    {
        DetachActiveTurnAndCompleteStream(turn, result, exception);
        SignalTurnCompletion(turn, result, exception);
    }

    public void DetachActiveTurnAndCompleteStream(ActiveTurnState turn, TurnResult? result, Exception? exception)
    {
        ActiveTurn = null;
        turn.Activity?.Dispose();

        StringBuilder builder = turn.ResponseText;
        if (builder.Capacity <= MaxRetainedResponseBuilderChars)
        {
            builder.Clear();
            Volatile.Write(ref _reusableResponseBuilder, builder);
        }

        if (exception is null && result is not null)
        {
            CacheTurnResult(turn.SendKey, result);
            turn.StreamSink?.TryComplete();
        }
        else
        {
            turn.StreamSink?.TryComplete(exception);
        }
    }

    public static void SignalTurnCompletion(ActiveTurnState turn, TurnResult? result, Exception? exception)
    {
        if (exception is null && result is not null)
        {
            turn.Completion?.TrySetResult(result);
        }
        else if (exception is not null)
        {
            turn.Completion?.TrySetException(exception);
        }
    }

    public void FailActiveTurn(Exception ex)
    {
        ActiveTurnState? turn = ActiveTurn;
        if (turn is null)
        {
            return;
        }

        CompleteActiveTurn(turn, new TurnResult
        {
            SessionId = sessionId,
            TurnId = turn.TurnId,
            SendKey = turn.SendKey,
            Outcome = TurnOutcome.Interrupted,
            ResponseText = turn.ResponseText.ToString(),
            Usage = new TurnUsage(),
        }, ex);
    }

    public TurnResult BuildTurnResult(
        ActiveTurnState turn,
        TurnOutcome outcome,
        string? structuredOutputJson,
        IReadOnlyDictionary<string, PendingInteraction> pendingInteractions,
        long? durationMsOverride = null,
        TurnEvent? completedEvent = null)
    {
        long durationMs = durationMsOverride is > 0
            ? durationMsOverride.Value
            : (long)timeProvider.GetElapsedTime(turn.StartedTimestamp).TotalMilliseconds;

        return new TurnResult
        {
            SessionId = sessionId,
            TurnId = turn.TurnId,
            SendKey = turn.SendKey,
            Outcome = outcome,
            ResponseText = turn.ResponseText.ToString(),
            StructuredOutputJson = structuredOutputJson,
            Usage = new TurnUsage
            {
                InputTokens = turn.InputTokens,
                OutputTokens = turn.OutputTokens,
                CacheReadTokens = turn.CacheReadTokens,
                CacheWriteTokens = turn.CacheWriteTokens,
                EstimatedCostUsd = turn.EstimatedCostUsd,
            },
            DurationMs = durationMs,
            PendingInteractions = pendingInteractions.Count == 0 ? [] : [.. pendingInteractions.Values],
            StopReason = completedEvent?.StopReason,
            Errors = completedEvent?.Errors ?? [],
            NumTurns = completedEvent?.NumTurns,
            DurationApiMs = completedEvent?.DurationApiMs,
            Model = completedEvent?.Model ?? turn.LastModel,
            Diagnostics = completedEvent?.Diagnostics,
            Origin = turn.Origin,
        };
    }

    public bool TryGetCachedTurnResult(string sendKey, out TurnResult? result)
    {
        lock (_cacheLock)
        {
            return _cachedTurnResults.TryGetValue(sendKey, out result);
        }
    }

    public bool IsInteractionAlreadyResolved(string interactionId, IReadOnlySet<string> admittedSendKeys)
    {
        if (_resolvedInteractionIds.Contains(interactionId))
        {
            return true;
        }

        if (admittedSendKeys.Count == 0)
        {
            return false;
        }

        const string prefix = "resolve:";
        int totalLen = prefix.Length + interactionId.Length;
        if (totalLen <= ResolveKeyStackLimit)
        {
            if (admittedSendKeys is HashSet<string> hashSet
                && hashSet.TryGetAlternateLookup(out HashSet<string>.AlternateLookup<ReadOnlySpan<char>> hsLookup))
            {
                Span<char> keyBuf = stackalloc char[ResolveKeyStackLimit];
                prefix.AsSpan().CopyTo(keyBuf);
                interactionId.AsSpan().CopyTo(keyBuf[prefix.Length..]);
                return hsLookup.Contains(keyBuf[..totalLen]);
            }

            if (admittedSendKeys is FrozenSet<string> frozenSet
                && frozenSet.TryGetAlternateLookup(out FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> fsLookup))
            {
                Span<char> keyBuf = stackalloc char[ResolveKeyStackLimit];
                prefix.AsSpan().CopyTo(keyBuf);
                interactionId.AsSpan().CopyTo(keyBuf[prefix.Length..]);
                return fsLookup.Contains(keyBuf[..totalLen]);
            }
        }

        return admittedSendKeys.Contains(string.Concat(prefix, interactionId));
    }

    public void TrackResolvedInteraction(string interactionId)
    {
        if (!_resolvedInteractionIds.Add(interactionId))
        {
            return;
        }

        _resolvedInteractionOrder.Enqueue(interactionId);
        int maxTracked = Math.Max(options.MaxCachedTurnResults, SessionFold.DefaultMaxAdmittedSendKeys);
        while (_resolvedInteractionOrder.Count > maxTracked)
        {
            string oldest = _resolvedInteractionOrder.Dequeue();
            _resolvedInteractionIds.Remove(oldest);
        }
    }

    public UsageObservedEvent NormalizeUsageEvent(UsageObservedEvent usage)
    {
        decimal? processDelta = ComputeProcessCostDelta(usage);
        ulong totalTokens = usage.InputTokens + usage.OutputTokens + usage.CacheReadTokens
            + usage.CacheWrite5mTokens + usage.CacheWrite1hTokens;

        decimal? normalizedCost;
        if (options.PricingCatalog is not null)
        {
            decimal? catalogCost = options.PricingCatalog.EstimateCostUsd(usage);
            normalizedCost = catalogCost.HasValue && (catalogCost.Value > 0m || totalTokens > 0)
                ? catalogCost.Value
                : processDelta;
        }
        else if (processDelta.HasValue)
        {
            normalizedCost = processDelta.Value;
        }
        else
        {
            decimal? fallbackCost = DefaultModelPricingCatalog.Instance.EstimateCostUsd(usage);
            normalizedCost = fallbackCost.HasValue && (fallbackCost.Value > 0m || totalTokens > 0)
                ? fallbackCost.Value
                : null;
        }

        return normalizedCost == usage.EstimatedCostUsd
            ? usage
            : usage with { EstimatedCostUsd = normalizedCost };
    }

    public bool RecordUsageAndShouldWarnCacheMiss(UsageObservedEvent usage)
    {
        RecordTokenMetrics(usage);

        ActiveTurnState? turn = ActiveTurn ?? ActiveAutonomousTurn;
        if (turn is null)
        {
            return false;
        }

        turn.InputTokens += usage.InputTokens;
        turn.OutputTokens += usage.OutputTokens;
        turn.CacheReadTokens += usage.CacheReadTokens;
        turn.CacheWriteTokens += usage.CacheWrite5mTokens + usage.CacheWrite1hTokens;
        turn.LastCacheReadRatio = usage.CacheReadRatio;
        turn.SawUsage = true;
        if (!string.IsNullOrWhiteSpace(usage.Model) && !string.Equals(usage.Model, "unknown", StringComparison.Ordinal))
        {
            turn.LastModel = usage.Model;
        }
        if (usage.EstimatedCostUsd.HasValue)
        {
            turn.EstimatedCostUsd = (turn.EstimatedCostUsd ?? 0m) + usage.EstimatedCostUsd.Value;
        }

        if (turn.Activity is not null)
        {
            turn.Activity.SetTag(AgentSdkDiagnostics.InputTokensTag, usage.InputTokens);
            turn.Activity.SetTag(AgentSdkDiagnostics.OutputTokensTag, usage.OutputTokens);
            turn.Activity.SetTag(AgentSdkDiagnostics.CacheReadTokensTag, usage.CacheReadTokens);
            turn.Activity.SetTag(AgentSdkDiagnostics.CacheWriteTokensTag, usage.CacheWrite5mTokens + usage.CacheWrite1hTokens);
        }

        if (turn.Origin == TurnOrigin.User
            && turn.CheckCacheMissOnResume
            && !turn.CacheMissWarningEmitted
            && usage.IsTurnTotal
            && usage.CacheReadRatio == 0.0)
        {
            turn.CacheMissWarningEmitted = true;
            return true;
        }

        return false;
    }

    public void RecordTurnOperationDuration(ActiveTurnState turn, TurnOutcome outcome)
    {
        double elapsedSeconds = timeProvider.GetElapsedTime(turn.StartedTimestamp).TotalSeconds;
        bool isErrorOutcome = outcome is TurnOutcome.Error or TurnOutcome.ProcessExit or TurnOutcome.BudgetExceeded or TurnOutcome.QuotaLimit;
        if (isErrorOutcome)
        {
            AgentSdkDiagnostics.OperationDuration.Record(
                elapsedSeconds,
                new KeyValuePair<string, object?>(AgentSdkDiagnostics.ProviderNameTag, provider.Value),
                new KeyValuePair<string, object?>(AgentSdkDiagnostics.OperationNameTag, "invoke_agent"),
                new KeyValuePair<string, object?>(AgentSdkDiagnostics.ErrorTypeTag, outcome.ToString()));
        }
        else
        {
            AgentSdkDiagnostics.OperationDuration.Record(
                elapsedSeconds,
                new KeyValuePair<string, object?>(AgentSdkDiagnostics.ProviderNameTag, provider.Value),
                new KeyValuePair<string, object?>(AgentSdkDiagnostics.OperationNameTag, "invoke_agent"));
        }
    }

    public bool TryAppendResponseText(ActiveTurnState turn, string text, out int exceededLimit)
    {
        exceededLimit = 0;
        if (turn.OutputLimitExceeded || string.IsNullOrEmpty(text))
        {
            return false;
        }

        int limit = options.MaxTurnOutputBytes > 0 ? options.MaxTurnOutputBytes : DefaultMaxTurnOutputBytes;
        int remaining = limit - turn.ResponseText.Length;
        if (remaining <= 0)
        {
            turn.OutputLimitExceeded = true;
            exceededLimit = limit;
            return true;
        }

        if (text.Length <= remaining)
        {
            turn.ResponseText.Append(text);
            return false;
        }

        int safeLength = remaining < text.Length && char.IsHighSurrogate(text[remaining - 1])
            ? remaining - 1
            : remaining;
        if (safeLength > 0)
        {
            turn.ResponseText.Append(text.AsSpan(0, safeLength));
        }

        turn.OutputLimitExceeded = true;
        exceededLimit = limit;
        return true;
    }

    private void CacheTurnResult(string sendKey, TurnResult result)
    {
        int max = options.MaxCachedTurnResults;
        if (max <= 0)
        {
            return;
        }

        lock (_cacheLock)
        {
            ref TurnResult? slot = ref CollectionsMarshal.GetValueRefOrAddDefault(_cachedTurnResults, sendKey, out bool exists);
            if (!exists)
            {
                _cachedTurnOrder.Enqueue(sendKey);
            }

            slot = result;
            while (_cachedTurnOrder.Count > max)
            {
                string oldest = _cachedTurnOrder.Dequeue();
                _cachedTurnResults.Remove(oldest);
            }
        }
    }

    private decimal? ComputeProcessCostDelta(UsageObservedEvent usage)
    {
        if (usage.EstimatedCostUsd is not { } reportedCost)
        {
            return null;
        }

        if (!options.TreatProcessCostAsCumulative || !usage.IsTurnTotal)
        {
            return reportedCost;
        }

        decimal delta = _lastCumulativeProcessCostUsd is { } prev && reportedCost >= prev
            ? reportedCost - prev
            : reportedCost;
        _lastCumulativeProcessCostUsd = reportedCost;
        return delta;
    }

    private void RecordTokenMetrics(UsageObservedEvent usage)
    {
        KeyValuePair<string, object?> providerTag = new(AgentSdkDiagnostics.ProviderNameTag, provider.Value);
        if (usage.InputTokens > 0)
        {
            AgentSdkDiagnostics.TokenUsage.Record(
                (long)usage.InputTokens,
                providerTag,
                new KeyValuePair<string, object?>("gen_ai.token.type", "input"));
        }

        if (usage.OutputTokens > 0)
        {
            AgentSdkDiagnostics.TokenUsage.Record(
                (long)usage.OutputTokens,
                providerTag,
                new KeyValuePair<string, object?>("gen_ai.token.type", "output"));
        }

        if (usage.CacheReadTokens > 0)
        {
            AgentSdkDiagnostics.TokenUsage.Record(
                (long)usage.CacheReadTokens,
                providerTag,
                new KeyValuePair<string, object?>("gen_ai.token.type", "cache_read"));
        }

        ulong cacheWrite = usage.CacheWrite5mTokens + usage.CacheWrite1hTokens;
        if (cacheWrite > 0)
        {
            AgentSdkDiagnostics.TokenUsage.Record(
                (long)cacheWrite,
                providerTag,
                new KeyValuePair<string, object?>("gen_ai.token.type", "cache_write"));
        }
    }

    private Activity? StartTurnActivity(string? agentSlug)
    {
        Activity? activity = AgentSdkDiagnostics.ActivitySource.StartActivity("gen_ai.turn", ActivityKind.Client);
        if (activity is null)
        {
            return null;
        }

        activity.SetTag(AgentSdkDiagnostics.OperationNameTag, "invoke_agent");
        activity.SetTag(AgentSdkDiagnostics.ProviderNameTag, provider.Value);
        activity.SetTag(AgentSdkDiagnostics.ConversationIdTag, sessionId.Value);
        if (!string.IsNullOrEmpty(agentSlug))
        {
            activity.SetTag(AgentSdkDiagnostics.AgentNameTag, agentSlug);
        }

        return activity;
    }

    internal static string NewPrefixedId(string prefix) =>
        string.Create(prefix.Length + 32, prefix, static (span, p) =>
        {
            p.AsSpan().CopyTo(span);
            Guid.NewGuid().TryFormat(span[p.Length..], out _, "N");
        });

    internal sealed class ActiveTurnState(
        string turnId,
        string sendKey,
        TaskCompletionSource<TurnResult>? completion,
        ChannelWriter<AgentEvent>? streamSink,
        Activity? activity,
        bool checkCacheMissOnResume,
        long startedTimestamp,
        DateTimeOffset startedAtUtc,
        StringBuilder responseText)
    {
        private HashSet<AccountId>? _excludedAccounts;

        public string TurnId { get; } = turnId;
        public string SendKey { get; } = sendKey;
        public TaskCompletionSource<TurnResult>? Completion { get; } = completion;
        public ChannelWriter<AgentEvent>? StreamSink { get; } = streamSink;
        public Activity? Activity { get; } = activity;
        public bool CheckCacheMissOnResume { get; } = checkCacheMissOnResume;
        public long StartedTimestamp { get; } = startedTimestamp;
        public DateTimeOffset StartedAtUtc { get; } = startedAtUtc;
        public StringBuilder ResponseText { get; } = responseText;
        public ulong InputTokens { get; set; }
        public ulong OutputTokens { get; set; }
        public ulong CacheReadTokens { get; set; }
        public ulong CacheWriteTokens { get; set; }
        public decimal? EstimatedCostUsd { get; set; }
        public string? LastModel { get; set; }
        public double LastCacheReadRatio { get; set; }
        public bool SawUsage { get; set; }
        public bool CacheMissWarningEmitted { get; set; }
        public bool YieldRequested { get; set; }
        public bool OutputLimitExceeded { get; set; }
        public bool EmittedOutput { get; set; }
        public bool HasAttemptedAccountFailover { get; set; }
        public bool BackgroundTaskCompletedDuringTurn { get; set; }
        public TurnOrigin Origin { get; init; } = TurnOrigin.User;
        public IReadOnlySet<AccountId>? ExcludedAccounts => _excludedAccounts;
        public PromptInput? LastPrompt { get; init; }
        public SendOptions? LastSendOptions { get; init; }

        public void AddExcludedAccount(AccountId accountId)
        {
            _excludedAccounts ??= [];
            _excludedAccounts.Add(accountId);
        }
    }

    internal sealed record PendingUserSend(
        PromptInput Prompt,
        SendOptions Options,
        string SendKey,
        TaskCompletionSource<TurnResult> Completion,
        ChannelWriter<AgentEvent>? StreamSink,
        CancellationToken CancellationToken);
}
