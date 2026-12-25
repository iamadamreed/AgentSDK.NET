using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Demo.Web;
using AgentSdk.Extensions.DependencyInjection;
using AgentSdk.Hosting.Processes.Execution;
using AgentSdk.Hosting.Processes.Sandbox;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASPNETCORE_URLS")) &&
    !args.Any(static a => a.StartsWith("--urls", StringComparison.OrdinalIgnoreCase)))
{
    builder.WebHost.UseUrls("http://127.0.0.1:5188");
}

builder.Services.ConfigureHttpJsonOptions(static options =>
{
    options.SerializerOptions.TypeInfoResolverChain.Insert(0, DemoJsonContext.Default);
});

builder.Services.AddAgentSdk(static options =>
{
    options.ConfigureCapabilities = DemoCapabilityCatalog.RegisterAll;
});
builder.Services.AddSingleton<DemoEventBus>();
builder.Services.AddSingleton<LiveArenaService>();
builder.Services.AddSingleton<LiveFactoryService>();
builder.Services.AddSingleton<SafetyLabService>();
builder.Services.AddSingleton<AccountPoolLabService>();

WebApplication app = builder.Build();
ConfigureOptionalBasicAuth(app);
app.UseDefaultFiles();
app.UseStaticFiles();

MapReadEndpoints(app);
MapArenaEndpoints(app);
MapFactoryEndpoints(app);
MapSafetyLabEndpoints(app);
MapAccountPoolEndpoints(app);
MapSseEndpoint(app);

app.Lifetime.ApplicationStarted.Register(() =>
{
    string url = app.Urls.FirstOrDefault() ?? "http://127.0.0.1:5188";
    Console.WriteLine($"AgentSDK.NET Live Multi-Harness Studio running at {url}");
});

await app.RunAsync().ConfigureAwait(false);

static void ConfigureOptionalBasicAuth(WebApplication app)
{
    string? configured = Environment.GetEnvironmentVariable("AGENTSDK_DEMO_BASIC_AUTH");
    if (string.IsNullOrWhiteSpace(configured))
    {
        return;
    }

    byte[] expectedBytes = Encoding.UTF8.GetBytes(configured);
    app.Use(async (context, next) =>
    {
        if (IsAuthorizedBasic(context.Request.Headers.Authorization.ToString(), expectedBytes))
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        context.Response.Headers.WWWAuthenticate = "Basic realm=\"AgentSDK.NET Live Demo\"";
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
    });
}

static bool IsAuthorizedBasic(string headerValue, byte[] expectedBytes)
{
    const string prefix = "Basic ";
    if (!headerValue.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
    {
        return false;
    }

    try
    {
        byte[] suppliedBytes = Convert.FromBase64String(headerValue[prefix.Length..].Trim());
        return CryptographicOperations.FixedTimeEquals(suppliedBytes, expectedBytes);
    }
    catch (FormatException)
    {
        return false;
    }
}

static void MapReadEndpoints(WebApplication app)
{
    app.MapGet("/api/status", async (
        WorkerToolchainProbe toolchainProbe,
        TimeProvider timeProvider,
        CancellationToken ct) =>
    {
        IReadOnlyList<InstalledToolchain> installed = await toolchainProbe
            .ProbeAsync(["dotnet", "git"], ct)
            .ConfigureAwait(false);

        ToolchainInfoDto[] toolchains =
        [
            .. installed.Select(static t => new ToolchainInfoDto(t.Name, t.Version ?? "unknown", t.ResolvedPath)),
        ];

        SandboxPreflightResult preflight = await new SandboxedProcessHost(new LocalProcessHost(timeProvider))
            .CheckPreflightAsync(ct)
            .ConfigureAwait(false);
        string sandboxSummary = preflight.IsAvailable
            ? $"{preflight.Backend} Ready"
            : $"{preflight.Backend} Unavailable";

        HostStatusDto status = new(
            timeProvider.GetUtcNow(),
            "Subscription-safe guardrail: haiku / gemini-helium / grok-4.5 @ ReasoningEffort.Low",
            toolchains,
            DemoModelGuardrail.ProbeProviders(),
            preflight.IsAvailable,
            sandboxSummary);

        return Results.Json(status, DemoJsonContext.Default.HostStatusDto);
    });

    app.MapGet("/api/statechart", (LiveFactoryService factory) =>
        Results.Json(factory.GetStatechartMetadata(), DemoJsonContext.Default.StatechartMetadataDto));
}

static void MapArenaEndpoints(WebApplication app)
{
    app.MapGet("/api/arena/sessions", (LiveArenaService arena) =>
        Results.Json(arena.GetSessions(), DemoJsonContext.Default.IReadOnlyListArenaSessionView));

    app.MapPost("/api/arena/launch", LaunchArenaAsync);
    app.MapPost("/api/arena/sessions/{id}/turn", SendArenaTurnAsync);
    app.MapPost("/api/arena/sessions/{id}/sleep", SleepArenaAsync);
    app.MapPost("/api/arena/sessions/{id}/fork", ForkArenaAsync);
    app.MapDelete("/api/arena/sessions/{id}", CloseArenaAsync);
}

static async Task<IResult> LaunchArenaAsync(ArenaLaunchRequest request, LiveArenaService arena, CancellationToken ct) =>
    await ExecuteArenaAsync(async () => Results.Json(await arena.LaunchSessionsAsync(request, ct).ConfigureAwait(false), DemoJsonContext.Default.IReadOnlyListArenaSessionView)).ConfigureAwait(false);

static async Task<IResult> SendArenaTurnAsync(string id, ArenaTurnRequest request, LiveArenaService arena, CancellationToken ct) =>
    await ExecuteArenaAsync(async () => Results.Json(await arena.SendFollowUpAsync(id, request.Prompt, ct).ConfigureAwait(false), DemoJsonContext.Default.ArenaSessionView)).ConfigureAwait(false);

static async Task<IResult> SleepArenaAsync(string id, LiveArenaService arena, CancellationToken ct) =>
    await ExecuteArenaAsync(async () => Results.Json(await arena.SleepSessionAsync(id, ct).ConfigureAwait(false), DemoJsonContext.Default.ArenaSessionView)).ConfigureAwait(false);

static async Task<IResult> ForkArenaAsync(string id, LiveArenaService arena, CancellationToken ct) =>
    await ExecuteArenaAsync(async () => Results.Json(await arena.ForkSessionAsync(id, ct).ConfigureAwait(false), DemoJsonContext.Default.ArenaSessionView)).ConfigureAwait(false);

static async Task<IResult> CloseArenaAsync(string id, LiveArenaService arena, CancellationToken ct)
{
    await arena.CloseSessionAsync(id, ct).ConfigureAwait(false);
    return Results.NoContent();
}

static async Task<IResult> ExecuteArenaAsync(Func<Task<IResult>> action)
{
    try
    {
        return await action().ConfigureAwait(false);
    }
    catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException)
    {
        return Results.Json(new ApiErrorDto(ex.Message), DemoJsonContext.Default.ApiErrorDto, statusCode: 400);
    }
}

static void MapFactoryEndpoints(WebApplication app)
{
    app.MapGet("/api/factory/current", (LiveFactoryService factory) =>
    {
        FactoryRunView? current = factory.GetCurrentRun();
        return current is null
            ? Results.NoContent()
            : Results.Json(current, DemoJsonContext.Default.FactoryRunView);
    });

    app.MapPost("/api/factory/start", (FactoryStartRequest request, LiveFactoryService factory) =>
    {
        try
        {
            return Results.Json(factory.StartRun(request), DemoJsonContext.Default.FactoryRunView);
        }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException)
        {
            return Results.Json(new ApiErrorDto(ex.Message), DemoJsonContext.Default.ApiErrorDto, statusCode: 400);
        }
    });

    app.MapPost("/api/factory/decision", (FactoryDecisionRequest request, LiveFactoryService factory) =>
    {
        try
        {
            return Results.Json(factory.SubmitHumanDecision(request), DemoJsonContext.Default.FactoryRunView);
        }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException)
        {
            return Results.Json(new ApiErrorDto(ex.Message), DemoJsonContext.Default.ApiErrorDto, statusCode: 400);
        }
    });

    app.MapPost("/api/factory/reset", (LiveFactoryService factory) =>
    {
        factory.ResetCurrentRun();
        return Results.NoContent();
    });
}

static void MapSafetyLabEndpoints(WebApplication app)
{
    app.MapPost("/api/safety/redteam", async (SafetyLabService safety, CancellationToken ct) =>
        Results.Json(await safety.RunRedTeamSuiteAsync(ct).ConfigureAwait(false), DemoJsonContext.Default.RedTeamSuiteResultDto));

    app.MapPost("/api/safety/holder-recovery", async (SafetyLabService safety, CancellationToken ct) =>
        Results.Json(await safety.RunHolderCrashRecoveryDemoAsync(ct).ConfigureAwait(false), DemoJsonContext.Default.HolderRecoveryResultDto));
}

static void MapAccountPoolEndpoints(WebApplication app)
{
    app.MapGet("/api/accounts/pool", (AccountPoolLabService accounts) =>
        Results.Json(accounts.GetDashboard(), DemoJsonContext.Default.AccountPoolDashboardDto));

    app.MapPost("/api/accounts/pool/action", async (AccountPoolActionRequest request, AccountPoolLabService accounts, CancellationToken ct) =>
        Results.Json(await accounts.RunActionAsync(request, ct).ConfigureAwait(false), DemoJsonContext.Default.AccountPoolDashboardDto));
}

static void MapSseEndpoint(WebApplication app)
{
    app.MapGet("/api/events", async (HttpContext httpContext, DemoEventBus bus, CancellationToken ct) =>
    {
        httpContext.Response.Headers.ContentType = "text/event-stream";
        httpContext.Response.Headers.CacheControl = "no-cache";
        httpContext.Response.Headers.Connection = "keep-alive";

        (Guid subId, System.Threading.Channels.ChannelReader<DemoSseEvent> reader) = bus.Subscribe();
        try
        {
            foreach (DemoSseEvent recent in bus.GetRecentEvents())
            {
                await WriteSseEventAsync(httpContext.Response, recent, ct).ConfigureAwait(false);
            }

            await foreach (DemoSseEvent evt in reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                await WriteSseEventAsync(httpContext.Response, evt, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Client disconnected.
        }
        finally
        {
            bus.Unsubscribe(subId);
        }
    });
}

static async Task WriteSseEventAsync(HttpResponse response, DemoSseEvent evt, CancellationToken ct)
{
    string json = JsonSerializer.Serialize(evt, DemoJsonContext.Default.DemoSseEvent);
    await response.WriteAsync($"data: {json}\n\n", ct).ConfigureAwait(false);
    await response.Body.FlushAsync(ct).ConfigureAwait(false);
}
