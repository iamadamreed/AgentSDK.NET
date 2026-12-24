using System.IO.Compression;
using System.Text;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Serialization;
using AgentSdk.Nats.Storage;
using AgentSdk.Worker;
using NATS.Client.Core;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Nats.Tests;

public sealed class OnDemandBundleArchiveCacheTests
{
    [Test]
    public async Task EnsureArchiveExtractedAsync_Downloads_Lazily_Reuses_Cache_And_Lists_Hashes()
    {
        string cacheRoot = Path.Combine(Path.GetTempPath(), $"agentsdk-bundle-cache-{Guid.NewGuid():N}");
        try
        {
            NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
            NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
            await using (conn.ConfigureAwait(false))
            {
                (_, SubjectRegistry subjects, NatsFabricProvisioner provisioner) = NatsBrokerFixture.CreateIsolatedFabric(conn);
                await provisioner.ProvisionAsync().ConfigureAwait(false);

                IAgentSerializer serializer = NatsSerializerFactory.CreateDefault();
                NatsArtifactStore artifactStore = new(conn, provisioner, subjects, serializer);

                byte[] zipBytes = CreateZipArchive([
                    ("SKILL.md", "# Test Skill\nHello bundle"),
                    ("scripts/run.sh", "#!/bin/sh\necho ok\n"),
                ]);
                string sha256 = await artifactStore.PutArchiveAsync(zipBytes, description: "valid-bundle").ConfigureAwait(false);

                OnDemandBundleArchiveCache cache = new(artifactStore, cacheRoot);
                await Assert.That(cache.IsCached(sha256)).IsFalse();
                await Assert.That((await cache.GetCachedHashesAsync().ConfigureAwait(false)).Count).IsEqualTo(0);

                string extractedDir = await cache.EnsureArchiveExtractedAsync(sha256).ConfigureAwait(false);
                await Assert.That(Directory.Exists(extractedDir)).IsTrue();
                await Assert.That(await File.ReadAllTextAsync(Path.Combine(extractedDir, "SKILL.md")).ConfigureAwait(false))
                    .IsEqualTo("# Test Skill\nHello bundle");
                await Assert.That(File.Exists(Path.Combine(extractedDir, "scripts", "run.sh"))).IsTrue();
                await Assert.That(cache.IsCached(sha256)).IsTrue();
                await Assert.That(await cache.GetCachedHashesAsync().ConfigureAwait(false)).IsEquivalentTo([sha256]);

                string cachedAgain = await cache.EnsureArchiveExtractedAsync(sha256).ConfigureAwait(false);
                await Assert.That(cachedAgain).IsEqualTo(extractedDir);
            }
        }
        finally
        {
            if (Directory.Exists(cacheRoot))
            {
                Directory.Delete(cacheRoot, recursive: true);
            }
        }
    }

    [Test]
    public async Task EnsureArchiveExtractedAsync_Rejects_ZipSlip_Path_Traversal()
    {
        string cacheRoot = Path.Combine(Path.GetTempPath(), $"agentsdk-zipslip-{Guid.NewGuid():N}");
        try
        {
            NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
            NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
            await using (conn.ConfigureAwait(false))
            {
                (_, SubjectRegistry subjects, NatsFabricProvisioner provisioner) = NatsBrokerFixture.CreateIsolatedFabric(conn);
                await provisioner.ProvisionAsync().ConfigureAwait(false);

                IAgentSerializer serializer = NatsSerializerFactory.CreateDefault();
                NatsArtifactStore artifactStore = new(conn, provisioner, subjects, serializer);

                byte[] maliciousZip = CreateZipArchive([
                    ("../../escape.txt", "pwned"),
                ]);
                string sha256 = await artifactStore.PutArchiveAsync(maliciousZip, description: "zip-slip").ConfigureAwait(false);

                OnDemandBundleArchiveCache cache = new(artifactStore, cacheRoot);

                await Assert.That(async () => await cache.EnsureArchiveExtractedAsync(sha256).ConfigureAwait(false))
                    .Throws<InvalidDataException>();

                await Assert.That(cache.IsCached(sha256)).IsFalse();
                await Assert.That(File.Exists(Path.Combine(cacheRoot, "escape.txt"))).IsFalse();
            }
        }
        finally
        {
            if (Directory.Exists(cacheRoot))
            {
                Directory.Delete(cacheRoot, recursive: true);
            }
        }
    }

    private static byte[] CreateZipArchive(IReadOnlyList<(string EntryName, string Content)> entries)
    {
        using MemoryStream ms = new();
        using (ZipArchive archive = new(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach ((string entryName, string content) in entries)
            {
                ZipArchiveEntry entry = archive.CreateEntry(entryName);
                using Stream entryStream = entry.Open();
                byte[] bytes = Encoding.UTF8.GetBytes(content);
                entryStream.Write(bytes, 0, bytes.Length);
            }
        }

        return ms.ToArray();
    }
}
