// AgentSdk.Worker.Host — standalone distributed worker host daemon pairing AgentSdk.Worker,
// AgentSdk.Nats, AgentSdk.Extensions.DependencyInjection, and concrete harness drivers.
// Run with: dotnet run --project samples/AgentSdk.Worker.Host -- --dry-run

using System.Globalization;
using System.Runtime.InteropServices;
using AgentSdk.Abstractions.Accounts;
using AgentSdk.Extensions.DependencyInjection;
using AgentSdk.Harness.Antigravity;
using AgentSdk.Harness.Claude;
using AgentSdk.Harness.Grok;
using AgentSdk.Hosting.Processes.Accounts;
using AgentSdk.Hosting.Processes.Holder;
using AgentSdk.Nats.DependencyInjection;
using AgentSdk.Worker;
using Microsoft.Extensions.DependencyInjection;

if (await HolderDaemon.TryRunFromArgsAsync(args).ConfigureAwait(false))
{
    return 0;
}

bool dryRun = args.Any(static arg => string.Equals(arg, "--dry-run", StringComparison.OrdinalIgnoreCase));

ServiceCollection services = new();
services.AddAgentSdk();
services.AddSingleton<IAccountCredentialStore>(new EnvironmentAccountCredentialStore());
services.AddHarnessDriver(static sp => new ClaudeHarnessDriver(timeProvider: sp.GetRequiredService<TimeProvider>()));
services.AddHarnessDriver(static sp => new AntigravityHarnessDriver(timeProvider: sp.GetRequiredService<TimeProvider>()));
services.AddHarnessDriver(static sp => new GrokHarnessDriver(timeProvider: sp.GetRequiredService<TimeProvider>()));
services.AddAgentNats();
services.AddAgentWorker();

ServiceProvider serviceProvider = services.BuildServiceProvider();
await using (serviceProvider.ConfigureAwait(false))
{
    AgentWorkerOptions options = serviceProvider.GetRequiredService<AgentWorkerOptions>();
    AgentWorkerService workerService = serviceProvider.GetRequiredService<AgentWorkerService>();

    if (dryRun)
    {
        string providers = string.Join(",", workerService.CurrentAdvertisement.SupportedProviders.Select(static p => p.Value));
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"AgentSdk.Worker.Host dry-run ready: workerId={options.WorkerId.Value} profile={options.Profile} os={options.Os} maxConcurrency={options.MaxConcurrency} providers=[{providers}]"));
        return 0;
    }

    using CancellationTokenSource shutdownCts = new();
    Console.CancelKeyPress += (_, eventArgs) =>
    {
        eventArgs.Cancel = true;
        shutdownCts.Cancel();
    };
    using PosixSignalRegistration sigTerm = PosixSignalRegistration.Create(
        PosixSignal.SIGTERM,
        context =>
        {
            context.Cancel = true;
            shutdownCts.Cancel();
        });

    await workerService.StartAsync(shutdownCts.Token).ConfigureAwait(false);
    try
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, shutdownCts.Token).ConfigureAwait(false);
    }
    catch (OperationCanceledException)
    {
        // Graceful shutdown requested.
    }

    await workerService.StopAsync(CancellationToken.None).ConfigureAwait(false);
    return 0;
}
