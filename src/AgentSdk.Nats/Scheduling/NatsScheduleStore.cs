using System.Globalization;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Nats.Fabric;
using AgentSdk.StageGates;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using NATS.Client.KeyValueStore;

namespace AgentSdk.Nats.Scheduling;

/// <summary>
/// Durable JetStream-backed store for delayed undo-window releases using
/// <c>&lt;P&gt;_SCHEDULES</c> (<c>AllowMsgSchedules = true</c>) with raw scheduling headers
/// (<c>Nats-Schedule</c>, <c>Nats-Schedule-Target</c>, <c>Nats-Schedule-TTL</c>) and
/// <see cref="UndoWindowRecord"/> metadata persisted in <c>&lt;P&gt;_META</c>.
/// </summary>
public sealed class NatsScheduleStore
{
    /// <summary>JetStream header specifying the schedule expression (for example <c>@at &lt;rfc3339&gt;</c>).</summary>
    public const string ScheduleHeader = "Nats-Schedule";

    /// <summary>JetStream header specifying the destination subject for a scheduled message.</summary>
    public const string ScheduleTargetHeader = "Nats-Schedule-Target";

    /// <summary>JetStream header specifying the TTL applied to a scheduled message.</summary>
    public const string ScheduleTtlHeader = "Nats-Schedule-TTL";

    /// <summary>Header emitted on verified manual release carrying the verified SHA-256 digest.</summary>
    public const string PayloadSha256Header = "X-AgentSdk-Payload-Sha256";

    private const int StreamNotFoundHttpCode = 404;
    private const int WrongLastSequenceErrCode = 10071;
    private const int MaxCasAttempts = 12;

    private readonly NatsFabricProvisioner _provisioner;
    private readonly SubjectRegistry _subjects;
    private readonly IAgentSerializer _serializer;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance of the <see cref="NatsScheduleStore"/> class.
    /// </summary>
    /// <param name="provisioner">Fabric provisioner supplying JetStream and KV contexts and <see cref="NatsFabricProvisioner.BuildSchedulesStreamSpec"/>.</param>
    /// <param name="subjects">Subject and bucket naming registry.</param>
    /// <param name="serializer">AOT-safe wire serializer for <see cref="UndoWindowRecord"/>.</param>
    /// <param name="timeProvider">Optional clock abstraction; defaults to <see cref="TimeProvider.System"/>.</param>
    public NatsScheduleStore(
        NatsFabricProvisioner provisioner,
        SubjectRegistry subjects,
        IAgentSerializer serializer,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(provisioner);
        ArgumentNullException.ThrowIfNull(subjects);
        ArgumentNullException.ThrowIfNull(serializer);

        _provisioner = provisioner;
        _subjects = subjects;
        _serializer = serializer;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Builds the sanitized schedule stream subject for <paramref name="scheduleId"/>.</summary>
    /// <param name="scheduleId">Unique schedule identifier.</param>
    /// <returns>A subject matched by <c>&lt;P&gt;_SCHEDULES</c>.</returns>
    public string ScheduleSubject(string scheduleId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scheduleId);
        return $"{_subjects.SubjectPrefix}.sched.{SubjectRegistry.SanitizeToken(scheduleId)}";
    }

    /// <summary>
    /// Builds the default ADR-51 delivery target subject inside <c>&lt;P&gt;_SCHEDULES</c> for
    /// <paramref name="scheduleId"/> (distinct from <see cref="ScheduleSubject"/>).
    /// </summary>
    /// <param name="scheduleId">Unique schedule identifier.</param>
    /// <returns>A target subject matched by <c>&lt;P&gt;_SCHEDULES</c>.</returns>
    public string ScheduleTargetSubject(string scheduleId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scheduleId);
        return $"{_subjects.SubjectPrefix}.sched.due.{SubjectRegistry.SanitizeToken(scheduleId)}";
    }

    /// <summary>Builds the sanitized <c>&lt;P&gt;_META</c> KV key for <paramref name="scheduleId"/>.</summary>
    /// <param name="scheduleId">Unique schedule identifier.</param>
    /// <returns>The KV key storing the corresponding <see cref="UndoWindowRecord"/>.</returns>
    public static string UndoWindowMetaKey(string scheduleId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scheduleId);
        return $"undo.{SubjectRegistry.SanitizeToken(scheduleId)}";
    }

    /// <summary>
    /// Formats a UTC release timestamp as a NATS <c>Nats-Schedule: @at &lt;rfc3339&gt;</c> header value.
    /// </summary>
    /// <param name="releaseAtUtc">Release timestamp.</param>
    /// <returns>The formatted <c>@at</c> schedule header value.</returns>
    public static string FormatAtScheduleHeader(DateTimeOffset releaseAtUtc) =>
        string.Concat("@at ", releaseAtUtc.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));

    /// <summary>
    /// Formats a schedule TTL as a whole-second Go duration header clamped to at least <c>"1s"</c>.
    /// </summary>
    /// <param name="ttl">Requested TTL duration.</param>
    /// <returns>The formatted duration header (for example <c>"60s"</c>).</returns>
    public static string FormatScheduleTtlHeader(TimeSpan ttl)
    {
        long seconds = ttl <= TimeSpan.Zero ? 1L : Math.Max(1L, (long)Math.Ceiling(ttl.TotalSeconds));
        return string.Create(CultureInfo.InvariantCulture, $"{seconds}s");
    }

    /// <summary>
    /// Ensures the <c>&lt;P&gt;_SCHEDULES</c> JetStream stream exists using
    /// <see cref="NatsFabricProvisioner.BuildSchedulesStreamSpec"/>.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    public async Task EnsureSchedulesStreamAsync(CancellationToken ct = default)
    {
        StreamSpec spec = _provisioner.BuildSchedulesStreamSpec();
        spec.Validate();
        _ = await _provisioner.JetStream
            .CreateOrUpdateStreamAsync(spec.ToStreamConfig(), ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Persists an <see cref="UndoWindowRecord"/> capturing the exact SHA-256 of
    /// <see cref="ScheduledMessageSpec.Payload"/> in <c>&lt;P&gt;_META</c> and publishes the
    /// scheduled message with raw <c>Nats-Schedule*</c> headers into <c>&lt;P&gt;_SCHEDULES</c>.
    /// </summary>
    /// <param name="spec">Scheduled message specification.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The persisted <see cref="UndoWindowRecord"/>.</returns>
    public async Task<UndoWindowRecord> ScheduleUndoWindowAsync(
        ScheduledMessageSpec spec,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentException.ThrowIfNullOrWhiteSpace(spec.ScheduleId, nameof(spec));
        ArgumentException.ThrowIfNullOrWhiteSpace(spec.TargetSubject, nameof(spec));

        await EnsureSchedulesStreamAsync(ct).ConfigureAwait(false);

        DateTimeOffset releaseAtUtc = spec.ReleaseAtUtc.ToUniversalTime();
        string payloadSha256 = UndoWindowRecord.ComputeSha256Hex(spec.Payload.Span);
        UndoWindowRecord record = new()
        {
            ScheduleId = spec.ScheduleId,
            TargetSubject = spec.TargetSubject,
            PayloadSha256 = payloadSha256,
            ReleaseAtUtc = releaseAtUtc,
            Cancelled = false,
        };

        INatsKVStore meta = await GetMetaStoreAsync(ct).ConfigureAwait(false);
        byte[] metaBytes = _serializer.Serialize(record).ToArray();
        _ = await meta
            .PutAsync(UndoWindowMetaKey(spec.ScheduleId), metaBytes, NatsRawSerializer<byte[]>.Default, ct)
            .ConfigureAwait(false);

        NatsHeaders headers = BuildScheduleHeaders(record, spec.Ttl);
        PubAckResponse ack = await _provisioner.JetStream
            .PublishAsync(
                ScheduleSubject(spec.ScheduleId),
                spec.Payload.ToArray(),
                NatsRawSerializer<byte[]>.Default,
                new NatsJSPubOpts { MsgId = $"sched:{spec.ScheduleId}" },
                headers,
                ct)
            .ConfigureAwait(false);
        ack.EnsureSuccess();

        return record;
    }

    /// <summary>
    /// Reads the persisted <see cref="UndoWindowRecord"/> for <paramref name="scheduleId"/> from <c>&lt;P&gt;_META</c>.
    /// </summary>
    /// <param name="scheduleId">Unique schedule identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The stored record, or <see langword="null"/> if absent.</returns>
    public async Task<UndoWindowRecord?> GetUndoWindowAsync(string scheduleId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scheduleId);

        INatsKVStore meta = await GetMetaStoreAsync(ct).ConfigureAwait(false);
        (UndoWindowRecord? record, _) = await ReadMetaEntryAsync(meta, UndoWindowMetaKey(scheduleId), ct)
            .ConfigureAwait(false);
        return record;
    }

    /// <summary>
    /// Cancels a pending undo window by purging its scheduled message from <c>&lt;P&gt;_SCHEDULES</c>
    /// and marking its <see cref="UndoWindowRecord"/> as <see cref="UndoWindowRecord.Cancelled"/> in <c>&lt;P&gt;_META</c>.
    /// </summary>
    /// <param name="scheduleId">Unique schedule identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><see langword="true"/> if the undo window was cancelled; <see langword="false"/> if absent or already cancelled.</returns>
    public async Task<bool> CancelUndoWindowAsync(string scheduleId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scheduleId);

        INatsKVStore meta = await GetMetaStoreAsync(ct).ConfigureAwait(false);
        string key = UndoWindowMetaKey(scheduleId);

        bool markedCancelled = false;
        for (int attempt = 0; attempt < MaxCasAttempts; attempt++)
        {
            (UndoWindowRecord? existing, ulong revision) = await ReadMetaEntryAsync(meta, key, ct)
                .ConfigureAwait(false);
            if (existing is null || existing.Cancelled)
            {
                return false;
            }

            UndoWindowRecord cancelled = existing with { Cancelled = true };
            byte[] payload = _serializer.Serialize(cancelled).ToArray();
            if (await TryUpdateMetaCasAsync(meta, key, payload, revision, ct).ConfigureAwait(false))
            {
                markedCancelled = true;
                break;
            }
        }

        if (!markedCancelled)
        {
            return false;
        }

        await PurgeScheduleSubjectBestEffortAsync(ScheduleSubject(scheduleId), ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Verifies fail-closed that the undo window exists, is not cancelled, and that
    /// <paramref name="payload"/> matches the approved <see cref="UndoWindowRecord.PayloadSha256"/>
    /// before purging the pending schedule and publishing the verified payload to <see cref="UndoWindowRecord.TargetSubject"/>.
    /// </summary>
    /// <param name="scheduleId">Unique schedule identifier.</param>
    /// <param name="payload">Exact candidate payload bytes to verify and release.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><see langword="true"/> if verified and released; otherwise <see langword="false"/>.</returns>
    public async Task<bool> VerifyAndReleaseAsync(
        string scheduleId,
        ReadOnlyMemory<byte> payload,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scheduleId);

        UndoWindowRecord? record = await GetUndoWindowAsync(scheduleId, ct).ConfigureAwait(false);
        if (record is null || record.Cancelled || !record.VerifyExactBytes(payload.Span))
        {
            return false;
        }

        await PurgeScheduleSubjectBestEffortAsync(ScheduleSubject(scheduleId), ct).ConfigureAwait(false);

        NatsHeaders headers = new()
        {
            [PayloadSha256Header] = record.PayloadSha256,
            ["X-AgentSdk-Schedule-Id"] = record.ScheduleId,
            ["X-AgentSdk-Released-At"] = _timeProvider.GetUtcNow().ToString("O", CultureInfo.InvariantCulture),
        };

        PubAckResponse ack = await _provisioner.JetStream
            .PublishAsync(
                record.TargetSubject,
                payload.ToArray(),
                NatsRawSerializer<byte[]>.Default,
                new NatsJSPubOpts { MsgId = $"sched-release:{record.ScheduleId}" },
                headers,
                ct)
            .ConfigureAwait(false);
        ack.EnsureSuccess();
        return true;
    }

    private static NatsHeaders BuildScheduleHeaders(UndoWindowRecord record, TimeSpan? ttl)
    {
        NatsHeaders headers = new()
        {
            [ScheduleHeader] = FormatAtScheduleHeader(record.ReleaseAtUtc),
            [ScheduleTargetHeader] = record.TargetSubject,
            [PayloadSha256Header] = record.PayloadSha256,
        };

        if (ttl is { } effectiveTtl)
        {
            headers[ScheduleTtlHeader] = FormatScheduleTtlHeader(effectiveTtl);
        }

        return headers;
    }

    private async Task PurgeScheduleSubjectBestEffortAsync(string subject, CancellationToken ct)
    {
        try
        {
            INatsJSStream stream = await _provisioner.JetStream
                .GetStreamAsync(_subjects.SchedulesStream, request: null, ct)
                .ConfigureAwait(false);
            _ = await stream
                .PurgeAsync(new StreamPurgeRequest { Filter = subject }, ct)
                .ConfigureAwait(false);
        }
        catch (NatsJSApiException ex) when (ex.Error.Code == StreamNotFoundHttpCode)
        {
            // Stream not yet created; nothing to purge.
        }
    }

    private async Task<(UndoWindowRecord? Record, ulong Revision)> ReadMetaEntryAsync(
        INatsKVStore meta,
        string key,
        CancellationToken ct)
    {
        NatsResult<NatsKVEntry<byte[]>> entry = await meta
            .TryGetEntryAsync<byte[]>(key, revision: 0, NatsRawSerializer<byte[]>.Default, ct)
            .ConfigureAwait(false);

        if (!entry.Success
            || entry.Value.Operation != NatsKVOperation.Put
            || entry.Value.Value is not { Length: > 0 } bytes)
        {
            return (null, 0);
        }

        UndoWindowRecord record = _serializer.Deserialize<UndoWindowRecord>(bytes);
        return (record, entry.Value.Revision);
    }

    private static async Task<bool> TryUpdateMetaCasAsync(
        INatsKVStore meta,
        string key,
        byte[] payload,
        ulong expectedRevision,
        CancellationToken ct)
    {
        try
        {
            _ = await meta
                .UpdateAsync(key, payload, expectedRevision, NatsRawSerializer<byte[]>.Default, ct)
                .ConfigureAwait(false);
            return true;
        }
        catch (NatsKVWrongLastRevisionException)
        {
            return false;
        }
        catch (NatsJSApiException ex) when (ex.Error.Code == 400 && ex.Error.ErrCode == WrongLastSequenceErrCode)
        {
            return false;
        }
    }

    private async Task<INatsKVStore> GetMetaStoreAsync(CancellationToken ct) =>
        await _provisioner.GetKvStoreAsync(_subjects.MetaBucket, ct).ConfigureAwait(false);
}
