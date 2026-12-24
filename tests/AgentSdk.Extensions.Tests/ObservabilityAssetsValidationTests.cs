using System.Text.Json;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using VYaml.Parser;

namespace AgentSdk.Extensions.Tests;

public sealed class ObservabilityAssetsValidationTests
{
    private const string DashboardRelativePath = "deploy/observability/grafana/dashboards/agentsdk-worker-fleet.json";
    private const string CollectorConfigRelativePath = "deploy/observability/otel-collector-config.yaml";
    private const string AlertsRelativePath = "deploy/observability/prometheus/agentsdk-alerts.yaml";

    private static readonly string[] RequiredDashboardVariables =
    [
        "datasource",
        "provider",
        "agent",
    ];

    private static readonly string[] RequiredMetricStems =
    [
        "gen_ai_client_operation_duration",
        "gen_ai_client_token_usage",
        "agentsdk_account_pool_selections",
        "agentsdk_account_pool_failovers",
        "agentsdk_process_launches",
        "agentsdk_process_exits",
        "agentsdk_process_watchdog_kills",
        "agentsdk_process_reattaches",
        "agentsdk_circuit_breaker_transitions",
        "agentsdk_flow_control_drops",
    ];

    private static readonly string[] RequiredCollectorTopLevelKeys =
    [
        "receivers",
        "processors",
        "exporters",
        "service",
    ];

    private static readonly string[] RequiredAlertNames =
    [
        "AgentSdkWorkQueueDeadLetterSpike",
        "AgentSdkWorkerHeartbeatStalled",
        "AgentSdkTurnCostOrTokenSpike",
        "AgentSdkTurnLatencyHigh",
        "AgentSdkCrashLoopBreakerOpen",
        "AgentSdkWatchdogKillSurge",
        "AgentSdkPromptCacheHitRatioLow",
    ];

    [Test]
    public async Task Grafana_Dashboard_Has_Expected_Metadata_Panels_And_Variables()
    {
        string path = ResolveRepoPath(DashboardRelativePath);
        await Assert.That(File.Exists(path)).IsTrue();

        string rawJson = await File.ReadAllTextAsync(path).ConfigureAwait(false);
        using JsonDocument document = JsonDocument.Parse(rawJson);
        JsonElement root = document.RootElement;

        await Assert.That(root.GetProperty("uid"u8).GetString()).IsEqualTo("agentsdk-worker-fleet");
        await Assert.That(root.GetProperty("schemaVersion"u8).GetInt32()).IsEqualTo(39);
        await Assert.That(root.GetProperty("panels"u8).GetArrayLength()).IsGreaterThanOrEqualTo(10);

        HashSet<string> variableNames = new(StringComparer.Ordinal);
        foreach (JsonElement variable in root.GetProperty("templating"u8).GetProperty("list"u8).EnumerateArray())
        {
            string? name = variable.GetProperty("name"u8).GetString();
            if (!string.IsNullOrWhiteSpace(name))
            {
                variableNames.Add(name);
            }
        }

        string missingVariables = FormatMissingItems(RequiredDashboardVariables, variableNames);
        await Assert.That(missingVariables).IsEqualTo(string.Empty);
    }

    [Test]
    public async Task Grafana_Dashboard_References_Core_AgentSdkDiagnostics_Metric_Stems()
    {
        string path = ResolveRepoPath(DashboardRelativePath);
        await Assert.That(File.Exists(path)).IsTrue();

        string rawJson = await File.ReadAllTextAsync(path).ConfigureAwait(false);
        List<string> missingStems = [];
        foreach (string metricStem in RequiredMetricStems)
        {
            if (!rawJson.Contains(metricStem, StringComparison.Ordinal))
            {
                missingStems.Add(metricStem);
            }
        }

        await Assert.That(string.Join(", ", missingStems)).IsEqualTo(string.Empty);
    }

    [Test]
    public async Task Otel_Collector_Config_Parses_To_StreamEnd_With_Required_TopLevel_Keys()
    {
        string path = ResolveRepoPath(CollectorConfigRelativePath);
        await Assert.That(File.Exists(path)).IsTrue();

        byte[] yamlBytes = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
        ParseEventType finalEvent = ParseYamlToEnd(yamlBytes);
        await Assert.That(finalEvent).IsEqualTo(ParseEventType.StreamEnd);

        HashSet<string> topLevelKeys = ReadTopLevelMappingKeys(yamlBytes);
        string missingKeys = FormatMissingItems(RequiredCollectorTopLevelKeys, topLevelKeys);
        await Assert.That(missingKeys).IsEqualTo(string.Empty);
    }

    [Test]
    public async Task Prometheus_Alerts_Parse_To_StreamEnd_With_Groups_And_Required_Alert_Names()
    {
        string path = ResolveRepoPath(AlertsRelativePath);
        await Assert.That(File.Exists(path)).IsTrue();

        byte[] yamlBytes = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
        ParseEventType finalEvent = ParseYamlToEnd(yamlBytes);
        await Assert.That(finalEvent).IsEqualTo(ParseEventType.StreamEnd);

        HashSet<string> topLevelKeys = ReadTopLevelMappingKeys(yamlBytes);
        await Assert.That(topLevelKeys.Contains("groups")).IsTrue();

        HashSet<string> alertNames = ReadAlertNames(yamlBytes);
        string missingAlerts = FormatMissingItems(RequiredAlertNames, alertNames);
        await Assert.That(missingAlerts).IsEqualTo(string.Empty);
    }

    private static string ResolveRepoPath(string relativePath)
    {
        string repoRoot = FindRepositoryRoot();
        string normalizedRelative = relativePath.Replace('/', Path.DirectorySeparatorChar);
        return Path.Combine(repoRoot, normalizedRelative);
    }

    private static string FindRepositoryRoot()
    {
        DirectoryInfo? current = new(AppContext.BaseDirectory);
        while (current is not null)
        {
            string candidate = Path.Combine(current.FullName, "AgentSDK.slnx");
            if (File.Exists(candidate))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException($"Could not locate AgentSDK.slnx starting from '{AppContext.BaseDirectory}'.");
    }

    private static string FormatMissingItems(string[] required, HashSet<string> actual)
    {
        List<string> missing = [];
        foreach (string item in required)
        {
            if (!actual.Contains(item))
            {
                missing.Add(item);
            }
        }

        return string.Join(", ", missing);
    }

    private static ParseEventType ParseYamlToEnd(byte[] yamlBytes)
    {
        YamlParser parser = YamlParser.FromBytes(yamlBytes);
        ParseEventType lastEvent = parser.CurrentEventType;

        while (!parser.End)
        {
            lastEvent = parser.CurrentEventType;
            if (lastEvent == ParseEventType.StreamEnd)
            {
                return lastEvent;
            }

            if (!parser.Read())
            {
                break;
            }

            lastEvent = parser.CurrentEventType;
        }

        return lastEvent;
    }

    private static bool AdvanceToRootMapping(ref YamlParser parser)
    {
        while (!parser.End && parser.CurrentEventType is ParseEventType.Nothing or ParseEventType.StreamStart or ParseEventType.DocumentStart)
        {
            if (!parser.Read())
            {
                return false;
            }
        }

        return !parser.End && parser.CurrentEventType == ParseEventType.MappingStart && parser.Read();
    }

    private static HashSet<string> ReadTopLevelMappingKeys(byte[] yamlBytes)
    {
        YamlParser parser = YamlParser.FromBytes(yamlBytes);
        HashSet<string> keys = new(StringComparer.Ordinal);
        if (!AdvanceToRootMapping(ref parser))
        {
            return keys;
        }

        while (!parser.End && parser.CurrentEventType != ParseEventType.MappingEnd)
        {
            if (parser.CurrentEventType != ParseEventType.Scalar)
            {
                SkipMappingEntry(ref parser);
                continue;
            }

            string? key = parser.ReadScalarAsString();
            if (!string.IsNullOrWhiteSpace(key))
            {
                keys.Add(key.Trim());
            }

            if (parser.End || parser.CurrentEventType == ParseEventType.MappingEnd)
            {
                break;
            }

            parser.SkipCurrentNode();
        }

        return keys;
    }

    private static HashSet<string> ReadAlertNames(byte[] yamlBytes)
    {
        YamlParser parser = YamlParser.FromBytes(yamlBytes);
        HashSet<string> alertNames = new(StringComparer.Ordinal);
        if (!AdvanceToRootMapping(ref parser))
        {
            return alertNames;
        }

        while (!parser.End && parser.CurrentEventType != ParseEventType.MappingEnd)
        {
            if (parser.CurrentEventType != ParseEventType.Scalar)
            {
                SkipMappingEntry(ref parser);
                continue;
            }

            string? key = parser.ReadScalarAsString();
            if (parser.End || parser.CurrentEventType == ParseEventType.MappingEnd)
            {
                break;
            }

            if (string.Equals(key, "groups", StringComparison.Ordinal))
            {
                ReadAlertNamesFromGroups(ref parser, alertNames);
            }
            else
            {
                parser.SkipCurrentNode();
            }
        }

        return alertNames;
    }

    private static void ReadAlertNamesFromGroups(ref YamlParser parser, HashSet<string> alertNames)
    {
        if (parser.CurrentEventType != ParseEventType.SequenceStart || !parser.Read())
        {
            parser.SkipCurrentNode();
            return;
        }

        while (!parser.End && parser.CurrentEventType != ParseEventType.SequenceEnd)
        {
            if (parser.CurrentEventType != ParseEventType.MappingStart || !parser.Read())
            {
                parser.SkipCurrentNode();
                continue;
            }

            while (!parser.End && parser.CurrentEventType != ParseEventType.MappingEnd)
            {
                if (parser.CurrentEventType != ParseEventType.Scalar)
                {
                    SkipMappingEntry(ref parser);
                    continue;
                }

                string? key = parser.ReadScalarAsString();
                if (parser.End || parser.CurrentEventType == ParseEventType.MappingEnd)
                {
                    break;
                }

                if (string.Equals(key, "rules", StringComparison.Ordinal))
                {
                    ReadAlertNamesFromRules(ref parser, alertNames);
                }
                else
                {
                    parser.SkipCurrentNode();
                }
            }

            if (!parser.End && parser.CurrentEventType == ParseEventType.MappingEnd)
            {
                parser.Read();
            }
        }

        if (!parser.End && parser.CurrentEventType == ParseEventType.SequenceEnd)
        {
            parser.Read();
        }
    }

    private static void ReadAlertNamesFromRules(ref YamlParser parser, HashSet<string> alertNames)
    {
        if (parser.CurrentEventType != ParseEventType.SequenceStart || !parser.Read())
        {
            parser.SkipCurrentNode();
            return;
        }

        while (!parser.End && parser.CurrentEventType != ParseEventType.SequenceEnd)
        {
            if (parser.CurrentEventType != ParseEventType.MappingStart || !parser.Read())
            {
                parser.SkipCurrentNode();
                continue;
            }

            while (!parser.End && parser.CurrentEventType != ParseEventType.MappingEnd)
            {
                if (parser.CurrentEventType != ParseEventType.Scalar)
                {
                    SkipMappingEntry(ref parser);
                    continue;
                }

                string? key = parser.ReadScalarAsString();
                if (parser.End || parser.CurrentEventType == ParseEventType.MappingEnd)
                {
                    break;
                }

                if (string.Equals(key, "alert", StringComparison.Ordinal) && parser.CurrentEventType == ParseEventType.Scalar)
                {
                    string? alertName = parser.ReadScalarAsString();
                    if (!string.IsNullOrWhiteSpace(alertName))
                    {
                        alertNames.Add(alertName.Trim());
                    }
                }
                else
                {
                    parser.SkipCurrentNode();
                }
            }

            if (!parser.End && parser.CurrentEventType == ParseEventType.MappingEnd)
            {
                parser.Read();
            }
        }

        if (!parser.End && parser.CurrentEventType == ParseEventType.SequenceEnd)
        {
            parser.Read();
        }
    }

    private static void SkipMappingEntry(ref YamlParser parser)
    {
        parser.SkipCurrentNode();
        if (!parser.End && parser.CurrentEventType != ParseEventType.MappingEnd)
        {
            parser.SkipCurrentNode();
        }
    }
}
