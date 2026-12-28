using System.Reflection;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Harness.Antigravity;
using AgentSdk.Harness.Claude;
using AgentSdk.Harness.Grok;
using AgentSdk.Nats.Client;
using AgentSdk.Nats.Serialization;
using AgentSdk.Session;
using AgentSdk.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Architecture.Tests;

public sealed partial class PublicContractGuardrailTests
{
    private static readonly Assembly[] AllSourceAssemblies =
    [
        typeof(AgentSdk.Abstractions.AssemblyAnchor).Assembly,
        typeof(AgentSdk.Hosting.Processes.AssemblyAnchor).Assembly,
        typeof(AgentSdk.Harness.Acp.AssemblyAnchor).Assembly,
        typeof(AgentSdk.Harness.Antigravity.AssemblyAnchor).Assembly,
        typeof(AgentSdk.Harness.Grok.AssemblyAnchor).Assembly,
        typeof(AgentSdk.Harness.Claude.AssemblyAnchor).Assembly,
        typeof(AgentSdk.Mcp.AssemblyAnchor).Assembly,
        typeof(AgentSdk.Capabilities.AssemblyAnchor).Assembly,
        typeof(AgentSdk.Session.AssemblyAnchor).Assembly,
        typeof(AgentSdk.StageGates.AssemblyAnchor).Assembly,
        typeof(AgentSdk.BehaviorTree.AssemblyAnchor).Assembly,
        typeof(AgentSdk.WorkQueue.AssemblyAnchor).Assembly,
        typeof(AgentSdk.Nats.AssemblyAnchor).Assembly,
        typeof(AgentSdk.Worker.AssemblyAnchor).Assembly,
        typeof(AgentSdk.Serialization.Protobuf.AssemblyAnchor).Assembly,
        typeof(AgentSdk.Extensions.AI.AssemblyAnchor).Assembly,
        typeof(AgentSdk.Extensions.DependencyInjection.AssemblyAnchor).Assembly,
        typeof(AgentSdk.Testing.AssemblyAnchor).Assembly,
    ];

    private static readonly Assembly[] NonHarnessAssemblies =
    [
        typeof(AgentSdk.Abstractions.AssemblyAnchor).Assembly,
        typeof(AgentSdk.Capabilities.AssemblyAnchor).Assembly,
        typeof(AgentSdk.Session.AssemblyAnchor).Assembly,
        typeof(AgentSdk.Mcp.AssemblyAnchor).Assembly,
        typeof(AgentSdk.Nats.AssemblyAnchor).Assembly,
        typeof(AgentSdk.Worker.AssemblyAnchor).Assembly,
    ];

    private static readonly Assembly[] ConcreteHarnessAssemblies =
    [
        typeof(ClaudeHarnessDriver).Assembly,
        typeof(AntigravityHarnessDriver).Assembly,
        typeof(GrokHarnessDriver).Assembly,
    ];

    private static readonly Type[] ConcreteDriverTypes =
    [
        typeof(ClaudeHarnessDriver),
        typeof(AntigravityHarnessDriver),
        typeof(GrokHarnessDriver),
    ];

    private static readonly HashSet<string> AllowedVendorOrCliTypes = new(StringComparer.Ordinal)
    {
        "AgentSdk.Abstractions.Errors.CliNotFoundException",
        "AgentSdk.Capabilities.Importers.ClaudeMarkdownImporter",
    };

    private static readonly HashSet<string> AllowedVendorOrCliMembers = new(StringComparer.Ordinal)
    {
        "AgentSdk.Abstractions.Identifiers.AgentProviderId.Claude",
        "AgentSdk.Abstractions.Identifiers.AgentProviderId.Antigravity",
        "AgentSdk.Abstractions.Identifiers.AgentProviderId.Grok",
        "AgentSdk.Abstractions.Errors.AgentErrorCode.CliNotFound",
        "AgentSdk.Capabilities.Importers.ClaudeMarkdownImporter.RewriteClaudeSkillPaths",
        "AgentSdk.Nats.Accounts.NatsLeaseManager.AntigravityExecutionMutexKey",
        "AgentSdk.Nats.Accounts.NatsLeaseManager.TryAcquireAntigravityExecutionMutexAsync",
        "AgentSdk.Nats.Accounts.NatsLeaseManager.TryRenewAntigravityExecutionMutexAsync",
        "AgentSdk.Nats.Accounts.NatsLeaseManager.ReleaseAntigravityExecutionMutexAsync",
    };

    private static readonly HashSet<string> ForbiddenJsonDomTypeNames = new(StringComparer.Ordinal)
    {
        "System.Text.Json.Nodes.JsonNode",
        "System.Text.Json.Nodes.JsonObject",
        "System.Text.Json.Nodes.JsonArray",
        "System.Text.Json.Nodes.JsonValue",
        "System.Text.Json.JsonElement",
        "System.Text.Json.JsonDocument",
    };

    private static readonly HashSet<string> AllowedFakeAgentClientHelpers = new(StringComparer.Ordinal)
    {
        "IsDisposed",
        "OpenSessionHandler",
        "AttachSessionHandler",
        "ForkSessionHandler",
        "ListSessionsHandler",
        "ListWorkersHandler",
        "RunRequests",
        "StreamRequests",
        "CreatedSessionOptions",
        "EnqueueRunResult",
        "EnqueueRunHandler",
        "EnqueueStreamEvents",
    };

    private static readonly HashSet<string> SingleHarnessCapabilityAllowlist = new(StringComparer.Ordinal)
    {
        "SupportsAudio",
        "SupportsStructuredOutput",
        "SupportsFallbackModel",
    };

    private static readonly Dictionary<string, string> SessionOptionToNatsRenameMap = new(StringComparer.Ordinal)
    {
        ["Agent"] = "AgentSlug",
        ["ProviderOverride"] = "PreferredProvider",
        ["AccountId"] = "PreferredAccountId",
    };

    private static readonly HashSet<string> NatsOnlySessionRequestProperties = new(StringComparer.Ordinal)
    {
        "ClientId",
    };

    private static readonly HashSet<string> AllowedPublicApiPragmaFiles = new(StringComparer.Ordinal)
    {
        "src/AgentSdk.Harness.Claude/ClaudeHarnessDriver.cs",
        "src/AgentSdk.Hosting.Processes/Rpc/JsonRpcConnection.cs",
        "src/AgentSdk.Mcp/ICustomMcpTool.cs",
    };

    private static readonly string[] ForbiddenMsBuildPublicApiSuppressions =
    [
        "RS0016",
        "RS0017",
        "RS0022",
        "RS0024",
        "RS0025",
        "RS0026",
        "RS0027",
        "RS0036",
        "RS0037",
    ];

    private static readonly HashSet<string> IgnoredObjectMethodNames = new(StringComparer.Ordinal)
    {
        nameof(object.Equals),
        nameof(object.GetHashCode),
        nameof(object.GetType),
        nameof(object.ToString),
    };

    [Test]
    public async Task NonHarness_Public_Apis_Must_Not_Leak_Vendor_Or_Cli_Symbols()
    {
        List<string> violations = [];
        HashSet<string> matchedTypes = new(StringComparer.Ordinal);
        HashSet<string> matchedMembers = new(StringComparer.Ordinal);

        foreach (Assembly assembly in NonHarnessAssemblies)
        {
            foreach (Type type in assembly.GetExportedTypes())
            {
                ScanTypeForVendorOrCliTokens(type, violations, matchedTypes, matchedMembers);
            }
        }

        string[] staleTypes = AllowedVendorOrCliTypes.Except(matchedTypes, StringComparer.Ordinal).OrderBy(static x => x, StringComparer.Ordinal).ToArray();
        string[] staleMembers = AllowedVendorOrCliMembers.Except(matchedMembers, StringComparer.Ordinal).OrderBy(static x => x, StringComparer.Ordinal).ToArray();

        await Assert.That(violations).IsEmpty().Because(string.Join(Environment.NewLine, violations));
        await Assert.That(staleTypes).IsEmpty().Because($"Stale type allowlist entries: {string.Join(", ", staleTypes)}");
        await Assert.That(staleMembers).IsEmpty().Because($"Stale member allowlist entries: {string.Join(", ", staleMembers)}");
    }

    [Test]
    public async Task Abstractions_Public_Contracts_Stay_Protocol_And_Serialization_Agnostic()
    {
        List<string> violations = [];
        Assembly abstractions = typeof(AgentSdk.Abstractions.AssemblyAnchor).Assembly;

        foreach (Type type in abstractions.GetExportedTypes())
        {
            ScanAbstractionsType(type, violations);
        }

        await Assert.That(violations).IsEmpty().Because(string.Join(Environment.NewLine, violations));
    }

    [Test]
    public async Task AgentClient_Implementations_Must_Maintain_Strict_Interface_Symmetry()
    {
        HashSet<string> expectedMethods = GetInterfaceMethodSignatures();
        HashSet<string> expectedMethodNames = GetInterfaceMethodNames();

        List<string> violations = [];
        CheckStrictClientSymmetry(typeof(DirectAgentClient), expectedMethods, allowTestDoubleHelpers: false, violations, out _);
        CheckStrictClientSymmetry(typeof(NatsAgentClient), expectedMethods, allowTestDoubleHelpers: false, violations, out _);
        CheckStrictClientSymmetry(typeof(FakeAgentClient), expectedMethods, allowTestDoubleHelpers: true, violations, out HashSet<string> matchedHelpers);

        CheckNoDuplicateInterfaceOverloads(typeof(FakeAgentClient), expectedMethodNames, expectedMethods, violations);
        string[] staleHelpers = AllowedFakeAgentClientHelpers.Except(matchedHelpers, StringComparer.Ordinal).OrderBy(static x => x, StringComparer.Ordinal).ToArray();

        await Assert.That(violations).IsEmpty().Because(string.Join(Environment.NewLine, violations));
        await Assert.That(staleHelpers).IsEmpty().Because($"Stale FakeAgentClient helper allowlist entries: {string.Join(", ", staleHelpers)}");
    }

    [Test]
    public async Task AgentCapabilities_Must_Follow_CrossHarness_Discipline()
    {
        PropertyInfo[] properties = typeof(AgentCapabilities)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(static p => !string.Equals(p.Name, "EqualityContract", StringComparison.Ordinal))
            .ToArray();

        AgentCapabilities[] driverCapabilities = ConcreteDriverTypes.Select(ReadDriverStaticCapabilities).ToArray();
        List<string> violations = [];
        HashSet<string> usedAllowlist = new(StringComparer.Ordinal);

        foreach (PropertyInfo prop in properties)
        {
            ValidateCapabilityProperty(prop, driverCapabilities, violations, usedAllowlist);
        }

        string[] staleEntries = SingleHarnessCapabilityAllowlist.Except(usedAllowlist, StringComparer.Ordinal).OrderBy(static x => x, StringComparer.Ordinal).ToArray();

        await Assert.That(properties.Length).IsGreaterThan(0);
        await Assert.That(violations).IsEmpty().Because(string.Join(Environment.NewLine, violations));
        await Assert.That(staleEntries).IsEmpty().Because($"Stale AgentCapabilities allowlist entries: {string.Join(", ", staleEntries)}");
    }

    [Test]
    public async Task AgentSessionOptions_And_NatsSessionCreateRequest_Must_Maintain_Field_Parity()
    {
        HashSet<string> sessionProps = GetRecordPropertyNames(typeof(AgentSessionOptions));
        HashSet<string> natsProps = GetRecordPropertyNames(typeof(NatsSessionCreateRequest));
        List<string> violations = [];

        foreach (string optionProp in sessionProps.OrderBy(static x => x, StringComparer.Ordinal))
        {
            string expectedNatsProp = SessionOptionToNatsRenameMap.TryGetValue(optionProp, out string? mapped) ? mapped : optionProp;
            if (!natsProps.Contains(expectedNatsProp))
            {
                violations.Add($"AgentSessionOptions.{optionProp} is missing from NatsSessionCreateRequest (expected '{expectedNatsProp}').");
            }
        }

        Dictionary<string, string> reverseMap = SessionOptionToNatsRenameMap.ToDictionary(static kv => kv.Value, static kv => kv.Key, StringComparer.Ordinal);
        foreach (string natsProp in natsProps.OrderBy(static x => x, StringComparer.Ordinal))
        {
            if (NatsOnlySessionRequestProperties.Contains(natsProp))
            {
                continue;
            }

            string expectedOptionProp = reverseMap.TryGetValue(natsProp, out string? mapped) ? mapped : natsProp;
            if (!sessionProps.Contains(expectedOptionProp))
            {
                violations.Add($"NatsSessionCreateRequest.{natsProp} is missing from AgentSessionOptions (expected '{expectedOptionProp}').");
            }
        }

        string[] staleNatsOnly = NatsOnlySessionRequestProperties.Except(natsProps, StringComparer.Ordinal).ToArray();
        await Assert.That(violations).IsEmpty().Because(string.Join(Environment.NewLine, violations));
        await Assert.That(staleNatsOnly).IsEmpty().Because($"Stale NATS-only property allowlist entries: {string.Join(", ", staleNatsOnly)}");
    }

    [Test]
    public async Task Ring0_And_Ring1_Contracts_Must_Not_Suppress_PublicApi_Analyzers()
    {
        string repoRoot = FindRepoRoot();
        string srcDir = Path.Combine(repoRoot, "src");
        List<string> violations = [];
        HashSet<string> matchedFiles = new(StringComparer.Ordinal);

        ScanSourcePragmas(repoRoot, srcDir, violations, matchedFiles);
        CheckSrcDirectoryBuildPropsNoWarn(repoRoot, violations);

        string[] staleAllowlist = AllowedPublicApiPragmaFiles.Except(matchedFiles, StringComparer.Ordinal).OrderBy(static x => x, StringComparer.Ordinal).ToArray();

        await Assert.That(violations).IsEmpty().Because(string.Join(Environment.NewLine, violations));
        await Assert.That(staleAllowlist).IsEmpty().Because($"Stale RS00* pragma allowlist entries: {string.Join(", ", staleAllowlist)}");
    }

    [Test]
    public async Task JsonSerializerContexts_Must_Have_Zero_Context_Level_Converters()
    {
        List<Type> contextTypes = AllSourceAssemblies
            .SelectMany(static a => a.GetTypes())
            .Where(static t => !t.IsAbstract && typeof(JsonSerializerContext).IsAssignableFrom(t))
            .OrderBy(static t => t.FullName, StringComparer.Ordinal)
            .ToList();

        List<string> violations = [];
        foreach (Type contextType in contextTypes)
        {
            PropertyInfo? defaultProp = contextType.GetProperty("Default", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly);
            if (defaultProp?.GetValue(null) is not JsonSerializerContext context)
            {
                violations.Add($"{contextType.FullName} does not expose a readable static Default JsonSerializerContext property.");
                continue;
            }

            int converterCount = context.Options.Converters.Count;
            if (converterCount != 0)
            {
                violations.Add($"{contextType.FullName}.Default.Options.Converters.Count is {converterCount} (expected 0 so CanUseSerializeHandler stays true).");
            }
        }

        await Assert.That(contextTypes.Count).IsGreaterThanOrEqualTo(8);
        await Assert.That(violations).IsEmpty().Because(string.Join(Environment.NewLine, violations));
    }

    [Test]
    public async Task Every_Concrete_Harness_Driver_Must_Have_A_Conformance_Test_Suite()
    {
        string[] concreteDrivers = ConcreteHarnessAssemblies
            .SelectMany(static a => a.GetTypes())
            .Where(static t => t is { IsClass: true, IsAbstract: false } && typeof(IHarnessDriver).IsAssignableFrom(t))
            .Select(static t => t.Name)
            .OrderBy(static n => n, StringComparer.Ordinal)
            .ToArray();

        string harnessTestsDir = Path.Combine(FindRepoRoot(), "tests", "AgentSdk.Harness.Tests");
        HashSet<string> coveredDrivers = FindConformanceSuiteTargets(harnessTestsDir);
        string[] missing = concreteDrivers.Where(d => !coveredDrivers.Contains(d)).ToArray();

        await Assert.That(concreteDrivers.Length).IsGreaterThanOrEqualTo(3);
        await Assert.That(missing).IsEmpty()
            .Because($"Concrete IHarnessDriver types missing HarnessConformanceSuite<TDriver>: {string.Join(", ", missing)}");
    }

    private static void ScanTypeForVendorOrCliTokens(
        Type type,
        List<string> violations,
        HashSet<string> matchedTypes,
        HashSet<string> matchedMembers)
    {
        string typeFullName = type.FullName ?? type.Name;
        if (VendorOrCliTokenRegex().IsMatch(type.Name))
        {
            if (AllowedVendorOrCliTypes.Contains(typeFullName))
            {
                matchedTypes.Add(typeFullName);
            }
            else
            {
                violations.Add($"Exported type leaks vendor/CLI symbol: {typeFullName}");
            }
        }

        const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        foreach (MemberInfo member in type.GetMembers(flags))
        {
            if (member is MethodInfo { IsSpecialName: true })
            {
                continue;
            }

            string memberKey = $"{typeFullName}.{member.Name}";
            if (VendorOrCliTokenRegex().IsMatch(member.Name))
            {
                if (AllowedVendorOrCliMembers.Contains(memberKey))
                {
                    matchedMembers.Add(memberKey);
                }
                else
                {
                    violations.Add($"Exported member leaks vendor/CLI symbol: {memberKey}");
                }
            }

            if (member is MethodBase methodBase)
            {
                foreach (ParameterInfo parameter in methodBase.GetParameters())
                {
                    if (!string.IsNullOrEmpty(parameter.Name) && VendorOrCliTokenRegex().IsMatch(parameter.Name))
                    {
                        violations.Add($"Exported parameter leaks vendor/CLI symbol: {memberKey}({parameter.Name})");
                    }
                }
            }
        }
    }

    private static void ScanAbstractionsType(Type type, List<string> violations)
    {
        string typeFullName = type.FullName ?? type.Name;
        if (AbstractionsForbiddenTokenRegex().IsMatch(type.Name))
        {
            violations.Add($"Abstractions type name leaks protocol/transport term: {typeFullName}");
        }

        const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        foreach (MemberInfo member in type.GetMembers(flags))
        {
            if (member is MethodInfo { IsSpecialName: true })
            {
                continue;
            }

            if (AbstractionsForbiddenTokenRegex().IsMatch(member.Name))
            {
                violations.Add($"Abstractions member leaks protocol/transport term: {typeFullName}.{member.Name}");
            }

            CheckAbstractionsMemberTypes(typeFullName, member, violations);
        }
    }

    private static void CheckAbstractionsMemberTypes(string typeFullName, MemberInfo member, List<string> violations)
    {
        switch (member)
        {
            case PropertyInfo prop:
                CheckNoJsonDomType(prop.PropertyType, $"{typeFullName}.{prop.Name}", violations);
                break;
            case FieldInfo field:
                CheckNoJsonDomType(field.FieldType, $"{typeFullName}.{field.Name}", violations);
                break;
            case MethodInfo method:
                CheckNoJsonDomType(method.ReturnType, $"{typeFullName}.{method.Name} (return)", violations);
                CheckParametersForAbstractions(typeFullName, method, violations);
                break;
            case ConstructorInfo ctor:
                CheckParametersForAbstractions(typeFullName, ctor, violations);
                break;
        }
    }

    private static void CheckParametersForAbstractions(string typeFullName, MethodBase methodBase, List<string> violations)
    {
        foreach (ParameterInfo parameter in methodBase.GetParameters())
        {
            if (!string.IsNullOrEmpty(parameter.Name) && AbstractionsForbiddenTokenRegex().IsMatch(parameter.Name))
            {
                violations.Add($"Abstractions parameter leaks protocol/transport term: {typeFullName}.{methodBase.Name}({parameter.Name})");
            }

            CheckNoJsonDomType(parameter.ParameterType, $"{typeFullName}.{methodBase.Name}({parameter.Name})", violations);
        }
    }

    private static void CheckNoJsonDomType(Type type, string location, List<string> violations)
    {
        if (type.IsByRef || type.IsArray || type.IsPointer)
        {
            Type? elementType = type.GetElementType();
            if (elementType is not null)
            {
                CheckNoJsonDomType(elementType, location, violations);
            }

            return;
        }

        string fullName = type.FullName ?? type.Name;
        if (ForbiddenJsonDomTypeNames.Contains(fullName))
        {
            violations.Add($"Abstractions public signature exposes JSON DOM type {fullName}: {location}");
        }

        if (type.IsGenericType)
        {
            foreach (Type arg in type.GetGenericArguments())
            {
                CheckNoJsonDomType(arg, location, violations);
            }
        }
    }

    private static HashSet<string> GetInterfaceMethodSignatures()
    {
        HashSet<string> signatures = new(StringComparer.Ordinal);
        foreach (Type iface in new[] { typeof(IAgentClient), typeof(IAsyncDisposable) })
        {
            foreach (MethodInfo method in iface.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                signatures.Add(FormatMethodSignature(method));
            }
        }

        return signatures;
    }

    private static HashSet<string> GetInterfaceMethodNames()
    {
        HashSet<string> names = new(StringComparer.Ordinal);
        foreach (Type iface in new[] { typeof(IAgentClient), typeof(IAsyncDisposable) })
        {
            foreach (MethodInfo method in iface.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                names.Add(method.Name);
            }
        }

        return names;
    }

    private static void CheckStrictClientSymmetry(
        Type clientType,
        HashSet<string> expectedMethods,
        bool allowTestDoubleHelpers,
        List<string> violations,
        out HashSet<string> matchedHelpers)
    {
        matchedHelpers = new HashSet<string>(StringComparer.Ordinal);
        const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance;

        foreach (PropertyInfo prop in clientType.GetProperties(flags))
        {
            if (allowTestDoubleHelpers && AllowedFakeAgentClientHelpers.Contains(prop.Name))
            {
                matchedHelpers.Add(prop.Name);
                continue;
            }

            violations.Add($"{clientType.Name} exposes extra public instance property '{prop.Name}' not on IAgentClient.");
        }

        HashSet<string> actualMethods = new(StringComparer.Ordinal);
        foreach (MethodInfo method in clientType.GetMethods(flags))
        {
            if (method.IsSpecialName || IgnoredObjectMethodNames.Contains(method.Name))
            {
                continue;
            }

            if (allowTestDoubleHelpers && AllowedFakeAgentClientHelpers.Contains(method.Name))
            {
                matchedHelpers.Add(method.Name);
                continue;
            }

            string signature = FormatMethodSignature(method);
            actualMethods.Add(signature);
            if (!expectedMethods.Contains(signature))
            {
                violations.Add($"{clientType.Name} exposes extra public instance method '{signature}' not on IAgentClient/IAsyncDisposable.");
            }
        }

        foreach (string expected in expectedMethods)
        {
            if (!actualMethods.Contains(expected))
            {
                violations.Add($"{clientType.Name} is missing public interface method '{expected}'.");
            }
        }
    }

    private static void CheckNoDuplicateInterfaceOverloads(
        Type clientType,
        HashSet<string> interfaceMethodNames,
        HashSet<string> expectedSignatures,
        List<string> violations)
    {
        foreach (MethodInfo method in clientType.GetMethods(BindingFlags.Public | BindingFlags.Instance))
        {
            if (interfaceMethodNames.Contains(method.Name))
            {
                string signature = FormatMethodSignature(method);
                if (!expectedSignatures.Contains(signature))
                {
                    violations.Add($"{clientType.Name} exposes non-interface overload '{signature}'.");
                }
            }
        }
    }

    private static string FormatMethodSignature(MethodInfo method)
    {
        string parameters = string.Join(", ", method.GetParameters().Select(static p => p.ParameterType.FullName ?? p.ParameterType.Name));
        string returnType = method.ReturnType.FullName ?? method.ReturnType.Name;
        return $"{returnType} {method.Name}({parameters})";
    }

    private static AgentCapabilities ReadDriverStaticCapabilities(Type driverType)
    {
        FieldInfo? field = driverType.GetField("Capabilities", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
        if (field?.GetValue(null) is AgentCapabilities capabilities)
        {
            return capabilities;
        }

        throw new InvalidOperationException($"Could not read static Capabilities field from {driverType.FullName}.");
    }

    private static void ValidateCapabilityProperty(
        PropertyInfo prop,
        AgentCapabilities[] driverCapabilities,
        List<string> violations,
        HashSet<string> usedAllowlist)
    {
        if (prop.PropertyType != typeof(bool) || !prop.Name.StartsWith("Supports", StringComparison.Ordinal))
        {
            violations.Add($"AgentCapabilities.{prop.Name} must be a bool property starting with 'Supports'.");
            return;
        }

        int supportedCount = driverCapabilities.Count(caps => prop.GetValue(caps) is true);
        if (supportedCount < 2)
        {
            if (SingleHarnessCapabilityAllowlist.Contains(prop.Name))
            {
                usedAllowlist.Add(prop.Name);
            }
            else
            {
                violations.Add($"AgentCapabilities.{prop.Name} is supported by only {supportedCount}/3 concrete drivers and is not allowlisted in ADR 0003.");
            }
        }
    }

    private static HashSet<string> GetRecordPropertyNames(Type recordType) =>
        recordType.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Select(static p => p.Name)
            .Where(static n => !string.Equals(n, "EqualityContract", StringComparison.Ordinal))
            .ToHashSet(StringComparer.Ordinal);

    private static void ScanSourcePragmas(
        string repoRoot,
        string srcDir,
        List<string> violations,
        HashSet<string> matchedFiles)
    {
        foreach (string filePath in Directory.EnumerateFiles(srcDir, "*.cs", SearchOption.AllDirectories))
        {
            string relPath = Path.GetRelativePath(repoRoot, filePath).Replace('\\', '/');
            if (relPath.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
                || relPath.Contains("/obj/", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string text = File.ReadAllText(filePath);
            if (!PublicApiPragmaDisableRegex().IsMatch(text))
            {
                continue;
            }

            if (AllowedPublicApiPragmaFiles.Contains(relPath))
            {
                matchedFiles.Add(relPath);
            }
            else
            {
                violations.Add($"Disallowed RS00* #pragma warning disable in {relPath}.");
            }
        }
    }

    private static void CheckSrcDirectoryBuildPropsNoWarn(string repoRoot, List<string> violations)
    {
        string propsPath = Path.Combine(repoRoot, "src", "Directory.Build.props");
        XDocument doc = XDocument.Load(propsPath);
        string[] tokens = doc.Descendants("NoWarn")
            .SelectMany(static e => e.Value.Split([';', ',', ' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries))
            .Where(static t => t.StartsWith("RS00", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (!tokens.Contains("RS0041", StringComparer.OrdinalIgnoreCase))
        {
            violations.Add("src/Directory.Build.props is expected to suppress only RS0041 for STJ generated oblivious nullability.");
        }

        foreach (string forbidden in ForbiddenMsBuildPublicApiSuppressions)
        {
            if (tokens.Contains(forbidden, StringComparer.OrdinalIgnoreCase))
            {
                violations.Add($"src/Directory.Build.props must not globally suppress {forbidden}.");
            }
        }
    }

    private static HashSet<string> FindConformanceSuiteTargets(string harnessTestsDir)
    {
        HashSet<string> targets = new(StringComparer.Ordinal);
        foreach (string filePath in Directory.EnumerateFiles(harnessTestsDir, "*.cs", SearchOption.TopDirectoryOnly))
        {
            string text = File.ReadAllText(filePath);
            foreach (Match match in ConformanceSuiteInheritanceRegex().Matches(text))
            {
                targets.Add(match.Groups["driver"].Value);
            }
        }

        return targets;
    }

    private static string FindRepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "AgentSDK.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not locate AgentSDK.slnx from test output directory.");
    }

    [GeneratedRegex("Cli(?!ent)|Claude|Grok|Antigravity|Agy|RawSubtype|ApiErrorOrigin|ProviderSettings|(?i:archon)", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex VendorOrCliTokenRegex();

    [GeneratedRegex("Ndjson|StreamJson|Acp|Nats|JetStream|Protobuf|_meta", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex AbstractionsForbiddenTokenRegex();

    [GeneratedRegex(@"^\s*#pragma\s+warning\s+disable\b.*\bRS00(?:16|17|22|24|25|26|27|36|37)\b", RegexOptions.Multiline | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex PublicApiPragmaDisableRegex();

    [GeneratedRegex(@":\s*HarnessConformanceSuite<(?<driver>[A-Za-z0-9_]+)>", RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ConformanceSuiteInheritanceRegex();
}
