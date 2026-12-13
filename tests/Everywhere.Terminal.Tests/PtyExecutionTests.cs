using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Porta.Pty;
using Serilog;
using Serilog.Core;
using ILogger = Microsoft.Extensions.Logging.ILogger;

namespace Everywhere.Terminal.Tests;

/// <summary>
/// Integration tests for PTY execution strategies (Rich and None) and real shell command execution.
/// Uses real PTY processes for NoneExecuteStrategy tests and simulated PTY output for RichExecuteStrategy tests.
/// </summary>
[TestFixture]
public class PtyExecutionTests
{
    public enum ShellExecutionScenario
    {
        SingleLine,
        MultiLine,
        EscapedLogicalSingleLine,
    }

    private ILogger _logger = NullLogger.Instance;
    private Logger? _serilogLogger;

    [OneTimeSetUp]
    public void SetupLogger()
    {
        _serilogLogger = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .WriteTo.Console(
                outputTemplate: "[{Timestamp:HH:mm:ss.fff}][{Level:u3}] {Message:lj}{NewLine}{Exception}")
            .CreateLogger();

        var loggerFactory = LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Debug);
            builder.AddSerilog(_serilogLogger);
        });

        _logger = loggerFactory.CreateLogger<PtyExecutionTests>();
    }

    [OneTimeTearDown]
    public void TearDownLogger()
    {
        _serilogLogger?.Dispose();
    }

    #region Shell Detection Helpers

    /// <summary>
    /// Detect the default shell for the current platform.
    /// </summary>
    private static (string ShellPath, ShellType Type) DetectPlatformShell()
    {
        if (OperatingSystem.IsWindows())
        {
            // Try pwsh first, fall back to PowerShell
            var pwsh = FindInPath("pwsh.exe") ?? FindInPath("pwsh");
            if (pwsh is not null) return (pwsh, ShellType.PowerShell);

            var powershell = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                @"WindowsPowerShell\v1.0\powershell.exe");
            return File.Exists(powershell) ? (powershell, ShellType.PowerShell) : ("powershell", ShellType.PowerShell);
        }

        if (OperatingSystem.IsMacOS())
        {
            return ("/bin/zsh", ShellType.Zsh);
        }

        return ("/bin/bash", ShellType.Bash);
    }

    private static string? FindInPath(string fileName)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathEnv)) return null;

        foreach (var path in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var fullPath = Path.Combine(path.Trim(), fileName);
                if (File.Exists(fullPath)) return fullPath;
            }
            catch
            {
                // Ignore
            }
        }
        return null;
    }

    /// <summary>
    /// Build minimal PTY options for testing (without shell integration scripts).
    /// </summary>
    private static PtyOptions BuildTestPtyOptions(string shellPath, ShellType shellType, string? cwd = null)
    {
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["NO_COLOR"] = "1",
            ["TERM"] = "xterm-256color",
        };

        // On Windows, ensure PATH is set
        if (OperatingSystem.IsWindows())
        {
            var machinePath = Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine);
            var userPath = Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User);
            var processPath = Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Process);
            var combined = string.Join(
                Path.PathSeparator,
                new[] { machinePath, userPath, processPath }.Where(s => !string.IsNullOrEmpty(s)));
            if (!string.IsNullOrEmpty(combined))
                environment["PATH"] = combined;
        }

        string[] args;
        switch (shellType)
        {
            case ShellType.PowerShell:
                args = ["-NoProfile", "-NoLogo"];
                break;
            case ShellType.Zsh:
                args = [];
                environment["HISTFILE"] = "/dev/null";
                break;
            case ShellType.Bash:
                args = ["--norc", "--noprofile"];
                environment["HISTFILE"] = "/dev/null";
                break;
            default:
                args = [];
                break;
        }

        return new PtyOptions
        {
            Name = "Everywhere-Test",
            Cols = TerminalDimensions.Default.Columns,
            Rows = TerminalDimensions.Default.Rows,
            Cwd = cwd ?? Directory.GetCurrentDirectory(),
            App = shellPath,
            CommandLine = args,
            VerbatimCommandLine = true,
            Environment = environment,
        };
    }

    /// <summary>
    /// Build PTY options that load the real OSC 633 shell integration script.
    /// </summary>
    private static PtyOptions BuildShellIntegrationPtyOptions(string shellPath, ShellType shellType, string? cwd = null)
    {
        var shellArgs = ShellIntegrationScript.BuildShellArgs(shellType, shellPath)
            ?? throw new AssertionException($"Shell integration script is not available for {shellType}");

        var nonce = Guid.NewGuid().ToString("N")[..16];
        var environment = ShellIntegrationScript.BuildEnvironmentVariables(shellType, nonce);
        var processPath = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(processPath))
        {
            environment["PATH"] = processPath;
        }

        return new PtyOptions
        {
            Name = "Everywhere-Rich-Test",
            Cols = TerminalDimensions.Default.Columns,
            Rows = TerminalDimensions.Default.Rows,
            Cwd = cwd ?? Directory.GetCurrentDirectory(),
            App = shellPath,
            CommandLine = shellArgs,
            VerbatimCommandLine = true,
            Environment = environment,
        };
    }

    private static IEnumerable<TestCaseData> ShellExecutionScenarios()
    {
        yield return new TestCaseData(ShellExecutionScenario.SingleLine);
        yield return new TestCaseData(ShellExecutionScenario.MultiLine);
        yield return new TestCaseData(ShellExecutionScenario.EscapedLogicalSingleLine);
    }

    private static (string Script, bool IsMultiline, string[] ExpectedOutput) BuildScenarioScript(
        ShellType shellType,
        ShellExecutionScenario scenario,
        string prefix)
    {
        return (shellType, scenario) switch
        {
            (ShellType.PowerShell, ShellExecutionScenario.SingleLine) => (
                $"Write-Host \"{prefix}_SINGLE\"",
                false,
                [$"{prefix}_SINGLE"]),

            (ShellType.PowerShell, ShellExecutionScenario.MultiLine) => (
                $"Write-Host \"{prefix}_MULTI_A\"\nWrite-Host \"{prefix}_MULTI_B\"",
                true,
                [$"{prefix}_MULTI_A", $"{prefix}_MULTI_B"]),

            (ShellType.PowerShell, ShellExecutionScenario.EscapedLogicalSingleLine) => (
                $"Write-Host \"{prefix}_CONT_A\" `\n\"{prefix}_CONT_B\"",
                OutputCleaner.IsMultilineCommand($"Write-Host \"{prefix}_CONT_A\" `\n\"{prefix}_CONT_B\"", shellType),
                [$"{prefix}_CONT_A", $"{prefix}_CONT_B"]),

            (_, ShellExecutionScenario.SingleLine) => (
                $"printf '%s\\n' '{prefix}_SINGLE'",
                false,
                [$"{prefix}_SINGLE"]),

            (_, ShellExecutionScenario.MultiLine) => (
                $"printf '%s\\n' '{prefix}_MULTI_A'\nprintf '%s\\n' '{prefix}_MULTI_B'",
                true,
                [$"{prefix}_MULTI_A", $"{prefix}_MULTI_B"]),

            (_, ShellExecutionScenario.EscapedLogicalSingleLine) => (
                $"printf '%s %s\\n' '{prefix}_CONT_A' \\\n'{prefix}_CONT_B'",
                OutputCleaner.IsMultilineCommand($"printf '%s %s\\n' '{prefix}_CONT_A' \\\n'{prefix}_CONT_B'", shellType),
                [$"{prefix}_CONT_A", $"{prefix}_CONT_B"]),

            _ => throw new ArgumentOutOfRangeException(nameof(scenario), $"Unhandled scenario {scenario} for shell {shellType}")
        };
    }

    private static void AssertContainsExpectedOutput(string output, IReadOnlyList<string> expectedOutput)
    {
        foreach (var expected in expectedOutput)
        {
            Assert.That(
                output,
                Does.Contain(expected),
                $"Expected output to contain '{expected}'. Actual output:\n{output}");
        }
    }

    #endregion

    #region NoneExecuteStrategy — Real PTY Tests

    [Test]
    public async Task NoneStrategy_SingleLineCommand_Echo()
    {
        var (shellPath, shellType) = DetectPlatformShell();
        _logger.LogInformation("Testing single-line command on {Shell} ({ShellType})", shellPath, shellType);

        var options = BuildTestPtyOptions(shellPath, shellType);
        using var pty = await PtyProvider.SpawnAsync(options, CancellationToken.None);
        var session = TerminalSession.FromPtyOptions(pty, options);

        var strategy = new NoneExecuteStrategy(_logger);
        var script = shellType == ShellType.PowerShell ? "Write-Host \"HELLO_PTY_TEST\"" : "echo \"HELLO_PTY_TEST\"";

        var result = await ExecuteSingleRunAsync(strategy, 
            session,
            script: script,
            shellType,
            timeout: TimeSpan.FromSeconds(15),
            cancellationToken: CancellationToken.None);

        _logger.LogInformation("Output: {Output}", result.OutputText);
        _logger.LogInformation("ExitCode: {ExitCode}", result.ExitCode);

        Assert.That(
            result.OutputText,
            Does.Contain("HELLO_PTY_TEST"),
            $"Expected output to contain 'HELLO_PTY_TEST'. Actual output:\n{result.OutputText}");
    }

    [Test]
    public async Task NoneStrategy_MultiLineCommand()
    {
        var (shellPath, shellType) = DetectPlatformShell();
        _logger.LogInformation("Testing multi-line command on {Shell} ({ShellType})", shellPath, shellType);

        var options = BuildTestPtyOptions(shellPath, shellType);
        using var pty = await PtyProvider.SpawnAsync(options, CancellationToken.None);
        var session = TerminalSession.FromPtyOptions(pty, options);

        var strategy = new NoneExecuteStrategy(_logger);
        string script;
        if (shellType == ShellType.PowerShell)
        {
            script = "Write-Host \"LINE_A\"\nWrite-Host \"LINE_B\"";
        }
        else
        {
            script = "echo \"LINE_A\"\necho \"LINE_B\"";
        }

        var result = await ExecuteSingleRunAsync(strategy, 
            session,
            script: script,
            shellType,
            timeout: TimeSpan.FromSeconds(15),
            cancellationToken: CancellationToken.None);

        _logger.LogInformation("Output: {Output}", result.OutputText);

        Assert.That(
            result.OutputText,
            Does.Contain("LINE_A"),
            $"Expected output to contain 'LINE_A'. Actual output:\n{result.OutputText}");
        Assert.That(
            result.OutputText,
            Does.Contain("LINE_B"),
            $"Expected output to contain 'LINE_B'. Actual output:\n{result.OutputText}");
    }

    [Test]
    public async Task NoneStrategy_EmptyOutputCommand()
    {
        var (shellPath, shellType) = DetectPlatformShell();
        _logger.LogInformation("Testing empty output command on {Shell} ({ShellType})", shellPath, shellType);

        var options = BuildTestPtyOptions(shellPath, shellType);
        using var pty = await PtyProvider.SpawnAsync(options, CancellationToken.None);
        var session = TerminalSession.FromPtyOptions(pty, options);

        var strategy = new NoneExecuteStrategy(_logger);
        // Use a command that genuinely produces no output
        // $null works in PowerShell but can be corrupted by stray control chars;
        // [void]0 is more robust as it's a pure expression with no side effects.
        var script = shellType == ShellType.PowerShell ? "[void]0" : "true";

        var result = await ExecuteSingleRunAsync(strategy, 
            session,
            script: script,
            shellType,
            timeout: TimeSpan.FromSeconds(15),
            cancellationToken: CancellationToken.None);

        _logger.LogInformation("Output length: {Length}, Output: '{Output}'", result.OutputText.Length, result.OutputText);

        Assert.That(result.OutputText, Does.Contain(script), "None mode keeps command echo instead of cleaning output.");
        Assert.That(result.ExitCode, Is.Null);
    }

    [Test]
    public async Task NoneStrategy_SpecialCharacters()
    {
        var (shellPath, shellType) = DetectPlatformShell();
        _logger.LogInformation("Testing special characters on {Shell} ({ShellType})", shellPath, shellType);

        var options = BuildTestPtyOptions(shellPath, shellType);
        using var pty = await PtyProvider.SpawnAsync(options, CancellationToken.None);
        var session = TerminalSession.FromPtyOptions(pty, options);

        var strategy = new NoneExecuteStrategy(_logger);
        // Use a unique marker to identify our output
        var script = shellType == ShellType.PowerShell ? "Write-Host \"SPECIAL_$HOME_TEST\"" : "echo \"SPECIAL_$HOME_TEST\"";

        var result = await ExecuteSingleRunAsync(strategy, 
            session,
            script: script,
            shellType,
            timeout: TimeSpan.FromSeconds(15),
            cancellationToken: CancellationToken.None);

        _logger.LogInformation("Output: {Output}", result.OutputText);

        // The $HOME part may or may not be expanded depending on quoting, but our marker should be there
        Assert.That(
            result.OutputText,
            Does.Contain("SPECIAL_"),
            $"Expected output to contain 'SPECIAL_'. Actual output:\n{result.OutputText}");
    }

    [Test]
    public async Task NoneStrategy_Timeout_GracefulHandling()
    {
        var (shellPath, shellType) = DetectPlatformShell();
        _logger.LogInformation("Testing timeout on {Shell} ({ShellType})", shellPath, shellType);

        var options = BuildTestPtyOptions(shellPath, shellType);
        using var pty = await PtyProvider.SpawnAsync(options, CancellationToken.None);
        var session = TerminalSession.FromPtyOptions(pty, options);

        var strategy = new NoneExecuteStrategy(_logger);
        var script = shellType == ShellType.PowerShell ? "Start-Sleep -Seconds 60" : "sleep 60";

        // Use a very short timeout
        var result = await ExecuteSingleRunAsync(strategy, 
            session,
            script: script,
            shellType,
            timeout: TimeSpan.FromSeconds(3),
            cancellationToken: CancellationToken.None);

        _logger.LogInformation("Output after timeout: '{Output}'", result.OutputText);

        // Should not throw — just return whatever was captured
        Assert.Pass("Timeout handled gracefully");
    }

    [Test]
    public async Task NoneStrategy_MultilineHeredoc_Bash()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("Heredoc test is only applicable on Unix shells");
            return;
        }

        var (shellPath, shellType) = DetectPlatformShell();
        _logger.LogInformation("Testing heredoc on {Shell} ({ShellType})", shellPath, shellType);

        var options = BuildTestPtyOptions(shellPath, shellType);
        using var pty = await PtyProvider.SpawnAsync(options, CancellationToken.None);
        var session = TerminalSession.FromPtyOptions(pty, options);

        var strategy = new NoneExecuteStrategy(_logger);
        var script = "cat <<'EOF'\nHEREDOC_LINE_1\nHEREDOC_LINE_2\nEOF";

        var result = await ExecuteSingleRunAsync(strategy, 
            session,
            script: script,
            shellType,
            timeout: TimeSpan.FromSeconds(15),
            cancellationToken: CancellationToken.None);

        _logger.LogInformation("Output: {Output}", result.OutputText);

        Assert.That(
            result.OutputText,
            Does.Contain("HEREDOC_LINE_1"),
            $"Expected output to contain 'HEREDOC_LINE_1'. Actual output:\n{result.OutputText}");
        Assert.That(
            result.OutputText,
            Does.Contain("HEREDOC_LINE_2"),
            $"Expected output to contain 'HEREDOC_LINE_2'. Actual output:\n{result.OutputText}");
    }

    [TestCaseSource(nameof(ShellExecutionScenarios))]
    public async Task NoneStrategy_CurrentPlatform_ExecutesScenario(ShellExecutionScenario scenario)
    {
        var (shellPath, shellType) = DetectPlatformShell();
        var (script, isMultiline, expectedOutput) = BuildScenarioScript(shellType, scenario, "NONE_REAL");

        _logger.LogInformation(
            "Testing None scenario {Scenario} on {Shell} ({ShellType}), isMultiline={IsMultiline}",
            scenario,
            shellPath,
            shellType,
            isMultiline);

        var options = BuildTestPtyOptions(shellPath, shellType);
        using var pty = await PtyProvider.SpawnAsync(options, CancellationToken.None);
        var session = TerminalSession.FromPtyOptions(pty, options);

        var strategy = new NoneExecuteStrategy(_logger);
        var result = await ExecuteSingleRunAsync(strategy, session, script, shellType, TimeSpan.FromSeconds(20), CancellationToken.None);

        _logger.LogInformation("[None {Scenario}] Output: {Output}", scenario, result.OutputText);
        AssertContainsExpectedOutput(result.OutputText, expectedOutput);
    }

    #endregion

    #region RichExecuteStrategy — Real Shell Integration Tests

    [TestCaseSource(nameof(ShellExecutionScenarios))]
    public async Task RichStrategy_CurrentPlatform_WithShellIntegration_ExecutesScenario(ShellExecutionScenario scenario)
    {
        var (shellPath, shellType) = DetectPlatformShell();
        var (script, isMultiline, expectedOutput) = BuildScenarioScript(shellType, scenario, "RICH_REAL");

        _logger.LogInformation(
            "Testing Rich scenario {Scenario} on {Shell} ({ShellType}), isMultiline={IsMultiline}",
            scenario,
            shellPath,
            shellType,
            isMultiline);

        var options = BuildShellIntegrationPtyOptions(shellPath, shellType);
        using var pty = await PtyProvider.SpawnAsync(options, CancellationToken.None);
        var session = TerminalSession.FromPtyOptions(pty, options);

        var strategy = await ExecuteStrategy.DetectStrategyAsync(session, shellType, _logger, CancellationToken.None);
        Assert.That(
            strategy,
            Is.TypeOf<RichExecuteStrategy>(),
            $"Expected shell integration to be detected for {shellType}");

        var result = await ExecuteSingleRunAsync(strategy, session, script, shellType, TimeSpan.FromSeconds(20), CancellationToken.None);

        _logger.LogInformation("[Rich {Scenario}] Output: {Output}", scenario, result.OutputText);
        AssertContainsExpectedOutput(result.OutputText, expectedOutput);
    }

    [Test]
    public async Task RichStrategy_Zsh_DisablesBangHistoryForDoubleQuotedExclamation()
    {
        if (!OperatingSystem.IsMacOS())
        {
            Assert.Ignore("Zsh history expansion regression only runs on macOS");
            return;
        }

        var shellPath = "/bin/zsh";
        var shellType = ShellType.Zsh;
        var options = BuildShellIntegrationPtyOptions(shellPath, shellType);
        using var pty = await PtyProvider.SpawnAsync(options, CancellationToken.None);
        var session = TerminalSession.FromPtyOptions(pty, options);

        var strategy = await ExecuteStrategy.DetectStrategyAsync(session, shellType, _logger, CancellationToken.None);
        Assert.That(strategy, Is.TypeOf<RichExecuteStrategy>());

        var result = await ExecuteSingleRunAsync(
            strategy,
            session,
            "echo \"Process completed!\"",
            shellType,
            TimeSpan.FromSeconds(10),
            CancellationToken.None);

        _logger.LogInformation("[Rich zsh bang history] Output: {Output}", result.OutputText);

        Assert.That(result.OutputText, Does.Contain("Process completed!"));
        Assert.That(result.OutputText, Does.Not.Contain("dquote>"));
        Assert.That(result.ExitCode, Is.EqualTo(0));
    }

    [Test]
    public async Task RichStrategy_Bash_DisablesHistoryAndHistoryExpansion()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("Bash history regression only runs on Unix shells");
            return;
        }

        var shellPath = File.Exists("/bin/bash") ? "/bin/bash" : FindInPath("bash");
        if (shellPath is null)
        {
            Assert.Ignore("Bash is not available");
            return;
        }

        var shellType = ShellType.Bash;
        var options = BuildShellIntegrationPtyOptions(shellPath, shellType);
        using var pty = await PtyProvider.SpawnAsync(options, CancellationToken.None);
        var session = TerminalSession.FromPtyOptions(pty, options);

        var strategy = await ExecuteStrategy.DetectStrategyAsync(session, shellType, _logger, CancellationToken.None);
        Assert.That(strategy, Is.TypeOf<RichExecuteStrategy>());

        var result = await ExecuteSingleRunAsync(
            strategy,
            session,
            "printf 'HISTFILE=%s\\n' \"${HISTFILE-<unset>}\"; printf 'HISTSIZE=%s\\n' \"${HISTSIZE-<unset>}\"; printf 'HISTFILESIZE=%s\\n' \"${HISTFILESIZE-<unset>}\"; set -o | grep -E '^(history|histexpand)'; history; echo \"Process completed!\"",
            shellType,
            TimeSpan.FromSeconds(10),
            CancellationToken.None);

        _logger.LogInformation("[Rich bash history] Output: {Output}", result.OutputText);

        Assert.That(result.OutputText, Does.Contain("HISTFILE=/dev/null"));
        Assert.That(result.OutputText, Does.Contain("HISTSIZE=0"));
        Assert.That(result.OutputText, Does.Contain("HISTFILESIZE=0"));
        Assert.That(result.OutputText, Does.Contain("histexpand").And.Contain("off"));
        Assert.That(result.OutputText, Does.Contain("history").And.Contain("off"));
        Assert.That(result.OutputText, Does.Contain("Process completed!"));
        Assert.That(result.ExitCode, Is.EqualTo(0));
    }

    #endregion

    #region RichExecuteStrategy — Simulated PTY Output Tests

    /// <summary>
    /// Create a mock IPtyConnection with a pre-built ReaderStream containing the given content.
    /// The WriterStream is a MemoryStream that captures written data.
    /// </summary>
    private static (TerminalSession session, MemoryStream writerStream) CreateMockPty(byte[] readerContent)
    {
        var readerStream = new MemoryStream(readerContent);
        var writerStream = new MemoryStream();
        var pty = Substitute.For<IPtyConnection>();
        pty.ReaderStream.Returns(readerStream);
        pty.WriterStream.Returns(writerStream);
        pty.Pid.Returns(0);
        return (new TerminalSession(pty, TerminalDimensions.Default), writerStream);
    }

    private static TerminalSession CreateMockPty(Stream readerStream)
    {
        return CreateMockPtyWithWriter(readerStream).session;
    }

    private static (TerminalSession session, MemoryStream writerStream) CreateMockPtyWithWriter(Stream readerStream)
    {
        var writerStream = new MemoryStream();
        var pty = Substitute.For<IPtyConnection>();
        pty.ReaderStream.Returns(readerStream);
        pty.WriterStream.Returns(writerStream);
        pty.Pid.Returns(0);
        pty.WaitForTerminationAsync(Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var token = callInfo.Arg<CancellationToken>();
                var tcs = new TaskCompletionSource<PtyTermination>(TaskCreationOptions.RunContinuationsAsynchronously);
                token.Register(() => tcs.TrySetCanceled(token));
                return tcs.Task;
            });
        return (new TerminalSession(pty, TerminalDimensions.Default), writerStream);
    }

    private static async Task<TerminalRun> ExecuteSingleRunAsync(
        ExecuteStrategy strategy,
        TerminalSession session,
        string script,
        ShellType shellType,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var execution = strategy.ExecuteAsync(session, script, shellType, timeout, cancellationToken);

        TerminalRun? lastRun = null;
        await foreach (var run in execution)
        {
            lastRun = run;
            await run.WaitAsync(cancellationToken);
        }

        return lastRun ?? throw new InvalidOperationException("Execution produced no terminal runs.");
    }

    private static async Task DrainExecuteAsync(
        ExecuteStrategy strategy,
        TerminalSession session,
        string script,
        ShellType shellType,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var execution = strategy.ExecuteAsync(session, script, shellType, timeout, cancellationToken);

        await foreach (var run in execution)
        {
            await run.WaitAsync(cancellationToken);
        }
    }

    [Test]
    public async Task DetectStrategy_ReusesSessionParser()
    {
        var (session, _) = CreateMockPty(BuildRichSequence("prompt ready"));
        var parser = session.Parser;

        var strategy = await ExecuteStrategy.DetectStrategyAsync(
            session,
            ShellType.PowerShell,
            _logger,
            CancellationToken.None);

        Assert.That(strategy, Is.TypeOf<RichExecuteStrategy>());
        Assert.That(session.Parser, Is.SameAs(parser));
        Assert.That(session.Parser.HasDetectedShellIntegration, Is.True);
    }

    [Test]
    public async Task DetectStrategy_WaitsForCommandReadyBeforeReturningRich()
    {
        await using var readerStream = new ChunkedReadStream(
            "\e]633;D\a"u8.ToArray(),
            "\e]633;A\aprompt \e[?2004h\e]633;B\a"u8.ToArray());
        var session = CreateMockPty(readerStream);

        var strategy = await ExecuteStrategy.DetectStrategyAsync(
            session,
            ShellType.Zsh,
            _logger,
            CancellationToken.None);

        Assert.That(strategy, Is.TypeOf<RichExecuteStrategy>());
        Assert.That(session.Parser.HasDetectedShellIntegration, Is.True);
        Assert.That(session.Parser.IsBracketedPasteModeEnabled, Is.True);
    }

    [Test]
    public async Task TerminalSession_WritesTerminalQueryResponses_UsingDimensions()
    {
        var readerStream = new MemoryStream();
        var writerStream = new MemoryStream();
        var pty = Substitute.For<IPtyConnection>();
        pty.ReaderStream.Returns(readerStream);
        pty.WriterStream.Returns(writerStream);
        var session = new TerminalSession(pty, new TerminalDimensions(77, 33));

        session.Parser.Feed("\e[18t\e[6n");
        await session.FlushTerminalResponsesAsync(CancellationToken.None);

        var written = Encoding.ASCII.GetString(writerStream.ToArray());
        Assert.That(written, Does.Contain("\e[8;33;77t"));
        Assert.That(written, Does.Contain("\e[1;1R"));
    }

    /// <summary>
    /// Build a simulated PTY output sequence with Shell Integration markers (OSC 633).
    /// Sequence: A(PromptStart) → B(CommandReady) → E(CommandLine) → C(CommandExecuted) → [output] → D(CommandFinished;exitCode) → A(PromptStart)
    /// </summary>
    private static byte[] BuildRichSequence(string outputText, int exitCode = 0)
    {
        var sb = new StringBuilder();

        // A — PromptStart
        sb.Append("\e]633;A\a");
        // B — CommandReady (prompt is ready, at end of prompt line)
        sb.Append("\e]633;B\a");
        // \r\n — simulate pressing Enter (cursor moves to next line, output starts here)
        sb.Append("\r\n");
        // E — CommandLine
        sb.Append("\e]633;E;mock command\a");
        // C — CommandExecuted
        sb.Append("\e]633;C\a");
        // Command output
        sb.Append(outputText);
        sb.Append("\r\n");
        // D — CommandFinished with exit code
        sb.Append($"\e]633;D;{exitCode}\a");
        // A — PromptStart (next prompt)
        sb.Append("\e]633;A\a");

        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    private static byte[] BuildBracketedPasteProbeSequence(bool supported)
    {
        var sb = new StringBuilder();
        AppendProbeRun("probe A");
        if (!supported)
        {
            AppendProbeRun("probe B");
        }

        return Encoding.UTF8.GetBytes(sb.ToString());

        void AppendProbeRun(string commandLine)
        {
            sb.Append($"\e]633;E;{commandLine}\a");
            sb.Append("\e]633;C\a");
            sb.Append("\e]633;D;0\a");
            sb.Append("\e]633;A\a");
            sb.Append("\e]633;B\a");
        }
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }

    [Test]
    public async Task RichStrategy_SingleLineCommand_ExtractsOutput()
    {
        var expectedOutput = "HELLO_RICH_TEST";
        var ptyData = BuildRichSequence(expectedOutput);
        var (session, _) = CreateMockPty(ptyData);

        var strategy = new RichExecuteStrategy(_logger);
        var result = await ExecuteSingleRunAsync(strategy, 
            session,
            script: "echo test",
            ShellType.Unknown,
            timeout: TimeSpan.FromSeconds(10),
            cancellationToken: CancellationToken.None);

        _logger.LogInformation("Rich output: '{Output}', ExitCode: {ExitCode}", result.OutputText, result.ExitCode);

        Assert.That(
            result.OutputText,
            Does.Contain(expectedOutput),
            $"Expected output to contain '{expectedOutput}'. Actual output:\n{result.OutputText}");
        Assert.That(result.ExitCode, Is.EqualTo(0));
    }

    [Test]
    public async Task RichStrategy_MultiLineCommand_ExtractsOutput()
    {
        var expectedOutput = "LINE_A\r\nLINE_B";
        var ptyData = BuildRichSequence(expectedOutput);
        var (session, _) = CreateMockPty(ptyData);

        var strategy = new RichExecuteStrategy(_logger);
        var result = await ExecuteSingleRunAsync(strategy, 
            session,
            script: "echo LINE_A\necho LINE_B",
            ShellType.Unknown,
            timeout: TimeSpan.FromSeconds(10),
            cancellationToken: CancellationToken.None);

        _logger.LogInformation("Rich output: '{Output}', ExitCode: {ExitCode}", result.OutputText, result.ExitCode);

        Assert.That(
            result.OutputText,
            Does.Contain("LINE_A"),
            $"Expected output to contain 'LINE_A'. Actual output:\n{result.OutputText}");
        Assert.That(
            result.OutputText,
            Does.Contain("LINE_B"),
            $"Expected output to contain 'LINE_B'. Actual output:\n{result.OutputText}");
    }

    [Test]
    public async Task RichStrategy_MultiLineCommand_PreservesTranscriptOrderAcrossTerminalRedraw()
    {
        var sb = new StringBuilder();
        sb.Append("\e]633;A\a");
        sb.Append("PS C:\\test> ");
        sb.Append("\e]633;B\a");

        // Simulate PSReadLine repainting a pasted multi-line command before execution.
        // This mutates the virtual screen but must not enter the captured transcript.
        sb.Append("Write-Host 'FIRST'\r\nWrite-Host 'SECOND'\r\nWrite-Host 'THIRD'");
        sb.Append("\e[2A\e[2KWrite-Host 'THIRD'\r\n\e[2KWrite-Host 'SECOND'\r\n\e[2KWrite-Host 'FIRST'\r\n");

        sb.Append("\e]633;E;mock command\a");
        sb.Append("\e]633;C\a");
        sb.Append("FIRST\r\nSECOND\r\nTHIRD\r\n");
        sb.Append("\e]633;D;0\a");
        sb.Append("\e]633;A\a");

        var (session, _) = CreateMockPty(Encoding.UTF8.GetBytes(sb.ToString()));
        var strategy = new RichExecuteStrategy(_logger);
        var result = await ExecuteSingleRunAsync(strategy, 
            session,
            script: "Write-Host 'FIRST'\nWrite-Host 'SECOND'\nWrite-Host 'THIRD'",
            ShellType.Unknown,
            timeout: TimeSpan.FromSeconds(10),
            cancellationToken: CancellationToken.None);

        _logger.LogInformation("Rich redraw output: '{Output}', ExitCode: {ExitCode}", result.OutputText, result.ExitCode);

        Assert.That(result.OutputText.Replace("\r\n", "\n"), Is.EqualTo("FIRST\nSECOND\nTHIRD"));
    }

    [Test]
    public async Task RichStrategy_MultipleCommandExecutedMarkers_SingleFinishMarker_ExtractsChronologicalOutput()
    {
        var sb = new StringBuilder();
        sb.Append("\e]633;A\a");
        sb.Append("\e]633;B\a");
        sb.Append("\r\n");
        sb.Append("\e]633;E;first command\a");
        sb.Append("\e]633;C\a");
        sb.Append("FIRST\r\n");
        sb.Append("\e]633;E;second command\a");
        sb.Append("\e]633;C\a");
        sb.Append("SECOND\r\n");
        sb.Append("\e]633;D;0\a");
        sb.Append("\e]633;A\a");

        var (session, _) = CreateMockPty(Encoding.UTF8.GetBytes(sb.ToString()));
        var strategy = new RichExecuteStrategy(_logger);
        var result = await ExecuteSingleRunAsync(strategy, 
            session,
            script: "echo FIRST\necho SECOND",
            ShellType.Unknown,
            timeout: TimeSpan.FromSeconds(10),
            cancellationToken: CancellationToken.None);

        _logger.LogInformation("Rich multi-C output: '{Output}', ExitCode: {ExitCode}", result.OutputText, result.ExitCode);

        Assert.That(result.OutputText.Replace("\r\n", "\n"), Is.EqualTo("FIRST\nSECOND"));
        Assert.That(result.ExitCode, Is.EqualTo(0));
    }

    [Test]
    public async Task RichStrategy_MultipleFinishedMarkers_ProducesMultipleRuns()
    {
        var first = Encoding.UTF8.GetBytes(
            "\e]633;A\a" +
            "\e]633;B\a" +
            "\r\n" +
            "\e]633;E;first command\a" +
            "\e]633;C\a" +
            "FIRST\r\n" +
            "\e]633;D;0\a" +
            "\e]633;A\a");
        var second = Encoding.UTF8.GetBytes(
            "\e]633;B\a" +
            "\e]633;E;second command\a" +
            "\e]633;C\a" +
            "SECOND\r\n" +
            "\e]633;D;7\a" +
            "\e]633;A\a");

        await using var readerStream = new ChunkedReadStream(first, second);
        var session = CreateMockPty(readerStream);
        var strategy = new RichExecuteStrategy(_logger);
        var runs = new List<TerminalRun>();

        var execution = strategy.ExecuteAsync(
            session,
            "first command\nsecond command",
            ShellType.Unknown,
            TimeSpan.FromSeconds(10),
            CancellationToken.None);

        await foreach (var run in execution)
        {
            runs.Add(run);
            await run.WaitAsync(CancellationToken.None);
        }

        Assert.That(runs, Has.Count.EqualTo(2));
        Assert.That(runs[0].CommandLine, Is.EqualTo("first command"));
        Assert.That(runs[0].OutputText.Replace("\r\n", "\n"), Is.EqualTo("FIRST"));
        Assert.That(runs[0].ExitCode, Is.EqualTo(0));
        Assert.That(runs[1].CommandLine, Is.EqualTo("second command"));
        Assert.That(runs[1].OutputText.Replace("\r\n", "\n"), Is.EqualTo("SECOND"));
        Assert.That(runs[1].ExitCode, Is.EqualTo(7));
    }

    [Test]
    public async Task RichStrategy_CommandLine_UsesOsc633E()
    {
        var ptyData = BuildRichSequence("ok");
        var (session, _) = CreateMockPty(ptyData);

        var strategy = new RichExecuteStrategy(_logger);
        var result = await ExecuteSingleRunAsync(
            strategy,
            session,
            script: "submitted command",
            ShellType.Unknown,
            timeout: TimeSpan.FromSeconds(10),
            cancellationToken: CancellationToken.None);

        Assert.That(result.CommandLine, Is.EqualTo("mock command"));
    }

    [Test]
    public async Task RichStrategy_CommandLine_DecodesEscapedSemicolon()
    {
        var sb = new StringBuilder();
        sb.Append("\e]633;A\a");
        sb.Append("\e]633;B\a");
        sb.Append("\r\n");
        sb.Append("\e]633;E;echo \"1\"\\x3becho \"2\"\a");
        sb.Append("\e]633;C\a");
        sb.Append("1\r\n");
        sb.Append("2\r\n");
        sb.Append("\e]633;D;0\a");
        sb.Append("\e]633;A\a");

        var (session, _) = CreateMockPty(Encoding.UTF8.GetBytes(sb.ToString()));
        var strategy = new RichExecuteStrategy(_logger);
        var result = await ExecuteSingleRunAsync(
            strategy,
            session,
            script: "echo \"1\";echo \"2\"",
            ShellType.Unknown,
            timeout: TimeSpan.FromSeconds(10),
            cancellationToken: CancellationToken.None);

        Assert.That(result.CommandLine, Is.EqualTo("echo \"1\";echo \"2\""));
        Assert.That(result.OutputText.Replace("\r\n", "\n"), Is.EqualTo("1\n2"));
    }

    [Test]
    public async Task RichStrategy_CommandLine_PreservesEmoji()
    {
        var sb = new StringBuilder();
        sb.Append("\e]633;A\a");
        sb.Append("\e]633;B\a");
        sb.Append("\r\n");
        sb.Append("\e]633;E;echo \"🚀\"\a");
        sb.Append("\e]633;C\a");
        sb.Append("🚀\r\n");
        sb.Append("\e]633;D;0\a");
        sb.Append("\e]633;A\a");

        var (session, _) = CreateMockPty(Encoding.UTF8.GetBytes(sb.ToString()));
        var strategy = new RichExecuteStrategy(_logger);
        var result = await ExecuteSingleRunAsync(
            strategy,
            session,
            script: "echo \"🚀\"",
            ShellType.Unknown,
            timeout: TimeSpan.FromSeconds(10),
            cancellationToken: CancellationToken.None);

        Assert.That(result.CommandLine, Is.EqualTo("echo \"🚀\""));
        Assert.That(result.OutputText.Replace("\r\n", "\n"), Is.EqualTo("🚀"));
    }

    [Test]
    public async Task RichStrategy_ClearDisplay_ClearsActiveRunOutput()
    {
        var sb = new StringBuilder();
        sb.Append("\e]633;A\a");
        sb.Append("\e]633;B\a");
        sb.Append("\r\n");
        sb.Append("\e]633;E;clear command\a");
        sb.Append("\e]633;C\a");
        sb.Append("BEFORE\r\n");
        sb.Append("\e[2J");
        sb.Append("AFTER\r\n");
        sb.Append("\e]633;D;0\a");
        sb.Append("\e]633;A\a");

        var (session, _) = CreateMockPty(Encoding.UTF8.GetBytes(sb.ToString()));
        var strategy = new RichExecuteStrategy(_logger);
        var result = await ExecuteSingleRunAsync(
            strategy,
            session,
            script: "clear command",
            ShellType.Unknown,
            timeout: TimeSpan.FromSeconds(10),
            cancellationToken: CancellationToken.None);

        Assert.That(result.OutputText.Replace("\r\n", "\n"), Is.EqualTo("AFTER"));
    }

    [Test]
    public async Task RichStrategy_NonZeroExitCode()
    {
        var ptyData = BuildRichSequence("error output", exitCode: 42);
        var (session, _) = CreateMockPty(ptyData);

        var strategy = new RichExecuteStrategy(_logger);
        var result = await ExecuteSingleRunAsync(strategy, 
            session,
            script: "exit 42",
            ShellType.Unknown,
            timeout: TimeSpan.FromSeconds(10),
            cancellationToken: CancellationToken.None);

        _logger.LogInformation("Rich output: '{Output}', ExitCode: {ExitCode}", result.OutputText, result.ExitCode);

        Assert.That(result.ExitCode, Is.EqualTo(42));
    }

    [Test]
    public async Task RichStrategy_EmptyOutput()
    {
        var ptyData = BuildRichSequence("", exitCode: 0);
        var (session, _) = CreateMockPty(ptyData);

        var strategy = new RichExecuteStrategy(_logger);
        var result = await ExecuteSingleRunAsync(strategy, 
            session,
            script: "true",
            ShellType.Unknown,
            timeout: TimeSpan.FromSeconds(10),
            cancellationToken: CancellationToken.None);

        _logger.LogInformation("Rich output: '{Output}', ExitCode: {ExitCode}", result.OutputText, result.ExitCode);

        Assert.That(result.ExitCode, Is.EqualTo(0));
        // Output should be empty or near-empty
        Assert.That(result.OutputText.Trim(), Is.EqualTo(string.Empty).Or.Length.LessThanOrEqualTo(5));
    }

    [Test]
    public async Task RichStrategy_WaitsForCommandFinishedAfterSilentPeriod()
    {
        await using var readerStream = new DelayedReadStream(
            (
                TimeSpan.Zero,
                Encoding.UTF8.GetBytes(
                    "\e]633;A\a\e]633;B\a\r\n" +
                    "\e]633;E;python3 -c \"import time; time.sleep(10)\"\a" +
                    "\e]633;C\a" +
                    "Start\r\n")),
            (
                TimeSpan.FromMilliseconds(2600),
                Encoding.UTF8.GetBytes(
                    "End\r\n" +
                    "\e]633;D;0\a" +
                    "\e]633;A\a\e]633;B\a")));
        var session = CreateMockPty(readerStream);
        session.Parser.Feed("\e[?2004h");

        var strategy = new RichExecuteStrategy(_logger);
        var result = await ExecuteSingleRunAsync(
            strategy,
            session,
            "python3 -c \"import time; time.sleep(10)\"",
            ShellType.Zsh,
            timeout: TimeSpan.FromSeconds(10),
            cancellationToken: CancellationToken.None);

        _logger.LogInformation("[Rich silent period] Output: {Output}", result.OutputText);

        Assert.That(result.OutputText, Does.Contain("Start"));
        Assert.That(result.OutputText, Does.Contain("End"));
        Assert.That(result.ExitCode, Is.EqualTo(0));
    }

    [Test]
    public async Task RichStrategy_WhenRunningOutputEndsWithPercentBeforeSilentPeriod_WaitsForFinishedMarker()
    {
        await using var readerStream = new DelayedReadStream(
            (
                TimeSpan.Zero,
                Encoding.UTF8.GetBytes(
                    "\e]633;A\a\e]633;B\a\r\n" +
                    "\e]633;E;long install\a" +
                    "\e]633;C\a" +
                    "50%\r\n")),
            (
                TimeSpan.FromMilliseconds(1000),
                Encoding.UTF8.GetBytes(
                    "FINISHED\r\n" +
                    "\e]633;D;23\a" +
                    "\e]633;A\a\e]633;B\a")));
        var session = CreateMockPty(readerStream);

        var strategy = new RichExecuteStrategy(_logger);
        var result = await ExecuteSingleRunAsync(
            strategy,
            session,
            "long install",
            ShellType.PowerShell,
            timeout: TimeSpan.FromSeconds(10),
            cancellationToken: CancellationToken.None);

        Assert.That(result.OutputText, Does.Contain("50%"));
        Assert.That(result.OutputText, Does.Contain("FINISHED"));
        Assert.That(result.ExitCode, Is.EqualTo(23));
    }

    [Test]
    public async Task RichStrategy_WhenRootExitsWhileChildHoldsPtyOpen_DrainsAtMostTwoSecondsAndKeepsExitCode()
    {
        await using var readerStream = new HangingAfterChunkStream(Encoding.UTF8.GetBytes(
            "\e]633;A\a\e]633;B\a\r\n" +
            "\e]633;E;spawn child\a" +
            "\e]633;C\a" +
            "FINISHED\r\n"));
        var writerStream = new MemoryStream();
        var pty = Substitute.For<IPtyConnection>();
        pty.ReaderStream.Returns(readerStream);
        pty.WriterStream.Returns(writerStream);
        pty.Pid.Returns(0);
        pty.WaitForTerminationAsync(Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(new PtyTermination(PtyTerminationKind.Exited, 23)));
        var session = new TerminalSession(pty, TerminalDimensions.Default, "pwsh.exe");

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = await ExecuteSingleRunAsync(
            new RichExecuteStrategy(_logger),
            session,
            "spawn child",
            ShellType.PowerShell,
            timeout: TimeSpan.FromSeconds(15),
            cancellationToken: CancellationToken.None);
        sw.Stop();
        await session.CancelPendingReadAsync();

        Assert.Multiple(() =>
        {
            Assert.That(sw.Elapsed, Is.LessThan(TimeSpan.FromSeconds(4)));
            Assert.That(result.ExitCode, Is.EqualTo(23));
            Assert.That(result.IsOutputIncomplete, Is.True);
            Assert.That(result.OutputText, Does.Contain("FINISHED"));
        });
    }

    [Test]
    public async Task RichStrategy_FallbackOutput_UsesCommandStartBaseline()
    {
        var ptyData = "\r\nWrite-Host 'RESULT'\r\nRESULT\r\nPS C:\\test> "u8.ToArray();
        var (session, _) = CreateMockPty(ptyData);
        session.Parser.Feed("\e[?2004h");
        session.Parser.Feed("PS C:\\detect> ");

        var strategy = new RichExecuteStrategy(_logger);
        var result = await ExecuteSingleRunAsync(strategy, 
            session,
            script: "Write-Host 'RESULT'",
            ShellType.PowerShell,
            timeout: TimeSpan.FromSeconds(10),
            cancellationToken: CancellationToken.None);

        Assert.That(result.OutputText, Does.Contain("RESULT"));
        Assert.That(result.OutputText, Does.Not.Contain("detect"));
    }

    [Test]
    public async Task RichStrategy_SendsCommandCorrectly_SingleLine()
    {
        var ptyData = BuildRichSequence("ok");
        var (session, writerStream) = CreateMockPty(ptyData);

        var strategy = new RichExecuteStrategy(_logger);
        await DrainExecuteAsync(strategy, 
            session,
            script: "echo hello",
            ShellType.Unknown,
            timeout: TimeSpan.FromSeconds(10),
            cancellationToken: CancellationToken.None);

        var written = Encoding.UTF8.GetString(writerStream.ToArray());
        _logger.LogInformation("Written to PTY: {Escaped}", OutputCleaner.EscapeForLog(written));

        // Single line: should contain "echo hello\r"
        Assert.That(written, Does.Contain("echo hello"));
        Assert.That(written, Does.Contain("\r"));
        // Should NOT contain bracketed paste markers
        Assert.That(written, Does.Not.Contain("\e[200~"));
    }

    [Test]
    public async Task RichStrategy_SendsLogicalSingleLineNewlinesAsEnterKeys()
    {
        var ptyData = BuildRichSequence("ok");
        var (session, writerStream) = CreateMockPty(ptyData);

        var strategy = new RichExecuteStrategy(_logger);
        await DrainExecuteAsync(strategy, 
            session,
            script: "echo a \\\necho b",
            ShellType.Unknown,
            timeout: TimeSpan.FromSeconds(10),
            cancellationToken: CancellationToken.None);

        var written = Encoding.UTF8.GetString(writerStream.ToArray());
        _logger.LogInformation("Written logical single-line to PTY: {Escaped}", OutputCleaner.EscapeForLog(written));

        Assert.That(written, Does.Contain("echo a \\\recho b\r"));
        Assert.That(written, Does.Not.Contain("\e[200~"));
    }

    [Test]
    public async Task RichStrategy_SendsCommandCorrectly_MultiLine()
    {
        var ptyData = BuildRichSequence("ok");
        var (session, writerStream) = CreateMockPty(ptyData);
        session.Parser.Feed("\e[?2004h");

        var strategy = new RichExecuteStrategy(_logger);
        await DrainExecuteAsync(strategy, 
            session,
            script: "echo a\necho b",
            ShellType.Unknown,
            timeout: TimeSpan.FromSeconds(10),
            cancellationToken: CancellationToken.None);

        var written = Encoding.UTF8.GetString(writerStream.ToArray());
        _logger.LogInformation("Written to PTY: {Escaped}", OutputCleaner.EscapeForLog(written));

        // Multi-line: should use bracketed paste
        Assert.That(written, Does.Contain("\e[200~"), "Should start bracketed paste");
        Assert.That(written, Does.Contain("\e[201~"), "Should end bracketed paste");
        Assert.That(written, Does.Contain("echo a"));
        Assert.That(written, Does.Contain("echo b"));
    }

    [Test]
    public async Task RichStrategy_MultiLine_WithoutBracketedPasteMode_SendsLineByLine()
    {
        var ptyData = BuildRichSequence("ok");
        var (session, writerStream) = CreateMockPty(ptyData);

        var strategy = new RichExecuteStrategy(_logger);
        await DrainExecuteAsync(strategy, 
            session,
            script: "echo a\necho b",
            ShellType.Unknown,
            timeout: TimeSpan.FromSeconds(10),
            cancellationToken: CancellationToken.None);

        var written = Encoding.UTF8.GetString(writerStream.ToArray());
        _logger.LogInformation("Written without bracketed paste: {Escaped}", OutputCleaner.EscapeForLog(written));

        Assert.That(written, Is.EqualTo("echo a\recho b\r"));
        Assert.That(written, Does.Not.Contain("\e[200~"));
        Assert.That(written, Does.Not.Contain("\e[201~"));
    }

    [Test]
    public async Task RichStrategy_MultiLine_PowerShellWithoutMode_WhenProbeSucceeds_UsesBracketedPaste()
    {
        await using var readerStream = new DelayedReadStream(
            (TimeSpan.Zero, BuildBracketedPasteProbeSequence(supported: true)),
            (TimeSpan.FromMilliseconds(300), BuildRichSequence("ok")));
        var (session, writerStream) = CreateMockPtyWithWriter(readerStream);

        var strategy = new RichExecuteStrategy(_logger);
        await DrainExecuteAsync(
            strategy,
            session,
            script: "Write-Host \"A\"\nWrite-Host \"B\"",
            ShellType.PowerShell,
            timeout: TimeSpan.FromSeconds(10),
            cancellationToken: CancellationToken.None);

        var written = Encoding.UTF8.GetString(writerStream.ToArray());
        _logger.LogInformation("Written after successful bracketed paste probe: {Escaped}", OutputCleaner.EscapeForLog(written));

        Assert.That(CountOccurrences(written, "\e[200~"), Is.EqualTo(2), "Probe and command should both use bracketed paste");
        Assert.That(written, Does.Contain("\e[200~Write-Host \"A\"\nWrite-Host \"B\"\e[201~\r"));
        Assert.That(written, Does.Not.Contain("Write-Host \"A\"\rWrite-Host \"B\"\r"));
    }

    [Test]
    public async Task RichStrategy_MultiLine_PowerShellWithoutMode_WhenProbeFails_SendsLineByLine()
    {
        await using var readerStream = new DelayedReadStream(
            (TimeSpan.Zero, BuildBracketedPasteProbeSequence(supported: false)),
            (TimeSpan.FromMilliseconds(300), BuildRichSequence("ok")));
        var (session, writerStream) = CreateMockPtyWithWriter(readerStream);

        var strategy = new RichExecuteStrategy(_logger);
        await DrainExecuteAsync(
            strategy,
            session,
            script: "Write-Host \"A\"\nWrite-Host \"B\"",
            ShellType.PowerShell,
            timeout: TimeSpan.FromSeconds(10),
            cancellationToken: CancellationToken.None);

        var written = Encoding.UTF8.GetString(writerStream.ToArray());
        _logger.LogInformation("Written after failed bracketed paste probe: {Escaped}", OutputCleaner.EscapeForLog(written));

        Assert.That(CountOccurrences(written, "\e[200~"), Is.EqualTo(1), "Only the probe should use bracketed paste");
        Assert.That(written, Does.Contain("Write-Host \"A\"\rWrite-Host \"B\"\r"));
        Assert.That(written, Does.Not.Contain("\e[200~Write-Host \"A\"\nWrite-Host \"B\"\e[201~\r"));
    }

    [Test]
    public async Task RichStrategy_BracketedPaste_SuppressesExecution()
    {
        // Verify that \r inside bracketed paste does NOT trigger execution.
        // In real shell, bracketed paste wraps the entire multi-line script so the shell
        // treats it as a single paste block, not individual commands.
        var script = "Write-Host 'LINE_A'\rWrite-Host 'LINE_B'";
        var ptyData = BuildRichSequence("LINE_A\r\nLINE_B");
        var (session, writerStream) = CreateMockPty(ptyData);
        session.Parser.Feed("\e[?2004h");

        var strategy = new RichExecuteStrategy(_logger);
        var result = await ExecuteSingleRunAsync(strategy, 
            session,
            script: script,
            ShellType.Unknown,
            timeout: TimeSpan.FromSeconds(10),
            cancellationToken: CancellationToken.None);

        var written = Encoding.UTF8.GetString(writerStream.ToArray());
        _logger.LogInformation("Written to PTY: {Escaped}", OutputCleaner.EscapeForLog(written));

        // Verify bracketed paste markers are present
        Assert.That(written, Does.Contain("\e[200~"), "Should start bracketed paste");
        Assert.That(written, Does.Contain("\e[201~"), "Should end bracketed paste");
        // Verify output contains both lines
        Assert.That(
            result.OutputText,
            Does.Contain("LINE_A"),
            $"Expected output to contain 'LINE_A'. Actual output:\n{result.OutputText}");
        Assert.That(
            result.OutputText,
            Does.Contain("LINE_B"),
            $"Expected output to contain 'LINE_B'. Actual output:\n{result.OutputText}");
    }

    [Test]
    public async Task NoneStrategy_MultiLine_SendsLineByLine()
    {
        // Verify that None strategy sends multi-line commands line by line
        // (not as bracketed paste), and correctly collects output from each line.
        var (shellPath, shellType) = DetectPlatformShell();
        _logger.LogInformation("Testing line-by-line sending on {Shell} ({ShellType})", shellPath, shellType);

        var options = BuildTestPtyOptions(shellPath, shellType);
        using var pty = await PtyProvider.SpawnAsync(options, CancellationToken.None);
        var session = TerminalSession.FromPtyOptions(pty, options);

        var strategy = new NoneExecuteStrategy(_logger);
        string script;
        if (shellType == ShellType.PowerShell)
        {
            script = "Write-Host 'SPLIT_A'\nWrite-Host 'SPLIT_B'";
        }
        else
        {
            script = "echo 'SPLIT_A'\necho 'SPLIT_B'";
        }

        var result = await ExecuteSingleRunAsync(strategy, 
            session,
            script: script,
            shellType,
            timeout: TimeSpan.FromSeconds(30),
            cancellationToken: CancellationToken.None);

        _logger.LogInformation("Output: {Output}", result.OutputText);

        Assert.That(
            result.OutputText,
            Does.Contain("SPLIT_A"),
            $"Expected output to contain 'SPLIT_A'. Actual output:\n{result.OutputText}");
        Assert.That(
            result.OutputText,
            Does.Contain("SPLIT_B"),
            $"Expected output to contain 'SPLIT_B'. Actual output:\n{result.OutputText}");
    }

    #endregion

    #region IExecuteStrategy.DetectStrategyAsync

    [Test]
    public async Task DetectStrategy_WithShellIntegration_ReturnsRich()
    {
        // Build output that contains shell integration markers
        var output = BuildRichSequence("prompt ready");
        var readerStream = new MemoryStream(output);
        var writerStream = new MemoryStream();
        var pty = Substitute.For<IPtyConnection>();
        pty.ReaderStream.Returns(readerStream);
        pty.WriterStream.Returns(writerStream);
        var session = new TerminalSession(pty, TerminalDimensions.Default);

        var strategy = await ExecuteStrategy.DetectStrategyAsync(session, ShellType.PowerShell, _logger, CancellationToken.None);

        Assert.That(
            strategy,
            Is.TypeOf<RichExecuteStrategy>(),
            "Should detect Shell Integration and return RichExecuteStrategy");
    }

    [Test]
    public async Task DetectStrategy_WithBracketedPasteMode_PassesModeToRichStrategy()
    {
        var output = Encoding.UTF8.GetBytes("\e[?2004h" + Encoding.UTF8.GetString(BuildRichSequence("prompt ready")));
        var readerStream = new MemoryStream(output);
        var writerStream = new MemoryStream();
        var pty = Substitute.For<IPtyConnection>();
        pty.ReaderStream.Returns(readerStream);
        pty.WriterStream.Returns(writerStream);
        var session = new TerminalSession(pty, TerminalDimensions.Default);

        var strategy = await ExecuteStrategy.DetectStrategyAsync(session, ShellType.PowerShell, _logger, CancellationToken.None);

        Assert.That(strategy, Is.TypeOf<RichExecuteStrategy>());
        Assert.That(session.Parser.IsBracketedPasteModeEnabled, Is.True);
    }

    [Test]
    public async Task DetectStrategy_WithoutShellIntegration_ReturnsNone()
    {
        // Build output without any shell integration markers — just a plain prompt
        var output = "user@host:~$ "u8.ToArray();
        var readerStream = new MemoryStream(output);
        var writerStream = new MemoryStream();
        var pty = Substitute.For<IPtyConnection>();
        pty.ReaderStream.Returns(readerStream);
        pty.WriterStream.Returns(writerStream);
        var session = new TerminalSession(pty, TerminalDimensions.Default);

        var strategy = await ExecuteStrategy.DetectStrategyAsync(session, ShellType.Bash, _logger, CancellationToken.None);

        Assert.That(
            strategy,
            Is.TypeOf<NoneExecuteStrategy>(),
            "Should not detect Shell Integration and return NoneExecuteStrategy");
    }

    [Test]
    public async Task DetectStrategy_WhenIntegrationErrorPropertyEmitted_FastFailsToNoneWithoutWaitingIdle()
    {
        var output = Encoding.UTF8.GetBytes("\e]633;P;IntegrationError=System.Management.Automation.PSSecurityException\aPS C:\\> ");
        await using var readerStream = new DelayedReadStream(
            (TimeSpan.Zero, output),
            (TimeSpan.FromSeconds(5), []));
        var session = CreateMockPty(readerStream);

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var strategy = await ExecuteStrategy.DetectStrategyAsync(
            session,
            ShellType.PowerShell,
            _logger,
            idleTimeout: TimeSpan.FromSeconds(3),
            absoluteTimeout: TimeSpan.FromSeconds(10),
            "powershell.exe",
            CancellationToken.None);
        stopwatch.Stop();

        Assert.Multiple(() =>
        {
            Assert.That(strategy, Is.TypeOf<NoneExecuteStrategy>());
            Assert.That(session.Parser.HasDetectedShellIntegration, Is.False);
            Assert.That(stopwatch.Elapsed, Is.LessThan(TimeSpan.FromMilliseconds(500)));
        });
    }

    [Test]
    public async Task DetectStrategy_WhenColdStartIsSilentBeforeFirstByte_ContinuesWaitingPastIdleTimeout()
    {
        await using var readerStream = new DelayedReadStream(
            (TimeSpan.FromMilliseconds(250), BuildRichSequence("prompt ready")));
        var session = CreateMockPty(readerStream);

        var strategy = await ExecuteStrategy.DetectStrategyAsync(
            session,
            ShellType.PowerShell,
            _logger,
            idleTimeout: TimeSpan.FromMilliseconds(80),
            absoluteTimeout: TimeSpan.FromSeconds(2),
            "powershell.exe",
            CancellationToken.None);

        Assert.That(strategy, Is.TypeOf<RichExecuteStrategy>());
    }

    [Test]
    public async Task RichStrategy_SingleLine_PowerShellWithoutBracketedPasteMode_SkipsBracketedPasteProbe()
    {
        var (session, writerStream) = CreateMockPty(BuildRichSequence("ok"));

        var strategy = new RichExecuteStrategy(_logger);
        await DrainExecuteAsync(
            strategy,
            session,
            script: "Write-Output 'ok'",
            ShellType.PowerShell,
            timeout: TimeSpan.FromSeconds(10),
            cancellationToken: CancellationToken.None);

        var written = Encoding.UTF8.GetString(writerStream.ToArray());
        Assert.That(written, Does.Contain("Write-Output 'ok'\r"));
        Assert.That(written, Does.Not.Contain("\e[200~"));
    }

    [Test]
    public async Task DetectAndExecute_RealUnixShells_UseRichStrategyAndPreserveZdotdir()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("Unix shell integration test only runs on macOS/Linux.");
            return;
        }

        var shells = GetAvailableRealShells().Where(static s => s.Type is ShellType.Zsh or ShellType.Bash).ToArray();
        Assert.That(shells, Is.Not.Empty, "Expected at least one Unix shell (zsh/bash).");

        foreach (var (shellPath, shellType) in shells)
        {
            var options = BuildShellIntegrationPtyOptions(shellPath, shellType);
            using var pty = await PtyProvider.SpawnAsync(options, CancellationToken.None);
            try
            {
                var session = TerminalSession.FromPtyOptions(pty, options);
                var strategy = await ExecuteStrategy.DetectStrategyAsync(session, shellType, _logger, CancellationToken.None, shellPath);
                Assert.That(strategy, Is.TypeOf<RichExecuteStrategy>(), $"Expected RichExecuteStrategy for {shellPath}");

                var run = await ExecuteSingleRunAsync(
                    strategy,
                    session,
                    "echo \"UNIX_RICH_OK\"; (exit 17)",
                    shellType,
                    TimeSpan.FromSeconds(15),
                    CancellationToken.None);

                Assert.Multiple(() =>
                {
                    Assert.That(run.OutputText, Does.Contain("UNIX_RICH_OK"));
                    Assert.That(run.ExitCode, Is.EqualTo(17));
                });
            }
            finally
            {
                try { pty.Kill(); }
                catch { /* ignore */ }
            }
        }

        // Regression: ShellIntegrationScript must preserve a user's custom ZDOTDIR and .zshenv/.zshrc.
        var zshShell = shells.FirstOrDefault(static s => s.Type == ShellType.Zsh);
        if (zshShell.ShellPath is not null)
        {
            var customZdotdir = Path.Combine(Path.GetTempPath(), $"everywhere-zdotdir-{Guid.NewGuid():N}");
            Directory.CreateDirectory(customZdotdir);
            var previousZdotdir = Environment.GetEnvironmentVariable("ZDOTDIR");
            var previousUserZdotdir = Environment.GetEnvironmentVariable("USER_ZDOTDIR");
            try
            {
                await File.WriteAllTextAsync(
                    Path.Combine(customZdotdir, ".zshenv"),
                    "export EVERYWHERE_TEST_ZSHENV=1\n",
                    new UTF8Encoding(false));
                await File.WriteAllTextAsync(
                    Path.Combine(customZdotdir, ".zshrc"),
                    "export EVERYWHERE_TEST_ZSHRC=1\n",
                    new UTF8Encoding(false));

                Environment.SetEnvironmentVariable("ZDOTDIR", customZdotdir);
                Environment.SetEnvironmentVariable("USER_ZDOTDIR", null);

                var options = BuildShellIntegrationPtyOptions(zshShell.ShellPath, ShellType.Zsh);
                using var pty = await PtyProvider.SpawnAsync(options, CancellationToken.None);
                try
                {
                    var session = TerminalSession.FromPtyOptions(pty, options);
                    var strategy = await ExecuteStrategy.DetectStrategyAsync(session, ShellType.Zsh, _logger, CancellationToken.None, zshShell.ShellPath);
                    Assert.That(strategy, Is.TypeOf<RichExecuteStrategy>());

                    var run = await ExecuteSingleRunAsync(
                        strategy,
                        session,
                        "printf 'ZSHENV=%s ZSHRC=%s ZDOTDIR=%s\\n' \"$EVERYWHERE_TEST_ZSHENV\" \"$EVERYWHERE_TEST_ZSHRC\" \"$ZDOTDIR\"",
                        ShellType.Zsh,
                        TimeSpan.FromSeconds(15),
                        CancellationToken.None);

                    Assert.Multiple(() =>
                    {
                        Assert.That(run.OutputText, Does.Contain("ZSHENV=1"));
                        Assert.That(run.OutputText, Does.Contain("ZSHRC=1"));
                        Assert.That(run.OutputText, Does.Contain($"ZDOTDIR={customZdotdir}"));
                        Assert.That(run.ExitCode, Is.EqualTo(0));
                    });
                }
                finally
                {
                    try { pty.Kill(); }
                    catch { /* ignore */ }
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable("ZDOTDIR", previousZdotdir);
                Environment.SetEnvironmentVariable("USER_ZDOTDIR", previousUserZdotdir);
                if (Directory.Exists(customZdotdir))
                {
                    Directory.Delete(customZdotdir, recursive: true);
                }
            }
        }
    }

    public enum LargeMultilineExecutionMode
    {
        Rich,
        NoneDefault,
        NoneLineByLine,
    }

    // Regression: commands > 1 KB previously deadlocked in macOS PTY writes (~1,022 B kernel queue),
    // stalled in shellIntegration.zsh per-byte subshell escaping, or lost indentation/blank lines.
    [TestCase(LargeMultilineExecutionMode.Rich)]
    [TestCase(LargeMultilineExecutionMode.NoneDefault)]
    [TestCase(LargeMultilineExecutionMode.NoneLineByLine)]
    public async Task LargeMultilineScript_Over10Kb_PreservesIndentationBlankLinesAndUnicode_WithoutDeadlock(
        LargeMultilineExecutionMode mode)
    {
        var shells = GetAvailableRealShells();
        Assert.That(shells, Is.Not.Empty);

        foreach (var (shellPath, shellType) in shells)
        {
            if (mode == LargeMultilineExecutionMode.NoneLineByLine && shellType == ShellType.PowerShell)
            {
                continue;
            }

            // GNU readline intercepts raw Tab as filename completion in interactive bash when neither
            // shell integration (Rich) nor bracketed paste is active.
            var useTabIndent = mode == LargeMultilineExecutionMode.Rich || shellType != ShellType.Bash;
            var bodyBuilder = new StringBuilder();
            for (var i = 0; i < 160; i++)
            {
                if (i % 15 == 0)
                {
                    bodyBuilder.Append('\n');
                }

                var indent = i % 3 == 0 ? "    " : i % 3 == 1 ? (useTabIndent ? "\t" : "  ") : "        ";
                bodyBuilder.Append(indent)
                    .Append($"line_{i:D3}_中文进度验证_")
                    .Append("abcdefghijklmnopqrstuvwxyz0123456789")
                    .Append('\n');
            }

            var expectedBody = bodyBuilder.ToString().Replace("\r\n", "\n");
            Assert.That(Encoding.UTF8.GetByteCount(expectedBody), Is.GreaterThan(10_000));

            var tempDir = Path.Combine(Path.GetTempPath(), $"everywhere-large-pty-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            try
            {
                var targetFile = Path.Combine(tempDir, "payload.txt");
                var script = shellType == ShellType.PowerShell
                    ? $"$content = @'\n{expectedBody}'@\n[System.IO.File]::WriteAllText('{targetFile.Replace("'", "''")}', $content + \"`n\", [System.Text.UTF8Encoding]::new($false))\nWrite-Output 'LARGE_OK'"
                    : $"cat <<'__EVERYWHERE_EOF__' > '{targetFile.Replace("'", "'\\''")}'\n{expectedBody}__EVERYWHERE_EOF__\necho LARGE_OK";

                PtyOptions options;
                if (mode == LargeMultilineExecutionMode.Rich)
                {
                    options = BuildShellIntegrationPtyOptions(shellPath, shellType, tempDir);
                }
                else
                {
                    options = BuildTestPtyOptions(shellPath, shellType, tempDir);
                    if (mode == LargeMultilineExecutionMode.NoneLineByLine)
                    {
                        if (shellType == ShellType.Zsh && options.Environment is { } zshEnv)
                        {
                            var zdotdir = Path.Combine(tempDir, "no-bp-zdotdir");
                            Directory.CreateDirectory(zdotdir);
                            await File.WriteAllTextAsync(
                                Path.Combine(zdotdir, ".zshrc"),
                                "unset zle_bracketed_paste\nPS1='%# '\n",
                                new UTF8Encoding(false));
                            zshEnv["ZDOTDIR"] = zdotdir;
                        }
                        else if (shellType == ShellType.Bash && options.Environment is { } bashEnv)
                        {
                            var inputRc = Path.Combine(tempDir, "inputrc");
                            await File.WriteAllTextAsync(
                                inputRc,
                                "set enable-bracketed-paste off\n",
                                new UTF8Encoding(false));
                            bashEnv["INPUTRC"] = inputRc;
                        }
                    }
                }

                using var pty = await PtyProvider.SpawnAsync(options, CancellationToken.None);
                try
                {
                    var session = TerminalSession.FromPtyOptions(pty, options);
                    ExecuteStrategy strategy;
                    if (mode == LargeMultilineExecutionMode.Rich)
                    {
                        strategy = await ExecuteStrategy.DetectStrategyAsync(session, shellType, _logger, CancellationToken.None, shellPath);
                        Assert.That(strategy, Is.TypeOf<RichExecuteStrategy>(), $"Expected RichExecuteStrategy for {shellPath}");
                    }
                    else
                    {
                        if (mode == LargeMultilineExecutionMode.NoneLineByLine)
                        {
                            await session.WaitForIdleAsync(TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(150), CancellationToken.None);
                            Assert.That(session.Parser.IsBracketedPasteModeEnabled, Is.False, $"Expected DECSET 2004 disabled for {shellPath}");
                        }
                        strategy = new NoneExecuteStrategy(_logger);
                    }

                    var run = await ExecuteSingleRunAsync(
                        strategy,
                        session,
                        script,
                        shellType,
                        TimeSpan.FromSeconds(25),
                        CancellationToken.None);

                    Assert.That(File.Exists(targetFile), Is.True, $"Target file was not written on {shellPath} ({mode}). Output:\n{run.OutputText}");
                    var actualBody = (await File.ReadAllTextAsync(targetFile, Encoding.UTF8)).Replace("\r\n", "\n");
                    Assert.That(actualBody, Is.EqualTo(expectedBody), $"Content mismatch on {shellPath} ({mode})");
                    Assert.That(run.OutputText, Does.Contain("LARGE_OK"));
                    if (mode == LargeMultilineExecutionMode.Rich)
                    {
                        Assert.That(run.ExitCode, Is.EqualTo(0));
                    }
                }
                finally
                {
                    try { pty.Kill(); }
                    catch { /* ignore */ }
                }
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }
    }

    // Regression: when a foreground child stops consuming stdin so PTY write blocks in the kernel buffer,
    // canceling the execution token must abort promptly and kill the shell instead of hanging forever.
    [TestCase(true)]
    [TestCase(false)]
    public async Task Execute_WhenPtyWriteBufferBlocksAndCanceled_TerminatesPromptly(bool useRichStrategy)
    {
        var (shellPath, shellType) = DetectPlatformShell();
        var options = useRichStrategy
            ? BuildShellIntegrationPtyOptions(shellPath, shellType)
            : BuildTestPtyOptions(shellPath, shellType);

        using var pty = await PtyProvider.SpawnAsync(options, CancellationToken.None);
        var session = TerminalSession.FromPtyOptions(pty, options);
        try
        {
            ExecuteStrategy strategy = useRichStrategy
                ? await ExecuteStrategy.DetectStrategyAsync(session, shellType, _logger, CancellationToken.None, shellPath)
                : new NoneExecuteStrategy(_logger);
            if (useRichStrategy)
            {
                Assert.That(strategy, Is.TypeOf<RichExecuteStrategy>());
                // Cache bracketed-paste capability while the shell is at the prompt (before `sleep 90`
                // causes zsh preexec to emit DECSET ?2004l), so `hugePayload` enters WriteInputWhileDrainingAsync.
                Assert.That(await session.IsBracketedPasteInputSupportedAsync(shellType, CancellationToken.None), Is.True);
            }

            using var shellProcess = Process.GetProcessById(pty.Pid);

            // Occupy the foreground without consuming stdin so the subsequent 20 KB payload fills the kernel PTY queue.
            var blockerCommand = shellType == ShellType.PowerShell ? "Start-Sleep -Seconds 90\r" : "sleep 90\r";
            await session.WriteInputAsync(blockerCommand, CancellationToken.None);
            await Task.Delay(300);
            await session.WaitForIdleAsync(TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(50), CancellationToken.None);

            var hugePayload = string.Join('\n', Enumerable.Range(0, 260).Select(static i => $"echo BLOCKED_LINE_{i:D3}_" + new string('x', 60)));
            using var cancelCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
            var sw = Stopwatch.StartNew();

            var ex = await Assert.CatchAsync<OperationCanceledException>(async () =>
                await DrainExecuteAsync(strategy, session, hugePayload, shellType, TimeSpan.FromSeconds(30), cancelCts.Token));
            sw.Stop();

            Assert.Multiple(() =>
            {
                Assert.That(ex, Is.Not.Null);
                Assert.That(sw.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)));
            });

            await shellProcess.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            await session.WaitForPendingOperationsBeforeDisposeAsync(TimeSpan.FromSeconds(1));

            if (OperatingSystem.IsWindows())
            {
                await session.CancelPendingReadAsync();
            }
            else
            {
                session.DiscardPendingRead();
            }
        }
    }

    // Regression: canceling execution must kill the entire process tree including SIGHUP-ignoring grandchildren.
    [TestCase(true)]
    [TestCase(false)]
    public async Task Execute_WhenCanceledWithSighupIgnoringGrandchild_KillsEntireProcessTree(bool useRichStrategy)
    {
        var (shellPath, shellType) = DetectPlatformShell();
        var options = useRichStrategy
            ? BuildShellIntegrationPtyOptions(shellPath, shellType)
            : BuildTestPtyOptions(shellPath, shellType);

        using var pty = await PtyProvider.SpawnAsync(options, CancellationToken.None);
        var session = TerminalSession.FromPtyOptions(pty, options);
        try
        {
            ExecuteStrategy strategy = useRichStrategy
                ? await ExecuteStrategy.DetectStrategyAsync(session, shellType, _logger, CancellationToken.None, shellPath)
                : new NoneExecuteStrategy(_logger);
            if (useRichStrategy)
            {
                Assert.That(strategy, Is.TypeOf<RichExecuteStrategy>());
            }

            using var shellProcess = Process.GetProcessById(pty.Pid);
            var command = shellType == ShellType.PowerShell
                ? "& (Get-Process -Id $PID).Path -NoProfile -Command 'Write-Output \"child=$PID\"; & (Get-Process -Id $PID).Path -NoProfile -Command \"Write-Output grandchild=`$PID; Start-Sleep -Seconds 90\"'"
                : "sh -c 'trap \"\" HUP; (trap \"\" HUP; sleep 90) & echo \"child=$$ grandchild=$!\"; wait'";

            using var cancelCts = new CancellationTokenSource();
            using var safetyTimeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancelCts.Token, safetyTimeoutCts.Token);
            var runOutputText = string.Empty;
            var sw = Stopwatch.StartNew();
            await Assert.CatchAsync<OperationCanceledException>(async () =>
            {
                await foreach (var run in strategy.ExecuteAsync(session, command, shellType, TimeSpan.FromSeconds(30), linkedCts.Token))
                {
                    var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
                    while (DateTimeOffset.UtcNow < deadline && !linkedCts.IsCancellationRequested)
                    {
                        runOutputText = run.OutputText;
                        if (System.Text.RegularExpressions.Regex.IsMatch(runOutputText, @"child=\d+") &&
                            System.Text.RegularExpressions.Regex.IsMatch(runOutputText, @"grandchild=\d+"))
                        {
                            break;
                        }

                        await Task.Delay(50, linkedCts.Token);
                    }

                    await cancelCts.CancelAsync();
                    await run.WaitAsync(linkedCts.Token);
                }
            });
            sw.Stop();
            Assert.That(cancelCts.IsCancellationRequested, Is.True, "Test safety timeout elapsed before child/grandchild PIDs were observed.");

            var childMatch = System.Text.RegularExpressions.Regex.Match(runOutputText, @"child=(\d+)");
            var grandchildMatch = System.Text.RegularExpressions.Regex.Match(runOutputText, @"grandchild=(\d+)");
            Assert.Multiple(() =>
            {
                Assert.That(childMatch.Success, Is.True, $"Missing child PID in output:\n{runOutputText}");
                Assert.That(grandchildMatch.Success, Is.True, $"Missing grandchild PID in output:\n{runOutputText}");
                Assert.That(sw.Elapsed, Is.LessThan(TimeSpan.FromSeconds(8)));
            });

            var childPid = int.Parse(childMatch.Groups[1].Value);
            var grandchildPid = int.Parse(grandchildMatch.Groups[1].Value);

            await shellProcess.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await WaitForProcessExitByIdAsync(childPid, TimeSpan.FromSeconds(5));
            await WaitForProcessExitByIdAsync(grandchildPid, TimeSpan.FromSeconds(5));
        }
        finally
        {
            await session.WaitForPendingOperationsBeforeDisposeAsync(TimeSpan.FromSeconds(1));

            if (OperatingSystem.IsWindows())
            {
                await session.CancelPendingReadAsync();
            }
            else
            {
                session.DiscardPendingRead();
            }
        }
    }

    private static List<(string ShellPath, ShellType Type)> GetAvailableRealShells()
    {
        var shells = new List<(string ShellPath, ShellType Type)>();
        if (OperatingSystem.IsWindows())
        {
            if ((FindInPath("pwsh.exe") ?? FindInPath("pwsh")) is { } pwsh)
            {
                shells.Add((pwsh, ShellType.PowerShell));
            }

            var legacyPs = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                @"WindowsPowerShell\v1.0\powershell.exe");
            if (File.Exists(legacyPs))
            {
                shells.Add((legacyPs, ShellType.PowerShell));
            }

            return shells;
        }

        if (OperatingSystem.IsMacOS())
        {
            if (File.Exists("/bin/zsh")) shells.Add(("/bin/zsh", ShellType.Zsh));
            if (File.Exists("/bin/bash")) shells.Add(("/bin/bash", ShellType.Bash));
            return shells;
        }

        var bash = File.Exists("/bin/bash") ? "/bin/bash" : FindInPath("bash");
        if (bash is not null) shells.Add((bash, ShellType.Bash));
        var zsh = File.Exists("/bin/zsh") ? "/bin/zsh" : FindInPath("zsh");
        if (zsh is not null) shells.Add((zsh, ShellType.Zsh));
        return shells;
    }

    private static async Task WaitForProcessExitByIdAsync(int pid, TimeSpan timeout)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            await process.WaitForExitAsync().WaitAsync(timeout);
        }
        catch (ArgumentException)
        {
            // Process already exited before lookup.
        }
    }

    // Regression: normal command completion must not abort or kill the underlying PTY session,
    // allowing subsequent commands to run on the same TerminalSession.
    [TestCase(true)]
    [TestCase(false)]
    public async Task Execute_WhenCompletedNormally_PreservesSessionForSubsequentCommand(bool useRichStrategy)
    {
        var (shellPath, shellType) = DetectPlatformShell();
        var options = useRichStrategy
            ? BuildShellIntegrationPtyOptions(shellPath, shellType)
            : BuildTestPtyOptions(shellPath, shellType);

        using var pty = await PtyProvider.SpawnAsync(options, CancellationToken.None);
        var session = TerminalSession.FromPtyOptions(pty, options);
        try
        {
            ExecuteStrategy strategy = useRichStrategy
                ? await ExecuteStrategy.DetectStrategyAsync(session, shellType, _logger, CancellationToken.None, shellPath)
                : new NoneExecuteStrategy(_logger);
            if (useRichStrategy)
            {
                Assert.That(strategy, Is.TypeOf<RichExecuteStrategy>());
            }

            var firstCommand = shellType == ShellType.PowerShell ? "Write-Output 'FIRST_RUN'" : "echo FIRST_RUN";
            var secondCommand = shellType == ShellType.PowerShell ? "Write-Output 'SECOND_RUN'" : "echo SECOND_RUN";

            var firstRun = await ExecuteSingleRunAsync(strategy, session, firstCommand, shellType, TimeSpan.FromSeconds(15), CancellationToken.None);
            var secondRun = await ExecuteSingleRunAsync(strategy, session, secondCommand, shellType, TimeSpan.FromSeconds(15), CancellationToken.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(firstRun.OutputText, Does.Contain("FIRST_RUN"));
                Assert.That(secondRun.OutputText, Does.Contain("SECOND_RUN"));
                Assert.That(pty.WaitForExit(0), Is.False, "Normal command completion must not terminate the shell.");
                if (useRichStrategy)
                {
                    Assert.That(firstRun.ExitCode, Is.Zero);
                    Assert.That(secondRun.ExitCode, Is.Zero);
                }
            }
        }
        finally
        {
            try { pty.Kill(); }
            catch { /* ignore */ }

            if (OperatingSystem.IsWindows())
            {
                await session.CancelPendingReadAsync();
            }
            else
            {
                session.DiscardPendingRead();
            }
        }
    }

    [Test]
    public async Task DetectAndExecute_RealWindowsPowerShellHosts_UseRichStrategy()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Ignore("Windows PowerShell host test only runs on Windows.");
            return;
        }

        var hosts = new List<string>();
        var legacyPs = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            @"WindowsPowerShell\v1.0\powershell.exe");
        if (File.Exists(legacyPs)) hosts.Add(legacyPs);
        if (FindInPath("pwsh.exe") is { } pwsh) hosts.Add(pwsh);
        Assert.That(hosts, Is.Not.Empty);

        foreach (var shellPath in hosts)
        {
            await AssertRichHostRunAsync(
                shellPath,
                script: "Write-Output 'SINGLE_OK'; cmd.exe /d /c \"exit 23\"",
                expectedText: "SINGLE_OK",
                expectedExitCode: 23);

            await AssertRichHostRunAsync(
                shellPath,
                script: "cmd.exe /d /c \"exit 23\"; Write-Output 'RECOVERED_OK'",
                expectedText: "RECOVERED_OK",
                expectedExitCode: 0);

            await AssertRichHostRunAsync(
                shellPath,
                script: "Write-Output '50%'; Start-Sleep -Seconds 2; Write-Output 'FINISHED'; cmd.exe /d /c \"exit 23\"",
                expectedText: "FINISHED",
                expectedExitCode: 23);

            await AssertRichHostRunAsync(
                shellPath,
                script: "$first = 'MULTI_ONE'\n$second = 'MULTI_TWO'\nWrite-Output \"$first|$second\"",
                expectedText: "MULTI_ONE|MULTI_TWO",
                expectedExitCode: 0);
        }

        async Task AssertRichHostRunAsync(string shellPath, string script, string expectedText, int expectedExitCode)
        {
            var options = BuildShellIntegrationPtyOptions(shellPath, ShellType.PowerShell);
            using var pty = await PtyProvider.SpawnAsync(options, CancellationToken.None);
            try
            {
                var session = TerminalSession.FromPtyOptions(pty, options);
                var strategy = await ExecuteStrategy.DetectStrategyAsync(
                    session,
                    ShellType.PowerShell,
                    _logger,
                    CancellationToken.None,
                    shellPath);

                Assert.That(strategy, Is.TypeOf<RichExecuteStrategy>(), $"Expected RichExecuteStrategy for {shellPath}");

                var run = await ExecuteSingleRunAsync(
                    strategy,
                    session,
                    script,
                    ShellType.PowerShell,
                    timeout: TimeSpan.FromSeconds(15),
                    CancellationToken.None);
                Assert.That(run.OutputText, Does.Contain(expectedText));
                Assert.That(run.ExitCode, Is.EqualTo(expectedExitCode));
            }
            finally
            {
                try { pty.Kill(); }
                catch
                {
                    // Ignore if shell already exited.
                }
            }
        }
    }

    #endregion

    #region Cross-Platform Shell Execution Matrix

    [Test]
    public async Task Matrix_PowerShell_SingleLine()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Ignore("PowerShell test only runs on Windows");
            return;
        }

        var (shellPath, shellType) = DetectPlatformShell();
        _logger.LogInformation("Detected shell: {ShellPath} (type: {ShellType})", shellPath, shellType);
        Assert.That(shellType, Is.EqualTo(ShellType.PowerShell));

        var options = BuildTestPtyOptions(shellPath, shellType);
        using var pty = await PtyProvider.SpawnAsync(options, CancellationToken.None);
        var session = TerminalSession.FromPtyOptions(pty, options);

        var strategy = new NoneExecuteStrategy(_logger);
        var result = await ExecuteSingleRunAsync(strategy, 
            session,
            script: "Write-Host \"MATRIX_PS_TEST\"",
            shellType,
            timeout: TimeSpan.FromSeconds(15),
            cancellationToken: CancellationToken.None);

        _logger.LogInformation("[PowerShell] Output: {Output}", result.OutputText);
        Assert.That(result.OutputText, Does.Contain("MATRIX_PS_TEST"));
    }

    [Test]
    public async Task Matrix_PowerShell_MultiLine()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Ignore("PowerShell test only runs on Windows");
            return;
        }

        var (shellPath, shellType) = DetectPlatformShell();
        var options = BuildTestPtyOptions(shellPath, shellType);
        using var pty = await PtyProvider.SpawnAsync(options, CancellationToken.None);
        var session = TerminalSession.FromPtyOptions(pty, options);

        var strategy = new NoneExecuteStrategy(_logger);
        var result = await ExecuteSingleRunAsync(strategy, 
            session,
            script: "Write-Host \"PS_LINE1\"\nWrite-Host \"PS_LINE2\"",
            shellType,
            timeout: TimeSpan.FromSeconds(15),
            cancellationToken: CancellationToken.None);

        _logger.LogInformation("[PowerShell MultiLine] Output: {Output}", result.OutputText);
        Assert.That(result.OutputText, Does.Contain("PS_LINE1"));
        Assert.That(result.OutputText, Does.Contain("PS_LINE2"));
    }

    [Test]
    public async Task Matrix_Bash_SingleLine()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("Bash test only runs on Unix");
            return;
        }

        var (shellPath, shellType) = DetectPlatformShell();
        var options = BuildTestPtyOptions(shellPath, shellType);
        using var pty = await PtyProvider.SpawnAsync(options, CancellationToken.None);
        var session = TerminalSession.FromPtyOptions(pty, options);

        var strategy = new NoneExecuteStrategy(_logger);
        var result = await ExecuteSingleRunAsync(strategy, 
            session,
            script: "echo \"MATRIX_BASH_TEST\"",
            shellType,
            timeout: TimeSpan.FromSeconds(15),
            cancellationToken: CancellationToken.None);

        _logger.LogInformation("[Bash] Output: {Output}", result.OutputText);
        Assert.That(result.OutputText, Does.Contain("MATRIX_BASH_TEST"));
    }

    [Test]
    public async Task Matrix_Bash_MultiLine()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("Bash test only runs on Unix");
            return;
        }

        var (shellPath, shellType) = DetectPlatformShell();
        var options = BuildTestPtyOptions(shellPath, shellType);
        using var pty = await PtyProvider.SpawnAsync(options, CancellationToken.None);
        var session = TerminalSession.FromPtyOptions(pty, options);

        var strategy = new NoneExecuteStrategy(_logger);
        var result = await ExecuteSingleRunAsync(strategy, 
            session,
            script: "echo \"BASH_L1\"\necho \"BASH_L2\"",
            shellType,
            timeout: TimeSpan.FromSeconds(15),
            cancellationToken: CancellationToken.None);

        _logger.LogInformation("[Bash MultiLine] Output: {Output}", result.OutputText);
        Assert.That(result.OutputText, Does.Contain("BASH_L1"));
        Assert.That(result.OutputText, Does.Contain("BASH_L2"));
    }

    [Test]
    public async Task Matrix_Zsh_SingleLine()
    {
        if (!OperatingSystem.IsMacOS())
        {
            Assert.Ignore("Zsh test only runs on macOS");
            return;
        }

        var (shellPath, shellType) = DetectPlatformShell();
        Assert.That(shellType, Is.EqualTo(ShellType.Zsh));

        var options = BuildTestPtyOptions(shellPath, shellType);
        using var pty = await PtyProvider.SpawnAsync(options, CancellationToken.None);
        var session = TerminalSession.FromPtyOptions(pty, options);

        var strategy = new NoneExecuteStrategy(_logger);
        var result = await ExecuteSingleRunAsync(strategy, 
            session,
            script: "echo \"MATRIX_ZSH_TEST\"",
            shellType,
            timeout: TimeSpan.FromSeconds(15),
            cancellationToken: CancellationToken.None);

        _logger.LogInformation("[Zsh] Output: {Output}", result.OutputText);
        Assert.That(result.OutputText, Does.Contain("MATRIX_ZSH_TEST"));
    }

    [Test]
    public async Task Matrix_Zsh_MultiLine()
    {
        if (!OperatingSystem.IsMacOS())
        {
            Assert.Ignore("Zsh test only runs on macOS");
            return;
        }

        var (shellPath, shellType) = DetectPlatformShell();
        var options = BuildTestPtyOptions(shellPath, shellType);
        using var pty = await PtyProvider.SpawnAsync(options, CancellationToken.None);
        var session = TerminalSession.FromPtyOptions(pty, options);

        var strategy = new NoneExecuteStrategy(_logger);
        var result = await ExecuteSingleRunAsync(strategy, 
            session,
            script: "echo \"ZSH_L1\"\necho \"ZSH_L2\"",
            shellType,
            timeout: TimeSpan.FromSeconds(15),
            cancellationToken: CancellationToken.None);

        _logger.LogInformation("[Zsh MultiLine] Output: {Output}", result.OutputText);
        Assert.That(result.OutputText, Does.Contain("ZSH_L1"));
        Assert.That(result.OutputText, Does.Contain("ZSH_L2"));
    }

    #endregion

    #region Output Order Regression Tests (regression: multi-line output reversal)

    [Test]
    public async Task RichStrategy_MultiLine_Simulated_OutputPreservesOrder()
    {
        // Regression: multi-line output must preserve line order (1,2,3, not 3,2,1).
        var sb = new StringBuilder();
        sb.Append("\e]633;A\a");
        sb.Append("\e]633;B\a");
        sb.Append("\r\n");
        sb.Append("\e]633;E;seq 1 5\a");
        sb.Append("\e]633;C\a");
        // Output lines MUST be captured in the order they arrive
        sb.Append("1\r\n2\r\n3\r\n4\r\n5\r\n");
        sb.Append("\e]633;D;0\a");
        sb.Append("\e]633;A\a");

        var (session, _) = CreateMockPty(Encoding.UTF8.GetBytes(sb.ToString()));
        var strategy = new RichExecuteStrategy(_logger);
        var result = await ExecuteSingleRunAsync(strategy, 
            session,
            script: "seq 1 5",
            ShellType.Unknown,
            timeout: TimeSpan.FromSeconds(10),
            cancellationToken: CancellationToken.None);

        _logger.LogInformation("Rich order regression output: '{Output}'", result.OutputText);

        var normalized = result.OutputText.Replace("\r\n", "\n").Replace("\r", "\n");
        Assert.That(
            normalized,
            Does.Contain("1"),
            "Output must contain the first line");
        Assert.That(
            normalized,
            Does.Contain("5"),
            "Output must contain the last line");

        // Verify 1 appears before 2, 2 before 3, etc.
        var idx1 = normalized.IndexOf('1', StringComparison.Ordinal);
        var idx2 = normalized.IndexOf('2', StringComparison.Ordinal);
        var idx3 = normalized.IndexOf('3', StringComparison.Ordinal);
        var idx4 = normalized.IndexOf('4', StringComparison.Ordinal);
        var idx5 = normalized.IndexOf('5', StringComparison.Ordinal);

        Assert.That(idx1, Is.LessThan(idx2), "'1' must appear before '2'");
        Assert.That(idx2, Is.LessThan(idx3), "'2' must appear before '3'");
        Assert.That(idx3, Is.LessThan(idx4), "'3' must appear before '4'");
        Assert.That(idx4, Is.LessThan(idx5), "'4' must appear before '5'");
        Assert.That(result.ExitCode, Is.EqualTo(0));
    }

    [Test]
    public async Task RichStrategy_MultiLine_MultiC_Simulated_OutputPreservesOrder()
    {
        // Regression: multiple C (CommandExecuted) markers from multi-line paste
        // must not cause output reversal.
        var sb = new StringBuilder();
        sb.Append("\e]633;A\a");
        sb.Append("\e]633;B\a");
        sb.Append("\r\n");
        // First command
        sb.Append("\e]633;E;Write-Host 'A'\a");
        sb.Append("\e]633;C\a");
        sb.Append("A\r\n");
        // Second command
        sb.Append("\e]633;E;Write-Host 'B'\a");
        sb.Append("\e]633;C\a");
        sb.Append("B\r\n");
        // Third command
        sb.Append("\e]633;E;Write-Host 'C'\a");
        sb.Append("\e]633;C\a");
        sb.Append("C\r\n");
        sb.Append("\e]633;D;0\a");
        sb.Append("\e]633;A\a");

        var (session, _) = CreateMockPty(Encoding.UTF8.GetBytes(sb.ToString()));
        var strategy = new RichExecuteStrategy(_logger);
        var result = await ExecuteSingleRunAsync(strategy, 
            session,
            script: "Write-Host 'A'\nWrite-Host 'B'\nWrite-Host 'C'",
            ShellType.Unknown,
            timeout: TimeSpan.FromSeconds(10),
            cancellationToken: CancellationToken.None);

        _logger.LogInformation("Rich multi-C order output: '{Output}'", result.OutputText);

        var normalized = result.OutputText.Replace("\r\n", "\n").Replace("\r", "\n");
        var idxA = normalized.IndexOf('A', StringComparison.Ordinal);
        var idxB = normalized.IndexOf('B', StringComparison.Ordinal);
        var idxC = normalized.IndexOf('C', StringComparison.Ordinal);

        Assert.That(idxA, Is.GreaterThanOrEqualTo(0), "Must contain 'A'");
        Assert.That(idxB, Is.GreaterThanOrEqualTo(0), "Must contain 'B'");
        Assert.That(idxC, Is.GreaterThanOrEqualTo(0), "Must contain 'C'");
        Assert.That(idxA, Is.LessThan(idxB), "'A' must appear before 'B' (multi-C marker order)");
        Assert.That(idxB, Is.LessThan(idxC), "'B' must appear before 'C' (multi-C marker order)");
    }

    [Test]
    public async Task NoneStrategy_MultiLine_OutputPreservesOrder()
    {
        // Integration test: verify that multi-line output from a real shell
        // preserves chronological order.
        var (shellPath, shellType) = DetectPlatformShell();
        _logger.LogInformation(
            "Testing multi-line output order on {Shell} ({ShellType})",
            shellPath,
            shellType);

        var options = BuildTestPtyOptions(shellPath, shellType);
        using var pty = await PtyProvider.SpawnAsync(options, CancellationToken.None);
        var session = TerminalSession.FromPtyOptions(pty, options);

        var strategy = new NoneExecuteStrategy(_logger);
        string script;
        if (shellType == ShellType.PowerShell)
        {
            // Generate ordered output: 1, 2, 3, 4, 5
            script = "1..5 | ForEach-Object { Write-Host $_ }";
        }
        else
        {
            script = "seq 1 5";
        }

        var result = await ExecuteSingleRunAsync(strategy, 
            session,
            script: script,
            shellType,
            timeout: TimeSpan.FromSeconds(15),
            cancellationToken: CancellationToken.None);

        _logger.LogInformation("[None Order] Output: {Output}", result.OutputText);

        var normalized = result.OutputText.Replace("\r\n", "\n").Replace("\r", "\n");

        var lines = normalized
            .Split('\n')
            .Select(line => line.Trim())
            .ToArray();

        var idx1 = Array.IndexOf(lines, "1");
        var idx2 = Array.IndexOf(lines, "2");
        var idx3 = Array.IndexOf(lines, "3");
        var idx4 = Array.IndexOf(lines, "4");
        var idx5 = Array.IndexOf(lines, "5");

        Assert.That(idx1, Is.GreaterThanOrEqualTo(0), "Must contain output line '1'");
        Assert.That(idx2, Is.GreaterThanOrEqualTo(0), "Must contain output line '2'");
        Assert.That(idx3, Is.GreaterThanOrEqualTo(0), "Must contain output line '3'");
        Assert.That(idx4, Is.GreaterThanOrEqualTo(0), "Must contain output line '4'");
        Assert.That(idx5, Is.GreaterThanOrEqualTo(0), "Must contain output line '5'");

        Assert.That(
            idx1,
            Is.LessThan(idx2),
            $"Output order violated: '1' (at {idx1}) should be before '2' (at {idx2}). Output:\n{result.OutputText}");
        Assert.That(
            idx2,
            Is.LessThan(idx3),
            $"Output order violated: '2' (at {idx2}) should be before '3' (at {idx3}). Output:\n{result.OutputText}");
        Assert.That(
            idx3,
            Is.LessThan(idx4),
            $"Output order violated: '3' (at {idx3}) should be before '4' (at {idx4}). Output:\n{result.OutputText}");
        Assert.That(
            idx4,
            Is.LessThan(idx5),
            $"Output order violated: '4' (at {idx4}) should be before '5' (at {idx5}). Output:\n{result.OutputText}");
    }

    [Test]
    public async Task NoneStrategy_MultiLineCommand_OutputPreservesOrder()
    {
        // Regression: when sending multi-line commands (line by line via NoneStrategy),
        // the output from each line must arrive in chronological order.
        var (shellPath, shellType) = DetectPlatformShell();
        _logger.LogInformation(
            "Testing multi-line command output order on {Shell} ({ShellType})",
            shellPath,
            shellType);

        var options = BuildTestPtyOptions(shellPath, shellType);
        using var pty = await PtyProvider.SpawnAsync(options, CancellationToken.None);
        var session = TerminalSession.FromPtyOptions(pty, options);

        var strategy = new NoneExecuteStrategy(_logger);
        string script;
        if (shellType == ShellType.PowerShell)
        {
            script = "Write-Host 'FIRST_OUT'\nWrite-Host 'SECOND_OUT'\nWrite-Host 'THIRD_OUT'";
        }
        else
        {
            script = "echo 'FIRST_OUT'\necho 'SECOND_OUT'\necho 'THIRD_OUT'";
        }

        var result = await ExecuteSingleRunAsync(strategy, 
            session,
            script: script,
            shellType,
            timeout: TimeSpan.FromSeconds(20),
            cancellationToken: CancellationToken.None);

        _logger.LogInformation("[None MultiCmd Order] Output: {Output}", result.OutputText);

        var normalized = result.OutputText.Replace("\r\n", "\n").Replace("\r", "\n");

        var idxFirst = normalized.IndexOf("FIRST_OUT", StringComparison.Ordinal);
        var idxSecond = normalized.IndexOf("SECOND_OUT", StringComparison.Ordinal);
        var idxThird = normalized.IndexOf("THIRD_OUT", StringComparison.Ordinal);

        Assert.That(idxFirst, Is.GreaterThanOrEqualTo(0), "Must contain FIRST_OUT");
        Assert.That(idxSecond, Is.GreaterThanOrEqualTo(0), "Must contain SECOND_OUT");
        Assert.That(idxThird, Is.GreaterThanOrEqualTo(0), "Must contain THIRD_OUT");
        Assert.That(
            idxFirst,
            Is.LessThan(idxSecond),
            $"FIRST_OUT (at {idxFirst}) must appear before SECOND_OUT (at {idxSecond})");
        Assert.That(
            idxSecond,
            Is.LessThan(idxThird),
            $"SECOND_OUT (at {idxSecond}) must appear before THIRD_OUT (at {idxThird})");
    }

    [Test]
    public async Task NoneStrategy_WhenRunningOutputEndsWithPercentBeforeSilentPeriod_DoesNotPrematurelyComplete()
    {
        await using var readerStream = new DelayedReadStream(
            (TimeSpan.Zero, Encoding.UTF8.GetBytes("PS C:\\> ")),
            (TimeSpan.FromMilliseconds(600), Encoding.UTF8.GetBytes("long install\r\n50%")),
            (TimeSpan.FromMilliseconds(900), Encoding.UTF8.GetBytes("\r\nFINISHED\r\nPS C:\\> ")),
            (TimeSpan.FromSeconds(10), []));
        var session = CreateMockPty(readerStream);

        var strategy = new NoneExecuteStrategy(_logger);
        var result = await ExecuteSingleRunAsync(
            strategy,
            session,
            script: "long install",
            ShellType.PowerShell,
            timeout: TimeSpan.FromSeconds(10),
            cancellationToken: CancellationToken.None);

        Assert.That(result.OutputText, Does.Contain("50%"));
        Assert.That(result.OutputText, Does.Contain("FINISHED"));
        Assert.That(result.ExitCode, Is.Null);
    }

    [Test]
    public async Task NoneStrategy_WhenSilentPauseExceedsOldTwoSecondFallback_WaitsForPrompt()
    {
        await using var readerStream = new DelayedReadStream(
            (TimeSpan.Zero, Encoding.UTF8.GetBytes("PS C:\\> ")),
            (TimeSpan.FromMilliseconds(600), Encoding.UTF8.GetBytes("download\r\ndownloading\r\n")),
            (TimeSpan.FromMilliseconds(2600), Encoding.UTF8.GetBytes("FINISHED\r\nPS C:\\> ")),
            (TimeSpan.FromSeconds(10), []));
        var session = CreateMockPty(readerStream);

        var strategy = new NoneExecuteStrategy(_logger);
        var result = await ExecuteSingleRunAsync(
            strategy,
            session,
            script: "download",
            ShellType.PowerShell,
            timeout: TimeSpan.FromSeconds(10),
            cancellationToken: CancellationToken.None);

        Assert.That(result.OutputText, Does.Contain("downloading"));
        Assert.That(result.OutputText, Does.Contain("FINISHED"));
        Assert.That(result.ExitCode, Is.Null);
    }

    #endregion

    private sealed class ChunkedReadStream(params byte[][] chunks) : Stream
    {
        private readonly Queue<byte[]> _chunks = new(chunks);

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_chunks.Count == 0)
            {
                return ValueTask.FromResult(0);
            }

            var chunk = _chunks.Dequeue();
            var bytesToCopy = Math.Min(chunk.Length, buffer.Length);
            chunk.AsSpan(0, bytesToCopy).CopyTo(buffer.Span);

            if (bytesToCopy < chunk.Length)
            {
                _chunks.Enqueue(chunk[bytesToCopy..]);
            }

            return ValueTask.FromResult(bytesToCopy);
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_chunks.Count == 0)
            {
                return 0;
            }

            var chunk = _chunks.Dequeue();
            var bytesToCopy = Math.Min(chunk.Length, count);
            chunk.AsSpan(0, bytesToCopy).CopyTo(buffer.AsSpan(offset, bytesToCopy));

            if (bytesToCopy < chunk.Length)
            {
                _chunks.Enqueue(chunk[bytesToCopy..]);
            }

            return bytesToCopy;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            throw new NotSupportedException();
        }

        public override void SetLength(long value)
        {
            throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            throw new NotSupportedException();
        }
    }

    private sealed class DelayedReadStream(params (TimeSpan Delay, byte[] Bytes)[] chunks) : Stream
    {
        private readonly Queue<(TimeSpan Delay, byte[] Bytes)> _chunks = new(chunks);

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_chunks.Count == 0)
            {
                return 0;
            }

            var (delay, chunk) = _chunks.Dequeue();
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, cancellationToken);
            }

            var bytesToCopy = Math.Min(chunk.Length, buffer.Length);
            chunk.AsSpan(0, bytesToCopy).CopyTo(buffer.Span);

            if (bytesToCopy < chunk.Length)
            {
                _chunks.Enqueue((TimeSpan.Zero, chunk[bytesToCopy..]));
            }

            return bytesToCopy;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_chunks.Count == 0)
            {
                return 0;
            }

            var (_, chunk) = _chunks.Dequeue();
            var bytesToCopy = Math.Min(chunk.Length, count);
            chunk.AsSpan(0, bytesToCopy).CopyTo(buffer.AsSpan(offset, bytesToCopy));

            if (bytesToCopy < chunk.Length)
            {
                _chunks.Enqueue((TimeSpan.Zero, chunk[bytesToCopy..]));
            }

            return bytesToCopy;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            throw new NotSupportedException();
        }

        public override void SetLength(long value)
        {
            throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            throw new NotSupportedException();
        }
    }

    private sealed class HangingAfterChunkStream(byte[] initialChunk) : Stream
    {
        private bool _sentInitial;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_sentInitial)
            {
                _sentInitial = true;
                var len = Math.Min(initialChunk.Length, buffer.Length);
                initialChunk.AsSpan(0, len).CopyTo(buffer.Span);
                return len;
            }

            await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

}
