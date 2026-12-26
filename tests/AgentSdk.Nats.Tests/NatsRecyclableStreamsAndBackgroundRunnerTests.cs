using System.Security.Cryptography;
using System.Text;
using AgentSdk.Abstractions.Artifacts;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Serialization;
using AgentSdk.Nats.Storage;
using AgentSdk.Nats.Telemetry;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IO;
using NATS.Client.Core;
using NATS.Client.ObjectStore;
using NATS.Client.ObjectStore.Models;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Nats.Tests;

public sealed class NatsRecyclableStreamsAndBackgroundRunnerTests
{
    private static readonly AsyncLocal<string?> FlowProbe = new();

    [Test]
    public async Task NatsRecyclableStreams_Configures_Bounded_Pool_And_Disallows_ToArray()
    {
        RecyclableMemoryStream stream = NatsRecyclableStreams.GetStream("test.disallow.toarray");
        await using (stream.ConfigureAwait(false))
        {
            stream.Write("hello"u8);
            await Assert.That(() => stream.ToArray()).Throws<NotSupportedException>();
        }
    }

    [Test]
    public async Task NatsArtifactStore_MultiBlock_RawRead_And_Archive_RoundTrip()
    {
        const int payloadSize = (300 * 1024) + 137; // > 256 KiB => 10x 32 KiB RMS blocks

        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (_, SubjectRegistry subjects, NatsFabricProvisioner provisioner) = NatsBrokerFixture.CreateIsolatedFabric(conn);
            await provisioner.ProvisionAsync().ConfigureAwait(false);

            IAgentSerializer serializer = NatsSerializerFactory.CreateDefault();
            NatsArtifactStore store = new(conn, provisioner, subjects, serializer);

            string expectedText = BuildRepeatingAsciiPayload(payloadSize);
            byte[] expectedTextBytes = Encoding.UTF8.GetBytes(expectedText);
            string expectedTextSha = Convert.ToHexStringLower(SHA256.HashData(expectedTextBytes));

            INatsObjStore objStore = await provisioner.GetObjectStoreAsync(subjects.ArtifactsBucket).ConfigureAwait(false);
            await VerifyRawReadWithAndWithoutMetadataAsync(store, objStore, expectedText, expectedTextBytes, expectedTextSha)
                .ConfigureAwait(false);

            byte[] archiveBytes = BuildBinaryPayload(payloadSize);
            string expectedArchiveSha = Convert.ToHexStringLower(SHA256.HashData(archiveBytes));

            string storedSha = await store.PutArchiveAsync(archiveBytes, description: "multi-block").ConfigureAwait(false);
            await Assert.That(storedSha).IsEqualTo(expectedArchiveSha);

            byte[]? fetchedArchive = await store.GetArchiveAsync(storedSha).ConfigureAwait(false);
            await Assert.That(fetchedArchive).IsNotNull();
            await Assert.That(fetchedArchive!.Length).IsEqualTo(archiveBytes.Length);
            await Assert.That(Convert.ToHexStringLower(SHA256.HashData(fetchedArchive))).IsEqualTo(expectedArchiveSha);
            await Assert.That(fetchedArchive.AsSpan().SequenceEqual(archiveBytes)).IsTrue();
        }
    }

    private static async Task VerifyRawReadWithAndWithoutMetadataAsync(
        NatsArtifactStore store,
        INatsObjStore objStore,
        string expectedText,
        byte[] expectedTextBytes,
        string expectedTextSha)
    {
        using (MemoryStream input = new(expectedTextBytes, writable: false))
        {
            ArtifactMetadata putMeta = await store
                .PutStreamAsync("run-rms", "large.txt", "text/plain", input, createdBy: "test")
                .ConfigureAwait(false);
            await Assert.That(putMeta.Sha256).IsEqualTo(expectedTextSha);
            await Assert.That(putMeta.Bytes).IsEqualTo(expectedTextBytes.LongLength);
        }

        ArtifactEntry? readWithMeta = await store.ReadAsync("run-rms", "large.txt").ConfigureAwait(false);
        await Assert.That(readWithMeta).IsNotNull();
        await Assert.That(readWithMeta!.Metadata.Sha256).IsEqualTo(expectedTextSha);
        await Assert.That(readWithMeta.Metadata.Bytes).IsEqualTo(expectedTextBytes.LongLength);
        await Assert.That(readWithMeta.Content).IsEqualTo(expectedText);

        // Direct raw object without KV metadata exercises IncrementalHash over multi-segment ReadOnlySequence.
        ObjectMetadata rawMeta = new()
        {
            Name = "art.run-rms.large_nometa_txt",
            Description = "text/plain",
            Metadata = new Dictionary<string, string>(StringComparer.Ordinal) { ["format"] = "raw" },
            Options = new MetaDataOptions { MaxChunkSize = NatsArtifactStore.DefaultMaxChunkSizeBytes },
        };
        using (MemoryStream rawInput = new(expectedTextBytes, writable: false))
        {
            await objStore.PutAsync(rawMeta, rawInput, leaveOpen: true).ConfigureAwait(false);
        }

        ArtifactEntry? readNoMeta = await store.ReadAsync("run-rms", "large_nometa.txt").ConfigureAwait(false);
        await Assert.That(readNoMeta).IsNotNull();
        await Assert.That(readNoMeta!.Metadata.Sha256).IsEqualTo(expectedTextSha);
        await Assert.That(readNoMeta.Metadata.Bytes).IsEqualTo(expectedTextBytes.LongLength);
        await Assert.That(readNoMeta.Content).IsEqualTo(expectedText);
    }

    [Test]
    public async Task BackgroundTaskRunner_Suppresses_AsyncLocal_Flow_For_Tasks_And_Timers()
    {
        const string marker = "ambient-caller-value";
        FlowProbe.Value = marker;
        try
        {
            string? observedInTask = "sentinel";
            Task detached = BackgroundTaskRunner.RunDetached(() =>
            {
                observedInTask = FlowProbe.Value;
                return Task.CompletedTask;
            });

            await Assert.That(ExecutionContext.IsFlowSuppressed()).IsFalse();
            await detached.ConfigureAwait(false);
            await Assert.That(observedInTask).IsNull();

            string? observedInTimer = "sentinel";
            TaskCompletionSource timerFired = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // TimeProvider.System schedules on the ThreadPool so ExecutionContext.SuppressFlow() applies.
            // (FakeTimeProvider.Advance invokes callbacks synchronously on the caller's thread.)
            using ITimer timer = BackgroundTaskRunner.CreateDetachedTimer(
                TimeProvider.System,
                static state =>
                {
                    (Action<string?> setObserved, TaskCompletionSource tcs) = ((Action<string?>, TaskCompletionSource))state!;
                    setObserved(FlowProbe.Value);
                    tcs.TrySetResult();
                },
                ((Action<string?>)(v => observedInTimer = v), timerFired),
                TimeSpan.FromMilliseconds(20),
                Timeout.InfiniteTimeSpan);

            await Assert.That(ExecutionContext.IsFlowSuppressed()).IsFalse();
            await timerFired.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            await Assert.That(observedInTimer).IsNull();
        }
        finally
        {
            FlowProbe.Value = null;
        }
    }

    [Test]
    public async Task BackgroundTaskRunner_Handles_Already_Suppressed_ExecutionContext()
    {
        Task? detachedTask = null;
        ITimer? detachedTimer = null;
        FakeTimeProvider timeProvider = new();
        bool timerInvoked = false;

        using (ExecutionContext.SuppressFlow())
        {
            detachedTask = BackgroundTaskRunner.RunDetached(static () => Task.CompletedTask);
            detachedTimer = BackgroundTaskRunner.CreateDetachedTimer(
                timeProvider,
                state => ((Action)state!)(),
                (Action)(() => timerInvoked = true),
                TimeSpan.FromSeconds(1),
                Timeout.InfiniteTimeSpan);
        }

        await detachedTask.ConfigureAwait(false);
        timeProvider.Advance(TimeSpan.FromSeconds(1));
        detachedTimer.Dispose();
        await Assert.That(timerInvoked).IsTrue();
    }

    private static string BuildRepeatingAsciiPayload(int length)
    {
        const string alphabet = "0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ-_";
        return string.Create(length, alphabet, static (span, chars) =>
        {
            for (int i = 0; i < span.Length; i++)
            {
                span[i] = chars[i % chars.Length];
            }
        });
    }

    private static byte[] BuildBinaryPayload(int length)
    {
        byte[] data = new byte[length];
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = (byte)((i * 31 + 17) & 0xFF);
        }

        return data;
    }
}
