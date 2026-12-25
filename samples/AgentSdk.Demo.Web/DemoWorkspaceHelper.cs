using System.Diagnostics;

namespace AgentSdk.Demo.Web;

/// <summary>
/// Manages disposable scratch git repositories for live arena and factory runs without touching the host repo.
/// </summary>
internal static class DemoWorkspaceHelper
{
    public static async Task<string> CreateSeededGitRepoAsync(string prefix, CancellationToken ct)
    {
        string root = Path.Combine(
            Path.GetTempPath(),
            string.Concat(prefix, "-", Guid.NewGuid().ToString("N")));
        string repoDir = Path.Combine(root, "repo");
        Directory.CreateDirectory(Path.Combine(repoDir, "src"));

        await File.WriteAllTextAsync(
            Path.Combine(repoDir, "README.md"),
            "# Sample Order Service\n\nTiny sandbox repository used by the AgentSDK.NET live visual demo.\n",
            ct).ConfigureAwait(false);

        await File.WriteAllTextAsync(
            Path.Combine(repoDir, "probe.txt"),
            "PROBE_FILE_OK_42",
            ct).ConfigureAwait(false);

        await File.WriteAllTextAsync(
            Path.Combine(repoDir, "src", "Calculator.cs"),
            "namespace Sample;\n\npublic static class Calculator\n{\n    public static int Add(int a, int b) => a + b;\n    public static int Subtract(int a, int b) => a - b;\n}\n",
            ct).ConfigureAwait(false);

        await RunGitAsync(repoDir, ["init"], ct).ConfigureAwait(false);
        await RunGitAsync(repoDir, ["config", "user.email", "demo@example.invalid"], ct).ConfigureAwait(false);
        await RunGitAsync(repoDir, ["config", "user.name", "AgentSdk Demo"], ct).ConfigureAwait(false);
        await RunGitAsync(repoDir, ["add", "."], ct).ConfigureAwait(false);
        await RunGitAsync(repoDir, ["commit", "-m", "Seed demo workspace"], ct).ConfigureAwait(false);

        return root;
    }

    public static async Task<string> GetGitStatusAsync(string repoDir, CancellationToken ct)
    {
        string status = await RunGitAsync(repoDir, ["status", "--porcelain"], ct).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(status) ? "clean" : status.Trim();
    }

    public static async Task<string> GetGitDiffAsync(string repoDir, CancellationToken ct)
    {
        await RunGitAsync(repoDir, ["add", "-N", "."], ct).ConfigureAwait(false);
        return await RunGitAsync(repoDir, ["diff"], ct).ConfigureAwait(false);
    }

    public static async Task<IReadOnlyList<string>> GetChangedPathsAsync(string repoDir, CancellationToken ct)
    {
        string output = await RunGitAsync(repoDir, ["diff", "--name-only"], ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(output))
        {
            return [];
        }

        return
        [
            .. output
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
        ];
    }

    public static async Task<string> RunGitAsync(
        string workingDirectory,
        IReadOnlyList<string> args,
        CancellationToken ct)
    {
        ProcessStartInfo psi = new("git")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };

        foreach (string arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using Process process = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start git process.");

        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
        Task<string> stderrTask = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        string stdout = await stdoutTask.ConfigureAwait(false);
        string stderr = await stderrTask.ConfigureAwait(false);

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"git {string.Join(' ', args)} failed ({process.ExitCode}): {stderr.Trim()}");
        }

        return stdout;
    }

    public static void TryDeleteDirectory(string directoryPath)
    {
        try
        {
            if (Directory.Exists(directoryPath))
            {
                Directory.Delete(directoryPath, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort temp cleanup.
        }
    }
}
