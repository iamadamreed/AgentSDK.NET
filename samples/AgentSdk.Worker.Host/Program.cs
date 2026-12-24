// AgentSdk.Worker.Host — scaffold for the standalone distributed worker host daemon (planned for M5).
// This sample will pair AgentSdk.Worker, AgentSdk.Nats, AgentSdk.Extensions.DependencyInjection,
// and concrete harness drivers to execute queued agent sessions across a distributed fleet.
// Run scaffold with: dotnet run --project samples/AgentSdk.Worker.Host

using AgentSdk.Hosting.Processes.Holder;

if (await HolderDaemon.TryRunFromArgsAsync(args).ConfigureAwait(false))
{
    return 0;
}

Console.WriteLine("AgentSdk.Worker.Host scaffold ready.");
return 0;
