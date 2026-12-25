using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using AgentSdk.Nats.Fabric;
using NATS.Client.Core;
using Testcontainers.Nats;

namespace AgentSdk.Nats.Tests;

/// <summary>
/// Manages a shared ephemeral JetStream-enabled NATS broker for integration tests,
/// preferring a local <c>nats-server</c> binary and falling back to <see cref="NatsContainer"/>.
/// </summary>
public sealed class NatsBrokerFixture : IAsyncDisposable
{
    private static readonly SemaphoreSlim SharedGate = new(1, 1);
    private static NatsBrokerFixture? s_shared;

    private Process? _process;
    private NatsContainer? _container;
    private string? _storeDirectory;
    private int _disposed;

    private NatsBrokerFixture(string url, Process? process, NatsContainer? container, string? storeDirectory)
    {
        Url = url;
        _process = process;
        _container = container;
        _storeDirectory = storeDirectory;
    }

    /// <summary>Gets the NATS broker URL (e.g. <c>nats://127.0.0.1:4222</c>).</summary>
    public string Url { get; }

    /// <summary>Gets whether the broker is backed by a local <c>nats-server</c> process.</summary>
    public bool IsLocalProcess => _process is not null;

    /// <summary>
    /// Gets or starts the process-wide shared ephemeral NATS broker.
    /// </summary>
    public static async Task<NatsBrokerFixture> GetSharedAsync(CancellationToken ct = default)
    {
        if (s_shared is not null)
        {
            return s_shared;
        }

        await SharedGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (s_shared is not null)
            {
                return s_shared;
            }

            s_shared = await StartAsync(ct).ConfigureAwait(false);
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                try
                {
                    s_shared?.DisposeSync();
                }
                catch (Exception)
                {
                    // Best-effort process-exit cleanup.
                }
            };
            return s_shared;
        }
        finally
        {
            SharedGate.Release();
        }
    }

    /// <summary>
    /// Starts a fresh isolated JetStream NATS broker instance.
    /// </summary>
    public static async Task<NatsBrokerFixture> StartAsync(CancellationToken ct = default)
    {
        string? localBinary = FindLocalNatsServerBinary();
        if (localBinary is not null)
        {
            return await StartLocalProcessAsync(localBinary, ct).ConfigureAwait(false);
        }

        NatsContainer container = new NatsBuilder("nats:2.15.1-alpine")
            .WithCommand("-js")
            .Build();
        await container.StartAsync(ct).ConfigureAwait(false);
        return new NatsBrokerFixture(container.GetConnectionString(), process: null, container, storeDirectory: null);
    }

    /// <summary>
    /// Checks whether a local <c>nats-server</c> executable is available.
    /// </summary>
    public static string? FindLocalNatsServerBinary()
    {
        string exeName = OperatingSystem.IsWindows() ? "nats-server.exe" : "nats-server";

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (string segment in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string candidate = Path.Combine(segment, exeName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        string[] wellKnown =
        [
            "/opt/homebrew/bin/nats-server",
            "/usr/local/bin/nats-server",
        ];
        foreach (string candidate in wellKnown)
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>
    /// Returns <see langword="true"/> when a Docker daemon responds to <c>docker info</c>.
    /// </summary>
    public static bool IsDockerAvailable()
    {
        try
        {
            ProcessStartInfo psi = new()
            {
                FileName = "docker",
                ArgumentList = { "info" },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            using Process? proc = Process.Start(psi);
            if (proc is null)
            {
                return false;
            }

            if (!proc.WaitForExit(milliseconds: 5000))
            {
                try
                {
                    proc.Kill(entireProcessTree: true);
                }
                catch (Exception)
                {
                    // Ignore cleanup error.
                }

                return false;
            }

            return proc.ExitCode == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Opens and connects a new <see cref="NatsConnection"/> to the specified URL.
    /// </summary>
    public static async Task<NatsConnection> CreateConnectionAsync(string url, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        NatsOpts opts = NatsOpts.Default with
        {
            Url = url,
            ConnectTimeout = TimeSpan.FromSeconds(10),
        };
        NatsConnection connection = new(opts);
        await connection.ConnectAsync().ConfigureAwait(false);
        return connection;
    }

    /// <summary>
    /// Creates an isolated per-test fabric using a unique subject prefix and memory storage.
    /// </summary>
    public static (NatsFabricOptions Options, SubjectRegistry Subjects, NatsFabricProvisioner Provisioner) CreateIsolatedFabric(
        INatsConnection connection,
        Action<NatsFabricOptions>? configure = null)
    {
        string prefix = $"t{Guid.NewGuid():N}"[..10];
        NatsFabricOptions options = new()
        {
            SubjectPrefix = prefix,
            Storage = StreamStorage.Memory,
            Replicas = 1,
            DuplicatesWindow = TimeSpan.FromMinutes(2),
            WorkerHeartbeatTtl = TimeSpan.FromSeconds(30),
            DefaultAckWait = TimeSpan.FromSeconds(5),
            AckProgressInterval = TimeSpan.FromSeconds(1),
        };
        configure?.Invoke(options);

        SubjectRegistry subjects = new(options);
        NatsFabricProvisioner provisioner = new(connection, options, subjects);
        return (options, subjects, provisioner);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_container is not null)
        {
            await _container.DisposeAsync().ConfigureAwait(false);
            _container = null;
        }

        KillProcessAndDeleteStore();
    }

    private void DisposeSync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        KillProcessAndDeleteStore();
    }

    private void KillProcessAndDeleteStore()
    {
        Process? proc = Interlocked.Exchange(ref _process, null);
        if (proc is not null)
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(milliseconds: 5000);
                }
            }
            catch (Exception)
            {
                // Best effort.
            }
            finally
            {
                proc.Dispose();
            }
        }

        string? storeDir = Interlocked.Exchange(ref _storeDirectory, null);
        if (!string.IsNullOrEmpty(storeDir) && Directory.Exists(storeDir))
        {
            try
            {
                Directory.Delete(storeDir, recursive: true);
            }
            catch (Exception)
            {
                // Best effort cleanup on Windows file locks.
            }
        }
    }

    private static async Task<NatsBrokerFixture> StartLocalProcessAsync(string binaryPath, CancellationToken ct)
    {
        int port = ReserveFreePort();
        string storeDir = Path.Combine(Path.GetTempPath(), $"agentsdk-nats-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(storeDir);

        ProcessStartInfo psi = new()
        {
            FileName = binaryPath,
            ArgumentList = { "-js", "-a", "127.0.0.1", "-p", port.ToString(System.Globalization.CultureInfo.InvariantCulture), "-sd", storeDir },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        Process proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to launch '{binaryPath}'.");
        string url = $"nats://127.0.0.1:{port}";

        try
        {
            await WaitForPortReadyAsync("127.0.0.1", port, proc, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            return new NatsBrokerFixture(url, proc, container: null, storeDir);
        }
        catch
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                }
            }
            catch (Exception)
            {
                // Ignore.
            }

            proc.Dispose();
            if (Directory.Exists(storeDir))
            {
                try
                {
                    Directory.Delete(storeDir, recursive: true);
                }
                catch (Exception)
                {
                    // Ignore.
                }
            }

            throw;
        }
    }

    private static int ReserveFreePort()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task WaitForPortReadyAsync(
        string host,
        int port,
        Process process,
        TimeSpan timeout,
        CancellationToken ct)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (process.HasExited)
            {
                string stderr = await process.StandardError.ReadToEndAsync(ct).ConfigureAwait(false);
                throw new InvalidOperationException($"nats-server exited prematurely ({process.ExitCode}): {stderr}");
            }

            try
            {
                using TcpClient client = new();
                await client.ConnectAsync(host, port, ct).ConfigureAwait(false);
                return;
            }
            catch (SocketException)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), ct).ConfigureAwait(false);
            }
        }

        throw new TimeoutException($"nats-server did not start listening on {host}:{port} within {timeout}.");
    }
}
