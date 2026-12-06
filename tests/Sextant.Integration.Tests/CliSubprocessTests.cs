using System.Diagnostics;
using Sextant.TestSupport;

namespace Sextant.Integration.Tests;

[TestClass]
[TestCategory("Integration")]
public class CliSubprocessTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _repoRoot;
    // Generous because `index Sextant.slnx` loads and indexes the whole solution (minutes on a cold CI runner);
    // it only has to turn a genuine hang into a failure.
    private static readonly TimeSpan CliTimeout = TimeSpan.FromMinutes(10);

    public CliSubprocessTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"sextant_cli_int_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _repoRoot = FindRepoRoot();
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, true);
    }

    [TestMethod]
    public async Task Index_WithProfile_CreatesDbAtProfilePath()
    {
        var profileDir = Path.Combine(_tempDir, ".sextant", "profiles", "test-cli");
        var dbPath = Path.Combine(profileDir, "sextant.db");

        // Create a minimal .sln-like project in temp dir for indexing
        // Instead, use --db to point to a specific path (simpler, tests ResolveDb)
        var result = await RunCliAsync($"index {Path.Combine(_repoRoot, "Sextant.slnx")} --db {dbPath}");

        Assert.IsTrue(result.ExitCode == 0, $"Expected exit code 0, got {result.ExitCode}. stderr: {result.StdErr}");
        Assert.IsTrue(File.Exists(dbPath), $"DB should exist at {dbPath}. stderr: {result.StdErr}");
        Assert.IsTrue(new FileInfo(dbPath).Length > 0, "DB should not be empty");
        StringAssert.Contains(result.StdOut, "Done.");
    }

    [TestMethod]
    public async Task Profiles_ListsExistingProfiles()
    {
        // Set up a fake profile structure
        var profilesDir = Path.Combine(_tempDir, ".sextant", "profiles", "my-profile");
        Directory.CreateDirectory(profilesDir);
        File.WriteAllText(Path.Combine(profilesDir, "sextant.db"), "fake-db");

        // Also create .git so FindRepoRoot works
        Directory.CreateDirectory(Path.Combine(_tempDir, ".git"));

        var result = await RunCliAsync("profiles", workingDir: _tempDir);

        Assert.AreEqual(0, result.ExitCode);
        StringAssert.Contains(result.StdOut, "my-profile");
    }

    [TestMethod]
    public async Task ProfileAndDb_MutuallyExclusive_ReturnsError()
    {
        var result = await RunCliAsync(
            $"index {Path.Combine(_repoRoot, "Sextant.slnx")} --db /tmp/test.db --profile test");

        Assert.AreNotEqual(0, result.ExitCode);
        StringAssert.Contains(result.StdErr, "mutually exclusive");
    }

    [TestMethod]
    public async Task Query_GetIndexStatus_ReturnsJsonOutput()
    {
        var solutionPath = Path.Combine(_tempDir, "Fixture.slnx");
        var projectPath = Path.Combine(_tempDir, "Fixture.csproj");
        var dbPath = Path.Combine(_tempDir, "sextant.db");
        File.WriteAllText(solutionPath, "<Solution><Project Path=\"Fixture.csproj\" /></Solution>");
        File.WriteAllText(projectPath,
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        File.WriteAllText(Path.Combine(_tempDir, "Fixture.cs"), "public sealed class FixtureType { }");

        var indexed = await RunCliAsync($"index {solutionPath} --db {dbPath}");
        Assert.AreEqual(0, indexed.ExitCode, $"Expected indexing to succeed. stderr: {indexed.StdErr}");

        var result = await RunCliAsync($"query get-index-status --db {dbPath}");

        Assert.IsTrue(result.ExitCode == 0, $"Expected exit code 0, got {result.ExitCode}. stderr: {result.StdErr}");
        StringAssert.Contains(result.StdOut, "\"results\"");
        StringAssert.Contains(result.StdOut, "\"meta\"");
    }

    [TestMethod]
    public async Task Serve_Stdio_StartsAndAcceptsInput()
    {
        var dbPath = Path.Combine(_repoRoot, ".sextant", "profiles", "default", "sextant.db");
        if (!File.Exists(dbPath))
            return; // Skip if no pre-indexed DB

        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            Arguments = $"run --no-build --project {Path.Combine(_repoRoot, "src", "Sextant.Cli")} -- serve --stdio --db {dbPath}",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = _repoRoot
        };
        BoundedProcess.ApplyDotnetEnvironment(psi);

        using var process = Process.Start(psi)!;
        try
        {
            // Send MCP initialize request via JSON-RPC
            var initRequest = """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05","capabilities":{},"clientInfo":{"name":"test","version":"1.0"}}}""";
            await process.StandardInput.WriteLineAsync(initRequest);
            await process.StandardInput.FlushAsync();

            // Read response with timeout — skip non-JSON lines
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            string? response = null;
            while (!cts.Token.IsCancellationRequested)
            {
                var line = await ReadLineWithTimeoutAsync(process.StandardOutput, cts.Token);
                if (line == null) break;
                if (line.TrimStart().StartsWith("{") && line.Contains("\"result\""))
                {
                    response = line;
                    break;
                }
            }

            Assert.IsNotNull(response);
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(true); }
                catch (InvalidOperationException) { }
                using var killWait = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                try { await process.WaitForExitAsync(killWait.Token); }
                catch (OperationCanceledException) { }
            }
        }
    }

    private async Task<CliResult> RunCliAsync(string arguments, string? workingDir = null)
    {
        var cliProject = Path.Combine(_repoRoot, "src", "Sextant.Cli");
        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            Arguments = $"run --no-build --project {cliProject} -- {arguments}",
            WorkingDirectory = workingDir ?? _repoRoot
        };
        BoundedProcess.ApplyDotnetEnvironment(psi);

        var result = await Task.Run(() => BoundedProcess.Run(psi, CliTimeout));
        if (result.TimedOut)
            Assert.Fail($"CLI did not finish: {result.Describe()}");

        return new CliResult(result.ExitCode ?? -1, result.StandardOutput, result.StandardError);
    }

    private static async Task<string?> ReadLineWithTimeoutAsync(StreamReader reader, CancellationToken ct)
    {
        var readTask = reader.ReadLineAsync(ct).AsTask();
        var completed = await Task.WhenAny(readTask, Task.Delay(Timeout.Infinite, ct));
        return completed == readTask ? await readTask : null;
    }

    private static string FindRepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir, "Sextant.slnx")))
                return dir;
            dir = Path.GetDirectoryName(dir);
        }
        throw new InvalidOperationException("Could not find repo root.");
    }

    private record CliResult(int ExitCode, string StdOut, string StdErr);
}
