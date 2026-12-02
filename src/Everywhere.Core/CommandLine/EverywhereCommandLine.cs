using System.CommandLine;
using System.CommandLine.Parsing;
using Everywhere.Modding;
using Everywhere.Modding.DevHost;
using Everywhere.ProcessIsolation.Activation;
using Everywhere.ProcessIsolation.Roles;

namespace Everywhere.CommandLine;

/// <summary>
/// Declarative <see cref="System.CommandLine"/> parser unifying process roles, Hosts control commands,
/// isolated mod dev host flags, mod safe-mode flags, autorun, and protocol callback URLs.
/// </summary>
public static class EverywhereCommandLine
{
    /// <summary>Switch indicating OS login autorun launch.</summary>
    public const string AutorunOption = "--autorun";

    /// <summary>Switch enabling built-in mods only while keeping third-party mods disabled.</summary>
    public const string SafeModeOption = "--safe-mode";

    /// <summary>Switch disabling all mod activations for diagnostic startup.</summary>
    public const string NoModsOption = "--no-mods";

    /// <summary>Switch enabling side-effect-isolated mod dev host mode without implying headless rendering.</summary>
    public const string DevHostOption = "--dev-host";

    /// <summary>Switch selecting Avalonia's Headless + Skia rendering backend.</summary>
    public const string HeadlessOption = "--headless";

    /// <summary>Option specifying the dev host RPC NamedPipe endpoint (implies <see cref="DevHostOption"/>).</summary>
    public const string ControlPipeOption = "--control-pipe";

    /// <summary>Repeatable option importing and activating a mod archive or unpacked directory on startup.</summary>
    public const string DevModOption = "--dev-mod";

    /// <summary>Switch skipping automatic built-in mod activation so only supplied dev mods load.</summary>
    public const string OnlyDevModsOption = "--only-dev-mods";

    /// <summary>Option specifying a compiled mod test assembly to run inside an isolated dev host (implies <see cref="DevHostOption"/>).</summary>
    public const string RunTestsOption = "--run-tests";

    /// <summary>Option filtering tests executed by <see cref="RunTestsOption"/>.</summary>
    public const string TestFilterOption = "--test-filter";

    /// <summary>Switch listing matching tests from <see cref="RunTestsOption"/> without executing them.</summary>
    public const string ListTestsOption = "--list-tests";

    /// <summary>Switch allowing <see cref="RunTestsOption"/> to proceed even when a mod fails to load or activate.</summary>
    public const string AllowModLoadFailureOption = "--allow-mod-load-failure";

    private const string ArgsParamName = "args";

    private static readonly ParserConfiguration ParserConfiguration = new()
    {
        EnablePosixBundling = false,
        ResponseFileTokenReplacer = null
    };

    /// <summary>
    /// Parses <paramref name="args"/> into a validated <see cref="AppLaunchCommand"/> without executing actions
    /// so each platform entry point preserves its native STA/MTA thread model.
    /// </summary>
    public static AppLaunchCommand Parse(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);

        var schema = new CommandSchema();
        var normalizedArgs = NormalizeOptionNames(args, schema.KnownLongOptions);
        var parseResult = schema.Root.Parse(normalizedArgs, ParserConfiguration);

        if (parseResult.Errors.Count > 0)
        {
            throw new ArgumentException(RedactSensitiveText(parseResult.Errors[0].Message), nameof(args));
        }

        ValidateSingleOccurrence(parseResult, schema.ProcessRole, ProcessRoleCommandLine.RoleOption);
        ValidateSingleOccurrence(parseResult, schema.HostsControl, ProcessRoleCommandLine.HostsControlOption);
        ValidateSingleOccurrence(parseResult, schema.RpcEndpoint, ProcessRoleCommandLine.RpcEndpointOption);
        ValidateSingleOccurrence(parseResult, schema.ReplaceExisting, ProcessRoleCommandLine.ReplaceExistingOption);
        ValidateSingleOccurrence(parseResult, schema.ControlPipe, ControlPipeOption);
        ValidateSingleOccurrence(parseResult, schema.RunTests, RunTestsOption);
        ValidateSingleOccurrence(parseResult, schema.TestFilter, TestFilterOption);

        var hasHostsControl = WasProvided(parseResult, schema.HostsControl);
        var hasProcessRole = WasProvided(parseResult, schema.ProcessRole);
        if (hasHostsControl && hasProcessRole)
        {
            throw new ArgumentException("The --process-role and --hosts-control options cannot be combined.", nameof(args));
        }

        var positionalArgs = parseResult.GetValue(schema.PositionalArguments) ?? [];

        if (hasHostsControl)
        {
            return ParseHostsControl(parseResult, schema, positionalArgs);
        }

        var role = hasProcessRole ? parseResult.GetValue(schema.ProcessRole) : ProcessRole.Main;
        return role is not ProcessRole.Main ?
            ParseRoleHost(role, parseResult, schema, positionalArgs) :
            ParseMainApp(parseResult, schema, positionalArgs);
    }

    private static HostsControlLaunchCommand ParseHostsControl(
        ParseResult parseResult,
        CommandSchema schema,
        string[] positionalArgs
    )
    {
        var operation = parseResult.GetValue(schema.HostsControl);
        var shouldReplaceExisting = WasProvided(parseResult, schema.ReplaceExisting) &&
            parseResult.GetValue(schema.ReplaceExisting);

        if (operation is not HostsControlOperation.Install && shouldReplaceExisting)
        {
            throw new ArgumentException(
                "The replacement option is valid only with --hosts-control install.",
                ArgsParamName);
        }

        RejectExtraArgumentsForNonMain(
            parseResult,
            positionalArgs,
            "--hosts-control",
            schema.RpcEndpoint,
            schema.Autorun,
            schema.SafeMode,
            schema.NoMods,
            schema.DevHost,
            schema.Headless,
            schema.ControlPipe,
            schema.DevMod,
            schema.OnlyDevMods,
            schema.RunTests,
            schema.TestFilter,
            schema.ListTests,
            schema.AllowModLoadFailure);

        return new HostsControlLaunchCommand(new HostsControlCommand(operation, shouldReplaceExisting));
    }

    private static ProcessRoleHostLaunchCommand ParseRoleHost(
        ProcessRole role,
        ParseResult parseResult,
        CommandSchema schema,
        string[] positionalArgs
    )
    {
        RejectExtraArgumentsForNonMain(
            parseResult,
            positionalArgs,
            "Host",
            schema.ReplaceExisting,
            schema.Autorun,
            schema.SafeMode,
            schema.NoMods,
            schema.DevHost,
            schema.Headless,
            schema.ControlPipe,
            schema.DevMod,
            schema.OnlyDevMods,
            schema.RunTests,
            schema.TestFilter,
            schema.ListTests,
            schema.AllowModLoadFailure);

        if (!WasProvided(parseResult, schema.RpcEndpoint))
        {
            return new ProcessRoleHostLaunchCommand(role, null);
        }

        var endpointOverride = parseResult.GetValue(schema.RpcEndpoint);
        if (string.IsNullOrWhiteSpace(endpointOverride))
        {
            throw new ArgumentException("The --rpc-endpoint option requires a non-empty value.", ArgsParamName);
        }

        return new ProcessRoleHostLaunchCommand(role, endpointOverride);
    }

    private static MainAppLaunchCommand ParseMainApp(
        ParseResult parseResult,
        CommandSchema schema,
        string[] positionalArgs
    )
    {
        if (WasProvided(parseResult, schema.ReplaceExisting))
        {
            throw new ArgumentException("The --replace-existing option is valid only with --hosts-control install.", ArgsParamName);
        }

        if (WasProvided(parseResult, schema.RpcEndpoint))
        {
            throw new ArgumentException("The --rpc-endpoint option is valid only for isolated worker roles.", ArgsParamName);
        }

        string? controlPipe = null;
        if (WasProvided(parseResult, schema.ControlPipe))
        {
            var rawPipe = parseResult.GetValue(schema.ControlPipe);
            if (string.IsNullOrWhiteSpace(rawPipe))
            {
                throw new ArgumentException("The --control-pipe option requires a non-empty value.", ArgsParamName);
            }

            controlPipe = rawPipe.Trim();
        }

        var devModsRaw = parseResult.GetValue(schema.DevMod) ?? [];
        var devMods = new List<string>(devModsRaw.Length);
        foreach (var rawPath in devModsRaw)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                throw new ArgumentException("The --dev-mod option requires a non-empty path.", ArgsParamName);
            }

            devMods.Add(Path.GetFullPath(rawPath.Trim().Trim('"')));
        }

        string? runTestsAssemblyPath = null;
        if (WasProvided(parseResult, schema.RunTests))
        {
            var rawTestAssembly = parseResult.GetValue(schema.RunTests);
            if (string.IsNullOrWhiteSpace(rawTestAssembly))
            {
                throw new ArgumentException("The --run-tests option requires a non-empty assembly path.", ArgsParamName);
            }

            runTestsAssemblyPath = Path.GetFullPath(rawTestAssembly.Trim().Trim('"'));
        }

        string? testFilter = null;
        if (WasProvided(parseResult, schema.TestFilter))
        {
            if (runTestsAssemblyPath is null)
            {
                throw new ArgumentException("The --test-filter option requires --run-tests.", ArgsParamName);
            }

            testFilter = parseResult.GetValue(schema.TestFilter);
        }

        var shouldListTests = WasProvided(parseResult, schema.ListTests) && parseResult.GetValue(schema.ListTests);
        if (shouldListTests && runTestsAssemblyPath is null)
        {
            throw new ArgumentException("The --list-tests option requires --run-tests.", ArgsParamName);
        }

        var shouldAllowModLoadFailure = WasProvided(parseResult, schema.AllowModLoadFailure) &&
            parseResult.GetValue(schema.AllowModLoadFailure);
        if (shouldAllowModLoadFailure && runTestsAssemblyPath is null)
        {
            throw new ArgumentException("The --allow-mod-load-failure option requires --run-tests.", ArgsParamName);
        }

        var isDevHost =
            (WasProvided(parseResult, schema.DevHost) && parseResult.GetValue(schema.DevHost)) ||
            controlPipe is not null ||
            runTestsAssemblyPath is not null;
        var isHeadless = WasProvided(parseResult, schema.Headless) && parseResult.GetValue(schema.Headless);
        var onlyDevMods = WasProvided(parseResult, schema.OnlyDevMods) && parseResult.GetValue(schema.OnlyDevMods);

        var hasNoMods = WasProvided(parseResult, schema.NoMods) && parseResult.GetValue(schema.NoMods);
        var hasSafeMode = WasProvided(parseResult, schema.SafeMode) && parseResult.GetValue(schema.SafeMode);
        ModLaunchMode? requestedLaunchMode = hasNoMods ? ModLaunchMode.NoMods : hasSafeMode ? ModLaunchMode.SafeMode : null;

        var isAutorun = WasProvided(parseResult, schema.Autorun) && parseResult.GetValue(schema.Autorun);
        var callbackUrl = positionalArgs
            .Concat(parseResult.UnmatchedTokens)
            .FirstOrDefault(static token => token.StartsWith($"{UrlCallbackActivationRequest.UrlScheme}:", StringComparison.OrdinalIgnoreCase));

        return new MainAppLaunchCommand(
            isAutorun,
            callbackUrl,
            requestedLaunchMode,
            new ModDevHostRuntimeOptions
            {
                IsDevHost = isDevHost,
                IsHeadless = isHeadless,
                ControlPipeName = controlPipe,
                DevModPaths = devMods,
                OnlyDevMods = onlyDevMods,
                RunTestsAssemblyPath = runTestsAssemblyPath,
                TestFilter = testFilter,
                ShouldListTests = shouldListTests,
                ShouldAllowModLoadFailure = shouldAllowModLoadFailure
            });
    }

    private static void RejectExtraArgumentsForNonMain(
        ParseResult parseResult,
        string[] positionalArgs,
        string scopeName,
        params Option[] disallowedOptions
    )
    {
        foreach (var option in disallowedOptions)
        {
            if (WasProvided(parseResult, option))
            {
                throw new ArgumentException($"The {scopeName} command contains an unsupported argument: {option.Name}", ArgsParamName);
            }
        }

        if (positionalArgs.Length > 0)
        {
            throw new ArgumentException(
                $"The {scopeName} command contains an unsupported argument: {RedactSensitiveText(positionalArgs[0])}",
                ArgsParamName);
        }

        if (parseResult.UnmatchedTokens.Count > 0)
        {
            throw new ArgumentException(
                $"The {scopeName} command contains an unsupported argument: {RedactSensitiveText(parseResult.UnmatchedTokens[0])}",
                ArgsParamName);
        }
    }

    private static void ValidateSingleOccurrence(ParseResult parseResult, Option option, string optionName)
    {
        if (parseResult.GetResult(option) is { IdentifierTokenCount: > 1 })
        {
            throw new ArgumentException($"The {optionName} option may only be specified once.", ArgsParamName);
        }
    }

    private static bool WasProvided(ParseResult parseResult, Option option) =>
        parseResult.GetResult(option) is { Implicit: false };

    private static IReadOnlyList<string> NormalizeOptionNames(IReadOnlyList<string> args, HashSet<string> knownLongOptions)
    {
        if (args.Count == 0)
        {
            return args;
        }

        var normalized = new string[args.Count];
        for (var i = 0; i < args.Count; i++)
        {
            var token = args[i];
            if (!token.StartsWith("--", StringComparison.Ordinal))
            {
                normalized[i] = token;
                continue;
            }

            var equalsIndex = token.IndexOf('=');
            var candidateName = equalsIndex >= 0 ? token[..equalsIndex] : token;
            var lowerName = candidateName.ToLowerInvariant();
            if (!knownLongOptions.Contains(lowerName))
            {
                normalized[i] = token;
                continue;
            }

            normalized[i] = equalsIndex >= 0 ? string.Concat(lowerName, token[equalsIndex..]) : lowerName;
        }

        return normalized;
    }

    private static string RedactSensitiveText(string message)
    {
        const string Prefix = $"{UrlCallbackActivationRequest.UrlScheme}:";
        var index = message.IndexOf(Prefix, StringComparison.OrdinalIgnoreCase);
        return index < 0 ? message : string.Concat(message[..index], "<redacted-callback-url>");
    }

    private static ProcessRole ParseProcessRoleToken(ArgumentResult result)
    {
        if (result.Tokens.Count == 0)
        {
            result.AddError("The --process-role option requires a value.");
            return ProcessRole.Main;
        }

        return result.Tokens[0].Value.Trim().ToLowerInvariant() switch
        {
            "main" => ProcessRole.Main,
            "input" => ProcessRole.Input,
            "automation" => ProcessRole.Automation,
            _ => FailProcessRole(result)
        };

        static ProcessRole FailProcessRole(ArgumentResult result)
        {
            result.AddError("The --process-role value must be main, input, or automation.");
            return ProcessRole.Main;
        }
    }

    private static HostsControlOperation ParseHostsControlToken(ArgumentResult result)
    {
        if (result.Tokens.Count == 0)
        {
            result.AddError("The --hosts-control option requires a value.");
            return HostsControlOperation.Start;
        }

        return result.Tokens[0].Value.Trim().ToLowerInvariant() switch
        {
            "start" => HostsControlOperation.Start,
            "stop" => HostsControlOperation.Stop,
            "shutdown" => HostsControlOperation.Shutdown,
            "install" => HostsControlOperation.Install,
            "uninstall" => HostsControlOperation.Uninstall,
            "launch" => HostsControlOperation.Launch,
            _ => FailHostsControl(result)
        };

        static HostsControlOperation FailHostsControl(ArgumentResult result)
        {
            result.AddError("The --hosts-control value must be start, stop, shutdown, install, uninstall, or launch.");
            return HostsControlOperation.Start;
        }
    }

    private sealed class CommandSchema
    {
        public RootCommand Root { get; }
        public HashSet<string> KnownLongOptions { get; } = new(StringComparer.Ordinal);

        public Option<ProcessRole> ProcessRole { get; }
        public Option<HostsControlOperation> HostsControl { get; }
        public Option<string> RpcEndpoint { get; }
        public Option<bool> ReplaceExisting { get; }
        public Option<bool> Autorun { get; }
        public Option<bool> SafeMode { get; }
        public Option<bool> NoMods { get; }
        public Option<bool> DevHost { get; }
        public Option<bool> Headless { get; }
        public Option<string> ControlPipe { get; }
        public Option<string[]> DevMod { get; }
        public Option<bool> OnlyDevMods { get; }
        public Option<string> RunTests { get; }
        public Option<string> TestFilter { get; }
        public Option<bool> ListTests { get; }
        public Option<bool> AllowModLoadFailure { get; }
        public Argument<string[]> PositionalArguments { get; }

        public CommandSchema()
        {
            Root = new RootCommand("Everywhere desktop assistant and isolated host runner.")
            {
                TreatUnmatchedTokensAsErrors = false
            };

            // Remove built-in --help / --version options so strict non-Main command modes cannot silently accept them.
            Root.Options.Clear();

            ProcessRole = new Option<ProcessRole>(ProcessRoleCommandLine.RoleOption)
            {
                Arity = ArgumentArity.ExactlyOne,
                CustomParser = ParseProcessRoleToken
            };
            HostsControl = new Option<HostsControlOperation>(ProcessRoleCommandLine.HostsControlOption)
            {
                Arity = ArgumentArity.ExactlyOne,
                CustomParser = ParseHostsControlToken
            };
            RpcEndpoint = new Option<string>(ProcessRoleCommandLine.RpcEndpointOption)
            {
                Arity = ArgumentArity.ExactlyOne
            };
            ReplaceExisting = new Option<bool>(ProcessRoleCommandLine.ReplaceExistingOption);
            Autorun = new Option<bool>(AutorunOption);
            SafeMode = new Option<bool>(SafeModeOption);
            NoMods = new Option<bool>(NoModsOption);
            DevHost = new Option<bool>(DevHostOption);
            Headless = new Option<bool>(HeadlessOption);
            ControlPipe = new Option<string>(ControlPipeOption)
            {
                Arity = ArgumentArity.ExactlyOne
            };
            DevMod = new Option<string[]>(DevModOption)
            {
                AllowMultipleArgumentsPerToken = false,
                Arity = ArgumentArity.OneOrMore
            };
            OnlyDevMods = new Option<bool>(OnlyDevModsOption);
            RunTests = new Option<string>(RunTestsOption)
            {
                Arity = ArgumentArity.ExactlyOne
            };
            TestFilter = new Option<string>(TestFilterOption)
            {
                Arity = ArgumentArity.ExactlyOne
            };
            ListTests = new Option<bool>(ListTestsOption);
            AllowModLoadFailure = new Option<bool>(AllowModLoadFailureOption);
            PositionalArguments = new Argument<string[]>("arguments")
            {
                Arity = ArgumentArity.ZeroOrMore
            };

            Option[] options =
            [
                ProcessRole,
                HostsControl,
                RpcEndpoint,
                ReplaceExisting,
                Autorun,
                SafeMode,
                NoMods,
                DevHost,
                Headless,
                ControlPipe,
                DevMod,
                OnlyDevMods,
                RunTests,
                TestFilter,
                ListTests,
                AllowModLoadFailure
            ];

            foreach (var option in options)
            {
                Root.Options.Add(option);
                KnownLongOptions.Add(option.Name);
            }

            Root.Arguments.Add(PositionalArguments);
        }
    }
}
