// Console.Out and Console.Error are wrapped in TextWriter.Synchronized over synchronous OS standard handles,
// so their async overloads still lock and block synchronously while risking dropped diagnostics when a CancellationToken is already canceled.
// ReSharper disable MethodHasAsyncOverloadWithCancellation

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security;
using System.Text;
using Avalonia.Threading;
using Everywhere.Common;
using Everywhere.Modding.Abstractions;
using Everywhere.Modding.Packaging;
using Microsoft.Extensions.DependencyInjection;

namespace Everywhere.Modding.DevHost;

/// <summary>
/// Discovers, filters, and executes <see cref="ModDevTestAttribute"/> tests inside a live
/// isolated Mod Dev Host process using a collectible <see cref="AssemblyLoadContext"/>.
/// </summary>
internal static class ModDevTestRunner
{
    /// <summary>
    /// Runs or lists matching tests from <see cref="ModDevHostRuntimeOptions.RunTestsAssemblyPath"/> and returns a process exit code.
    /// </summary>
    public static async Task<int> RunAsync(
        IServiceProvider serviceProvider,
        ModDevHostRuntimeOptions options,
        CancellationToken cancellationToken
    )
    {
        TryConfigureUtf8Console();

        var assemblyPath = options.RunTestsAssemblyPath;
        if (string.IsNullOrWhiteSpace(assemblyPath) || !File.Exists(assemblyPath))
        {
            Console.Error.WriteLine($"Mod test assembly was not found: '{assemblyPath}'.");
            Console.Error.Flush();
            return 1;
        }

        var loadContext = new ModTestAssemblyLoadContext(assemblyPath);
        try
        {
            var assembly = loadContext.LoadFromAssemblyPath(assemblyPath);
            if (!TryDiscoverTests(assembly, out var discovered, out var discoveryError))
            {
                Console.Error.WriteLine(discoveryError);
                Console.Error.Flush();
                return 1;
            }

            var matching = discovered
                .Where(test => MatchesFilter(test.FullyQualifiedName, test.DisplayName, options.TestFilter))
                .ToArray();

            if (!options.ShouldListTests)
            {
                return await ExecuteTestsAsync(serviceProvider, options, assemblyPath, matching, cancellationToken).ConfigureAwait(false);
            }

            Console.Out.WriteLine("The following Tests are available:");
            foreach (var test in matching)
            {
                Console.Out.WriteLine($"    {test.FullyQualifiedName}");
            }

            Console.Out.Flush();
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Mod dev test runner failed: {ex}");
            Console.Error.Flush();
            return 1;
        }
        finally
        {
            loadContext.Unload();
        }
    }

    /// <summary>
    /// Evaluates simplified VSTest-compatible filter expressions (<c>|</c>, <c>&amp;</c>, <c>!</c>,
    /// <c>FullyQualifiedName~/=</c>, <c>Name~/=</c>, <c>ClassName~/=</c>, and plain substring match).
    /// </summary>
    internal static bool MatchesFilter(string fullyQualifiedName, string displayName, string? filter)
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
            matched = fullyQualifiedName.Contains(value, StringComparison.OrdinalIgnoreCase) || displayName.Contains(value, StringComparison.OrdinalIgnoreCase);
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
            return CompareString(methodName, filterValue, isExact) || CompareString(displayName, filterValue, isExact);
        }

        if (string.Equals(key, "ClassName", StringComparison.OrdinalIgnoreCase))
        {
            return CompareString(classFullName, filterValue, isExact) || isExact && CompareString(classSimpleName, filterValue, isExact: true);
        }

        return CompareString(fullyQualifiedName, filterValue, isExact) || CompareString(displayName, filterValue, isExact);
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

    private static async Task<int> ExecuteTestsAsync(
        IServiceProvider serviceProvider,
        ModDevHostRuntimeOptions options,
        string assemblyPath,
        DiscoveredTest[] tests,
        CancellationToken cancellationToken
    )
    {
        var modManager = serviceProvider.GetService<IModManager>();
        var activeMods = modManager?.InstalledMods.Where(static m => m.State == ModState.Active).ToArray() ?? [];
        var modFailureMessages = CollectModLoadFailures(modManager, options, activeMods);

        foreach (var failureMessage in modFailureMessages)
        {
            Console.Error.WriteLine(failureMessage);
        }

        if (modFailureMessages.Count > 0 && !options.ShouldAllowModLoadFailure)
        {
            Console.Error.WriteLine(
                "Aborting test run because one or more mods failed to load or activate. " +
                "Pass --allow-mod-load-failure or set <EverywhereTestAllowModLoadFailure>true</EverywhereTestAllowModLoadFailure> to run tests anyway.");
            Console.Out.Flush();
            Console.Error.Flush();
            return 1;
        }

        if (tests.Length == 0)
        {
            var message = !string.IsNullOrWhiteSpace(options.TestFilter)
                ? $"No tests matched the filter '{options.TestFilter}' in '{Path.GetFileName(assemblyPath)}'."
                : $"No [ModDevTest] methods were discovered in '{Path.GetFileName(assemblyPath)}'.";
            Console.Error.WriteLine(message);
            Console.Out.Flush();
            Console.Error.Flush();
            return 1;
        }

        Console.Out.WriteLine(
            $"Running {tests.Length} mod dev test(s) from {Path.GetFileName(assemblyPath)} "
            + $"(Headless={options.IsHeadless}, ActiveMods={activeMods.Length})...");

        var context = new ModDevTestContext(serviceProvider, modManager, options.IsHeadless);
        var suiteStopwatch = Stopwatch.StartNew();
        var passed = 0;
        var failed = 0;
        var skipped = 0;

        foreach (var test in tests)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!string.IsNullOrWhiteSpace(test.Attribute.Skip))
            {
                skipped++;
                Console.Out.WriteLine($"  Skipped {test.DisplayName} ({test.Attribute.Skip})");
                continue;
            }

            var testStopwatch = Stopwatch.StartNew();
            try
            {
                await ExecuteSingleTestAsync(test, context, cancellationToken).ConfigureAwait(false);
                testStopwatch.Stop();
                passed++;
                Console.Out.WriteLine($"  Passed {test.DisplayName} [{testStopwatch.ElapsedMilliseconds} ms]");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                testStopwatch.Stop();
                failed++;
                Console.Error.WriteLine($"  Failed {test.DisplayName} [{testStopwatch.ElapsedMilliseconds} ms]");
                Console.Error.WriteLine($"    {ex.Message}");
                Console.Error.WriteLine(ex.ToString());
            }
        }

        suiteStopwatch.Stop();
        var statusLine = failed == 0 ? "Test Run Successful." : "Test Run Failed.";
        Console.Out.WriteLine(statusLine);
        Console.Out.WriteLine(
            $"Total tests: {tests.Length}  Passed: {passed}  Failed: {failed}  Skipped: {skipped}  Duration: {suiteStopwatch.Elapsed.TotalSeconds:0.00} s");

        Console.Out.Flush();
        Console.Error.Flush();
        return failed == 0 ? 0 : 1;
    }

    private static List<string> CollectModLoadFailures(
        IModManager? modManager,
        ModDevHostRuntimeOptions options,
        ModSummary[] activeMods
    )
    {
        var messages = new List<string>();
        if (modManager is null)
        {
            if (options.DevModPaths.Count > 0)
            {
                messages.Add("Mod manager service is unavailable, so requested --dev-mod packages could not be loaded.");
            }

            return messages;
        }

        messages.AddRange(
            modManager.StartupDiagnostics.Select(diagnostic =>
                $"Mod startup diagnostic [{diagnostic.ModId}]: {diagnostic.Code}: {diagnostic.Detail}"));
        messages.AddRange(
            modManager.RestartDiagnostics.Select(diagnostic =>
                $"Mod restart diagnostic [{diagnostic.ModId}]: {diagnostic.Code}: {diagnostic.Detail}"));
        messages.AddRange(
            from installedMod in modManager.InstalledMods
            let isFailureState = installedMod.State == ModState.Failed || installedMod.Diagnostics.Count > 0
                || options.OnlyDevMods && installedMod.State == ModState.Skipped
            where isFailureState
            let detail = installedMod.Diagnostics.Count > 0
                ? string.Join("; ", installedMod.Diagnostics.Select(static d => $"{d.Code}: {d.Detail}"))
                : installedMod.SkipReason?.ToString() ?? installedMod.State.ToString()
            select $"Mod diagnostic [{installedMod.Id} ({installedMod.State})]: {detail}");

        if (options.DevModPaths.Count > 0 && activeMods.Length == 0 && messages.Count == 0)
        {
            messages.Add("None of the requested --dev-mod packages activated.");
        }

        return messages;
    }

    private static async Task ExecuteSingleTestAsync(
        DiscoveredTest test,
        IModDevTestContext context,
        CancellationToken cancellationToken
    )
    {
        var method = test.Method;
        var parameters = ResolveInvocationArguments(method, context, cancellationToken);
        var returnKind = ResolveReturnKind(method.ReturnType);

        object? instance = null;
        if (!method.IsStatic)
        {
            instance = CreateTestInstance(test.DeclaringType, context);
        }

        var uiExceptions = new ConcurrentQueue<Exception>();
        App.SetDevTestUnhandledUIExceptionObserver(uiExceptions.Enqueue);
        try
        {
            if (test.Attribute.RunOnUIThread)
            {
                await context
                    .InvokeOnUIThreadAsync(() => InvokeMethodAsync(method, instance, parameters, returnKind), cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                await InvokeMethodAsync(method, instance, parameters, returnKind).ConfigureAwait(false);
            }

            await context.DrainUIAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            App.SetDevTestUnhandledUIExceptionObserver(null);
            switch (instance)
            {
                case IAsyncDisposable asyncDisposable:
                    await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                    break;
                case IDisposable disposable:
                    disposable.Dispose();
                    break;
            }
        }

        if (!uiExceptions.IsEmpty)
        {
            var captured = uiExceptions.ToArray();
            if (captured.Length == 1)
            {
                throw new InvalidOperationException(
                    $"Unhandled UI thread exception occurred during test execution: {captured[0].Message}",
                    captured[0]);
            }

            throw new AggregateException(
                "Multiple unhandled UI thread exceptions occurred during test execution.",
                captured);
        }
    }

    private static object?[] ResolveInvocationArguments(
        MethodInfo method,
        IModDevTestContext context,
        CancellationToken cancellationToken
    )
    {
        var parameters = method.GetParameters();
        return parameters.Length switch
        {
            0 => [],
            1 when parameters[0].ParameterType == typeof(IModDevTestContext) => [context],
            1 when parameters[0].ParameterType == typeof(CancellationToken) => [cancellationToken],
            2 when parameters[0].ParameterType == typeof(IModDevTestContext) &&
                parameters[1].ParameterType == typeof(CancellationToken) => [context, cancellationToken],
            _ => throw new InvalidOperationException(
                $"Test method '{method.DeclaringType?.FullName}.{method.Name}' has an unsupported parameter signature. " +
                "Supported parameters are (), (IModDevTestContext), (CancellationToken), or (IModDevTestContext, CancellationToken).")
        };
    }

    private static TestReturnKind ResolveReturnKind(Type returnType)
    {
        if (returnType == typeof(void)) return TestReturnKind.Void;
        if (returnType == typeof(Task)) return TestReturnKind.Task;
        if (returnType == typeof(ValueTask)) return TestReturnKind.ValueTask;

        throw new InvalidOperationException(
            $"Test method return type '{returnType.FullName}' is unsupported. Supported return types are void, Task, and ValueTask.");
    }

    private static object CreateTestInstance(Type declaringType, IModDevTestContext context)
    {
        var contextCtor = declaringType.GetConstructor(
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
            [typeof(IModDevTestContext)]);
        if (contextCtor is not null)
        {
            try
            {
                return contextCtor.Invoke([context]);
            }
            catch (TargetInvocationException tie)
            {
                ExceptionDispatchInfo.Throw(tie.InnerException ?? tie);
            }
        }

        try
        {
            return Activator.CreateInstance(declaringType, nonPublic: true)
                ?? throw new InvalidOperationException($"Failed to instantiate test class '{declaringType.FullName}'.");
        }
        catch (TargetInvocationException tie)
        {
            ExceptionDispatchInfo.Throw(tie.InnerException ?? tie);
            throw;
        }
    }

    private static async Task InvokeMethodAsync(
        MethodInfo method,
        object? instance,
        object?[] parameters,
        TestReturnKind returnKind
    )
    {
        object? result = null;
        try
        {
            result = method.Invoke(instance, parameters);
        }
        catch (TargetInvocationException tie)
        {
            ExceptionDispatchInfo.Throw(tie.InnerException ?? tie);
        }

        switch (returnKind)
        {
            case TestReturnKind.Task when result is Task task:
                await task.ConfigureAwait(false);
                break;
            case TestReturnKind.ValueTask when result is ValueTask valueTask:
                await valueTask.ConfigureAwait(false);
                break;
        }
    }

    private static bool TryDiscoverTests(
        Assembly assembly,
        out List<DiscoveredTest> discovered,
        [NotNullWhen(false)] out string? error
    )
    {
        discovered = [];
        error = null;

        Type[] types;
        try
        {
            types = assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            var details = string.Join(Environment.NewLine, ex.LoaderExceptions.Select(static e => e?.ToString() ?? "Unknown loader error"));
            error = $"Failed to inspect mod test assembly '{assembly.FullName}':{Environment.NewLine}{details}";
            return false;
        }

        foreach (var type in types)
        {
            if (!type.IsClass || type.IsAbstract || type.ContainsGenericParameters)
            {
                continue;
            }

            var typeName = type.FullName ?? type.Name;
            var methods = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);
            foreach (var method in methods)
            {
                if (method.GetCustomAttribute<ModDevTestAttribute>(inherit: false) is not { } attribute)
                {
                    continue;
                }

                var fqn = $"{typeName}.{method.Name}";
                var displayName = string.IsNullOrWhiteSpace(attribute.DisplayName) ? fqn : attribute.DisplayName.Trim();
                discovered.Add(new DiscoveredTest(type, method, attribute, fqn, displayName));
            }
        }

        discovered.Sort(static (a, b) => string.CompareOrdinal(a.FullyQualifiedName, b.FullyQualifiedName));
        return true;
    }

    private static void TryConfigureUtf8Console()
    {
        try
        {
            Console.OutputEncoding = Encoding.UTF8;
        }
        catch (IOException)
        {
        }
        catch (SecurityException)
        {
        }
    }

    private enum TestReturnKind
    {
        Void,
        Task,
        ValueTask
    }

    private sealed record DiscoveredTest(
        Type DeclaringType,
        MethodInfo Method,
        ModDevTestAttribute Attribute,
        string FullyQualifiedName,
        string DisplayName
    );

    private sealed class ModTestAssemblyLoadContext(string testAssemblyPath) : AssemblyLoadContext("ModDevTest", isCollectible: true)
    {
        private readonly string _testDirectory = Path.GetDirectoryName(Path.GetFullPath(testAssemblyPath)) ?? string.Empty;
        private readonly AssemblyDependencyResolver? _resolver = TryCreateDependencyResolver(testAssemblyPath);

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            try
            {
                // Share host and Abstractions/Avalonia/Core assemblies with the host default ALC so type identities match.
                return Default.LoadFromAssemblyName(assemblyName);
            }
            catch (FileNotFoundException)
            {
            }
            catch (FileLoadException)
            {
            }

            var resolvedPath = _resolver?.ResolveAssemblyToPath(assemblyName) ?? ResolveLocalAssemblyPath(assemblyName);
            return resolvedPath is null ? null : LoadFromAssemblyPath(resolvedPath);
        }

        protected override nint LoadUnmanagedDll(string unmanagedDllName)
        {
            var resolvedPath = _resolver?.ResolveUnmanagedDllToPath(unmanagedDllName) ?? ResolveLocalNativeLibraryPath(unmanagedDllName);
            return resolvedPath is null ? nint.Zero : LoadUnmanagedDllFromPath(resolvedPath);
        }

        private static AssemblyDependencyResolver? TryCreateDependencyResolver(string path)
        {
            try
            {
                return new AssemblyDependencyResolver(path);
            }
            catch (InvalidOperationException)
            {
                // Microsoft.macOS.Sdk app bundles embed CoreCLR without running hostpolicy's corehost_main,
                // so AssemblyDependencyResolver throws InvalidOperationException; fall back to local output probing.
                return null;
            }
        }

        private string? ResolveLocalAssemblyPath(AssemblyName assemblyName)
        {
            if (string.IsNullOrWhiteSpace(assemblyName.Name) || string.IsNullOrEmpty(_testDirectory))
            {
                return null;
            }

            var fileName = $"{assemblyName.Name}.dll";
            if (!string.IsNullOrEmpty(assemblyName.CultureName))
            {
                var satellitePath = Path.Combine(_testDirectory, assemblyName.CultureName, fileName);
                return File.Exists(satellitePath) ? satellitePath : null;
            }

            var directPath = Path.Combine(_testDirectory, fileName);
            if (File.Exists(directPath))
            {
                return directPath;
            }

            var runtimesDirectory = Path.Combine(_testDirectory, "runtimes");
            if (!Directory.Exists(runtimesDirectory))
            {
                return null;
            }

            foreach (var platform in ModPlatformSelector.GetFallbackPlatforms(RuntimeInformation.RuntimeIdentifier))
            {
                var libRoot = Path.Combine(runtimesDirectory, platform, "lib");
                if (!Directory.Exists(libRoot))
                {
                    continue;
                }

                foreach (var tfmDirectory in Directory.EnumerateDirectories(libRoot))
                {
                    var candidate = Path.Combine(tfmDirectory, fileName);
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
            }

            return null;
        }

        private string? ResolveLocalNativeLibraryPath(string unmanagedDllName)
        {
            if (string.IsNullOrWhiteSpace(unmanagedDllName) || string.IsNullOrEmpty(_testDirectory))
            {
                return null;
            }

            var candidates = GetCandidateNativeFileNames(unmanagedDllName).Distinct(
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

            foreach (var candidateName in candidates)
            {
                var directPath = Path.Combine(_testDirectory, candidateName);
                if (File.Exists(directPath))
                {
                    return directPath;
                }
            }

            var runtimesDirectory = Path.Combine(_testDirectory, "runtimes");
            if (!Directory.Exists(runtimesDirectory))
            {
                return null;
            }

            foreach (var platform in ModPlatformSelector.GetFallbackPlatforms(RuntimeInformation.RuntimeIdentifier))
            {
                var nativeDirectory = Path.Combine(runtimesDirectory, platform, "native");
                if (!Directory.Exists(nativeDirectory))
                {
                    continue;
                }

                foreach (var candidateName in candidates)
                {
                    var candidatePath = Path.Combine(nativeDirectory, candidateName);
                    if (File.Exists(candidatePath))
                    {
                        return candidatePath;
                    }
                }
            }

            return null;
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
    }

    private sealed class ModDevTestContext(
        IServiceProvider serviceProvider,
        IModManager? modManager,
        bool isHeadless
    ) : IModDevTestContext
    {
        public IServiceProvider Services => serviceProvider;

        public IModCatalog Mods { get; } = new HostModCatalog(modManager);

        public bool IsHeadless => isHeadless;

        public string DataDirectory => RuntimeConstants.WritableFolderPath;

        public Task InvokeOnUIThreadAsync(Action action, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(action);
            return Dispatcher.UIThread.InvokeAsync(action, DispatcherPriority.Normal, cancellationToken).GetTask();
        }

        public Task<T> InvokeOnUIThreadAsync<T>(Func<T> func, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(func);
            return Dispatcher.UIThread.InvokeAsync(func, DispatcherPriority.Normal, cancellationToken).GetTask();
        }

        public async Task InvokeOnUIThreadAsync(Func<Task> func, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(func);
            var operationTask = await Dispatcher.UIThread
                .InvokeAsync(func, DispatcherPriority.Normal, cancellationToken)
                .GetTask()
                .ConfigureAwait(false);
            await operationTask.ConfigureAwait(false);
        }

        public async Task<T> InvokeOnUIThreadAsync<T>(Func<Task<T>> func, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(func);
            var operationTask = await Dispatcher.UIThread
                .InvokeAsync(func, DispatcherPriority.Normal, cancellationToken)
                .GetTask()
                .ConfigureAwait(false);
            return await operationTask.ConfigureAwait(false);
        }

        public Task DrainUIAsync(CancellationToken cancellationToken = default) =>
            Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background, cancellationToken).GetTask();
    }

    private sealed class HostModCatalog(IModManager? modManager) : IModCatalog
    {
        public bool IsAvailable(string modId) => TryGetInfo(modId, out var info) && info.State == ModState.Active;

        public bool TryGetInfo(string modId, [NotNullWhen(true)] out ModInfo? info)
        {
            if (modManager is null)
            {
                info = null;
                return false;
            }

            foreach (var summary in modManager.InstalledMods)
            {
                if (!string.Equals(summary.Id, modId, StringComparison.Ordinal))
                {
                    continue;
                }

                info = new ModInfo
                {
                    Id = summary.Id,
                    Version = summary.Version,
                    IsEnabled = summary.IsEnabled,
                    State = summary.State,
                    SkipReason = summary.SkipReason
                };
                return true;
            }

            info = null;
            return false;
        }
    }
}
