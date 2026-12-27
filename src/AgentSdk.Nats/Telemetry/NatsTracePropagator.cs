using System.Collections.Frozen;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using AgentSdk.Abstractions.Diagnostics;
using NATS.Client.Core;

namespace AgentSdk.Nats.Telemetry;

/// <summary>
/// Propagates W3C <c>traceparent</c>, <c>tracestate</c>, and <c>baggage</c> headers across NATS Core and JetStream messages.
/// </summary>
/// <remarks>
/// <c>NATS.Net 3.4.1</c> includes opt-in <see cref="NatsInstrumentationOptions.PropagateBaggage"/> and
/// <see cref="NatsMsgTelemetryExtensions"/> helpers, but this propagator explicitly writes and restores W3C headers on
/// <see cref="AgentSdkDiagnostics.ActivitySource"/> so tracing and baggage work consistently regardless of client instrumentation settings.
/// </remarks>
public static class NatsTracePropagator
{
    /// <summary>W3C trace context parent header name.</summary>
    public const string TraceParentHeader = "traceparent";

    /// <summary>W3C trace state header name.</summary>
    public const string TraceStateHeader = "tracestate";

    /// <summary>W3C baggage header name.</summary>
    public const string BaggageHeader = "baggage";

    /// <summary>
    /// Injects W3C trace context and baggage from <paramref name="activity"/> into <paramref name="headers"/>.
    /// </summary>
    /// <param name="activity">The activity whose trace context and baggage should be injected, or <see langword="null"/> to no-op.</param>
    /// <param name="headers">Target NATS message headers.</param>
    public static void Inject(Activity? activity, NatsHeaders headers)
    {
        ArgumentNullException.ThrowIfNull(headers);

        if (activity is not null)
        {
            string? traceParent = FormatTraceParent(activity);
            if (!string.IsNullOrEmpty(traceParent))
            {
                headers[TraceParentHeader] = traceParent;
            }

            if (!string.IsNullOrWhiteSpace(activity.TraceStateString))
            {
                headers[TraceStateHeader] = activity.TraceStateString;
            }
        }

        string? baggageValue = FormatBaggage(activity);
        if (!string.IsNullOrEmpty(baggageValue))
        {
            headers[BaggageHeader] = baggageValue;
        }
    }

    /// <summary>
    /// Injects <see cref="Activity.Current"/> trace context and baggage into <paramref name="headers"/>.
    /// </summary>
    /// <param name="headers">Target NATS message headers.</param>
    public static void InjectCurrent(NatsHeaders headers) => Inject(Activity.Current, headers);

    /// <summary>
    /// Extracts W3C trace context and baggage from <paramref name="headers"/> and starts a child <see cref="Activity"/> on <see cref="AgentSdkDiagnostics.ActivitySource"/>.
    /// </summary>
    /// <param name="operationName">Name of the span to start.</param>
    /// <param name="headers">Incoming NATS message headers, if any.</param>
    /// <param name="kind">Activity kind; defaults to <see cref="ActivityKind.Consumer"/>.</param>
    /// <returns>The started activity, or <see langword="null"/> if no listener is sampling it.</returns>
    public static Activity? StartConsumerActivity(
        string operationName,
        NatsHeaders? headers,
        ActivityKind kind = ActivityKind.Consumer)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationName);

        Activity? activity = TryExtractContext(headers, out ActivityContext parentContext)
            ? AgentSdkDiagnostics.ActivitySource.StartActivity(operationName, kind, parentContext)
            : AgentSdkDiagnostics.ActivitySource.StartActivity(operationName, kind);

        if (activity is null)
        {
            return null;
        }

        IReadOnlyDictionary<string, string> baggage = ExtractBaggage(headers);
        foreach (KeyValuePair<string, string> entry in baggage)
        {
            activity.AddBaggage(entry.Key, entry.Value);
        }

        return activity;
    }

    /// <summary>
    /// Extracts W3C <c>traceparent</c> and <c>tracestate</c> from <paramref name="headers"/> into an <see cref="ActivityContext"/>.
    /// </summary>
    /// <param name="headers">Incoming NATS message headers, if any.</param>
    /// <param name="parentContext">The parsed W3C activity context when extraction succeeds.</param>
    /// <returns><see langword="true"/> if a valid <c>traceparent</c> header was parsed; otherwise <see langword="false"/>.</returns>
    public static bool TryExtractContext(NatsHeaders? headers, out ActivityContext parentContext)
    {
        parentContext = default;
        if (headers is null || !headers.TryGetLastValue(TraceParentHeader, out string? traceParent) || string.IsNullOrWhiteSpace(traceParent))
        {
            return false;
        }

        headers.TryGetLastValue(TraceStateHeader, out string? traceState);
        return ActivityContext.TryParse(traceParent, traceState, out parentContext);
    }

    /// <summary>
    /// Extracts W3C <c>baggage</c> key/value pairs from <paramref name="headers"/>.
    /// </summary>
    /// <param name="headers">Incoming NATS message headers, if any.</param>
    /// <returns>A dictionary of decoded baggage key/value pairs.</returns>
    public static IReadOnlyDictionary<string, string> ExtractBaggage(NatsHeaders? headers)
    {
        if (headers is null
            || !headers.TryGetLastValue(BaggageHeader, out string? rawHeader)
            || string.IsNullOrWhiteSpace(rawHeader))
        {
            return FrozenDictionary<string, string>.Empty;
        }

        Dictionary<string, string>? result = null;
        ReadOnlySpan<char> headerSpan = rawHeader.AsSpan();
        foreach (Range range in headerSpan.Split(','))
        {
            ReadOnlySpan<char> member = headerSpan[range].Trim();
            if (member.IsEmpty)
            {
                continue;
            }

            int semiIndex = member.IndexOf(';');
            ReadOnlySpan<char> pair = semiIndex >= 0 ? member[..semiIndex].Trim() : member;
            int eqIndex = pair.IndexOf('=');
            if (eqIndex <= 0)
            {
                continue;
            }

            ReadOnlySpan<char> rawKey = pair[..eqIndex].Trim();
            if (rawKey.IsEmpty)
            {
                continue;
            }

            ReadOnlySpan<char> rawValue = pair[(eqIndex + 1)..].Trim();
            string key = UnescapeIfNeeded(rawKey);
            string value = UnescapeIfNeeded(rawValue);
            result ??= new Dictionary<string, string>(StringComparer.Ordinal);
            result[key] = value;
        }

        return result ?? (IReadOnlyDictionary<string, string>)FrozenDictionary<string, string>.Empty;
    }

    private static string UnescapeIfNeeded(ReadOnlySpan<char> span)
    {
        if (span.IsEmpty)
        {
            return string.Empty;
        }

        string text = span.ToString();
        return text.Contains('%', StringComparison.Ordinal) ? Uri.UnescapeDataString(text) : text;
    }

    private static string? FormatTraceParent(Activity activity)
    {
        if (activity.IdFormat == ActivityIdFormat.W3C && !string.IsNullOrEmpty(activity.Id))
        {
            return activity.Id;
        }

        if (activity.TraceId == default || activity.SpanId == default)
        {
            return null;
        }

        return string.Create(
            55,
            (activity.TraceId, activity.SpanId, (byte)activity.ActivityTraceFlags),
            static (span, state) =>
            {
                span[0] = '0';
                span[1] = '0';
                span[2] = '-';
                Span<byte> traceBytes = stackalloc byte[16];
                state.TraceId.CopyTo(traceBytes);
                _ = Convert.TryToHexStringLower(traceBytes, span[3..35], out _);
                span[35] = '-';
                Span<byte> spanBytes = stackalloc byte[8];
                state.SpanId.CopyTo(spanBytes);
                _ = Convert.TryToHexStringLower(spanBytes, span[36..52], out _);
                span[52] = '-';
                state.Item3.TryFormat(span[53..55], out _, "x2", CultureInfo.InvariantCulture);
            });
    }

    private static string? FormatBaggage(Activity? activity)
    {
        if (activity is null)
        {
            return null;
        }

        string? firstKey = null;
        string? firstValue = null;
        Dictionary<string, string?>? merged = null;

        foreach (KeyValuePair<string, string?> entry in activity.Baggage)
        {
            if (string.IsNullOrWhiteSpace(entry.Key))
            {
                continue;
            }

            if (merged is not null)
            {
                merged.TryAdd(entry.Key, entry.Value);
            }
            else if (firstKey is null)
            {
                firstKey = entry.Key;
                firstValue = entry.Value;
            }
            else if (!string.Equals(firstKey, entry.Key, StringComparison.Ordinal))
            {
                merged = new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [firstKey] = firstValue,
                };
                merged.TryAdd(entry.Key, entry.Value);
            }
        }

        if (firstKey is null)
        {
            return null;
        }

        return merged is null
            ? string.Concat(Uri.EscapeDataString(firstKey), "=", Uri.EscapeDataString(firstValue ?? string.Empty))
            : FormatBaggageDictionary(merged);
    }

    private static string FormatBaggageDictionary(Dictionary<string, string?> merged)
    {
        StringBuilder builder = new();
        foreach (KeyValuePair<string, string?> entry in merged)
        {
            if (builder.Length > 0)
            {
                builder.Append(',');
            }

            builder.Append(Uri.EscapeDataString(entry.Key));
            builder.Append('=');
            builder.Append(Uri.EscapeDataString(entry.Value ?? string.Empty));
        }

        return builder.ToString();
    }
}
