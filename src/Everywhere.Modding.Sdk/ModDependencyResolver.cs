using System.IO.Compression;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Everywhere.Common;
using Everywhere.Modding.Packaging;

namespace Everywhere.Modding.Sdk;

/// <summary>
/// Resolves <c>EverywhereModDependency</c> declarations across staged sibling projects, explicit packages,
/// and embedded host built-in mods for compilation, packaging, and testing.
/// </summary>
internal static class ModDependencyResolver
{
    private const string BuiltInModsPrefix = "Everywhere.BuiltInMods";

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static readonly SdkJsonSerializerContext HostDescriptorJsonContext = new(
        new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            RespectNullableAnnotations = true
        });

    /// <summary>
    /// Resolves declared mod dependencies and emits <c>references.txt</c>, <c>dependencies.txt</c>,
    /// and <c>stages.txt</c> into <paramref name="workDirectory"/>.
    /// </summary>
    public static async Task ResolveAsync(
        string hostDirectory,
        string projectDirectory,
        string workDirectory
    )
    {
        var fullProjectDirectory = Path.GetFullPath(projectDirectory);
        var fullWorkDirectory = Path.GetFullPath(workDirectory);
        Directory.CreateDirectory(fullWorkDirectory);

        var normalizedHostDirectory = NormalizeHostDirectory(hostDirectory);
        var descriptor = ReadHostDescriptor(normalizedHostDirectory, hostDirectory);
        var requests = ReadRequests(Path.Combine(fullWorkDirectory, "requests.txt"));
        var stagedProjects = ReadStagedProjects(Path.Combine(fullWorkDirectory, "staged-projects.txt"));
        var existingReferences = ReadExistingReferenceNames(Path.Combine(fullWorkDirectory, "existing-refs.txt"));

        using var builtInRepository = TryOpenBuiltInRepository(normalizedHostDirectory, descriptor);

        var referencePaths = new List<string>();
        var seenReferencePaths = new HashSet<string>(PathComparer);
        var dependencyLines = new List<string>();
        var stagePaths = new List<string>();
        var seenStagePaths = new HashSet<string>(PathComparer);

        foreach (var request in requests)
        {
            var resolved = await ResolveSingleAsync(
                request,
                descriptor,
                fullProjectDirectory,
                fullWorkDirectory,
                stagedProjects,
                builtInRepository).ConfigureAwait(false);

            if (resolved is null)
            {
                dependencyLines.Add(FormatDependencyLine(request.Id, request.RawVersion, request.IsOptional, request.RawAssemblies));
                continue;
            }

            foreach (var stagePath in resolved.StageDirectories)
            {
                if (seenStagePaths.Add(stagePath))
                {
                    stagePaths.Add(stagePath);
                }
            }

            foreach (var assemblyPath in resolved.ReferenceAssemblyPaths)
            {
                var assemblyName = AssemblyName.GetAssemblyName(assemblyPath).Name;
                if (assemblyName is not null && existingReferences.Contains(assemblyName))
                {
                    continue;
                }

                if (seenReferencePaths.Add(assemblyPath))
                {
                    referencePaths.Add(assemblyPath);
                }
            }

            dependencyLines.Add(FormatDependencyLine(request.Id, resolved.VersionRange, request.IsOptional, resolved.EffectiveAssemblies));
        }

        await WriteAllLinesIfChangedAsync(Path.Combine(fullWorkDirectory, "references.txt"), referencePaths).ConfigureAwait(false);
        await WriteAllLinesIfChangedAsync(Path.Combine(fullWorkDirectory, "dependencies.txt"), dependencyLines).ConfigureAwait(false);
        await WriteAllLinesIfChangedAsync(Path.Combine(fullWorkDirectory, "stages.txt"), stagePaths).ConfigureAwait(false);
    }

    private static async Task<ResolvedDependency?> ResolveSingleAsync(
        DependencyRequest request,
        ModHostDescriptor descriptor,
        string projectDirectory,
        string workDirectory,
        IReadOnlyList<StagedProjectInfo> stagedProjects,
        BuiltInModRepositoryReader? builtInRepository
    )
    {
        var requestedRange = ValidateRequestedRange(request);
        string? incompatibleVersion = null;
        CandidateResolution? candidate = null;

        if (!string.IsNullOrEmpty(request.ProjectPath))
        {
            candidate = ResolveFromExplicitProject(request, stagedProjects, projectDirectory);
        }
        else if (!string.IsNullOrEmpty(request.PackagePath))
        {
            candidate = await ResolveFromExplicitPackageAsync(request, projectDirectory, workDirectory).ConfigureAwait(false);
        }
        else
        {
            if (TryMatchStagedBuiltInProject(request.Id, requestedRange, stagedProjects, ref incompatibleVersion) is { } stagedMatch)
            {
                candidate = stagedMatch;
            }

            if (candidate is null && builtInRepository is not null)
            {
                candidate = await builtInRepository.ResolveAsync(
                    request.Id,
                    requestedRange,
                    descriptor.RuntimeIdentifier,
                    workDirectory,
                    version => incompatibleVersion ??= version).ConfigureAwait(false);
            }
        }

        if (candidate is null)
        {
            if (!string.IsNullOrEmpty(request.ProjectPath))
            {
                throw new ModValidationException(
                    "MissingModDependency",
                    $"Could not locate staged project output for dependency '{request.Id}' ('{request.ProjectPath}').");
            }

            if (!string.IsNullOrEmpty(request.PackagePath))
            {
                throw new ModValidationException(
                    "MissingModDependency",
                    $"Could not locate package '{request.PackagePath}' for dependency '{request.Id}'.");
            }

            if (incompatibleVersion is not null)
            {
                throw new ModValidationException(
                    "IncompatibleModDependency",
                    $"Dependency '{request.Id}' version '{incompatibleVersion}' does not satisfy requested range '{request.RawVersion}'.");
            }

            if (requestedRange is null)
            {
                throw new ModValidationException(
                    "MissingModDependency",
                    $"Could not resolve mod dependency '{request.Id}' from staged projects, packages, or host built-in mods.");
            }

            // Preserve manifest-only backward compatibility when an explicit range and manual references are supplied.
            return null;
        }

        if (requestedRange is not null)
        {
            var resolvedVersion = ModCompatibility.ParseVersion(candidate.Manifest.Version);
            if (!requestedRange.Contains(resolvedVersion))
            {
                throw new ModValidationException(
                    "IncompatibleModDependency",
                    $"Resolved dependency '{request.Id}@{candidate.Manifest.Version}' does not satisfy requested range '{request.RawVersion}'.");
            }
        }

        var selectedEntry = ModPlatformSelector.Select(candidate.Manifest, descriptor.RuntimeIdentifier)
            ?? throw new ModValidationException(
                "IncompatibleModDependency",
                $"Dependency '{request.Id}@{candidate.Manifest.Version}' has no compatible entry for '{descriptor.RuntimeIdentifier}'.");

        var versionRange = requestedRange is not null
            ? request.RawVersion
            : InferVersionRange(candidate.Manifest.Version);

        var (referencePaths, simpleNames) = CollectExportedReferences(request, candidate.StageDirectory, selectedEntry);
        var effectiveAssemblies = !string.IsNullOrWhiteSpace(request.RawAssemblies)
            ? request.RawAssemblies
            : string.Join(';', simpleNames);

        var stageDirectories = new List<string>(candidate.TransitiveStageDirectories.Count + 1);
        stageDirectories.AddRange(candidate.TransitiveStageDirectories);
        stageDirectories.Add(candidate.StageDirectory);

        return new ResolvedDependency(versionRange, effectiveAssemblies, referencePaths, stageDirectories);
    }

    private static SemanticVersionRange? ValidateRequestedRange(DependencyRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.RawVersion))
        {
            return null;
        }

        if (!SemanticVersionRange.TryParse(request.RawVersion, out var range))
        {
            throw new ModValidationException(
                "InvalidDependency",
                $"Dependency '{request.Id}' has invalid version range '{request.RawVersion}'.");
        }

        return range;
    }

    private static string InferVersionRange(string versionText)
    {
        var parsed = ModCompatibility.ParseVersion(versionText);
        return $"[{parsed.ToNormalizedString()},{(long)parsed.Major + 1}.0.0-0)";
    }

    private static (IReadOnlyList<string> ReferencePaths, IReadOnlyList<string> SimpleNames) CollectExportedReferences(
        DependencyRequest request,
        string stageDirectory,
        UniversalModEntry selectedEntry
    )
    {
        var declaredAssets = selectedEntry.Assemblies.Length > 0
            ? selectedEntry.Assemblies
            : [selectedEntry.Assembly];

        var primaryPaths = declaredAssets
            .Where(static relative => !relative.EndsWith(".resources.dll", StringComparison.OrdinalIgnoreCase))
            .Select(relative => PackagePath.Resolve(stageDirectory, relative))
            .ToArray();

        if (primaryPaths.Length == 0)
        {
            primaryPaths = [PackagePath.Resolve(stageDirectory, selectedEntry.Assembly)];
        }

        var requestedFilter = request.RequestedAssemblies;
        var referencePaths = new List<string>(primaryPaths.Length);
        var simpleNames = new List<string>(primaryPaths.Length);

        foreach (var path in primaryPaths)
        {
            if (!File.Exists(path))
            {
                throw new ModValidationException(
                    "MissingModDependency",
                    $"Resolved dependency '{request.Id}' is missing declared assembly '{path}'.");
            }

            var simpleName = AssemblyName.GetAssemblyName(path).Name
                ?? throw new ModValidationException("InvalidModDependency", $"Invalid assembly identity '{path}'.");

            if (requestedFilter.Count > 0 && !requestedFilter.Contains(simpleName))
            {
                continue;
            }

            referencePaths.Add(path);
            simpleNames.Add(simpleName);
        }

        return (referencePaths, simpleNames);
    }

    private static CandidateResolution? ResolveFromExplicitProject(
        DependencyRequest request,
        IReadOnlyList<StagedProjectInfo> stagedProjects,
        string projectDirectory
    )
    {
        var expectedProjectPath = Path.GetFullPath(request.ProjectPath, projectDirectory);
        var match = stagedProjects.FirstOrDefault(item =>
            !string.IsNullOrEmpty(item.ProjectPath) && PathComparer.Equals(item.ProjectPath, expectedProjectPath))
            ?? stagedProjects.FirstOrDefault(item => string.Equals(item.ModId, request.Id, StringComparison.Ordinal));

        if (match is null || !Directory.Exists(match.StageDirectory))
        {
            return null;
        }

        var manifest = ModManifestFile.Read(match.StageDirectory);
        EnsureMatchingModId(request.Id, manifest.Id, expectedProjectPath);
        return new CandidateResolution(manifest, match.StageDirectory, match.TransitiveStageDirectories);
    }

    private static CandidateResolution? TryMatchStagedBuiltInProject(
        string modId,
        SemanticVersionRange? requestedRange,
        IReadOnlyList<StagedProjectInfo> stagedProjects,
        ref string? incompatibleVersion
    )
    {
        var match = stagedProjects.FirstOrDefault(item =>
            string.Equals(item.ModId, modId, StringComparison.Ordinal) && Directory.Exists(item.StageDirectory));
        if (match is null)
        {
            return null;
        }

        var manifest = ModManifestFile.Read(match.StageDirectory);
        EnsureMatchingModId(modId, manifest.Id, match.StageDirectory);

        if (requestedRange is not null && !requestedRange.Contains(ModCompatibility.ParseVersion(manifest.Version)))
        {
            incompatibleVersion ??= manifest.Version;
            return null;
        }

        return new CandidateResolution(manifest, match.StageDirectory, match.TransitiveStageDirectories);
    }

    private static async Task<CandidateResolution?> ResolveFromExplicitPackageAsync(
        DependencyRequest request,
        string projectDirectory,
        string workDirectory
    )
    {
        var fullPackagePath = Path.GetFullPath(request.PackagePath, projectDirectory);
        if (Directory.Exists(fullPackagePath))
        {
            var manifest = ModManifestFile.Read(fullPackagePath);
            EnsureMatchingModId(request.Id, manifest.Id, fullPackagePath);
            return new CandidateResolution(manifest, fullPackagePath, []);
        }

        if (!File.Exists(fullPackagePath))
        {
            return null;
        }

        var destinationDirectory = Path.Combine(workDirectory, "packages", request.Id, ComputeFileStamp(fullPackagePath));
        await ExtractZipIfChangedAsync(fullPackagePath, destinationDirectory).ConfigureAwait(false);
        var extractedManifest = ModManifestFile.Read(destinationDirectory);
        EnsureMatchingModId(request.Id, extractedManifest.Id, fullPackagePath);
        return new CandidateResolution(extractedManifest, destinationDirectory, []);
    }

    private static async Task ExtractZipIfChangedAsync(string archivePath, string destinationDirectory)
    {
        var stamp = ComputeFileStamp(archivePath);
        var stampFile = Path.Combine(destinationDirectory, ".deps.stamp");
        var manifestPath = Path.Combine(destinationDirectory, ModManifestFile.FileName);
        if (File.Exists(manifestPath) && File.Exists(stampFile) && File.ReadAllText(stampFile) == stamp)
        {
            return;
        }

        await ExtractZipBytesCoreAsync(() => File.OpenRead(archivePath), destinationDirectory, stamp).ConfigureAwait(false);
    }

    private static async Task ExtractZipBytesIfChangedAsync(
        byte[] archiveBytes,
        string archiveStamp,
        string destinationDirectory
    )
    {
        var stampFile = Path.Combine(destinationDirectory, ".deps.stamp");
        var manifestPath = Path.Combine(destinationDirectory, ModManifestFile.FileName);
        if (File.Exists(manifestPath) && File.Exists(stampFile) && File.ReadAllText(stampFile) == archiveStamp)
        {
            return;
        }

        await ExtractZipBytesCoreAsync(() => new MemoryStream(archiveBytes, writable: false), destinationDirectory, archiveStamp)
            .ConfigureAwait(false);
    }

    private static async Task ExtractZipBytesCoreAsync(
        Func<Stream> openArchiveStream,
        string destinationDirectory,
        string stamp
    )
    {
        var parent = Path.GetDirectoryName(destinationDirectory) ?? ".";
        Directory.CreateDirectory(parent);
        var tempDirectory = Path.Combine(parent, ".extract-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirectory);

        try
        {
            await using (var stream = openArchiveStream())
            {
                await ZipFile.ExtractToDirectoryAsync(stream, tempDirectory).ConfigureAwait(false);
            }

            await File.WriteAllTextAsync(Path.Combine(tempDirectory, ".deps.stamp"), stamp).ConfigureAwait(false);

            if (Directory.Exists(destinationDirectory))
            {
                Directory.Delete(destinationDirectory, recursive: true);
            }

            Directory.Move(tempDirectory, destinationDirectory);
        }
        finally
        {
            if (Directory.Exists(tempDirectory))
            {
                Directory.Delete(tempDirectory, recursive: true);
            }
        }
    }

    private static string ComputeFileStamp(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        var hash = SHA256.HashData(stream);
        var info = new FileInfo(filePath);
        return $"{info.Length}-{Convert.ToHexStringLower(hash)}";
    }

    private static string ComputeBytesStamp(byte[] bytes) =>
        $"{bytes.Length}-{Convert.ToHexStringLower(SHA256.HashData(bytes))}";

    private static void EnsureMatchingModId(string expectedId, string actualId, string source)
    {
        if (!string.Equals(expectedId, actualId, StringComparison.Ordinal))
        {
            throw new ModValidationException(
                "ModDependencyIdMismatch",
                $"Expected dependency mod ID '{expectedId}' but '{source}' declares '{actualId}'.");
        }
    }

    private static string NormalizeHostDirectory(string hostDirectory)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(hostDirectory));
        return trimmed.EndsWith(".app", StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(trimmed, "Contents", "MonoBundle")
            : trimmed;
    }

    private static ModHostDescriptor ReadHostDescriptor(string normalizedHostDirectory, string originalHostDirectory)
    {
        var descriptorPath = Path.Combine(normalizedHostDirectory, HostReferenceSet.DescriptorFileName);
        if (!File.Exists(descriptorPath))
        {
            throw new ModValidationException("UnsupportedHost", $"'{originalHostDirectory}' has no mod host import descriptor.");
        }

        using var stream = File.OpenRead(descriptorPath);
        var descriptor = JsonSerializer.Deserialize(stream, HostDescriptorJsonContext.ModHostDescriptor)
            ?? throw new ModValidationException("UnsupportedHost", "The host descriptor is empty.");
        PackagePath.ValidateRelative(descriptor.EntryAssembly);
        return descriptor;
    }

    private static BuiltInModRepositoryReader? TryOpenBuiltInRepository(string normalizedHostDirectory, ModHostDescriptor descriptor)
    {
        var entryAssemblyPath = PackagePath.Resolve(normalizedHostDirectory, descriptor.EntryAssembly);
        return File.Exists(entryAssemblyPath) ? BuiltInModRepositoryReader.TryCreate(entryAssemblyPath) : null;
    }

    private static IReadOnlyList<DependencyRequest> ReadRequests(string requestsPath)
    {
        if (!File.Exists(requestsPath))
        {
            return [];
        }

        var requests = new List<DependencyRequest>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var rawLine in File.ReadAllLines(requestsPath))
        {
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line)) continue;

            var parts = line.Split('|', 6);
            if (parts.Length < 4)
            {
                throw new ModValidationException("InvalidDependency", $"Malformed dependency request line '{line}'.");
            }

            var id = parts[0].Trim();
            if (!ModValidationRules.IsValidIdentifier(id))
            {
                throw new ModValidationException("InvalidDependency", $"Invalid dependency identifier '{id}'.");
            }

            if (!seenIds.Add(id))
            {
                throw new ModValidationException("DuplicateDependency", $"Duplicate EverywhereModDependency '{id}'.");
            }

            var rawVersion = parts[1].Trim();
            var optionalText = parts[2].Trim();
            var isOptional = false;
            if (!string.IsNullOrEmpty(optionalText) && !bool.TryParse(optionalText, out isOptional))
            {
                throw new ModValidationException("InvalidDependency", $"Invalid Optional flag '{optionalText}' for dependency '{id}'.");
            }

            var rawAssemblies = parts[3].Trim();
            var requestedAssemblies = rawAssemblies
                .Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var projectPath = parts.Length > 4 ? parts[4].Trim() : string.Empty;
            var packagePath = parts.Length > 5 ? parts[5].Trim() : string.Empty;

            requests.Add(
                new DependencyRequest(
                    id,
                    rawVersion,
                    isOptional,
                    rawAssemblies,
                    requestedAssemblies,
                    projectPath,
                    packagePath));
        }

        return requests;
    }

    private static IReadOnlyList<StagedProjectInfo> ReadStagedProjects(string stagedProjectsPath)
    {
        if (!File.Exists(stagedProjectsPath))
        {
            return [];
        }

        var items = new List<StagedProjectInfo>();
        foreach (var rawLine in File.ReadAllLines(stagedProjectsPath))
        {
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line)) continue;

            var parts = line.Split('|', 4);
            if (parts.Length < 2) continue;

            var stageDirectory = parts[0].Trim();
            var modId = parts[1].Trim();
            var transitiveRaw = parts.Length > 2 ? parts[2].Trim() : string.Empty;
            var projectPath = parts.Length > 3 ? parts[3].Trim() : string.Empty;
            if (string.IsNullOrEmpty(stageDirectory)) continue;

            var fullStageDirectory = Path.GetFullPath(stageDirectory);
            var transitiveDirectories = transitiveRaw
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(Path.GetFullPath)
                .ToArray();
            var fullProjectPath = string.IsNullOrEmpty(projectPath) ? string.Empty : Path.GetFullPath(projectPath);

            items.Add(new StagedProjectInfo(fullStageDirectory, modId, transitiveDirectories, fullProjectPath));
        }

        return items;
    }

    private static HashSet<string> ReadExistingReferenceNames(string existingRefsPath)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(existingRefsPath))
        {
            return names;
        }

        foreach (var rawLine in File.ReadAllLines(existingRefsPath))
        {
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line)) continue;

            var parts = line.Split('|', 2);
            var identity = parts[0].Trim();
            var hintPath = parts.Length > 1 ? parts[1].Trim() : string.Empty;
            var fileCandidate = !string.IsNullOrEmpty(hintPath) ? hintPath : identity;

            if (File.Exists(fileCandidate))
            {
                try
                {
                    if (AssemblyName.GetAssemblyName(fileCandidate).Name is { Length: > 0 } loadedName)
                    {
                        names.Add(loadedName);
                        continue;
                    }
                }
                catch (Exception exception) when (exception is BadImageFormatException or IOException)
                {
                    // Fall back to string identity below for non-PE entries.
                }
            }

            if (!string.IsNullOrEmpty(identity))
            {
                var commaIndex = identity.IndexOf(',');
                var simpleName = commaIndex > 0 ? identity[..commaIndex].Trim() : identity;
                if (!simpleName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) &&
                    !simpleName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    names.Add(simpleName);
                }
            }
        }

        return names;
    }

    private static string FormatDependencyLine(string id, string version, bool isOptional, string assemblies) =>
        $"{id}|{version}|{(isOptional ? "true" : "false")}|{assemblies}";

    private static async Task WriteAllLinesIfChangedAsync(string path, IReadOnlyList<string> lines)
    {
        var builder = new StringBuilder();
        foreach (var line in lines)
        {
            builder.AppendLine(line);
        }

        var content = builder.ToString();
        if (File.Exists(path) && await File.ReadAllTextAsync(path).ConfigureAwait(false) == content)
        {
            return;
        }

        await File.WriteAllTextAsync(path, content, Encoding.UTF8).ConfigureAwait(false);
    }

    private sealed record DependencyRequest(
        string Id,
        string RawVersion,
        bool IsOptional,
        string RawAssemblies,
        HashSet<string> RequestedAssemblies,
        string ProjectPath,
        string PackagePath
    );

    private sealed record StagedProjectInfo(
        string StageDirectory,
        string ModId,
        IReadOnlyList<string> TransitiveStageDirectories,
        string ProjectPath
    );

    private sealed record CandidateResolution(
        ModManifest Manifest,
        string StageDirectory,
        IReadOnlyList<string> TransitiveStageDirectories
    );

    private sealed record ResolvedDependency(
        string VersionRange,
        string EffectiveAssemblies,
        IReadOnlyList<string> ReferenceAssemblyPaths,
        IReadOnlyList<string> StageDirectories
    );

    /// <summary>
    /// Reads <c>Everywhere.BuiltInMods/*</c> manifest resources directly from a host PE binary
    /// using <see cref="PEReader"/> without loading the target assembly.
    /// </summary>
    private sealed class BuiltInModRepositoryReader : IDisposable
    {
        private readonly FileStream _stream;
        private readonly PEReader _peReader;
        private readonly MetadataReader _metadata;
        private readonly Dictionary<string, ManifestResourceHandle> _resourcesByName;
        private ModIndex? _cachedIndex;

        private BuiltInModRepositoryReader(
            FileStream stream,
            PEReader peReader,
            MetadataReader metadata,
            Dictionary<string, ManifestResourceHandle> resourcesByName
        )
        {
            _stream = stream;
            _peReader = peReader;
            _metadata = metadata;
            _resourcesByName = resourcesByName;
        }

        public static BuiltInModRepositoryReader? TryCreate(string assemblyPath)
        {
            var stream = File.OpenRead(assemblyPath);
            var peReader = new PEReader(stream);
            if (!peReader.HasMetadata)
            {
                peReader.Dispose();
                stream.Dispose();
                return null;
            }

            var metadata = peReader.GetMetadataReader();
            var resources = new Dictionary<string, ManifestResourceHandle>(StringComparer.Ordinal);
            foreach (var handle in metadata.ManifestResources)
            {
                var resource = metadata.GetManifestResource(handle);
                if (!resource.Implementation.IsNil)
                {
                    continue;
                }

                var name = metadata.GetString(resource.Name);
                if (name.StartsWith(BuiltInModsPrefix + "/", StringComparison.Ordinal) ||
                    name.StartsWith(BuiltInModsPrefix + ".", StringComparison.Ordinal))
                {
                    resources.TryAdd(name, handle);
                }
            }

            if (resources.Count == 0)
            {
                peReader.Dispose();
                stream.Dispose();
                return null;
            }

            return new BuiltInModRepositoryReader(stream, peReader, metadata, resources);
        }

        public async Task<CandidateResolution?> ResolveAsync(
            string modId,
            SemanticVersionRange? requestedRange,
            string runtimeIdentifier,
            string workDirectory,
            Action<string> onIncompatibleVersion
        )
        {
            var index = await EnsureIndexAsync().ConfigureAwait(false);
            if (index is null)
            {
                return null;
            }

            var modEntry = index.Mods.FirstOrDefault(item => string.Equals(item.Id, modId, StringComparison.Ordinal));
            if (modEntry is null)
            {
                return null;
            }

            var versions = LoadAllVersions(modEntry);
            ModIndexVersion? bestVersion = null;
            SemanticVersion? bestParsed = null;

            foreach (var candidate in versions)
            {
                if (ModPlatformSelector.Select(candidate.Entry, runtimeIdentifier) is null)
                {
                    continue;
                }

                var parsed = ModCompatibility.ParseVersion(candidate.Version);
                if (requestedRange is not null && !requestedRange.Contains(parsed))
                {
                    onIncompatibleVersion(candidate.Version);
                    continue;
                }

                if (bestParsed is null || parsed > bestParsed)
                {
                    bestParsed = parsed;
                    bestVersion = candidate;
                }
            }

            if (bestVersion is null)
            {
                return null;
            }

            var artifactBytes = TryReadEmbeddedAsset(bestVersion.Artifact.Url)
                ?? throw new ModValidationException(
                    "MissingArtifact",
                    $"Built-in dependency '{modId}@{bestVersion.Version}' is missing embedded archive '{bestVersion.Artifact.Url}'.");

            var stamp = ComputeBytesStamp(artifactBytes);
            var destinationDir = Path.Combine(workDirectory, "builtin", modId, bestVersion.Version);
            await ExtractZipBytesIfChangedAsync(artifactBytes, stamp, destinationDir).ConfigureAwait(false);

            var manifest = ModManifestFile.Read(destinationDir);
            EnsureMatchingModId(modId, manifest.Id, $"built-in:{modId}@{bestVersion.Version}");
            return new CandidateResolution(manifest, destinationDir, []);
        }

        public void Dispose()
        {
            _peReader.Dispose();
            _stream.Dispose();
        }

        private async Task<ModIndex?> EnsureIndexAsync()
        {
            if (_cachedIndex is not null)
            {
                return _cachedIndex;
            }

            var bytes = TryReadEmbeddedAsset(ModIndexFile.FileName);
            if (bytes is null)
            {
                return null;
            }

            await using var memoryStream = new MemoryStream(bytes, writable: false);
            _cachedIndex = await ModIndexFile.ReadAsync(memoryStream).ConfigureAwait(false);
            return _cachedIndex;
        }

        private IReadOnlyList<ModIndexVersion> LoadAllVersions(ModIndexEntry entry)
        {
            if (entry is not { VersionsUrl: { Length: > 0 } versionsUrl, VersionsSha256: { Length: > 0 } versionsSha256 })
            {
                return entry.Versions;
            }

            var shardBytes = TryReadEmbeddedAsset(versionsUrl);
            if (shardBytes is null)
            {
                return entry.Versions;
            }

            var catalog = ModVersionCatalogFile.Read(
                shardBytes,
                entry.Id,
                versionsSha256,
                effectivePublicKey: null,
                isSignatureRequired: false);
            return catalog.Versions;
        }

        private byte[]? TryReadEmbeddedAsset(string relativePath)
        {
            var normalized = relativePath.TrimStart('/').Replace('\\', '/');
            PackagePath.ValidateRelative(normalized);

            var slashName = $"{BuiltInModsPrefix}/{normalized}";
            var dottedName = $"{BuiltInModsPrefix}.{normalized.Replace('/', '.')}";
            if (!_resourcesByName.TryGetValue(slashName, out var handle) &&
                !_resourcesByName.TryGetValue(dottedName, out handle))
            {
                return null;
            }

            var resource = _metadata.GetManifestResource(handle);
            var resourcesDir = _peReader.PEHeaders.CorHeader?.ResourcesDirectory ?? default;
            if (resourcesDir.RelativeVirtualAddress == 0 || resourcesDir.Size <= 0)
            {
                return null;
            }

            var sectionData = _peReader.GetSectionData(resourcesDir.RelativeVirtualAddress);
            var offset = checked((int)resource.Offset);
            if (offset < 0 || offset + sizeof(int) > sectionData.Length)
            {
                throw new ModValidationException("MissingArtifact", $"Corrupt embedded resource header for '{relativePath}'.");
            }

            var reader = sectionData.GetReader(offset, sectionData.Length - offset);
            var length = reader.ReadInt32();
            if (length < 0 || length > reader.RemainingBytes)
            {
                throw new ModValidationException("MissingArtifact", $"Corrupt embedded resource length for '{relativePath}'.");
            }

            return reader.ReadBytes(length);
        }
    }
}
