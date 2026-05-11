// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using Microsoft.NET.TestFramework.Commands;

namespace Microsoft.DotNet.Format.IntegrationTests;

/// <summary>
/// Base class for dotnet-format integration tests. Each derived class targets a specific
/// repository and gets its own clone+restore lifecycle via <see cref="IAsyncLifetime"/>.
/// Two test methods (workspace format and folder format) are inherited automatically.
/// </summary>
public abstract class FormatIntegrationTestBase : IAsyncLifetime
{
    private readonly ITestOutputHelper _output;
    private string? _repoPath;

    /// <summary>The full GitHub URL of the repository (e.g. "https://github.com/dotnet/sdk").</summary>
    protected abstract string RepoUrl { get; }

    /// <summary>The commit SHA to test against.</summary>
    protected abstract string Sha { get; }

    /// <summary>The solution/slnf/slnx file name to format (e.g. "sdk.slnx").</summary>
    protected abstract string TargetSolution { get; }

    /// <summary>Short display name for the repo (e.g. "sdk"). Used for filtering and logging.</summary>
    protected abstract string RepoName { get; }

    /// <summary>
    /// When true, this test runs during PR validation. When false, it only runs in full CI.
    /// Override in derived classes to include a repo in PR runs.
    /// </summary>
    protected virtual bool RunInPRValidation => false;

    /// <summary>
    /// When true (default), restore uses the repo's own build script (eng/build.sh or eng/Build.ps1)
    /// which installs the correct SDK version and performs an Arcade-level restore.
    /// When false, restore uses the SDK under test's "dotnet restore" directly.
    /// Override to false for repos that don't use Arcade (e.g. project-system).
    /// </summary>
    protected virtual bool UseRepoBuildScript => true;

    protected FormatIntegrationTestBase(ITestOutputHelper output)
    {
        _output = output;
    }

    public ValueTask InitializeAsync()
    {
        SkipIfExcluded();

        _repoPath = Path.Combine(Path.GetTempPath(), "dotnet-format-tests", RepoName);

        if (Directory.Exists(_repoPath))
        {
            Directory.Delete(_repoPath, recursive: true);
        }

        Directory.CreateDirectory(_repoPath);
        CloneRepo();
        Restore();

        return default;
    }

    public ValueTask DisposeAsync()
    {
        // Clone is cleaned up at the start of the next run in InitializeAsync.
        return default;
    }

    [Fact]
    public void FormatWorkspace()
    {
        SkipIfExcluded();

        var solutionPath = FindSolution();
        _output.WriteLine($"Formatting workspace: {solutionPath}");

        var result = new DotnetCommand(_output, "format", solutionPath, "--no-restore", "--verify-no-changes", "-v", "diag")
            .WithWorkingDirectory(_repoPath!)
            .Execute();

        // Exit code 0 = no changes needed, 2 = format differences found (expected for external repos).
        // Any other exit code is an actual failure.
        Assert.True(result.ExitCode == 0 || result.ExitCode == 2,
            $"dotnet format exited with unexpected code {result.ExitCode}.\n{result.StdErr}");
    }

    [Fact]
    public void FormatFolder()
    {
        SkipIfExcluded();

        _output.WriteLine($"Formatting folder: {_repoPath}");

        var result = new DotnetCommand(_output, "format", "whitespace", _repoPath!, "--folder", "--verify-no-changes", "-v", "diag")
            .WithWorkingDirectory(_repoPath!)
            .Execute();

        Assert.True(result.ExitCode == 0 || result.ExitCode == 2,
            $"dotnet format exited with unexpected code {result.ExitCode}.\n{result.StdErr}");
    }

    /// <summary>
    /// Skips the test if it should not run in the current environment.
    /// Rules:
    ///   - In Helix (HELIX_WORKITEM_UPLOAD_ROOT is set):
    ///       - Only run on Linux.
    ///       - If DOTNET_SDK_PR_VALIDATION is "true", only run tests with RunInPRValidation=true.
    ///   - Locally: always run (all repos, all platforms).
    /// </summary>
    private void SkipIfExcluded()
    {
        var isHelix = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("HELIX_WORKITEM_UPLOAD_ROOT"));

        if (isHelix)
        {
            if (!OperatingSystem.IsLinux())
            {
                Assert.Skip("Format integration tests only run on Linux in CI.");
            }

            var isPR = string.Equals(Environment.GetEnvironmentVariable("DOTNET_SDK_PR_VALIDATION"), "true", StringComparison.OrdinalIgnoreCase);
            if (isPR && !RunInPRValidation)
            {
                Assert.Skip($"Skipped in PR validation: {RepoName} does not have RunInPRValidation=true.");
            }
        }
    }

    private void CloneRepo()
    {
        _output.WriteLine($"Cloning {RepoUrl} at {Sha}...");
        var sw = Stopwatch.StartNew();

        RunProcess("git", "init");
        RunProcess("git", $"remote add origin {RepoUrl}");
        RunProcess("git", $"fetch --progress --no-tags --depth=1 origin {Sha}");
        RunProcess("git", $"checkout {Sha}");

        sw.Stop();
        _output.WriteLine($"Clone completed in {sw.Elapsed:hh\\:mm\\:ss\\.ff}");
    }

    private void Restore()
    {
        var sw = Stopwatch.StartNew();

        if (UseRepoBuildScript)
        {
            RestoreWithBuildScript();
        }
        else
        {
            RestoreWithDotnet();
        }

        sw.Stop();
        _output.WriteLine($"Restore completed in {sw.Elapsed:hh\\:mm\\:ss\\.ff}");
    }

    /// <summary>
    /// Restores using the repo's Arcade build script, which installs the correct SDK
    /// version from global.json and performs an Arcade-level restore.
    /// </summary>
    private void RestoreWithBuildScript()
    {
        string scriptPath;
        string fileName;
        string arguments;

        if (OperatingSystem.IsWindows())
        {
            // Prefer eng/Build.ps1, fall back to eng/common/Build.ps1
            var engBuild = Path.Combine(_repoPath!, "eng", "Build.ps1");
            var commonBuild = Path.Combine(_repoPath!, "eng", "common", "Build.ps1");

            scriptPath = File.Exists(engBuild) ? engBuild : commonBuild;
            fileName = "powershell";
            arguments = $"-ExecutionPolicy ByPass -NoProfile -File \"{scriptPath}\" -restore";
        }
        else
        {
            var engBuild = Path.Combine(_repoPath!, "eng", "build.sh");
            var commonBuild = Path.Combine(_repoPath!, "eng", "common", "build.sh");

            scriptPath = File.Exists(engBuild) ? engBuild : commonBuild;
            fileName = "bash";
            arguments = $"{scriptPath} --restore";
        }

        if (!File.Exists(scriptPath))
        {
            _output.WriteLine($"Build script not found at {scriptPath}, falling back to dotnet restore.");
            RestoreWithDotnet();
            return;
        }

        _output.WriteLine($"Restoring with build script: {scriptPath}");
        RunProcess(fileName, arguments);
    }

    /// <summary>
    /// Restores using the SDK under test's "dotnet restore" command directly.
    /// Used for repos that don't use Arcade infrastructure.
    /// </summary>
    private void RestoreWithDotnet()
    {
        var solutionPath = FindSolution();
        _output.WriteLine($"Restoring {solutionPath} with dotnet restore...");

        new DotnetRestoreCommand(_output, solutionPath)
            .WithWorkingDirectory(_repoPath!)
            .Execute("--property:NuGetAudit=false")
            .Should()
            .Pass();
    }

    private void RunProcess(string fileName, string arguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            WorkingDirectory = _repoPath!,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();

        if (process.ExitCode != 0)
        {
            _output.WriteLine(stdout);
            _output.WriteLine(stderr);
            throw new InvalidOperationException($"'{fileName} {arguments}' failed with exit code {process.ExitCode}");
        }
    }

    private string FindSolution()
    {
        var matches = Directory.GetFiles(_repoPath!, TargetSolution, SearchOption.AllDirectories);
        Assert.True(matches.Length > 0,
            $"Target solution '{TargetSolution}' not found under {_repoPath}");

        return matches[0];
    }
}
