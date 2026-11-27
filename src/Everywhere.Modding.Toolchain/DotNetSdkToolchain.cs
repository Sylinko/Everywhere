using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Everywhere.Modding.Toolchain;

/// <summary>
/// Identifies where a resolved .NET SDK installation was discovered.
/// </summary>
public enum DotNetSdkSource
{
    /// <summary>Supplied directly via probe options.</summary>
    Explicit,

    /// <summary>Resolved from <c>EVERYWHERE_DOTNET_ROOT</c> or <c>DOTNET_ROOT</c> environment variables.</summary>
    Environment,

    /// <summary>Resolved from a <c>dotnet</c> executable found on <c>PATH</c>.</summary>
    Path,

    /// <summary>Resolved from an operating system standard installation location.</summary>
    StandardInstallLocation,

    /// <summary>Installed or cached in the Everywhere-managed portable SDK directory.</summary>
    ManagedCache
}

/// <summary>
/// Reports progress phases while ensuring a usable .NET SDK installation.
/// </summary>
public enum DotNetSdkInstallStage
{
    /// <summary>Probing local SDK installations.</summary>
    ProbingLocal,

    /// <summary>Fetching official .NET release metadata.</summary>
    ResolvingReleaseMetadata,

    /// <summary>Downloading the portable .NET SDK archive.</summary>
    DownloadingArchive,

    /// <summary>Extracting the portable .NET SDK archive.</summary>
    ExtractingArchive,

    /// <summary>SDK installation is ready for use.</summary>
    Completed
}

/// <summary>
/// Reports progress during <see cref="DotNetSdkToolchain.EnsureSdkAsync"/>.
/// </summary>
public sealed record DotNetSdkInstallProgress(DotNetSdkInstallStage Stage, double? Fraction = null, string? Detail = null);

/// <summary>
/// Represents a validated .NET SDK installation that can compile Everywhere mods.
/// </summary>
public sealed record DotNetSdkInstallation(
    string DotNetExecutablePath,
    string DotNetRoot,
    string SdkVersion,
    DotNetSdkSource Source
);

/// <summary>
/// Configures local SDK discovery and fallback portable SDK installation.
/// </summary>
public sealed record DotNetSdkProbeOptions(
    string? ExplicitDotNetRoot = null,
    string? ManagedCacheDirectory = null,
    DotNetSdkRequirement? Requirement = null,
    string? TargetRid = null,
    Uri? ReleaseMetadataBaseUri = null,
    TimeSpan? ProbeTimeout = null
);

/// <summary>
/// Discovers existing .NET SDK installations or provisions an isolated portable .NET SDK on demand.
/// </summary>
public sealed class DotNetSdkToolchain
{
    private const string DefaultReleaseMetadataBase = "https://builds.dotnet.microsoft.com/dotnet/release-metadata/";
    private static readonly SemaphoreSlim ProcessGate = new(1, 1);

    private readonly ISdkArchiveDownloader _downloader;
    private readonly Func<HttpClient>? _httpClientFactory;

    /// <summary>
    /// Initializes a new <see cref="DotNetSdkToolchain"/> instance.
    /// </summary>
    public DotNetSdkToolchain(ISdkArchiveDownloader? downloader = null, Func<HttpClient>? httpClientFactory = null)
    {
        _httpClientFactory = httpClientFactory;
        _downloader = downloader ?? new HttpSdkArchiveDownloader(httpClientFactory);
    }

    /// <summary>
    /// Gets the platform-default cache folder for Everywhere-managed portable .NET SDK installations.
    /// </summary>
    public static string GetDefaultManagedCacheDirectory()
    {
        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (string.IsNullOrWhiteSpace(baseDir))
        {
            baseDir = Path.GetTempPath();
        }

        return Path.Combine(baseDir, "Everywhere", "cache", "dotnet-sdk");
    }

    /// <summary>
    /// Returns the runtime identifier used when downloading portable .NET SDK archives (for example <c>win-x64</c>).
    /// </summary>
    public static string GetCurrentSdkRid()
    {
        var os = OperatingSystem.IsWindows() ? "win"
            : OperatingSystem.IsMacOS() ? "osx"
            : "linux";

        var arch = RuntimeInformation.OSArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            Architecture.X86 => "x86",
            Architecture.Arm => "arm",
            _ => RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()
        };

        return $"{os}-{arch}";
    }

    /// <summary>
    /// Applies isolated environment variables to <paramref name="startInfo"/> so <c>dotnet</c> never picks up stale global state.
    /// </summary>
    public static void ApplyIsolatedEnvironment(ProcessStartInfo startInfo, DotNetSdkInstallation sdk)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        ArgumentNullException.ThrowIfNull(sdk);

        startInfo.Environment["DOTNET_ROOT"] = sdk.DotNetRoot;
        startInfo.Environment["DOTNET_MULTILEVEL_LOOKUP"] = "0";
        startInfo.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        startInfo.Environment["DOTNET_NOLOGO"] = "1";
        startInfo.Environment["MSBUILDDISABLENODEREUSE"] = "1";

        var currentPath = startInfo.Environment.TryGetValue("PATH", out var existing) ? existing : Environment.GetEnvironmentVariable("PATH");
        startInfo.Environment["PATH"] = string.IsNullOrEmpty(currentPath) ? sdk.DotNetRoot : $"{sdk.DotNetRoot}{Path.PathSeparator}{currentPath}";
    }

    /// <summary>
    /// Searches machine and managed SDK roots in priority order without triggering a network download.
    /// </summary>
    public async Task<DotNetSdkInstallation?> TryFindLocalSdkAsync(
        DotNetSdkProbeOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        var effectiveOptions = options ?? new DotNetSdkProbeOptions();
        var requirement = effectiveOptions.Requirement ?? DotNetSdkRequirement.Default;
        var probeTimeout = effectiveOptions.ProbeTimeout ?? TimeSpan.FromSeconds(5);
        var managedCacheRoot = effectiveOptions.ManagedCacheDirectory ?? GetDefaultManagedCacheDirectory();

        foreach (var candidate in EnumerateCandidateRoots(effectiveOptions.ExplicitDotNetRoot, managedCacheRoot))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var installation = await ProbeRootAsync(candidate.Root, candidate.Source, requirement, probeTimeout, cancellationToken)
                .ConfigureAwait(false);
            if (installation is not null)
            {
                return installation;
            }
        }

        return null;
    }

    /// <summary>
    /// Returns a compatible local .NET SDK if present, or downloads and verifies the official portable SDK into the managed cache.
    /// </summary>
    public async Task<DotNetSdkInstallation> EnsureSdkAsync(
        DotNetSdkProbeOptions? options = null,
        IProgress<DotNetSdkInstallProgress>? progress = null,
        CancellationToken cancellationToken = default
    )
    {
        var effectiveOptions = options ?? new DotNetSdkProbeOptions();
        var requirement = effectiveOptions.Requirement ?? DotNetSdkRequirement.Default;
        var managedCacheRoot = Path.GetFullPath(effectiveOptions.ManagedCacheDirectory ?? GetDefaultManagedCacheDirectory());

        progress?.Report(new DotNetSdkInstallProgress(DotNetSdkInstallStage.ProbingLocal));
        var existing = await TryFindLocalSdkAsync(effectiveOptions, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            progress?.Report(new DotNetSdkInstallProgress(DotNetSdkInstallStage.Completed, 1d, existing.SdkVersion));
            return existing;
        }

        Directory.CreateDirectory(managedCacheRoot);
        await ProcessGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var crossProcessLock = await AcquireCrossProcessLockAsync(
                    Path.Combine(managedCacheRoot, "install.lock"),
                    cancellationToken)
                .ConfigureAwait(false);

            existing = await TryFindLocalSdkAsync(effectiveOptions, cancellationToken).ConfigureAwait(false);
            if (existing is not null)
            {
                progress?.Report(new DotNetSdkInstallProgress(DotNetSdkInstallStage.Completed, 1d, existing.SdkVersion));
                return existing;
            }

            var rid = effectiveOptions.TargetRid ?? GetCurrentSdkRid();
            var metadataBase = effectiveOptions.ReleaseMetadataBaseUri ?? new Uri(DefaultReleaseMetadataBase, UriKind.Absolute);

            progress?.Report(new DotNetSdkInstallProgress(DotNetSdkInstallStage.ResolvingReleaseMetadata));
            var archiveSpec = await ResolveReleaseArchiveAsync(metadataBase, requirement, rid, cancellationToken).ConfigureAwait(false);

            var downloadsDir = Path.Combine(managedCacheRoot, "downloads", archiveSpec.Version);
            var archivePath = Path.Combine(downloadsDir, archiveSpec.FileName);

            progress?.Report(new DotNetSdkInstallProgress(DotNetSdkInstallStage.DownloadingArchive, 0d, archiveSpec.Version));
            var downloadProgress = progress is null ?
                null :
                new Progress<double>(fraction =>
                    progress.Report(new DotNetSdkInstallProgress(DotNetSdkInstallStage.DownloadingArchive, fraction, archiveSpec.FileName)));

            await _downloader.DownloadAsync(
                    archivePath,
                    [new SdkDownloadMirror(archiveSpec.Url, "Official dotnet builds", Priority: 0)],
                    expectedSize: null,
                    sha512Hex: archiveSpec.Sha512,
                    downloadProgress,
                    cancellationToken)
                .ConfigureAwait(false);

            var installDir = Path.Combine(managedCacheRoot, archiveSpec.Version);
            var stagingDir = Path.Combine(managedCacheRoot, $"{archiveSpec.Version}.staging-{Guid.NewGuid():N}");

            progress?.Report(new DotNetSdkInstallProgress(DotNetSdkInstallStage.ExtractingArchive, 0d, archiveSpec.Version));
            try
            {
                await ExtractArchiveSafelyAsync(archivePath, stagingDir, cancellationToken).ConfigureAwait(false);

                if (Directory.Exists(installDir))
                {
                    Directory.Delete(installDir, recursive: true);
                }

                Directory.Move(stagingDir, installDir);
            }
            catch
            {
                TryDeleteDirectory(stagingDir);
                throw;
            }

            TryDeleteFile(archivePath);

            var installed = await ProbeRootAsync(
                    installDir,
                    DotNetSdkSource.ManagedCache,
                    requirement,
                    effectiveOptions.ProbeTimeout ?? TimeSpan.FromSeconds(5),
                    cancellationToken)
                .ConfigureAwait(false);

            if (installed is null)
            {
                throw new InvalidOperationException(
                    $"Extracted .NET SDK archive '{archiveSpec.Version}' at '{installDir}' does not provide a runnable matching SDK.");
            }

            progress?.Report(new DotNetSdkInstallProgress(DotNetSdkInstallStage.Completed, 1d, installed.SdkVersion));
            return installed;
        }
        finally
        {
            ProcessGate.Release();
        }
    }

    private async Task<SdkArchiveSpec> ResolveReleaseArchiveAsync(
        Uri releaseMetadataBaseUri,
        DotNetSdkRequirement requirement,
        string rid,
        CancellationToken cancellationToken
    )
    {
        var metadataUri = new Uri(releaseMetadataBaseUri, $"{requirement.Channel}/releases.json");
        var ownsClient = _httpClientFactory is null;
        var httpClient = _httpClientFactory?.Invoke() ?? new HttpClient();

        try
        {
            await using var stream = await httpClient.GetStreamAsync(metadataUri, cancellationToken).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);

            if (!document.RootElement.TryGetProperty("releases", out var releasesElement) ||
                releasesElement.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidOperationException($"Release metadata at '{metadataUri}' does not contain a 'releases' array.");
            }

            var candidates = new List<SdkArchiveSpec>();
            var expectedExtension = OperatingSystem.IsWindows() ? ".zip" : ".tar.gz";

            foreach (var release in releasesElement.EnumerateArray())
            {
                if (release.TryGetProperty("sdks", out var sdksElement) && sdksElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var sdkElement in sdksElement.EnumerateArray())
                    {
                        CollectArchiveCandidate(sdkElement, requirement, rid, expectedExtension, candidates);
                    }
                }
                else if (release.TryGetProperty("sdk", out var singleSdkElement) && singleSdkElement.ValueKind == JsonValueKind.Object)
                {
                    CollectArchiveCandidate(singleSdkElement, requirement, rid, expectedExtension, candidates);
                }
            }

            var bestVersion = requirement.SelectBestVersion(candidates.Select(static c => c.Version));
            if (bestVersion is null)
            {
                throw new InvalidOperationException(
                    $"No .NET SDK archive matching '{requirement.Version}' (rollForward: {requirement.RollForward}) for '{rid}' was found in '{metadataUri}'.");
            }

            return candidates.First(c => string.Equals(c.Version, bestVersion, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (ownsClient)
            {
                httpClient.Dispose();
            }
        }
    }

    private static void CollectArchiveCandidate(
        JsonElement sdkElement,
        DotNetSdkRequirement requirement,
        string rid,
        string expectedExtension,
        List<SdkArchiveSpec> candidates
    )
    {
        if (!sdkElement.TryGetProperty("version", out var versionElement) ||
            versionElement.GetString() is not { Length: > 0 } sdkVersion ||
            !requirement.IsSatisfiedBy(sdkVersion))
        {
            return;
        }

        if (!sdkElement.TryGetProperty("files", out var filesElement) ||
            filesElement.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var file in filesElement.EnumerateArray())
        {
            var fileRid = file.TryGetProperty("rid", out var ridEl) ? ridEl.GetString() : null;
            var fileName = file.TryGetProperty("name", out var nameEl) ? nameEl.GetString() : null;
            var url = file.TryGetProperty("url", out var urlEl) ? urlEl.GetString() : null;
            var hash = file.TryGetProperty("hash", out var hashEl) ? hashEl.GetString() : null;

            if (!string.Equals(fileRid, rid, StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(fileName) ||
                !fileName.EndsWith(expectedExtension, StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(url) ||
                string.IsNullOrWhiteSpace(hash))
            {
                continue;
            }

            candidates.Add(new SdkArchiveSpec(sdkVersion, Path.GetFileName(fileName), url, hash));
            break;
        }
    }

    private static async Task ExtractArchiveSafelyAsync(string archivePath, string destinationDirectory, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(destinationDirectory);
        var fullDestination = Path.GetFullPath(destinationDirectory);
        var prefix = EnsureTrailingSeparator(fullDestination);

        if (archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            await using var archiveStream = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            await using var archive = new ZipArchive(archiveStream, ZipArchiveMode.Read);
            foreach (var entry in archive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var targetPath = ResolveSafeExtractionPath(fullDestination, prefix, entry.FullName);
                if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
                {
                    Directory.CreateDirectory(targetPath);
                    continue;
                }

                var parentDir = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrEmpty(parentDir))
                {
                    Directory.CreateDirectory(parentDir);
                }

                await using var entryStream = await entry.OpenAsync(cancellationToken);
                await using var outputStream = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None);
                await entryStream.CopyToAsync(outputStream, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        if (archivePath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ||
            archivePath.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase))
        {
            await using var fileStream = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            await using var gzipStream = new GZipStream(fileStream, CompressionMode.Decompress);
            await using var tarReader = new TarReader(gzipStream);

            while (await tarReader.GetNextEntryAsync(copyData: false, cancellationToken).ConfigureAwait(false) is { } entry)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (entry.EntryType is TarEntryType.SymbolicLink or TarEntryType.HardLink)
                {
                    ValidateRelativeLinkTarget(fullDestination, prefix, entry.Name, entry.LinkName);
                }

                if (entry.EntryType == TarEntryType.Directory)
                {
                    var dirPath = ResolveSafeExtractionPath(fullDestination, prefix, entry.Name);
                    Directory.CreateDirectory(dirPath);
                    continue;
                }

                if (entry.EntryType == TarEntryType.RegularFile)
                {
                    var filePath = ResolveSafeExtractionPath(fullDestination, prefix, entry.Name);
                    var parentDir = Path.GetDirectoryName(filePath);
                    if (!string.IsNullOrEmpty(parentDir))
                    {
                        Directory.CreateDirectory(parentDir);
                    }

                    await entry.ExtractToFileAsync(filePath, overwrite: true, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (entry.EntryType == TarEntryType.SymbolicLink)
                {
                    var linkPath = ResolveSafeExtractionPath(fullDestination, prefix, entry.Name);
                    var parentDir = Path.GetDirectoryName(linkPath);
                    if (!string.IsNullOrEmpty(parentDir))
                    {
                        Directory.CreateDirectory(parentDir);
                    }

                    if (File.Exists(linkPath))
                    {
                        File.Delete(linkPath);
                    }

                    File.CreateSymbolicLink(linkPath, entry.LinkName);
                }
            }

            return;
        }

        throw new NotSupportedException($"Unsupported .NET SDK archive format: '{archivePath}'.");
    }

    private static string ResolveSafeExtractionPath(string fullDestination, string destinationPrefix, string entryName)
    {
        var normalized = entryName.Replace('\\', '/').TrimStart('/');
        var combined = Path.GetFullPath(Path.Combine(fullDestination, normalized));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!combined.StartsWith(destinationPrefix, comparison) && !string.Equals(combined, fullDestination, comparison))
        {
            throw new InvalidDataException($"Archive entry escapes extraction root: '{entryName}'.");
        }

        return combined;
    }

    private static void ValidateRelativeLinkTarget(string fullDestination, string destinationPrefix, string entryName, string? linkTarget)
    {
        if (string.IsNullOrEmpty(linkTarget) || Path.IsPathRooted(linkTarget))
        {
            throw new InvalidDataException($"Unsafe link target in archive entry '{entryName}': '{linkTarget}'.");
        }

        var entryDir = Path.GetDirectoryName(ResolveSafeExtractionPath(fullDestination, destinationPrefix, entryName)) ?? fullDestination;
        var resolvedTarget = Path.GetFullPath(Path.Combine(entryDir, linkTarget));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!resolvedTarget.StartsWith(destinationPrefix, comparison) && !string.Equals(resolvedTarget, fullDestination, comparison))
        {
            throw new InvalidDataException($"Archive link target escapes extraction root: '{entryName}' -> '{linkTarget}'.");
        }
    }

    private static string EnsureTrailingSeparator(string path) =>
        path.EndsWith(Path.DirectorySeparatorChar) ? path : path + Path.DirectorySeparatorChar;

    private static IEnumerable<(string Root, DotNetSdkSource Source)> EnumerateCandidateRoots(
        string? explicitRoot,
        string managedCacheRoot
    )
    {
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        if (!string.IsNullOrWhiteSpace(explicitRoot))
        {
            var full = NormalizeExistingDir(explicitRoot);
            if (full is not null && seen.Add(full))
            {
                yield return (full, DotNetSdkSource.Explicit);
            }
        }

        foreach (var envVar in new[]
                 {
                     "EVERYWHERE_DOTNET_ROOT",
                     "DOTNET_ROOT",
                     $"DOTNET_ROOT_{RuntimeInformation.OSArchitecture.ToString().ToUpperInvariant()}",
                     "DOTNET_ROOT(x86)"
                 })
        {
            var value = Environment.GetEnvironmentVariable(envVar);
            var full = NormalizeExistingDir(value);
            if (full is not null && seen.Add(full))
            {
                yield return (full, DotNetSdkSource.Environment);
            }
        }

        var pathValue = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathValue))
        {
            var exeName = GetDotNetExecutableName();
            foreach (var entry in pathValue.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var full = NormalizeExistingDir(entry);
                if (full is not null && File.Exists(Path.Combine(full, exeName)) && seen.Add(full))
                {
                    yield return (full, DotNetSdkSource.Path);
                }
            }
        }

        foreach (var standardRoot in GetStandardInstallLocations())
        {
            var full = NormalizeExistingDir(standardRoot);
            if (full is not null && seen.Add(full))
            {
                yield return (full, DotNetSdkSource.StandardInstallLocation);
            }
        }

        var fullManagedRoot = NormalizeExistingDir(managedCacheRoot);
        if (fullManagedRoot is not null)
        {
            if (seen.Add(fullManagedRoot))
            {
                yield return (fullManagedRoot, DotNetSdkSource.ManagedCache);
            }

            foreach (var versionDir in Directory.EnumerateDirectories(fullManagedRoot)
                         .OrderByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
            {
                if (Path.GetFileName(versionDir).Contains(".staging-", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var full = NormalizeExistingDir(versionDir);
                if (full is not null && seen.Add(full))
                {
                    yield return (full, DotNetSdkSource.ManagedCache);
                }
            }
        }
    }

    private static IEnumerable<string> GetStandardInstallLocations()
    {
        if (OperatingSystem.IsWindows())
        {
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            if (!string.IsNullOrEmpty(programFiles)) yield return Path.Combine(programFiles, "dotnet");
            if (!string.IsNullOrEmpty(programFilesX86)) yield return Path.Combine(programFilesX86, "dotnet");
            yield break;
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsMacOS())
        {
            yield return "/usr/local/share/dotnet";
            yield return "/usr/local/share/dotnet/x64";
            if (!string.IsNullOrEmpty(home)) yield return Path.Combine(home, ".dotnet");
            yield break;
        }

        yield return "/usr/share/dotnet";
        yield return "/usr/lib/dotnet";
        if (!string.IsNullOrEmpty(home)) yield return Path.Combine(home, ".dotnet");
    }

    private static async Task<DotNetSdkInstallation?> ProbeRootAsync(
        string root,
        DotNetSdkSource source,
        DotNetSdkRequirement requirement,
        TimeSpan probeTimeout,
        CancellationToken cancellationToken
    )
    {
        var executablePath = Path.Combine(root, GetDotNetExecutableName());
        if (!File.Exists(executablePath))
        {
            return null;
        }

        var versions = await TryListSdksAsync(executablePath, root, probeTimeout, cancellationToken).ConfigureAwait(false);
        if (versions.Count == 0)
        {
            // Fallback for minimal mock installations or directory-based SDK trees when host CLI probe cannot run.
            versions = ReadSdkDirectoryNames(root);
        }

        var bestVersion = requirement.SelectBestVersion(versions);
        return bestVersion is null ? null : new DotNetSdkInstallation(executablePath, root, bestVersion, source);
    }

    private static async Task<List<string>> TryListSdksAsync(
        string executablePath,
        string dotNetRoot,
        TimeSpan probeTimeout,
        CancellationToken cancellationToken
    )
    {
        var versions = new List<string>();
        try
        {
            var startInfo = new ProcessStartInfo(executablePath)
            {
                Arguments = "--list-sdks",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                Environment =
                {
                    ["DOTNET_ROOT"] = dotNetRoot,
                    ["DOTNET_MULTILEVEL_LOOKUP"] = "0",
                    ["DOTNET_NOLOGO"] = "1",
                },
            };

            using var process = Process.Start(startInfo);
            if (process is null) return versions;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(probeTimeout);

            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            var stdout = await stdoutTask.ConfigureAwait(false);
            await stderrTask.ConfigureAwait(false);

            if (process.ExitCode != 0) return versions;

            foreach (var rawLine in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var bracketIndex = rawLine.IndexOf('[');
                var versionPart = (bracketIndex >= 0 ? rawLine[..bracketIndex] : rawLine).Trim();
                if (!string.IsNullOrEmpty(versionPart))
                {
                    versions.Add(versionPart);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Probe failures fall through cleanly to directory scanning or next candidate root.
        }

        return versions;
    }

    private static List<string> ReadSdkDirectoryNames(string root)
    {
        var sdkDir = Path.Combine(root, "sdk");
        if (!Directory.Exists(sdkDir)) return [];

        return Directory.EnumerateDirectories(sdkDir)
            .Select(Path.GetFileName)
            .Where(static name => !string.IsNullOrEmpty(name))
            .Select(static name => name ?? string.Empty)
            .ToList();
    }

    private static string? NormalizeExistingDir(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;

        try
        {
            var full = Path.GetFullPath(path.Trim().Trim('"'));
            return Directory.Exists(full) ? full : null;
        }
        catch
        {
            return null;
        }
    }

    private static string GetDotNetExecutableName() => OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";

    private static async Task<FileStream> AcquireCrossProcessLockAsync(string lockFilePath, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(lockFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                await Task.Delay(150, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static void TryDeleteFile(string path)
    {
        if (!File.Exists(path)) return;
        try
        {
            File.Delete(path);
        }
        catch
        {
            // Ignore cleanup failure for transient archive downloads.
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
            // Ignore cleanup failure for staging directories.
        }
    }

    private sealed record SdkArchiveSpec(string Version, string FileName, string Url, string Sha512);
}
