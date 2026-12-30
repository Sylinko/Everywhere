using System.Buffers;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Everywhere.Chat.Permissions;
using Everywhere.Harness;
using Everywhere.Harness.Mcp;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Protocol;
using Tabler.Avalonia;

namespace Everywhere.Chat.Plugins;

/// <summary>Describes how an invocation enters the conversation's ordered tool stream.</summary>
public enum ToolExecutionMode
{
    Exclusive,
    Shared,
    Control
}

/// <summary>Limits what a tool may release when it stops blocking the model.</summary>
public enum ToolBackgroundingPolicy
{
    Disabled,
    Ordered,
    AllowIndependent
}

/// <summary>
/// Represents a tool function descriptor with localized presentation and approval metadata.
/// </summary>
public abstract class ChatFunction
{
    /// <summary>
    /// Gets the localized header for this function, used in approval requests and UI presentation.
    /// </summary>
    public virtual IDynamicLocaleKey HeaderKey => new DirectLocaleKey(Function.Name);

    /// <summary>
    /// Gets the localized description for this function, used in approval requests and UI presentation.
    /// </summary>
    public virtual IDynamicLocaleKey DescriptionKey => new DirectLocaleKey(Function.Description);

    /// <summary>
    /// Gets the optional icon for this function, used in approval requests and UI presentation.
    /// </summary>
    public TablerIconKind? Icon { get; init; }

    /// <summary>
    /// Gets the permissions required by this function.
    /// </summary>
    public virtual ChatFunctionPermissions Permissions => ChatFunctionPermissions.All;

    /// <summary>
    /// Gets whether calls to this function bypass approval when no user override exists.
    /// </summary>
    public bool IsDefaultBypassApproval => CanBypassApproval && Permissions <= ChatFunctionPermissions.BypassApproval;

    /// <summary>
    /// Gets whether persistent rules may bypass approval for this function.
    /// </summary>
    public virtual bool CanBypassApproval => false;

    /// <summary>
    /// Gets whether this function is considered experimental and shows a warning badge in the UI. Experimental functions may be removed or changed without notice.
    /// </summary>
    public bool IsExperimental { get; protected init; }

    /// <summary>
    /// Shared calls may run alongside adjacent shared calls. Control calls bypass the stream.
    /// </summary>
    public ToolExecutionMode ExecutionMode { get; init; }

    // A tool can expose a control action without letting its ordinary work skip the queue.
    internal Func<FunctionCallContent, bool>? IsControlCall { get; init; }

    /// <summary>
    /// Only explicitly independent work may release its place before execution ends.
    /// </summary>
    public virtual ToolBackgroundingPolicy Backgrounding { get; init; }

    /// <summary>Compatibility view for native plugins registered with the original flags.</summary>
    public bool SupportsParallelInvoke
    {
        get => ExecutionMode != ToolExecutionMode.Exclusive;
        protected init => ExecutionMode = value ? ToolExecutionMode.Shared : ToolExecutionMode.Exclusive;
    }

    /// <summary>Legacy opt-in grants ordered backgrounding, never independent execution.</summary>
    public bool SupportsBackgrounding
    {
        get => Backgrounding != ToolBackgroundingPolicy.Disabled;
        protected init => Backgrounding = value ? ToolBackgroundingPolicy.Ordered : ToolBackgroundingPolicy.Disabled;
    }

    /// <summary>
    /// Gets the automatic spill options applied during result capture when the invocation did not manage output
    /// streams explicitly. Use <see cref="ToolOutputSpillOptions.Unlimited"/> to disable automatic fallback spilling.
    /// </summary>
    public virtual ToolOutputSpillOptions OutputSpillOptions => ToolOutputSpillOptions.Default;

    /// <summary>
    /// Gets the native MEAI <see cref="AIFunction"/> backing this descriptor.
    /// </summary>
    public abstract AIFunction Function { get; }

    /// <summary>
    /// Gets the canonical function name within its owning plugin.
    /// </summary>
    public string Name => Function.Name;

    /// <summary>
    /// Gets the optional callback that creates display content before approval and execution.
    /// </summary>
    public virtual BeforeCallHook? BeforeCallHook => null;

    /// <summary>
    /// Gets the optional consent callback. A null result continues normal approval;
    /// true allows the call and false denies it without requesting consent.
    /// </summary>
    public virtual PermissionConsentHook? PermissionConsentHook => null;
}

/// <summary>
/// Wraps a native C# method or <see cref="AIFunction"/> as an Everywhere managed tool function.
/// </summary>
public sealed class NativeChatFunction : ChatFunction
{
    /// <summary>
    /// Maximum length allowed for a canonical native function name, leaving room for wire prefixes and suffixes.
    /// </summary>
    public const int MaxNativeFunctionNameLength = 55;

    /// <inheritdoc />
    public override IDynamicLocaleKey HeaderKey { get; }

    /// <inheritdoc />
    public override IDynamicLocaleKey DescriptionKey => field ?? base.DescriptionKey;

    /// <inheritdoc />
    public override ChatFunctionPermissions Permissions { get; }

    /// <inheritdoc />
    public override bool CanBypassApproval { get; }

    /// <inheritdoc />
    public override ToolOutputSpillOptions OutputSpillOptions { get; }

    /// <inheritdoc />
    public override AIFunction Function { get; }

    /// <inheritdoc />
    public override BeforeCallHook? BeforeCallHook { get; }

    /// <inheritdoc />
    public override PermissionConsentHook? PermissionConsentHook { get; }

    private static readonly SearchValues<char> AllowedFunctionNameChars =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_-");

    /// <summary>
    /// Registers an existing MEAI <see cref="AIFunction"/> with localized presentation and approval policy.
    /// </summary>
    public NativeChatFunction(
        AIFunction function,
        ChatFunctionPermissions permissions,
        IDynamicLocaleKey? headerKey = null,
        IDynamicLocaleKey? descriptionKey = null
    )
    {
        ValidateFunctionName(function.Name);
        Function = function;
        Permissions = permissions;
        CanBypassApproval = true;
        OutputSpillOptions = ToolOutputSpillOptions.Default;
        HeaderKey = headerKey ?? new DirectLocaleKey(function.Name);
        if (descriptionKey is not null)
        {
            DescriptionKey = descriptionKey;
        }
    }

    public NativeChatFunction(
        Delegate method,
        ChatFunctionPermissions permissions,
        TablerIconKind? icon = null,
        bool canBypassApproval = true,
        bool isExperimental = false,
        bool supportsParallelInvoke = false,
        bool supportsBackgrounding = false,
        ToolOutputSpillOptions? outputSpillOptions = null,
        BeforeCallHook? beforeCallHook = null,
        PermissionConsentHook? permissionConsentHook = null,
        string? functionName = null,
        string? description = null,
        IDynamicLocaleKey? headerKey = null,
        IDynamicLocaleKey? descriptionKey = null,
        JsonSerializerOptions? jsonSerializerOptions = null
    )
    {
        var attributeFunctionName = method.Method.GetCustomAttribute<ChatFunctionAttribute>(false)?.Name;
        var resolvedFunctionName = !functionName.IsNullOrWhiteSpace() ? functionName : attributeFunctionName;

        if (headerKey is not null)
        {
            HeaderKey = headerKey;
        }
        else if (method.Method.GetCustomAttributes<DynamicLocaleKeyAttribute>(false).FirstOrDefault() is { HeaderKey.Length: > 0 } attribute)
        {
            HeaderKey = new DynamicLocaleKey(attribute.HeaderKey);
            if (!attribute.DescriptionKey.IsNullOrWhiteSpace())
            {
                DescriptionKey = new DynamicLocaleKey(attribute.DescriptionKey);
            }
        }
        else if (!resolvedFunctionName.IsNullOrWhiteSpace())
        {
            HeaderKey = new DirectLocaleKey(resolvedFunctionName);
        }
        else
        {
            HeaderKey = new DirectLocaleKey(method.Method.Name);
        }

        if (descriptionKey is not null)
        {
            DescriptionKey = descriptionKey;
        }

        Permissions = permissions;
        Icon = icon;
        CanBypassApproval = canBypassApproval;
        IsExperimental = isExperimental;
        SupportsParallelInvoke = supportsParallelInvoke;
        SupportsBackgrounding = supportsBackgrounding;
        OutputSpillOptions = outputSpillOptions ?? ToolOutputSpillOptions.Default;
        BeforeCallHook = beforeCallHook;
        PermissionConsentHook = permissionConsentHook;

        Function = CreateNativeFunction(method, resolvedFunctionName, description, jsonSerializerOptions);
        ValidateFunctionName(Function.Name);
    }

    /// <summary>
    /// Copies presentation and permissions for a host-owned invocation wrapper.
    /// Callbacks supplied here resolve through the live registration rather than retaining plugin delegates.
    /// </summary>
    internal NativeChatFunction(
        AIFunction function,
        NativeChatFunction source,
        BeforeCallHook? beforeCallHook,
        PermissionConsentHook? permissionConsentHook
    )
    {
        Function = function;
        HeaderKey = source.HeaderKey;
        DescriptionKey = source.DescriptionKey;
        Icon = source.Icon;
        Permissions = source.Permissions;
        CanBypassApproval = source.CanBypassApproval;
        IsExperimental = source.IsExperimental;
        ExecutionMode = source.ExecutionMode;
        IsControlCall = source.IsControlCall;
        Backgrounding = source.Backgrounding;
        OutputSpillOptions = source.OutputSpillOptions;
        BeforeCallHook = beforeCallHook;
        PermissionConsentHook = permissionConsentHook;
    }

    private static void ValidateFunctionName(string name)
    {
        if (string.IsNullOrEmpty(name) ||
            name.Length > MaxNativeFunctionNameLength ||
            name.AsSpan().ContainsAnyExcept(AllowedFunctionNameChars))
        {
            throw new ArgumentException(
                $"Chat function name '{name}' must match ^[a-zA-Z0-9_-]{{1,{MaxNativeFunctionNameLength}}}$.",
                nameof(name));
        }
    }

    /// <summary>
    /// Creates an <see cref="AIFunction"/> using Everywhere's service-injection and raw-result marshaling conventions.
    /// </summary>
    public static AIFunction CreateNativeFunction(
        Delegate method,
        string? name = null,
        string? description = null,
        JsonSerializerOptions? jsonSerializerOptions = null
    )
    {
        var resolvedName = !name.IsNullOrWhiteSpace()
            ? name
            : method.Method.GetCustomAttribute<ChatFunctionAttribute>(false)?.Name;

        // MEAI caches ReflectionAIFunctionDescriptor weakly by SerializerOptions, and System.Text.Json
        // shares CachingContext across structurally identical read-only JsonSerializerOptions instances.
        // If a collectible mod initializes that shared CachingContext first, subsequent host calls
        // to AIJsonUtilities.DefaultOptions (or another mod) resolve JsonTypeInfo whose Options pins
        // the retired mod's clone and its ReflectionAIFunctionDescriptor until host shutdown.
        var effectiveSerializerOptions = ResolveEffectiveSerializerOptions(method.Method, jsonSerializerOptions);
        return AIFunctionFactory.Create(
            method,
            new AIFunctionFactoryOptions
            {
                Name = resolvedName,
                Description = description,
                ExcludeResultSchema = true,
                SerializerOptions = effectiveSerializerOptions,
                ConfigureParameterBinding = ConfigureServiceParameterBinding,
                MarshalResult = static (value, _, _) => ValueTask.FromResult(value)
            });
    }

    private static JsonSerializerOptions? ResolveEffectiveSerializerOptions(
        MethodInfo method,
        JsonSerializerOptions? jsonSerializerOptions
    )
    {
        if (!method.Module.Assembly.IsCollectible)
        {
            return jsonSerializerOptions;
        }

        if (jsonSerializerOptions is null)
        {
            return CreateIsolatedSerializerOptions(AIJsonUtilities.DefaultOptions);
        }

        if (ReferenceEquals(jsonSerializerOptions, AIJsonUtilities.DefaultOptions) ||
            ReferenceEquals(jsonSerializerOptions, JsonSerializerOptions.Default) ||
            ReferenceEquals(jsonSerializerOptions, JsonSerializerOptions.Web) ||
            ReferenceEquals(jsonSerializerOptions, JsonSerializerOptions.Strict))
        {
            return CreateIsolatedSerializerOptions(jsonSerializerOptions);
        }

        return jsonSerializerOptions;
    }

    private static JsonSerializerOptions CreateIsolatedSerializerOptions(JsonSerializerOptions source)
    {
        var isolated = new JsonSerializerOptions(source);
        IJsonTypeInfoResolver[] resolvers = isolated.TypeInfoResolverChain.Count > 0
            ? [.. isolated.TypeInfoResolverChain]
            : [new DefaultJsonTypeInfoResolver()];
        isolated.TypeInfoResolver = new IsolatedJsonTypeInfoResolver(resolvers);
        return isolated;
    }

    private static AIFunctionFactoryOptions.ParameterBindingOptions ConfigureServiceParameterBinding(ParameterInfo parameter)
    {
        if (!parameter.IsDefined(typeof(FromChatServicesAttribute), inherit: false))
        {
            return default;
        }

        return new AIFunctionFactoryOptions.ParameterBindingOptions
        {
            ExcludeFromSchema = true,
            BindParameter = static (param, arguments) =>
            {
                var services = arguments.Services
                    ?? throw new InvalidOperationException($"Services are required to bind parameter '{param.Name}'.");
                var service = services.GetService(param.ParameterType);
                if (service is null && !param.HasDefaultValue)
                {
                    throw new InvalidOperationException($"No service for type '{param.ParameterType}' has been registered.");
                }

                return service ?? param.DefaultValue;
            }
        };
    }

    /// <summary>
    /// Wraps a resolver chain in a unique reference-identity instance so <see cref="System.Text.Json"/>
    /// does not deduplicate this collectible <see cref="JsonSerializerOptions"/> onto a shared
    /// <c>CachingContext</c> owned by <see cref="AIJsonUtilities.DefaultOptions"/> or another mod.
    /// </summary>
    private sealed class IsolatedJsonTypeInfoResolver(IReadOnlyList<IJsonTypeInfoResolver> resolvers) : IJsonTypeInfoResolver
    {
        public JsonTypeInfo? GetTypeInfo(Type type, JsonSerializerOptions options)
        {
            foreach (var resolver in resolvers)
            {
                if (resolver.GetTypeInfo(type, options) is { } typeInfo)
                {
                    return typeInfo;
                }
            }

            return null;
        }
    }
}

/// <summary>
/// Wraps a remote MCP tool as a <see cref="ChatFunction"/>.
/// </summary>
public class McpChatFunction(ManagedMcpClientTool tool) : ChatFunction
{
    /// <inheritdoc />
    public override ToolBackgroundingPolicy Backgrounding { get; init; } = ToolBackgroundingPolicy.Ordered;

    /// <inheritdoc />
    public override IDynamicLocaleKey HeaderKey => new DirectLocaleKey(ResolveDisplayName(_tool.ProtocolTool));

    /// <inheritdoc />
    public override ChatFunctionPermissions Permissions => ChatFunctionPermissions.MCP;

    /// <inheritdoc />
    public override bool CanBypassApproval => true;

    /// <inheritdoc />
    public override ToolOutputSpillOptions OutputSpillOptions => ToolOutputSpillOptions.Default;

    /// <inheritdoc />
    public override ManagedMcpClientTool Function => _tool;

    /// <inheritdoc />
    public override BeforeCallHook BeforeCallHook => CreateBeforeCallDisplayBlock;

    /// <inheritdoc />
    public override PermissionConsentHook PermissionConsentHook => PermissionConsent;

    /// <summary>
    /// The original name of the MCP tool.
    /// </summary>
    public string OriginalName => _tool.ProtocolTool.Name;

    private ManagedMcpClientTool _tool = tool;

    /// <summary>
    /// Updates the underlying MCP tool to a new instance, preserving the original name and consent behavior.
    /// </summary>
    /// <param name="tool"></param>
    public void Update(ManagedMcpClientTool tool)
    {
        _tool = tool;
    }

    /// <summary>
    /// Captures the current tool without mutating the live settings UI descriptor on later discovery.
    /// </summary>
    public McpChatFunction Snapshot() => (McpChatFunction)MemberwiseClone();

    private static string ResolveDisplayName(Tool protocolTool)
    {
        if (!string.IsNullOrWhiteSpace(protocolTool.Title))
        {
            return protocolTool.Title.Trim();
        }

        if (!string.IsNullOrWhiteSpace(protocolTool.Annotations?.Title))
        {
            return protocolTool.Annotations.Title.Trim();
        }

        return protocolTool.Name;
    }

    private static ChatPluginDisplayBlock? CreateBeforeCallDisplayBlock(FunctionCallContent content)
    {
        var arguments = content.Arguments switch
        {
            null or { Count: 0 } => null,
            IReadOnlyDictionary<string, object?> readOnly => readOnly,
            _ => new Dictionary<string, object?>(content.Arguments)
        };
        var json = ToolCallPresentationFormatter.FormatArgumentsJson(arguments, out _);
        return json is null ? null : new ChatPluginCodeBlockDisplayBlock(json, "json");
    }

    /// <summary>
    /// Prepares server-specific consent using snapshot values, without retaining the live MCP plugin.
    /// The host handles the resulting tool-group approval like any other native or remote tool.
    /// </summary>
    private static bool? PermissionConsent(FunctionCallContext context, PermissionConsentRequest request)
    {
        request.HeaderKey = new FormattedDynamicLocaleKey(LocaleKey.ChatPluginConsentRequest_MCP_Header, context.ChatFunction.HeaderKey);
        request.CustomOptions =
        [
            new RequestConsentCustomOption(
                ToolConsentOption.BypassPluginApproval,
                new FormattedDynamicLocaleKey(LocaleKey.ChatPluginConsentRequest_MCP_BypassServerApproval_Header, context.ChatPlugin.HeaderKey),
                null)
        ];
        return null;
    }
}
