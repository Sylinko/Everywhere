using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Everywhere.Modding.Toolchain;

/// <summary>
/// Severity classification for build diagnostics produced during mod compilation.
/// </summary>
public enum ModDiagnosticSeverity
{
    /// <summary>Hidden diagnostic suppressed from normal output.</summary>
    Hidden,

    /// <summary>Informational diagnostic message.</summary>
    Info,

    /// <summary>Compiler, analyzer, or MSBuild warning.</summary>
    Warning,

    /// <summary>Fatal build error.</summary>
    Error
}

/// <summary>
/// Represents a structured compiler, XAMLIL, or MSBuild diagnostic emitted during a mod build.
/// </summary>
public sealed record ModBuildDiagnostic(
    ModDiagnosticSeverity Severity,
    string Code,
    string Message,
    string? FilePath = null,
    int? Line = null,
    int? Column = null,
    string? Source = null
);

/// <summary>
/// Options controlling a mod pack build executed via <see cref="ModProjectBuilder"/>.
/// </summary>
public sealed record ModBuildOptions(
    string ProjectPath,
    string EverywhereHost,
    string Configuration = "Release",
    string? OutputPackagePath = null,
    string? RestoreSources = null,
    string? NuGetPackageFolders = null,
    bool IsOfflineRestore = false,
    IReadOnlyDictionary<string, string>? AdditionalProperties = null,
    TimeSpan? Timeout = null
);

/// <summary>
/// Summarizes the outcome of <see cref="ModProjectBuilder.BuildPackageAsync"/>.
/// </summary>
public sealed record ModBuildResult(
    bool IsSuccess,
    int ExitCode,
    string? PackagePath,
    IReadOnlyList<ModBuildDiagnostic> Diagnostics,
    string StandardOutput,
    string StandardError,
    TimeSpan Duration
);

/// <summary>
/// Builds and packs Everywhere mod projects out-of-process with isolated SDK environment and structured diagnostics.
/// </summary>
public sealed partial class ModProjectBuilder
{
    private static readonly Regex MsBuildDiagnosticRegex = MyMsBuildDiagnosticRegex();

    /// <summary>
    /// Compiles and packs the specified mod project via <c>EverywherePack</c>, returning SARIF and MSBuild diagnostics.
    /// </summary>
    public async Task<ModBuildResult> BuildPackageAsync(
        DotNetSdkInstallation sdk,
        ModBuildOptions options,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ProjectPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.EverywhereHost);

        var stopwatch = Stopwatch.StartNew();
        var sarifDir = Path.Combine(Path.GetTempPath(), $"everywhere-mod-build-{Guid.NewGuid():N}");
        Directory.CreateDirectory(sarifDir);
        var sarifPath = Path.Combine(sarifDir, "compiler.sarif");

        try
        {
            var projectPath = Path.GetFullPath(options.ProjectPath);
            var workingDir = Path.GetDirectoryName(projectPath) ?? Directory.GetCurrentDirectory();
            var startInfo = new ProcessStartInfo(sdk.DotNetExecutablePath)
            {
                WorkingDirectory = workingDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            DotNetSdkToolchain.ApplyIsolatedEnvironment(startInfo, sdk);

            startInfo.ArgumentList.Add("msbuild");
            startInfo.ArgumentList.Add(projectPath);
            startInfo.ArgumentList.Add("-restore");
            startInfo.ArgumentList.Add("-t:EverywherePack");
            startInfo.ArgumentList.Add("-nodeReuse:false");
            startInfo.ArgumentList.Add("-m:1");
            startInfo.ArgumentList.Add("-v:minimal");
            startInfo.ArgumentList.Add("-p:UseSharedCompilation=false");
            startInfo.ArgumentList.Add($"-p:Configuration={options.Configuration}");
            startInfo.ArgumentList.Add($"-p:EverywhereHost={options.EverywhereHost}");
            startInfo.ArgumentList.Add($"-p:ErrorLog={sarifPath},version=2.1");

            if (!string.IsNullOrWhiteSpace(options.OutputPackagePath))
            {
                startInfo.ArgumentList.Add($"-p:EverywhereModPackagePath={options.OutputPackagePath}");
            }

            if (!string.IsNullOrWhiteSpace(options.RestoreSources))
            {
                startInfo.ArgumentList.Add($"-p:RestoreSources={options.RestoreSources}");
            }

            if (options.IsOfflineRestore)
            {
                startInfo.ArgumentList.Add("-p:RestoreIgnoreFailedSources=true");
            }

            if (!string.IsNullOrWhiteSpace(options.NuGetPackageFolders))
            {
                startInfo.ArgumentList.Add($"-p:NuGetPackageFolders={options.NuGetPackageFolders}");
            }

            if (options.AdditionalProperties is not null)
            {
                foreach (var (key, value) in options.AdditionalProperties)
                {
                    startInfo.ArgumentList.Add($"-p:{key}={value}");
                }
            }

            using var process = Process.Start(startInfo) ?? throw new InvalidOperationException($"Failed to launch '{sdk.DotNetExecutablePath}'.");

            var timeout = options.Timeout ?? TimeSpan.FromMinutes(5);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);

            var stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);

            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                TryKillProcessTree(process);
                throw;
            }

            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            stopwatch.Stop();

            var diagnostics = await ParseDiagnosticsAsync(sarifPath, stdout, stderr, cancellationToken).ConfigureAwait(false);
            var packagePath = ExtractCreatedPackagePath(stdout);
            var isSuccess = process.ExitCode == 0;

            return new ModBuildResult(
                isSuccess,
                process.ExitCode,
                packagePath,
                diagnostics,
                stdout,
                stderr,
                stopwatch.Elapsed);
        }
        finally
        {
            TryDeleteDirectory(sarifDir);
        }
    }

    internal static IReadOnlyList<ModBuildDiagnostic> ParseSarifDocument(string sarifJson)
    {
        if (string.IsNullOrWhiteSpace(sarifJson))
        {
            return [];
        }

        using var document = JsonDocument.Parse(sarifJson);
        if (!document.RootElement.TryGetProperty("runs", out var runs) || runs.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var diagnostics = new List<ModBuildDiagnostic>();
        foreach (var run in runs.EnumerateArray())
        {
            if (!run.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var result in results.EnumerateArray())
            {
                if (result.ValueKind != JsonValueKind.Object) continue;

                var ruleId = result.TryGetProperty("ruleId", out var ruleEl) && ruleEl.ValueKind == JsonValueKind.String ?
                    ruleEl.GetString() ?? "Unknown" :
                    "Unknown";
                var level = result.TryGetProperty("level", out var levelEl) && levelEl.ValueKind == JsonValueKind.String ?
                    levelEl.GetString() :
                    "warning";

                var message = string.Empty;
                if (result.TryGetProperty("message", out var msgEl))
                {
                    if (msgEl.ValueKind == JsonValueKind.String)
                    {
                        message = msgEl.GetString() ?? string.Empty;
                    }
                    else if (msgEl.ValueKind == JsonValueKind.Object &&
                             msgEl.TryGetProperty("text", out var msgText) &&
                             msgText.ValueKind == JsonValueKind.String)
                    {
                        message = msgText.GetString() ?? string.Empty;
                    }
                }

                string? filePath = null;
                int? line = null;
                int? column = null;

                if (result.TryGetProperty("locations", out var locations) &&
                    locations.ValueKind == JsonValueKind.Array &&
                    locations.GetArrayLength() > 0 &&
                    locations[0].ValueKind == JsonValueKind.Object &&
                    locations[0].TryGetProperty("physicalLocation", out var physical) &&
                    physical.ValueKind == JsonValueKind.Object)
                {
                    if (physical.TryGetProperty("artifactLocation", out var artifact) &&
                        artifact.ValueKind == JsonValueKind.Object &&
                        artifact.TryGetProperty("uri", out var uriEl) &&
                        uriEl.ValueKind == JsonValueKind.String &&
                        uriEl.GetString() is { Length: > 0 } rawUri)
                    {
                        filePath = Uri.TryCreate(rawUri, UriKind.Absolute, out var parsedUri) && parsedUri.IsFile ? parsedUri.LocalPath : rawUri;
                    }

                    if (physical.TryGetProperty("region", out var region) &&
                        region.ValueKind == JsonValueKind.Object)
                    {
                        if (region.TryGetProperty("startLine", out var lineEl) && lineEl.TryGetInt32(out var startLine))
                        {
                            line = startLine;
                        }

                        if (region.TryGetProperty("startColumn", out var colEl) && colEl.TryGetInt32(out var startCol))
                        {
                            column = startCol;
                        }
                    }
                }

                var severity = level?.ToLowerInvariant() switch
                {
                    "error" => ModDiagnosticSeverity.Error,
                    "note" => ModDiagnosticSeverity.Info,
                    "none" => ModDiagnosticSeverity.Hidden,
                    _ => ModDiagnosticSeverity.Warning
                };

                diagnostics.Add(new ModBuildDiagnostic(severity, ruleId, message, filePath, line, column, "sarif"));
            }
        }

        return diagnostics;
    }

    internal static IReadOnlyList<ModBuildDiagnostic> ParseTextDiagnostics(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var results = new List<ModBuildDiagnostic>();
        foreach (var rawLine in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var match = MsBuildDiagnosticRegex.Match(rawLine);
            if (!match.Success) continue;

            var location = match.Groups["loc"].Value.Trim();
            var severityText = match.Groups["severity"].Value;
            var code = match.Groups["code"].Value.Trim();
            var message = match.Groups["message"].Value.Trim();
            var severity = string.Equals(severityText, "error", StringComparison.OrdinalIgnoreCase) ?
                ModDiagnosticSeverity.Error :
                ModDiagnosticSeverity.Warning;

            int? line = int.TryParse(match.Groups["line"].Value, out var parsedLine) ? parsedLine : null;
            int? column = int.TryParse(match.Groups["col"].Value, out var parsedCol) ? parsedCol : null;

            results.Add(
                new ModBuildDiagnostic(
                    severity,
                    code,
                    message,
                    string.IsNullOrEmpty(location) ? null : location,
                    line,
                    column,
                    "msbuild"));
        }

        return results;
    }

    private static async Task<IReadOnlyList<ModBuildDiagnostic>> ParseDiagnosticsAsync(
        string sarifPath,
        string stdout,
        string stderr,
        CancellationToken cancellationToken
    )
    {
        var combined = new List<ModBuildDiagnostic>();
        var dedupeKeys = new HashSet<(ModDiagnosticSeverity, string, string, int?)>();

        if (File.Exists(sarifPath))
        {
            var sarifText = await File.ReadAllTextAsync(sarifPath, cancellationToken).ConfigureAwait(false);
            foreach (var diag in ParseSarifDocument(sarifText))
            {
                dedupeKeys.Add((diag.Severity, diag.Code, diag.Message, diag.Line));
                combined.Add(diag);
            }
        }

        foreach (var textDiag in ParseTextDiagnostics(stdout).Concat(ParseTextDiagnostics(stderr)))
        {
            if (dedupeKeys.Add((textDiag.Severity, textDiag.Code, textDiag.Message, textDiag.Line)))
            {
                combined.Add(textDiag);
            }
        }

        return combined;
    }

    private static string? ExtractCreatedPackagePath(string stdout)
    {
        foreach (var rawLine in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!rawLine.StartsWith('{') || !rawLine.EndsWith('}'))
            {
                continue;
            }

            try
            {
                using var doc = JsonDocument.Parse(rawLine);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        if (string.Equals(prop.Name, "path", StringComparison.OrdinalIgnoreCase) &&
                            prop.Value.ValueKind == JsonValueKind.String &&
                            prop.Value.GetString() is { Length: > 0 } path)
                        {
                            return path;
                        }
                    }
                }
            }
            catch
            {
                // Ignore non-JSON log lines that happen to start/end with braces.
            }
        }

        return null;
    }

    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Process may have exited concurrently.
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        if (!Directory.Exists(path)) return;
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Ignore temp cleanup failure.
        }
    }

    [GeneratedRegex(
        @"^(?:(?<loc>.*?)(?:\((?<line>\d+)(?:,(?<col>\d+))?\))?\s*:\s*)?(?<severity>error|warning)\s+(?<code>[A-Za-z]+\d+)\s*:\s*(?<message>.*?)(?:\s+\[.*\])?$",
        RegexOptions.IgnoreCase)]
    private static partial Regex MyMsBuildDiagnosticRegex();
}
