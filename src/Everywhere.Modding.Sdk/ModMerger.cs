using System.IO.Compression;
using Everywhere.Modding.Packaging;

namespace Everywhere.Modding.Sdk;

/// <summary>
/// Merges multiple per-platform mod packages or stage directories of the same mod version
/// into a single deterministic multi-platform package archive.
/// </summary>
internal static class ModMerger
{
    private const string PlatformsRootPrefix = "platforms/";
    private static readonly DateTimeOffset DeterministicZipTimestamp = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// Validates and combines <paramref name="inputPaths"/> into one deterministic ZIP package at <paramref name="outputPath"/>.
    /// </summary>
    public static string Merge(string outputPath, IReadOnlyList<string> inputPaths)
    {
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            throw new ModValidationException("MissingMergeOutput", "Merge output path is required.");
        }

        if (inputPaths.Count == 0)
        {
            throw new ModValidationException("MissingMergeInputs", "At least one package archive or stage directory is required.");
        }

        var fullOutputPath = Path.GetFullPath(outputPath);
        var extractionRoot = Path.Combine(Path.GetTempPath(), "everywhere-mod-merge-" + Guid.NewGuid().ToString("N"));

        try
        {
            var sources = LoadSources(inputPaths, extractionRoot);
            var baseline = sources[0];

            var mergedVariants = new List<ModPlatformVariant>();
            var seenPlatforms = new HashSet<string>(StringComparer.Ordinal);
            var mergedFiles = new Dictionary<string, FileSource>(StringComparer.OrdinalIgnoreCase);

            foreach (var source in sources)
            {
                ValidateMetadataAgreement(baseline, source);
                MergeSource(source, mergedVariants, seenPlatforms, mergedFiles);
            }

            mergedVariants.Sort(static (left, right) => StringComparer.Ordinal.Compare(left.Platform, right.Platform));

            var mergedManifest = baseline.Manifest with
            {
                Entry = new PlatformModEntry
                {
                    Variants = [.. mergedVariants]
                }
            };
            var manifestBytes = ModManifestFile.SerializeToUtf8Bytes(mergedManifest);
            ValidateMergedAssets(mergedManifest, mergedFiles);
            WriteDeterministicArchive(fullOutputPath, manifestBytes, mergedFiles);
            return fullOutputPath;
        }
        finally
        {
            if (Directory.Exists(extractionRoot))
            {
                Directory.Delete(extractionRoot, recursive: true);
            }
        }
    }

    private static List<MergeSourceInfo> LoadSources(IReadOnlyList<string> inputPaths, string extractionRoot)
    {
        var sources = new List<MergeSourceInfo>(inputPaths.Count);
        for (var index = 0; index < inputPaths.Count; index++)
        {
            var rawInput = inputPaths[index];
            var fullInput = Path.GetFullPath(rawInput);
            string sourceDirectory;

            if (Directory.Exists(fullInput))
            {
                sourceDirectory = fullInput;
            }
            else if (File.Exists(fullInput))
            {
                sourceDirectory = Path.Combine(extractionRoot, $"input-{index}");
                ExtractArchiveSafely(fullInput, sourceDirectory);
            }
            else
            {
                throw new ModValidationException("MissingMergeInput", $"Merge input '{fullInput}' does not exist.");
            }

            if (!File.Exists(Path.Combine(sourceDirectory, ModManifestFile.FileName)))
            {
                throw new ModValidationException(
                    "MissingManifest",
                    $"Merge input '{fullInput}' does not contain '{ModManifestFile.FileName}'.");
            }

            var manifest = ModManifestFile.Read(sourceDirectory);
            if (manifest.Entry is not PlatformModEntry platformEntry)
            {
                throw new ModValidationException(
                    "InvalidMergeInput",
                    $"Merge input '{fullInput}' uses a universal entry; only per-platform packages can be merged.");
            }

            sources.Add(new MergeSourceInfo(fullInput, sourceDirectory, manifest, platformEntry));
        }

        return sources;
    }

    private static void ExtractArchiveSafely(string archivePath, string destinationDirectory)
    {
        Directory.CreateDirectory(destinationDirectory);

        using var archive = ZipFile.OpenRead(archivePath);
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in archive.Entries)
        {
            var isDirectory = entry.FullName.EndsWith('/');
            var path = isDirectory ? entry.FullName[..^1] : entry.FullName;
            PackagePath.ValidateRelative(path);

            if (!seenPaths.Add(path))
            {
                throw new ModValidationException("DuplicatePackagePath", $"Duplicate archive path '{path}'.");
            }

            // Unix symlinks inside archives would change the meaning of later paths during extraction.
            if (((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
            {
                throw new ModValidationException("UnsupportedSymbolicLink", $"Archive symlink '{path}' is not supported.");
            }

            var destination = PackagePath.Resolve(destinationDirectory, path);
            if (isDirectory)
            {
                Directory.CreateDirectory(destination);
                continue;
            }

            var parent = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            using var entryStream = entry.Open();
            using var fileStream = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            entryStream.CopyTo(fileStream);
        }
    }

    private static void ValidateMetadataAgreement(MergeSourceInfo baseline, MergeSourceInfo candidate)
    {
        var expected = baseline.Manifest;
        var actual = candidate.Manifest;

        if (expected.SchemaVersion != actual.SchemaVersion)
        {
            ThrowMetadataConflict("schemaVersion", baseline.DisplayPath, candidate.DisplayPath);
        }

        if (!string.Equals(expected.Id, actual.Id, StringComparison.Ordinal))
        {
            ThrowMetadataConflict("id", baseline.DisplayPath, candidate.DisplayPath);
        }

        if (!string.Equals(expected.Version, actual.Version, StringComparison.Ordinal))
        {
            ThrowMetadataConflict("version", baseline.DisplayPath, candidate.DisplayPath);
        }

        if (!AreTranslationsEqual(expected.Name, actual.Name))
        {
            ThrowMetadataConflict("name", baseline.DisplayPath, candidate.DisplayPath);
        }

        if (!AreTranslationsEqual(expected.Description, actual.Description))
        {
            ThrowMetadataConflict("description", baseline.DisplayPath, candidate.DisplayPath);
        }

        if (!AreTranslationsEqual(expected.Readme, actual.Readme))
        {
            ThrowMetadataConflict("readme", baseline.DisplayPath, candidate.DisplayPath);
        }

        if (!string.Equals(expected.Author, actual.Author, StringComparison.Ordinal))
        {
            ThrowMetadataConflict("author", baseline.DisplayPath, candidate.DisplayPath);
        }

        if (!string.Equals(expected.Icon, actual.Icon, StringComparison.Ordinal))
        {
            ThrowMetadataConflict("icon", baseline.DisplayPath, candidate.DisplayPath);
        }

        if (!string.Equals(expected.Homepage, actual.Homepage, StringComparison.Ordinal))
        {
            ThrowMetadataConflict("homepage", baseline.DisplayPath, candidate.DisplayPath);
        }

        if (expected.Repository != actual.Repository)
        {
            ThrowMetadataConflict("repository", baseline.DisplayPath, candidate.DisplayPath);
        }

        if (!AreLicensesEqual(expected.License, actual.License))
        {
            ThrowMetadataConflict("license", baseline.DisplayPath, candidate.DisplayPath);
        }

        // Canonical full-serialization guard so future top-level ModManifest fields cannot drift silently.
        var sentinelEntry = expected.Entry;
        var expectedBytes = ModManifestFile.SerializeToUtf8Bytes(expected with { Entry = sentinelEntry });
        var actualBytes = ModManifestFile.SerializeToUtf8Bytes(actual with { Entry = sentinelEntry });
        if (!expectedBytes.AsSpan().SequenceEqual(actualBytes))
        {
            ThrowMetadataConflict("manifest", baseline.DisplayPath, candidate.DisplayPath);
        }
    }

    private static void ThrowMetadataConflict(string field, string baselinePath, string candidatePath) =>
        throw new ModValidationException(
            "MetadataConflict",
            $"Merge inputs disagree on '{field}': '{baselinePath}' vs '{candidatePath}'.");

    private static bool AreTranslationsEqual(Dictionary<string, string> left, Dictionary<string, string> right)
    {
        if (left.Count != right.Count) return false;

        foreach (var (key, value) in left)
        {
            if (!right.TryGetValue(key, out var other) || !string.Equals(value, other, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static bool AreLicensesEqual(ModLicense? left, ModLicense? right)
    {
        if (left is null && right is null) return true;
        if (left is null || right is null) return false;

        return string.Equals(left.Spdx, right.Spdx, StringComparison.Ordinal) &&
            string.Equals(left.File, right.File, StringComparison.Ordinal) &&
            left.IsAcceptanceRequired == right.IsAcceptanceRequired &&
            left.ThirdPartyFiles.SequenceEqual(right.ThirdPartyFiles, StringComparer.Ordinal);
    }

    private static void MergeSource(
        MergeSourceInfo source,
        List<ModPlatformVariant> mergedVariants,
        HashSet<string> seenPlatforms,
        Dictionary<string, FileSource> mergedFiles
    )
    {
        var variants = source.PlatformEntry.Variants;
        foreach (var variant in variants)
        {
            if (!seenPlatforms.Add(variant.Platform))
            {
                throw new ModValidationException(
                    "DuplicatePlatform",
                    $"Duplicate platform variant '{variant.Platform}' from '{source.DisplayPath}'.");
            }
        }

        Dictionary<string, string>? relocationMap = null;
        if (variants.Length == 1)
        {
            var variant = variants[0];
            relocationMap = BuildSingleVariantRelocationMap(variant);
            mergedVariants.Add(RewriteVariantPaths(variant, relocationMap));
        }
        else
        {
            mergedVariants.AddRange(variants);
        }

        foreach (var filePath in Directory.EnumerateFiles(source.Directory, "*", SearchOption.AllDirectories))
        {
            var relativePath = NormalizeRelativePath(Path.GetRelativePath(source.Directory, filePath));
            if (string.Equals(relativePath, ModManifestFile.FileName, StringComparison.OrdinalIgnoreCase)) continue;

            // Only declared managed assemblies and their .deps.json/.pdb sidecars are relocated per platform;
            // all root-relative assets (icon, readme, license, Content, runtimes/{rid}/native) remain at root.
            var targetRelativePath = relocationMap is not null && relocationMap.TryGetValue(relativePath, out var relocated)
                ? relocated
                : relativePath;

            AddOrVerifyFile(mergedFiles, targetRelativePath, new FileSource(filePath, source.DisplayPath));
        }
    }

    private static Dictionary<string, string> BuildSingleVariantRelocationMap(ModPlatformVariant variant)
    {
        var prefix = GetPlatformPrefix(variant.Platform);
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var declaredAssembly in variant.Assemblies)
        {
            var normalized = NormalizeRelativePath(declaredAssembly);
            var target = IsPlatformScopedPath(normalized, variant.Platform) ? normalized : prefix + normalized;
            map[normalized] = target;
        }

        foreach (var declaredAssembly in variant.Assemblies)
        {
            var normalized = NormalizeRelativePath(declaredAssembly);
            AddSidecarMapping(map, Path.ChangeExtension(normalized, ".deps.json"), variant.Platform, prefix);
            AddSidecarMapping(map, Path.ChangeExtension(normalized, ".pdb"), variant.Platform, prefix);
        }

        return map;
    }

    private static void AddSidecarMapping(
        Dictionary<string, string> map,
        string? rawSidecarPath,
        string platform,
        string prefix
    )
    {
        if (string.IsNullOrWhiteSpace(rawSidecarPath)) return;

        var normalized = NormalizeRelativePath(rawSidecarPath);
        if (map.ContainsKey(normalized)) return;

        map[normalized] = IsPlatformScopedPath(normalized, platform) ? normalized : prefix + normalized;
    }

    private static ModPlatformVariant RewriteVariantPaths(
        ModPlatformVariant variant,
        IReadOnlyDictionary<string, string> relocationMap
    )
    {
        return variant with
        {
            Assembly = relocationMap[NormalizeRelativePath(variant.Assembly)],
            Assemblies = [.. variant.Assemblies.Select(path => relocationMap[NormalizeRelativePath(path)])]
        };
    }

    private static string GetPlatformPrefix(string platform) => $"{PlatformsRootPrefix}{platform}/";

    private static bool IsPlatformScopedPath(string path, string platform) =>
        NormalizeRelativePath(path).StartsWith(GetPlatformPrefix(platform), StringComparison.OrdinalIgnoreCase);

    private static string NormalizeRelativePath(string path) => path.Replace('\\', '/');

    private static void AddOrVerifyFile(
        Dictionary<string, FileSource> mergedFiles,
        string targetRelativePath,
        FileSource candidate
    )
    {
        PackagePath.ValidateRelative(targetRelativePath);
        if (!mergedFiles.TryGetValue(targetRelativePath, out var existing))
        {
            mergedFiles.Add(targetRelativePath, candidate);
            return;
        }

        if (!AreFilesIdentical(existing.FullPath, candidate.FullPath))
        {
            throw new ModValidationException(
                "PackagePathConflict",
                $"Merge inputs disagree on shared asset '{targetRelativePath}': '{existing.SourceDisplayPath}' vs '{candidate.SourceDisplayPath}'.");
        }
    }

    private static bool AreFilesIdentical(string firstPath, string secondPath)
    {
        var firstInfo = new FileInfo(firstPath);
        var secondInfo = new FileInfo(secondPath);
        if (firstInfo.Length != secondInfo.Length) return false;

        const int bufferSize = 81920;
        var firstBuffer = new byte[bufferSize];
        var secondBuffer = new byte[bufferSize];
        using var firstStream = File.OpenRead(firstPath);
        using var secondStream = File.OpenRead(secondPath);

        while (true)
        {
            var firstRead = firstStream.ReadAtLeast(firstBuffer, bufferSize, throwOnEndOfStream: false);
            var secondRead = secondStream.ReadAtLeast(secondBuffer, bufferSize, throwOnEndOfStream: false);
            if (firstRead != secondRead) return false;
            if (firstRead == 0) return true;
            if (!firstBuffer.AsSpan(0, firstRead).SequenceEqual(secondBuffer.AsSpan(0, secondRead))) return false;
        }
    }

    private static void ValidateMergedAssets(ModManifest manifest, Dictionary<string, FileSource> mergedFiles)
    {
        var declaredAssets = new List<string>();
        if (manifest.Icon is not null) declaredAssets.Add(NormalizeRelativePath(manifest.Icon));
        declaredAssets.AddRange(manifest.Readme.Values.Select(NormalizeRelativePath));
        if (manifest.License is { } license)
        {
            if (license.File is not null) declaredAssets.Add(NormalizeRelativePath(license.File));
            declaredAssets.AddRange(license.ThirdPartyFiles.Select(NormalizeRelativePath));
        }

        if (manifest.Entry is PlatformModEntry platformEntry)
        {
            foreach (var variant in platformEntry.Variants)
            {
                declaredAssets.AddRange(variant.Assemblies.Select(NormalizeRelativePath));
            }
        }

        foreach (var asset in declaredAssets)
        {
            if (!mergedFiles.ContainsKey(asset))
            {
                throw new ModValidationException("MissingAsset", $"Merged package is missing declared asset '{asset}'.");
            }
        }
    }

    private static void WriteDeterministicArchive(
        string outputPath,
        byte[] manifestBytes,
        Dictionary<string, FileSource> mergedFiles
    )
    {
        var outputDirectory = Path.GetDirectoryName(outputPath) ?? ".";
        Directory.CreateDirectory(outputDirectory);
        var temporaryArchive = outputPath + "." + Guid.NewGuid().ToString("N") + ".tmp";

        try
        {
            using (var stream = File.Create(temporaryArchive))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                var manifestEntry = archive.CreateEntry(ModManifestFile.FileName, CompressionLevel.Optimal);
                manifestEntry.LastWriteTime = DeterministicZipTimestamp;
                using (var entryStream = manifestEntry.Open())
                {
                    entryStream.Write(manifestBytes);
                }

                foreach (var (relativePath, source) in mergedFiles.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
                {
                    var entry = archive.CreateEntry(relativePath, CompressionLevel.Optimal);
                    entry.LastWriteTime = DeterministicZipTimestamp;
                    using var entryStream = entry.Open();
                    using var sourceStream = File.OpenRead(source.FullPath);
                    sourceStream.CopyTo(entryStream);
                }
            }

            File.Move(temporaryArchive, outputPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryArchive))
            {
                File.Delete(temporaryArchive);
            }
        }
    }

    private sealed record MergeSourceInfo(
        string DisplayPath,
        string Directory,
        ModManifest Manifest,
        PlatformModEntry PlatformEntry
    );

    private sealed record FileSource(string FullPath, string SourceDisplayPath);
}
