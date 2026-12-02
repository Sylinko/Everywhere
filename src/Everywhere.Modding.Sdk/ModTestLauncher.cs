using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Everywhere.Modding.Abstractions;
using Everywhere.Modding.Packaging;

namespace Everywhere.Modding.Sdk;

/// <summary>
/// Launches the configured Everywhere host in isolated headless/UI dev-test mode and forwards test output and exit status.
/// </summary>
internal static partial class ModTestLauncher
{
    private const int DefaultTimeoutSeconds = 300;
    private const int TimeoutExitCode = 124;
    private const int CancelledExitCode = 130;

    private const string ModDevTestAttributeName = nameof(ModDevTestAttribute);

    private static readonly string ModDevTestAttributeNamespace =
        typeof(ModDevTestAttribute).Namespace ?? "Everywhere.Modding.Abstractions";

    public static async Task<int> RunAsync(string specPath)
    {
        if (!File.Exists(specPath))
        {
            throw new InvalidOperationException($"Mod test specification file '{specPath}' does not exist.");
        }

        var spec = ParseSpec(specPath);
        if (string.IsNullOrWhiteSpace(spec.TestAssembly) || !File.Exists(spec.TestAssembly))
        {
            throw new InvalidOperationException($"TestAssembly '{spec.TestAssembly}' does not exist.");
        }

        if (spec.ListTests)
        {
            return ListTestsFromMetadata(spec.TestAssembly, spec.TestFilter);
        }

        if (string.IsNullOrWhiteSpace(spec.HostDirectory))
        {
            throw new InvalidOperationException("HostDirectory is required in the mod test specification.");
        }

        var hostLaunch = ResolveHostExecutable(spec.HostDirectory);
        var ephemeralProfileDirectory = Path.Combine(Path.GetTempPath(), "Everywhere.ModDevTests", Guid.NewGuid().ToString("N"));
        var dataDirectory = Path.Combine(ephemeralProfileDirectory, "data");
        var userDirectory = Path.Combine(ephemeralProfileDirectory, "user");
        var cacheDirectory = Path.Combine(ephemeralProfileDirectory, "cache");
        Directory.CreateDirectory(dataDirectory);
        Directory.CreateDirectory(userDirectory);
        Directory.CreateDirectory(cacheDirectory);

        try
        {
            var startInfo = new ProcessStartInfo(hostLaunch.FileName)
            {
                WorkingDirectory = hostLaunch.WorkingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                Environment =
                {
                    ["EVERYWHERE_DATA_DIR"] = dataDirectory,
                    ["EVERYWHERE_USER_DIR"] = userDirectory,
                    ["EVERYWHERE_CACHE_DIR"] = cacheDirectory
                }
            };

            if (hostLaunch.EntryAssemblyArgument is not null)
            {
                startInfo.ArgumentList.Add(hostLaunch.EntryAssemblyArgument);
            }

            startInfo.ArgumentList.Add("--dev-host");
            if (spec.Headless)
            {
                startInfo.ArgumentList.Add("--headless");
            }

            if (spec.OnlyDevMods)
            {
                startInfo.ArgumentList.Add("--only-dev-mods");
            }

            foreach (var devMod in spec.DevMods)
            {
                if (!string.IsNullOrWhiteSpace(devMod))
                {
                    startInfo.ArgumentList.Add("--dev-mod");
                    startInfo.ArgumentList.Add(Path.GetFullPath(devMod));
                }
            }

            startInfo.ArgumentList.Add("--run-tests");
            startInfo.ArgumentList.Add(Path.GetFullPath(spec.TestAssembly));

            if (!string.IsNullOrWhiteSpace(spec.TestFilter))
            {
                startInfo.ArgumentList.Add("--test-filter");
                startInfo.ArgumentList.Add(spec.TestFilter);
            }

            if (spec.AllowModLoadFailure)
            {
                startInfo.ArgumentList.Add("--allow-mod-load-failure");
            }

            using var process = new Process();
            process.StartInfo = startInfo;
            if (!process.Start())
            {
                throw new InvalidOperationException($"Failed to start Everywhere host process '{hostLaunch.FileName}'.");
            }

            return await WaitForHostProcessAsync(process, spec.TimeoutSeconds).ConfigureAwait(false);
        }
        finally
        {
            TryDeleteDirectory(ephemeralProfileDirectory);
        }
    }

    private static async Task<int> WaitForHostProcessAsync(Process process, int timeoutSeconds)
    {
        var stdoutPump = PumpLinesAsync(process.StandardOutput, Console.Out);
        var stderrPump = PumpLinesAsync(process.StandardError, Console.Error);

        using var cancelScope = new CancelPressScope();
        using var timeoutCts = timeoutSeconds > 0
            ? new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds))
            : new CancellationTokenSource();
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancelScope.Token, timeoutCts.Token);

        try
        {
            await process.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
            await Task.WhenAll(stdoutPump, stderrPump).ConfigureAwait(false);
            await Console.Out.FlushAsync().ConfigureAwait(false);
            await Console.Error.FlushAsync().ConfigureAwait(false);
            return process.ExitCode;
        }
        catch (OperationCanceledException)
        {
            TryKillProcessTree(process);
            try
            {
                await Task.WhenAll(stdoutPump, stderrPump).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }
            catch (OperationCanceledException)
            {
            }

            if (cancelScope.WasUserCancelled)
            {
                await Console.Error.WriteLineAsync("Mod test run was cancelled; terminated the isolated dev host process tree.")
                    .ConfigureAwait(false);
            }
            else
            {
                await Console.Error.WriteLineAsync(
                        $"Mod test run timed out after {timeoutSeconds} second(s); terminated the isolated dev host process tree.")
                    .ConfigureAwait(false);
            }

            await Console.Out.FlushAsync().ConfigureAwait(false);
            await Console.Error.FlushAsync().ConfigureAwait(false);
            return cancelScope.WasUserCancelled ? CancelledExitCode : TimeoutExitCode;
        }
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
        catch (InvalidOperationException)
        {
        }
        catch (Win32Exception)
        {
        }
    }

    private static int ListTestsFromMetadata(string testAssemblyPath, string? testFilter)
    {
        using var stream = new FileStream(testAssemblyPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var peReader = new PEReader(stream);
        if (!peReader.HasMetadata)
        {
            Console.Error.WriteLine($"Mod test assembly '{testAssemblyPath}' does not contain managed metadata.");
            Console.Error.Flush();
            return 1;
        }

        var metadata = peReader.GetMetadataReader();
        var discovered = new List<(string FullyQualifiedName, string DisplayName)>();

        foreach (var typeHandle in metadata.TypeDefinitions)
        {
            var typeDef = metadata.GetTypeDefinition(typeHandle);
            if (!IsDiscoverableTestClass(metadata, typeDef))
            {
                continue;
            }

            var typeFullName = GetTypeFullName(metadata, typeDef);
            foreach (var methodHandle in typeDef.GetMethods())
            {
                var methodDef = metadata.GetMethodDefinition(methodHandle);
                if (!TryReadModDevTestDisplayName(metadata, methodDef, out var displayName))
                {
                    continue;
                }

                var methodName = metadata.GetString(methodDef.Name);
                var fqn = $"{typeFullName}.{methodName}";
                var effectiveDisplay = string.IsNullOrWhiteSpace(displayName) ? fqn : displayName.Trim();
                discovered.Add((fqn, effectiveDisplay));
            }
        }

        discovered.Sort(static (a, b) => string.CompareOrdinal(a.FullyQualifiedName, b.FullyQualifiedName));

        Console.Out.WriteLine("The following Tests are available:");
        foreach (var test in discovered)
        {
            if (MatchesFilter(test.FullyQualifiedName, test.DisplayName, testFilter))
            {
                Console.Out.WriteLine($"    {test.FullyQualifiedName}");
            }
        }

        Console.Out.Flush();
        return 0;
    }

    private static bool IsDiscoverableTestClass(MetadataReader metadata, TypeDefinition typeDef)
    {
        var attributes = typeDef.Attributes;
        if ((attributes & TypeAttributes.ClassSemanticsMask) != TypeAttributes.Class ||
            (attributes & TypeAttributes.Abstract) != 0)
        {
            return false;
        }

        if (IsValueTypeOrEnum(metadata, typeDef.BaseType))
        {
            return false;
        }

        var current = typeDef;
        while (true)
        {
            if (current.GetGenericParameters().Count > 0)
            {
                return false;
            }

            var declaringType = current.GetDeclaringType();
            if (declaringType.IsNil)
            {
                break;
            }

            current = metadata.GetTypeDefinition(declaringType);
        }

        return true;
    }

    private static bool IsValueTypeOrEnum(MetadataReader metadata, EntityHandle baseType)
    {
        if (baseType.IsNil)
        {
            return false;
        }

        if (baseType.Kind != HandleKind.TypeReference)
        {
            return false;
        }

        var typeRef = metadata.GetTypeReference((TypeReferenceHandle)baseType);
        var ns = metadata.GetString(typeRef.Namespace);
        var name = metadata.GetString(typeRef.Name);
        return string.Equals(ns, "System", StringComparison.Ordinal) &&
            (string.Equals(name, "ValueType", StringComparison.Ordinal) ||
             string.Equals(name, "Enum", StringComparison.Ordinal));
    }

    private static string GetTypeFullName(MetadataReader metadata, TypeDefinition typeDef)
    {
        var parts = new Stack<string>();
        var current = typeDef;
        while (true)
        {
            parts.Push(metadata.GetString(current.Name));
            var declaring = current.GetDeclaringType();
            if (declaring.IsNil)
            {
                var ns = metadata.GetString(current.Namespace);
                var nestedName = string.Join('+', parts);
                return ns.Length > 0 ? $"{ns}.{nestedName}" : nestedName;
            }

            current = metadata.GetTypeDefinition(declaring);
        }
    }

    private static bool TryReadModDevTestDisplayName(
        MetadataReader metadata,
        MethodDefinition methodDef,
        out string? displayName
    )
    {
        displayName = null;
        foreach (var attrHandle in methodDef.GetCustomAttributes())
        {
            var attr = metadata.GetCustomAttribute(attrHandle);
            if (!IsModDevTestAttributeConstructor(metadata, attr.Constructor))
            {
                continue;
            }

            try
            {
                var decoded = attr.DecodeValue(MinimalAttributeTypeProvider.Instance);
                foreach (var namedArg in decoded.NamedArguments)
                {
                    if (string.Equals(namedArg.Name, nameof(ModDevTestAttribute.DisplayName), StringComparison.Ordinal) &&
                        namedArg.Value is string text)
                    {
                        displayName = text;
                        break;
                    }
                }
            }
            catch (BadImageFormatException)
            {
            }

            return true;
        }

        return false;
    }

    private static bool IsModDevTestAttributeConstructor(MetadataReader metadata, EntityHandle constructorHandle)
    {
        if (constructorHandle.IsNil)
        {
            return false;
        }

        EntityHandle attributeType;
        if (constructorHandle.Kind == HandleKind.MemberReference)
        {
            attributeType = metadata.GetMemberReference((MemberReferenceHandle)constructorHandle).Parent;
        }
        else if (constructorHandle.Kind == HandleKind.MethodDefinition)
        {
            attributeType = metadata.GetMethodDefinition((MethodDefinitionHandle)constructorHandle).GetDeclaringType();
        }
        else
        {
            return false;
        }

        if (attributeType.Kind == HandleKind.TypeReference)
        {
            var typeRef = metadata.GetTypeReference((TypeReferenceHandle)attributeType);
            return string.Equals(metadata.GetString(typeRef.Namespace), ModDevTestAttributeNamespace, StringComparison.Ordinal) &&
                string.Equals(metadata.GetString(typeRef.Name), ModDevTestAttributeName, StringComparison.Ordinal);
        }

        if (attributeType.Kind == HandleKind.TypeDefinition)
        {
            var typeDef = metadata.GetTypeDefinition((TypeDefinitionHandle)attributeType);
            return string.Equals(metadata.GetString(typeDef.Namespace), ModDevTestAttributeNamespace, StringComparison.Ordinal) &&
                string.Equals(metadata.GetString(typeDef.Name), ModDevTestAttributeName, StringComparison.Ordinal);
        }

        return false;
    }

    private static bool MatchesFilter(string fullyQualifiedName, string displayName, string? filter)
    {
        if (string.IsNullOrWhiteSpace(filter))
        {
            return true;
        }

        var orClauses = filter.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (orClauses.Length == 0)
        {
            return true;
        }

        foreach (var orClause in orClauses)
        {
            if (MatchesAndClause(fullyQualifiedName, displayName, orClause))
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesAndClause(string fullyQualifiedName, string displayName, string andClause)
    {
        var andTerms = andClause.Split('&', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var rawTerm in andTerms)
        {
            if (!MatchesTerm(fullyQualifiedName, displayName, rawTerm))
            {
                return false;
            }
        }

        return true;
    }

    private static bool MatchesTerm(string fullyQualifiedName, string displayName, string rawTerm)
    {
        var term = rawTerm.Trim();
        if (term.Length == 0)
        {
            return true;
        }

        var isNegated = false;
        if (term.StartsWith('!'))
        {
            isNegated = true;
            term = term[1..].TrimStart();
        }

        var opIndex = term.IndexOfAny(['~', '=']);
        bool matched;
        if (opIndex < 0)
        {
            var value = StripOptionalQuotes(term);
            matched = fullyQualifiedName.Contains(value, StringComparison.OrdinalIgnoreCase) ||
                displayName.Contains(value, StringComparison.OrdinalIgnoreCase);
            return isNegated ? !matched : matched;
        }

        var key = term[..opIndex].Trim();
        var op = term[opIndex];
        var filterValue = StripOptionalQuotes(term[(opIndex + 1)..].Trim());
        matched = EvaluatePropertyCondition(fullyQualifiedName, displayName, key, op, filterValue);
        return isNegated ? !matched : matched;
    }

    private static bool EvaluatePropertyCondition(
        string fullyQualifiedName,
        string displayName,
        string key,
        char op,
        string filterValue
    )
    {
        var lastDot = fullyQualifiedName.LastIndexOf('.');
        var methodName = lastDot >= 0 ? fullyQualifiedName[(lastDot + 1)..] : fullyQualifiedName;
        var classFullName = lastDot > 0 ? fullyQualifiedName[..lastDot] : string.Empty;
        var classDot = classFullName.LastIndexOf('.');
        var classSimpleName = classDot >= 0 ? classFullName[(classDot + 1)..] : classFullName;

        var isExact = op == '=';
        if (string.Equals(key, "FullyQualifiedName", StringComparison.OrdinalIgnoreCase))
        {
            return CompareString(fullyQualifiedName, filterValue, isExact);
        }

        if (string.Equals(key, "Name", StringComparison.OrdinalIgnoreCase))
        {
            return CompareString(methodName, filterValue, isExact) ||
                CompareString(displayName, filterValue, isExact);
        }

        if (string.Equals(key, "ClassName", StringComparison.OrdinalIgnoreCase))
        {
            return CompareString(classFullName, filterValue, isExact) ||
                (isExact && CompareString(classSimpleName, filterValue, isExact: true));
        }

        return CompareString(fullyQualifiedName, filterValue, isExact) ||
            CompareString(displayName, filterValue, isExact);
    }

    private static bool CompareString(string target, string value, bool isExact) =>
        isExact
            ? string.Equals(target, value, StringComparison.OrdinalIgnoreCase)
            : target.Contains(value, StringComparison.OrdinalIgnoreCase);

    private static string StripOptionalQuotes(string value)
    {
        if (value.Length >= 2 &&
            ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
        {
            return value[1..^1];
        }

        return value;
    }

    private static async Task PumpLinesAsync(StreamReader reader, TextWriter writer)
    {
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            await writer.WriteLineAsync(line).ConfigureAwait(false);
        }
    }

    private static ModTestSpec ParseSpec(string specPath)
    {
        string? hostDirectory = null;
        string? testAssembly = null;
        var headless = true;
        var onlyDevMods = true;
        var allowModLoadFailure = false;
        var timeoutSeconds = DefaultTimeoutSeconds;
        string? testFilter = null;
        var listTests = false;
        var devMods = new List<string>();

        foreach (var rawLine in File.ReadLines(specPath, Encoding.UTF8))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            var separatorIndex = line.IndexOf('=');
            if (separatorIndex <= 0)
            {
                continue;
            }

            var key = line[..separatorIndex].Trim();
            var value = line[(separatorIndex + 1)..].Trim();
            if (value.Length == 0)
            {
                continue;
            }

            if (string.Equals(key, "HostDirectory", StringComparison.OrdinalIgnoreCase))
            {
                hostDirectory = value;
            }
            else if (string.Equals(key, "TestAssembly", StringComparison.OrdinalIgnoreCase))
            {
                testAssembly = value;
            }
            else if (string.Equals(key, "Headless", StringComparison.OrdinalIgnoreCase))
            {
                headless = !string.Equals(value, "false", StringComparison.OrdinalIgnoreCase);
            }
            else if (string.Equals(key, "OnlyDevMods", StringComparison.OrdinalIgnoreCase))
            {
                onlyDevMods = !string.Equals(value, "false", StringComparison.OrdinalIgnoreCase);
            }
            else if (string.Equals(key, "AllowModLoadFailure", StringComparison.OrdinalIgnoreCase))
            {
                allowModLoadFailure = string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
            }
            else if (string.Equals(key, "TimeoutSeconds", StringComparison.OrdinalIgnoreCase))
            {
                if (!int.TryParse(value, out var parsedTimeout) || parsedTimeout < 0)
                {
                    throw new InvalidOperationException(
                        $"Invalid TimeoutSeconds value '{value}' in mod test specification. Expected a non-negative integer.");
                }

                timeoutSeconds = parsedTimeout;
            }
            else if (string.Equals(key, "TestFilter", StringComparison.OrdinalIgnoreCase))
            {
                testFilter = value;
            }
            else if (string.Equals(key, "ListTests", StringComparison.OrdinalIgnoreCase))
            {
                listTests = string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
            }
            else if (string.Equals(key, "DevMod", StringComparison.OrdinalIgnoreCase))
            {
                devMods.Add(value);
            }
        }

        return new ModTestSpec(
            hostDirectory,
            testAssembly,
            headless,
            onlyDevMods,
            allowModLoadFailure,
            timeoutSeconds,
            testFilter,
            listTests,
            devMods);
    }

    private static HostLaunchTarget ResolveHostExecutable(string rawHostDirectory)
    {
        var fullHostDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawHostDirectory.Trim().Trim('"')));
        var isMacBundle = fullHostDirectory.EndsWith(".app", StringComparison.OrdinalIgnoreCase);
        var managedDirectory = isMacBundle
            ? Path.Combine(fullHostDirectory, "Contents", "MonoBundle")
            : fullHostDirectory;

        var descriptorPath = Path.Combine(managedDirectory, HostReferenceSet.DescriptorFileName);
        if (!File.Exists(descriptorPath))
        {
            throw new ModValidationException(
                "UnsupportedHost",
                $"Host directory '{fullHostDirectory}' must point to a built or installed Everywhere host containing '{HostReferenceSet.DescriptorFileName}'. " +
                "When building against source Everywhere.Core.csproj, specify EverywhereTestHostDirectory to point to the host executable directory.");
        }

        using var descriptorStream = File.OpenRead(descriptorPath);
        var descriptor = JsonSerializer.Deserialize(descriptorStream, ModTestLauncherJsonContext.Default.ModHostDescriptor)
            ?? throw new ModValidationException("UnsupportedHost", $"'{descriptorPath}' is empty.");

        PackagePath.ValidateRelative(descriptor.EntryAssembly);
        var entryAssemblyPath = PackagePath.Resolve(managedDirectory, descriptor.EntryAssembly);
        if (!File.Exists(entryAssemblyPath))
        {
            throw new ModValidationException("MissingHostEntry", $"Host entry assembly '{entryAssemblyPath}' was not found.");
        }

        if (isMacBundle)
        {
            var macExecutable = Path.Combine(
                fullHostDirectory,
                "Contents",
                "MacOS",
                Path.GetFileNameWithoutExtension(descriptor.EntryAssembly));
            if (File.Exists(macExecutable))
            {
                return new HostLaunchTarget(macExecutable, Path.GetDirectoryName(macExecutable) ?? managedDirectory, null);
            }
        }

        var entryName = Path.GetFileNameWithoutExtension(descriptor.EntryAssembly);
        var entryDirectory = Path.GetDirectoryName(entryAssemblyPath) ?? managedDirectory;
        var executableExtension = OperatingSystem.IsWindows() ? ".exe" : string.Empty;
        var apphostPath = Path.Combine(entryDirectory, $"{entryName}{executableExtension}");
        if (File.Exists(apphostPath))
        {
            return new HostLaunchTarget(apphostPath, entryDirectory, null);
        }

        if (!isMacBundle)
        {
            var siblingMacExecutable = Path.Combine(fullHostDirectory, $"{entryName}.app", "Contents", "MacOS", entryName);
            if (File.Exists(siblingMacExecutable))
            {
                return new HostLaunchTarget(
                    siblingMacExecutable,
                    Path.GetDirectoryName(siblingMacExecutable) ?? managedDirectory,
                    null);
            }
        }

        return new HostLaunchTarget("dotnet", entryDirectory, entryAssemblyPath);
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed record ModTestSpec(
        string? HostDirectory,
        string? TestAssembly,
        bool Headless,
        bool OnlyDevMods,
        bool AllowModLoadFailure,
        int TimeoutSeconds,
        string? TestFilter,
        bool ListTests,
        List<string> DevMods
    );

    private sealed record HostLaunchTarget(string FileName, string WorkingDirectory, string? EntryAssemblyArgument);

    private sealed class CancelPressScope : IDisposable
    {
        private readonly CancellationTokenSource _cts = new();
        private readonly Lock _gate = new();
        private bool _isDisposed;

        public CancellationToken Token => _cts.Token;

        public bool WasUserCancelled { get; private set; }

        public CancelPressScope()
        {
            Console.CancelKeyPress += OnCancelKeyPress;
        }

        public void Dispose()
        {
            Console.CancelKeyPress -= OnCancelKeyPress;
            lock (_gate)
            {
                if (_isDisposed)
                {
                    return;
                }

                _isDisposed = true;
                _cts.Dispose();
            }
        }

        private void OnCancelKeyPress(object? sender, ConsoleCancelEventArgs e)
        {
            e.Cancel = true;
            WasUserCancelled = true;
            lock (_gate)
            {
                if (!_isDisposed)
                {
                    _cts.Cancel();
                }
            }
        }
    }

    private sealed class MinimalAttributeTypeProvider : ICustomAttributeTypeProvider<string>
    {
        public static MinimalAttributeTypeProvider Instance { get; } = new();

        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();

        public string GetSystemType() => "System.Type";

        public string GetSZArrayType(string elementType) => $"{elementType}[]";

        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind)
        {
            var def = reader.GetTypeDefinition(handle);
            var ns = reader.GetString(def.Namespace);
            var name = reader.GetString(def.Name);
            return ns.Length > 0 ? $"{ns}.{name}" : name;
        }

        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
        {
            var typeRef = reader.GetTypeReference(handle);
            var ns = reader.GetString(typeRef.Namespace);
            var name = reader.GetString(typeRef.Name);
            return ns.Length > 0 ? $"{ns}.{name}" : name;
        }

        public string GetTypeFromSerializedName(string name) => name;

        public PrimitiveTypeCode GetUnderlyingEnumType(string type) => PrimitiveTypeCode.Int32;

        public bool IsSystemType(string type) => string.Equals(type, "System.Type", StringComparison.Ordinal);
    }

    [JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
    [JsonSerializable(typeof(ModHostDescriptor))]
    private sealed partial class ModTestLauncherJsonContext : JsonSerializerContext;
}
