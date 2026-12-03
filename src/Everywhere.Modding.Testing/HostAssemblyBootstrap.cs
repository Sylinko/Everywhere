using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text.Json;

namespace Everywhere.Modding.Testing;

/// <summary>
/// Bootstraps process-scoped isolated directories and installed-host assembly/native resolution
/// before any <c>Everywhere.Core</c> or Avalonia types are JIT-compiled in a <c>dotnet test</c> run.
/// </summary>
/// <remarks>
/// This class intentionally uses only BCL APIs so its methods can execute inside module initializers
/// and outer test wrappers before dependent assemblies are resolved from an installed host directory.
/// </remarks>
public static class HostAssemblyBootstrap
{
    /// <summary>
    /// Assembly metadata key carrying the installed host directory or macOS <c>.app</c> bundle path.
    /// </summary>
    public const string HostDirectoryMetadataKey = "Everywhere.Modding.HostDirectory";

    /// <summary>
    /// Assembly metadata key carrying each staged or local dev mod path configured for the test assembly.
    /// </summary>
    public const string StagedModMetadataKey = "Everywhere.Modding.StagedMod";

    private const string DescriptorFileName = "mod-host.json";

    private static readonly Lock InitGate = new();
    private static readonly ConcurrentDictionary<string, string> ManagedAssemblies = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, string> SatelliteAssemblies = new(StringComparer.OrdinalIgnoreCase);
    private static readonly List<string> NativeSearchDirectories = [];
    private static readonly Lock NativeSearchGate = new();

    private static string? _tempRootDirectory;
    private static string? _configuredHostDirectory;
    private static bool _isEnvironmentInitialized;
    private static bool _isResolverHooked;

    /// <summary>
    /// Initializes isolated runtime directories and, when <paramref name="hostDirectory"/> is supplied,
    /// registers default <see cref="AssemblyLoadContext"/> resolvers against the installed host's <c>mod-host.json</c>
    /// and <c>.deps.json</c>.
    /// </summary>
    public static void Initialize(string? hostDirectory = null)
    {
        if (AssemblyLoadContext.GetLoadContext(typeof(HostAssemblyBootstrap).Assembly) != AssemblyLoadContext.Default)
        {
            return;
        }

        lock (InitGate)
        {
            EnsureIsolatedEnvironment();

            if (!string.IsNullOrWhiteSpace(hostDirectory))
            {
                ConfigureInstalledHostResolver(hostDirectory);
            }
        }
    }

    /// <summary>
    /// Reads <see cref="HostDirectoryMetadataKey"/> from <paramref name="testAssembly"/> and invokes <see cref="Initialize"/>.
    /// </summary>
    public static void EnsureInitializedFromAssembly(Assembly testAssembly)
    {
        ArgumentNullException.ThrowIfNull(testAssembly);
        Initialize(GetHostDirectoryFromAssembly(testAssembly));
    }

    /// <summary>
    /// Reads the configured host directory metadata from <paramref name="testAssembly"/>, if present.
    /// </summary>
    public static string? GetHostDirectoryFromAssembly(Assembly testAssembly)
    {
        ArgumentNullException.ThrowIfNull(testAssembly);

        foreach (var attribute in testAssembly.GetCustomAttributes<AssemblyMetadataAttribute>())
        {
            if (string.Equals(attribute.Key, HostDirectoryMetadataKey, StringComparison.Ordinal) &&
                !string.IsNullOrWhiteSpace(attribute.Value))
            {
                return attribute.Value.Trim();
            }
        }

        return null;
    }

    /// <summary>
    /// Reads all staged or explicit dev mod paths emitted as metadata on <paramref name="testAssembly"/>.
    /// </summary>
    public static IReadOnlyList<string> GetStagedModPathsFromAssembly(Assembly testAssembly)
    {
        ArgumentNullException.ThrowIfNull(testAssembly);

        var paths = new List<string>();
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var attribute in testAssembly.GetCustomAttributes<AssemblyMetadataAttribute>())
        {
            if (!string.Equals(attribute.Key, StagedModMetadataKey, StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(attribute.Value))
            {
                continue;
            }

            var fullPath = Path.GetFullPath(attribute.Value.Trim());
            if (seen.Add(fullPath))
            {
                paths.Add(fullPath);
            }
        }

        return paths;
    }

    private static void EnsureIsolatedEnvironment()
    {
        if (_isEnvironmentInitialized)
        {
            return;
        }

        _isEnvironmentInitialized = true;
        var rootDirectory = Path.Combine(
            Path.GetTempPath(),
            "Everywhere.Tests",
            $"{Environment.ProcessId}-{Guid.NewGuid():N}");
        _tempRootDirectory = rootDirectory;

        SetEnvironmentIfUnset("EVERYWHERE_DATA_DIR", Path.Combine(rootDirectory, "data"));
        SetEnvironmentIfUnset("EVERYWHERE_CACHE_DIR", Path.Combine(rootDirectory, "cache"));
        SetEnvironmentIfUnset("EVERYWHERE_USER_DIR", Path.Combine(rootDirectory, "user"));

        AppDomain.CurrentDomain.ProcessExit += static (_, _) =>
        {
            if (_tempRootDirectory is not { Length: > 0 } path || !Directory.Exists(path))
            {
                return;
            }

            try
            {
                Directory.Delete(path, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        };
    }

    private static void SetEnvironmentIfUnset(string variableName, string value)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(variableName)))
        {
            Environment.SetEnvironmentVariable(variableName, value);
        }
    }

    private static void ConfigureInstalledHostResolver(string hostDirectory)
    {
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(hostDirectory.Trim().Trim('"')));
        var managedDirectory = normalized.EndsWith(".app", StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(normalized, "Contents", "MonoBundle")
            : normalized;

        if (string.Equals(_configuredHostDirectory, managedDirectory, StringComparison.Ordinal))
        {
            return;
        }

        var descriptorPath = Path.Combine(managedDirectory, DescriptorFileName);
        if (!File.Exists(descriptorPath))
        {
            throw new FileNotFoundException(
                $"Configured Everywhere host directory '{normalized}' does not contain '{DescriptorFileName}'.",
                descriptorPath);
        }

        string? entryAssemblyName;
        using (var descriptorStream = File.OpenRead(descriptorPath))
        using (var descriptorDoc = JsonDocument.Parse(descriptorStream))
        {
            entryAssemblyName = TryGetStringProperty(descriptorDoc.RootElement, "entryAssembly");
        }

        if (string.IsNullOrWhiteSpace(entryAssemblyName))
        {
            throw new InvalidOperationException($"Host descriptor '{descriptorPath}' does not declare 'entryAssembly'.");
        }

        var depsPath = Path.Combine(managedDirectory, Path.ChangeExtension(entryAssemblyName, ".deps.json"));
        if (!File.Exists(depsPath))
        {
            throw new FileNotFoundException(
                $"Host dependency manifest '{depsPath}' was not found alongside '{descriptorPath}'.",
                depsPath);
        }

        LoadManagedAndNativeMap(managedDirectory, depsPath);
        _configuredHostDirectory = managedDirectory;

        if (_isResolverHooked)
        {
            return;
        }

        AssemblyLoadContext.Default.Resolving += ResolveManagedAssembly;
        AssemblyLoadContext.Default.ResolvingUnmanagedDll += ResolveUnmanagedDll;
        _isResolverHooked = true;
    }

    private static readonly string[] SharedFrameworkRuntimePackPrefixes =
    [
        "runtimepack.Microsoft.NETCore.App.",
        "runtimepack.Microsoft.AspNetCore.App.",
        "runtimepack.Microsoft.WindowsDesktop.App."
    ];

    private static void LoadManagedAndNativeMap(string managedDirectory, string depsPath)
    {
        var (parsedManaged, parsedSatellites) = ParseHostAssets(managedDirectory, depsPath);
        foreach (var (simpleName, assetPath) in parsedManaged)
        {
            ManagedAssemblies.TryAdd(simpleName, assetPath);
        }

        foreach (var (key, assetPath) in parsedSatellites)
        {
            SatelliteAssemblies.TryAdd(key, assetPath);
        }

        lock (NativeSearchGate)
        {
            AddNativeSearchDirectory(managedDirectory);
            foreach (var rid in GetNativeFallbackRids())
            {
                AddNativeSearchDirectory(Path.Combine(managedDirectory, "runtimes", rid, "native"));
            }
        }
    }

    /// <summary>
    /// Parses managed and satellite assemblies from an installed host's <c>.deps.json</c>.
    /// Shared-framework runtimepacks (such as <c>Microsoft.NETCore.App</c>) are excluded so the
    /// running test host keeps its own BCL/runtime assemblies, whereas platform-projection
    /// runtimepacks (such as <c>Microsoft.Windows.SDK.NET.Ref</c>) are resolved because a plain
    /// <c>net11.0</c> test host does not include them.
    /// </summary>
    private static (Dictionary<string, string> ManagedAssemblies, Dictionary<string, string> SatelliteAssemblies) ParseHostAssets(
        string managedDirectory,
        string depsPath
    )
    {
        using var depsStream = File.OpenRead(depsPath);
        using var depsDoc = JsonDocument.Parse(depsStream);
        var root = depsDoc.RootElement;

        if (!root.TryGetProperty("runtimeTarget", out var runtimeTarget) ||
            TryGetStringProperty(runtimeTarget, "name") is not { Length: > 0 } targetName ||
            !root.TryGetProperty("targets", out var targets) ||
            !targets.TryGetProperty(targetName, out var target))
        {
            throw new InvalidOperationException($"Host dependency manifest '{depsPath}' is missing a valid runtimeTarget.");
        }

        var runtimePackLibraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("libraries", out var libraries))
        {
            foreach (var library in libraries.EnumerateObject())
            {
                if (string.Equals(TryGetStringProperty(library.Value, "type"), "runtimepack", StringComparison.OrdinalIgnoreCase))
                {
                    runtimePackLibraries.Add(library.Name);
                }
            }
        }

        var sharedFrameworkAssemblies = CollectSharedFrameworkAssemblyNames();
        var managedAssemblies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var satelliteAssemblies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var library in target.EnumerateObject())
        {
            var isRuntimePack = runtimePackLibraries.Contains(library.Name);
            if (isRuntimePack && IsSharedFrameworkRuntimePack(library.Name))
            {
                continue;
            }

            if (library.Value.TryGetProperty("runtime", out var runtimeAssets))
            {
                foreach (var asset in runtimeAssets.EnumerateObject())
                {
                    var assetPath = ResolveAssetPath(managedDirectory, asset.Name, fallbackDirectory: null);
                    if (assetPath is null)
                    {
                        continue;
                    }

                    var simpleName = Path.GetFileNameWithoutExtension(assetPath);
                    if (isRuntimePack && sharedFrameworkAssemblies.Contains(simpleName))
                    {
                        continue;
                    }

                    managedAssemblies.TryAdd(simpleName, assetPath);
                }
            }

            if (library.Value.TryGetProperty("resources", out var resourceAssets))
            {
                foreach (var asset in resourceAssets.EnumerateObject())
                {
                    var locale = TryGetStringProperty(asset.Value, "locale");
                    if (string.IsNullOrWhiteSpace(locale))
                    {
                        continue;
                    }

                    var assetPath = ResolveAssetPath(managedDirectory, asset.Name, Path.Combine(managedDirectory, locale));
                    if (assetPath is null)
                    {
                        continue;
                    }

                    var simpleName = Path.GetFileNameWithoutExtension(assetPath);
                    if (isRuntimePack && sharedFrameworkAssemblies.Contains(simpleName))
                    {
                        continue;
                    }

                    satelliteAssemblies.TryAdd($"{simpleName}|{locale}", assetPath);
                }
            }
        }

        return (managedAssemblies, satelliteAssemblies);
    }

    private static bool IsSharedFrameworkRuntimePack(string libraryName) =>
        SharedFrameworkRuntimePackPrefixes.Any(prefix => libraryName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    private static HashSet<string> CollectSharedFrameworkAssemblyNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sharedFrameworkDirectory = Path.GetDirectoryName(typeof(object).Assembly.Location);
        if (string.IsNullOrWhiteSpace(sharedFrameworkDirectory) || !Directory.Exists(sharedFrameworkDirectory))
        {
            return names;
        }

        foreach (var dllPath in Directory.EnumerateFiles(sharedFrameworkDirectory, "*.dll"))
        {
            names.Add(Path.GetFileNameWithoutExtension(dllPath));
        }

        return names;
    }

    private static string? ResolveAssetPath(string managedDirectory, string relativeAsset, string? fallbackDirectory)
    {
        var normalized = relativeAsset.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        var relativeCandidate = Path.Combine(managedDirectory, normalized);
        if (File.Exists(relativeCandidate))
        {
            return relativeCandidate;
        }

        var flatDir = fallbackDirectory ?? managedDirectory;
        var flatCandidate = Path.Combine(flatDir, Path.GetFileName(normalized));
        return File.Exists(flatCandidate) ? flatCandidate : null;
    }

    private static void AddNativeSearchDirectory(string directory)
    {
        if (Directory.Exists(directory) && !NativeSearchDirectories.Contains(directory, StringComparer.Ordinal))
        {
            NativeSearchDirectories.Add(directory);
        }
    }

    private static Assembly? ResolveManagedAssembly(AssemblyLoadContext context, AssemblyName assemblyName)
    {
        if (string.IsNullOrWhiteSpace(assemblyName.Name))
        {
            return null;
        }

        if (!string.IsNullOrEmpty(assemblyName.CultureName) &&
            SatelliteAssemblies.TryGetValue($"{assemblyName.Name}|{assemblyName.CultureName}", out var satellitePath) &&
            File.Exists(satellitePath))
        {
            return context.LoadFromAssemblyPath(satellitePath);
        }

        if (ManagedAssemblies.TryGetValue(assemblyName.Name, out var assemblyPath) &&
            File.Exists(assemblyPath))
        {
            return context.LoadFromAssemblyPath(assemblyPath);
        }

        return null;
    }

    private static nint ResolveUnmanagedDll(Assembly requestingAssembly, string unmanagedDllName)
    {
        if (string.IsNullOrWhiteSpace(unmanagedDllName))
        {
            return nint.Zero;
        }

        string[] directories;
        lock (NativeSearchGate)
        {
            directories = [.. NativeSearchDirectories];
        }

        foreach (var candidateName in GetCandidateNativeFileNames(unmanagedDllName))
        {
            foreach (var directory in directories)
            {
                var candidatePath = Path.Combine(directory, candidateName);
                if (File.Exists(candidatePath) && NativeLibrary.TryLoad(candidatePath, out var handle))
                {
                    return handle;
                }
            }
        }

        return nint.Zero;
    }

    private static IEnumerable<string> GetNativeFallbackRids()
    {
        var current = RuntimeInformation.RuntimeIdentifier;
        if (!string.IsNullOrWhiteSpace(current))
        {
            yield return current;
        }

        var arch = RuntimeInformation.OSArchitecture switch
        {
            Architecture.Arm64 => "arm64",
            Architecture.X64 => "x64",
            Architecture.X86 => "x86",
            _ => string.Empty
        };

        if (OperatingSystem.IsWindows())
        {
            if (arch.Length > 0) yield return $"win-{arch}";
            yield return "win";
        }
        else if (OperatingSystem.IsMacOS())
        {
            if (arch.Length > 0) yield return $"osx-{arch}";
            yield return "osx";
        }
        else
        {
            if (arch.Length > 0) yield return $"linux-{arch}";
            yield return "linux";
        }
    }

    private static IEnumerable<string> GetCandidateNativeFileNames(string name)
    {
        var fileName = Path.GetFileName(name);
        yield return fileName;

        if (OperatingSystem.IsWindows())
        {
            if (!fileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                yield return fileName + ".dll";
            }
        }
        else if (OperatingSystem.IsMacOS())
        {
            if (!fileName.EndsWith(".dylib", StringComparison.Ordinal))
            {
                yield return fileName + ".dylib";
                if (!fileName.StartsWith("lib", StringComparison.Ordinal))
                {
                    yield return "lib" + fileName + ".dylib";
                }
            }
        }
        else
        {
            if (!fileName.EndsWith(".so", StringComparison.Ordinal))
            {
                yield return fileName + ".so";
                if (!fileName.StartsWith("lib", StringComparison.Ordinal))
                {
                    yield return "lib" + fileName + ".so";
                }
            }
        }
    }

    private static string? TryGetStringProperty(JsonElement element, string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase) &&
                property.Value.ValueKind == JsonValueKind.String)
            {
                return property.Value.GetString();
            }
        }

        return null;
    }
}
