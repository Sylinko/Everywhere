using System.Diagnostics;
using System.Text;

namespace Everywhere.Terminal.Tests;

/// <summary>
/// Verifies shell integration environment defaults, POSIX wrapper ordering,
/// and profile-override restoration produced by <see cref="ShellIntegrationScript"/>.
/// </summary>
public sealed class ShellIntegrationScriptTests
{
    private static readonly (string Key, string Value)[] ExpectedNonInteractiveVariables =
    [
        ("NO_COLOR", "1"),
        ("PAGER", "cat"),
        ("GIT_PAGER", "cat"),
        ("GH_PAGER", "cat"),
        ("MANPAGER", "cat"),
        ("GIT_TERMINAL_PROMPT", "0")
    ];

    [TestCase(ShellType.PowerShell)]
    [TestCase(ShellType.Bash)]
    [TestCase(ShellType.Zsh)]
    public void BuildEnvironmentVariables_AllShellTypes_DisablesInteractivePagersAndPrompts(ShellType shellType)
    {
        var environment = ShellIntegrationScript.BuildEnvironmentVariables(shellType, "nonce-value");

        using (Assert.EnterMultipleScope())
        {
            foreach (var (key, expectedValue) in ExpectedNonInteractiveVariables)
            {
                Assert.That(environment[key], Is.EqualTo(expectedValue));
            }
        }
    }

    [Test]
    public void BuildEnvironmentVariables_PosixWrappers_ExportNonInteractiveDefaultsAfterProfileAndIntegration()
    {
        _ = ShellIntegrationScript.BuildEnvironmentVariables(ShellType.Bash, "nonce-bash");
        var zshEnv = ShellIntegrationScript.BuildEnvironmentVariables(ShellType.Zsh, "nonce-zsh");

        var bashArgs = ShellIntegrationScript.BuildShellArgs(ShellType.Bash);
        var bashScriptPath = ShellIntegrationScript.EnsureBashScript();
        var zshScriptPath = ShellIntegrationScript.EnsureZshScript();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(bashArgs, Is.Not.Null.And.Length.EqualTo(2));
            Assert.That(bashScriptPath, Is.Not.Null);
            Assert.That(zshScriptPath, Is.Not.Null);
        }

        var bashWrapperPath = bashArgs![1];
        var zshWrapperPath = Path.Combine(zshEnv["ZDOTDIR"], ".zshrc");

        var bashWrapperContent = File.ReadAllText(bashWrapperPath);
        var zshWrapperContent = File.ReadAllText(zshWrapperPath);
        var bashScriptContent = File.ReadAllText(bashScriptPath!);
        var zshScriptContent = File.ReadAllText(zshScriptPath!);

        using (Assert.EnterMultipleScope())
        {
            AssertExportsAfterIntegration(bashWrapperContent, "shellIntegration.bash");
            AssertExportsAfterIntegration(zshWrapperContent, "shellIntegration.zsh");
            AssertContainsNonInteractiveExports(bashScriptContent);
            AssertContainsNonInteractiveExports(zshScriptContent);
        }
    }

    [Test]
    public async Task BashIntegration_WhenUserProfileOverridesPagers_PreservesUserProfileAndRestoresNonInteractiveDefaults()
    {
        var bashExecutable = FindBashExecutable();
        if (bashExecutable is null)
        {
            Assert.Ignore("No non-WSL bash executable is installed on this machine.");
            return;
        }

        var integrationScriptPath = ShellIntegrationScript.EnsureBashScript();
        Assert.That(integrationScriptPath, Is.Not.Null);

        var tempDirectory = Path.Combine(
            Path.GetTempPath(),
            "Everywhere.ShellIntegrationTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirectory);

        try
        {
            var userProfilePath = Path.Combine(tempDirectory, "user.bashrc");
            await File.WriteAllTextAsync(
                userProfilePath,
                string.Join(
                    '\n',
                    "export EVERYWHERE_TEST_USER_PROFILE=loaded",
                    "export NO_COLOR=0",
                    "export PAGER=less",
                    "export GIT_PAGER=less",
                    "export GH_PAGER=less",
                    "export MANPAGER=less",
                    "export GIT_TERMINAL_PROMPT=1",
                    string.Empty),
                new UTF8Encoding(false));

            var env = ShellIntegrationScript.BuildEnvironmentVariables(ShellType.Bash, "test-nonce");
            var command = BuildPosixVerificationCommand(userProfilePath, integrationScriptPath!);
            var arguments = OperatingSystem.IsWindows()
                ? new[] { "-o", "igncr", "-c", command }
                : new[] { "-c", command };

            var (exitCode, output, error) = await RunShellAsync(bashExecutable, arguments, env);

            Assert.That(exitCode, Is.Zero, $"Bash exited with {exitCode}: {error}");
            var observed = ParseKeyValueOutput(output);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(observed.GetValueOrDefault("EVERYWHERE_TEST_USER_PROFILE"), Is.EqualTo("loaded"));
                foreach (var (key, expectedValue) in ExpectedNonInteractiveVariables)
                {
                    Assert.That(observed.GetValueOrDefault(key), Is.EqualTo(expectedValue), $"Mismatch for {key}");
                }
            }
        }
        finally
        {
            if (Directory.Exists(tempDirectory))
            {
                Directory.Delete(tempDirectory, recursive: true);
            }
        }
    }

    [Test]
    [Platform("Linux,MacOsX")]
    public async Task ZshIntegration_WhenUserProfileOverridesPagers_PreservesUserProfileAndRestoresNonInteractiveDefaults()
    {
        var zshExecutable = FindUnixExecutable("zsh");
        if (zshExecutable is null)
        {
            Assert.Ignore("No zsh executable is installed on this machine.");
            return;
        }

        var integrationScriptPath = ShellIntegrationScript.EnsureZshScript();
        Assert.That(integrationScriptPath, Is.Not.Null);

        var tempDirectory = Path.Combine(
            Path.GetTempPath(),
            "Everywhere.ShellIntegrationTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirectory);

        try
        {
            var userProfilePath = Path.Combine(tempDirectory, "user.zshrc");
            await File.WriteAllTextAsync(
                userProfilePath,
                string.Join(
                    '\n',
                    "export EVERYWHERE_TEST_USER_PROFILE=loaded",
                    "export NO_COLOR=0",
                    "export PAGER=less",
                    "export GIT_PAGER=less",
                    "export GH_PAGER=less",
                    "export MANPAGER=less",
                    "export GIT_TERMINAL_PROMPT=1",
                    string.Empty),
                new UTF8Encoding(false));

            var env = ShellIntegrationScript.BuildEnvironmentVariables(ShellType.Zsh, "test-nonce");
            var command = BuildPosixVerificationCommand(userProfilePath, integrationScriptPath!);
            var (exitCode, output, error) = await RunShellAsync(zshExecutable, ["-c", command], env);

            Assert.That(exitCode, Is.Zero, $"Zsh exited with {exitCode}: {error}");
            var observed = ParseKeyValueOutput(output);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(observed.GetValueOrDefault("EVERYWHERE_TEST_USER_PROFILE"), Is.EqualTo("loaded"));
                foreach (var (key, expectedValue) in ExpectedNonInteractiveVariables)
                {
                    Assert.That(observed.GetValueOrDefault(key), Is.EqualTo(expectedValue), $"Mismatch for {key}");
                }
            }
        }
        finally
        {
            if (Directory.Exists(tempDirectory))
            {
                Directory.Delete(tempDirectory, recursive: true);
            }
        }
    }

    private static void AssertContainsNonInteractiveExports(string content)
    {
        foreach (var (key, value) in ExpectedNonInteractiveVariables)
        {
            Assert.That(content, Does.Contain($"export {key}={value}"));
        }
    }

    private static void AssertExportsAfterIntegration(string wrapperContent, string integrationScriptName)
    {
        var sourceIndex = wrapperContent.IndexOf(integrationScriptName, StringComparison.Ordinal);
        Assert.That(sourceIndex, Is.GreaterThanOrEqualTo(0), $"Missing reference to '{integrationScriptName}' in wrapper.");

        foreach (var (key, value) in ExpectedNonInteractiveVariables)
        {
            var exportLine = $"export {key}={value}";
            var exportIndex = wrapperContent.IndexOf(exportLine, StringComparison.Ordinal);
            Assert.That(exportIndex, Is.GreaterThan(sourceIndex), $"Expected '{exportLine}' after '{integrationScriptName}'.");
        }
    }

    private static string BuildPosixVerificationCommand(string userProfilePath, string integrationScriptPath)
    {
        var normalizedProfile = userProfilePath.Replace('\\', '/').Replace("'", "'\\''");
        var normalizedIntegration = integrationScriptPath.Replace('\\', '/').Replace("'", "'\\''");
        return "__everywhere_test_report() { " +
            "printf '\\nEVERYWHERE_TEST_USER_PROFILE=%s\\nNO_COLOR=%s\\nPAGER=%s\\nGIT_PAGER=%s\\nGH_PAGER=%s\\nMANPAGER=%s\\nGIT_TERMINAL_PROMPT=%s\\n' " +
            "\"$EVERYWHERE_TEST_USER_PROFILE\" \"$NO_COLOR\" \"$PAGER\" \"$GIT_PAGER\" \"$GH_PAGER\" \"$MANPAGER\" \"$GIT_TERMINAL_PROMPT\"; " +
            "}; " +
            $"source '{normalizedProfile}'; source '{normalizedIntegration}'; __everywhere_test_report";
    }

    private static async Task<(int ExitCode, string Output, string Error)> RunShellAsync(
        string executable,
        IEnumerable<string> arguments,
        IReadOnlyDictionary<string, string> environment)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }
        foreach (var (key, value) in environment)
        {
            startInfo.Environment[key] = value;
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Failed to start shell '{executable}'.");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var outputTask = process.StandardOutput.ReadToEndAsync(cts.Token);
        var errorTask = process.StandardError.ReadToEndAsync(cts.Token);
        await process.WaitForExitAsync(cts.Token);

        return (process.ExitCode, await outputTask, await errorTask);
    }

    private static Dictionary<string, string> ParseKeyValueOutput(string output)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var rawLine in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var separatorIndex = rawLine.IndexOf('=');
            if (separatorIndex <= 0) continue;
            result[rawLine[..separatorIndex]] = rawLine[(separatorIndex + 1)..];
        }

        return result;
    }

    private static string? FindBashExecutable()
    {
        if (!OperatingSystem.IsWindows())
        {
            return FindUnixExecutable("bash");
        }

        string[] candidates =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "bin", "bash.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "usr", "bin", "bash.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Git", "bin", "bash.exe")
        ];
        return candidates.FirstOrDefault(File.Exists);
    }

    private static string? FindUnixExecutable(string executableName)
    {
        string[] standardPaths = [$"/bin/{executableName}", $"/usr/bin/{executableName}", $"/usr/local/bin/{executableName}"];
        if (standardPaths.FirstOrDefault(File.Exists) is { } standard)
        {
            return standard;
        }

        var pathValue = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathValue)) return null;

        return pathValue
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(directory => Path.Combine(directory.Trim(), executableName))
            .FirstOrDefault(File.Exists);
    }
}
