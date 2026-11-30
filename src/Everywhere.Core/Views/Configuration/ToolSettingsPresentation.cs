using System.Collections.Specialized;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Everywhere.Chat.Permissions;
using Everywhere.Chat.Plugins;
using Everywhere.Collections;

namespace Everywhere.Views;

/// <summary>
/// Resolves and edits tool settings for either the global settings context or one assistant.
/// </summary>
public sealed class ToolSettingsContext : IDisposable
{
    public bool IsGlobal => _isGlobal;

    public bool IsCustomizingTools => !_isGlobal && _overrides is not null;

    public bool CanEdit => _isGlobal || _overrides is not null;

    public bool CanEditBypassesApproval => _bypassApprovalRulesets is not null;

    public event EventHandler? Changed;

    private readonly ObservableToolRulesets _global;
    private readonly ObservableToolRulesets? _bypassApprovalRulesets;
    private readonly bool _isGlobal;
    private ObservableToolRulesets? _overrides;

    private ToolSettingsContext(
        ObservableToolRulesets global,
        ObservableToolRulesets? overrides,
        ObservableToolRulesets? bypassApprovalRulesets,
        bool isGlobal)
    {
        _global = global;
        _overrides = overrides;
        _bypassApprovalRulesets = bypassApprovalRulesets;
        _isGlobal = isGlobal;
        Subscribe(global);
        if (!ReferenceEquals(global, overrides)) Subscribe(overrides);
        Subscribe(bypassApprovalRulesets);
    }

    public static ToolSettingsContext CreateGlobal(
        ObservableToolRulesets enablement,
        ObservableToolRulesets bypassApprovalRulesets) =>
        new(enablement, enablement, bypassApprovalRulesets, isGlobal: true);

    public static ToolSettingsContext CreateAssistant(
        ObservableToolRulesets global,
        ObservableToolRulesets? assistantOverrides) =>
        new(global, assistantOverrides, bypassApprovalRulesets: null, isGlobal: false);

    public void SetAssistantOverrides(ObservableToolRulesets? value)
    {
        if (_isGlobal || ReferenceEquals(_overrides, value)) return;

        Unsubscribe(_overrides);
        _overrides = value;
        Subscribe(_overrides);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public bool GetPluginEnabled(ChatPlugin plugin)
    {
        if (!_isGlobal && _overrides?.GetPluginRule(plugin) is { } assistantValue) return assistantValue;
        if (plugin is NativeChatPlugin { IsVisible: false }) return true;
        return _global.GetPluginRule(plugin) ?? plugin.IsDefaultEnabled;
    }

    public bool GetFunctionEnabled(ChatPlugin plugin, ChatFunction function)
    {
        if (plugin is not McpChatPlugin)
        {
            return _isGlobal || (_overrides?.GetFunctionRule(plugin, function) ?? true);
        }

        if (!_isGlobal && _overrides?.GetFunctionRule(plugin, function) is { } assistantValue) return assistantValue;
        var defaultEnabled = function is not McpChatFunction mcpFunction || mcpFunction.IsDefaultEnabled;
        return _global.GetFunctionRule(plugin, function) ?? defaultEnabled;
    }

    public bool GetPluginBypassesApproval(ChatPlugin plugin) =>
        _bypassApprovalRulesets?.GetPluginRule(plugin) ?? false;

    public bool GetFunctionBypassesApproval(ChatPlugin plugin, ChatFunction function) =>
        _bypassApprovalRulesets is not null &&
        ToolBypassApprovalPolicy.BypassesApproval(_bypassApprovalRulesets, plugin, function);

    /// <summary>
    /// Sets only the plugin-level override. Function overrides remain unchanged.
    /// </summary>
    public void SetPluginEnabled(ChatPlugin plugin, bool value)
    {
        if (!CanEdit) return;

        SetPluginOverride(plugin, value);
    }

    /// <summary>
    /// Sets only the function-level override. The plugin-level override remains unchanged.
    /// In global settings, only <see cref="McpChatPlugin"/> functions are editable;
    /// assistant overrides may toggle individual functions of any plugin.
    /// </summary>
    public void SetFunctionEnabled(ChatPlugin plugin, ChatFunction function, bool value)
    {
        if (!CanEdit || (_isGlobal && plugin is not McpChatPlugin)) return;

        SetFunctionOverride(plugin, function, value);
    }

    public void SetPluginBypassApproval(ChatPlugin plugin, bool value)
    {
        if (_bypassApprovalRulesets is not null)
            ToolBypassApprovalPolicy.SetPluginRule(_bypassApprovalRulesets, plugin, value);
    }

    public void SetFunctionBypassesApproval(ChatPlugin plugin, ChatFunction function, bool value)
    {
        if (_bypassApprovalRulesets is not null)
            ToolBypassApprovalPolicy.SetFunctionRule(_bypassApprovalRulesets, plugin, function, value);
    }

    public void Dispose()
    {
        Unsubscribe(_global);
        if (!_isGlobal) Unsubscribe(_overrides);
        Unsubscribe(_bypassApprovalRulesets);
    }

    private void SetPluginOverride(ChatPlugin plugin, bool value)
    {
        var records = _overrides;
        if (records is null) return;

        var baseline = plugin is NativeChatPlugin { IsVisible: false } ||
            (_isGlobal ? plugin.IsDefaultEnabled : _global.GetPluginRule(plugin) ?? plugin.IsDefaultEnabled);
        SetOverride(records, ToolSettingsKey.ForPlugin(plugin), value, baseline);
    }

    private void SetFunctionOverride(ChatPlugin plugin, ChatFunction function, bool value)
    {
        var records = _overrides;
        if (records is null) return;

        bool baseline;
        if (plugin is McpChatPlugin)
        {
            var defaultEnabled = function is not McpChatFunction mcpFunction || mcpFunction.IsDefaultEnabled;
            baseline = _isGlobal ? defaultEnabled : _global.GetFunctionRule(plugin, function) ?? defaultEnabled;
        }
        else
        {
            baseline = true;
        }

        SetOverride(records, ToolSettingsKey.ForFunction(plugin, function), value, baseline);
    }

    private static void SetOverride(ObservableToolRulesets records, string key, bool value, bool baseline)
    {
        if (value == baseline)
        {
            records.Remove(key);
        }
        else
        {
            records[key] = value;
        }
    }

    private void Subscribe(ObservableToolRulesets? settings)
    {
        if (settings is not null) settings.CollectionChanged += HandleCollectionChanged;
    }

    private void Unsubscribe(ObservableToolRulesets? settings)
    {
        if (settings is not null) settings.CollectionChanged -= HandleCollectionChanged;
    }

    private void HandleCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        Changed?.Invoke(this, EventArgs.Empty);
}

/// <summary>
/// Incrementally projects the plugin catalog into stable settings rows.
/// </summary>
public sealed class ToolSettingsPresentation : IDisposable
{
    public IReadOnlyBindableList<ToolPluginPresentation> Plugins { get; }

    public IReadOnlyBindableList<ToolPluginPresentation> BuiltInPlugins { get; }

    public IReadOnlyBindableList<ToolPluginPresentation> McpPlugins { get; }

    public ToolSettingsContext Context { get; }

    private readonly CompositeDisposable _disposables = new();

    public ToolSettingsPresentation(IChatPluginManager manager, ToolSettingsContext context)
    {
        Context = context;
        var builtInChanges = context.IsGlobal
            ? manager.VisibleBuiltInPlugins.ToObservableChangeSet<IReadOnlyBindableList<BuiltInChatPlugin>, BuiltInChatPlugin>()
            : System.Reactive.Linq.Observable.Return<IChangeSet<BuiltInChatPlugin>>(
                new ChangeSet<BuiltInChatPlugin>(
                    manager.BuiltInPlugins.Select(static plugin => new Change<BuiltInChatPlugin>(ListChangeReason.Add, plugin))));

        Plugins = builtInChanges
            .Transform(ChatPlugin (plugin) => plugin)
            .Or(manager.McpPlugins
                .ToObservableChangeSet<IReadOnlyBindableList<McpChatPlugin>, McpChatPlugin>()
                .Transform(ChatPlugin (plugin) => plugin))
            .Transform(plugin => new ToolPluginPresentation(plugin, context))
            .DisposeMany()
            .BindEx(_disposables);

        BuiltInPlugins = Plugins
            .ToObservableChangeSet<IReadOnlyBindableList<ToolPluginPresentation>, ToolPluginPresentation>()
            .Filter(static presentation => presentation.Plugin is BuiltInChatPlugin)
            .BindEx(_disposables);
        McpPlugins = Plugins
            .ToObservableChangeSet<IReadOnlyBindableList<ToolPluginPresentation>, ToolPluginPresentation>()
            .Filter(static presentation => presentation.Plugin is McpChatPlugin)
            .BindEx(_disposables);
    }

    public void Dispose()
    {
        _disposables.Dispose();
        Context.Dispose();
    }
}

public sealed class ToolPluginPresentation : ObservableObject, IDisposable
{
    public ChatPlugin Plugin { get; }

    public McpChatPlugin? McpPlugin => Plugin as McpChatPlugin;

    public bool IsMcpPlugin => Plugin is McpChatPlugin;

    public bool HasSettingsItems => Plugin.SettingsItems is { Count: > 0 };

    public bool HasQuickSettings => Plugin.HasQuickSettings;

    public IReadOnlyBindableList<ToolFunctionPresentation> Functions { get; }

    public bool IsEnabled
    {
        get => _context.GetPluginEnabled(Plugin);
        set => _context.SetPluginEnabled(Plugin, value);
    }

    public bool CanEdit => _context.CanEdit;

    public bool BypassesApproval
    {
        get => _context.GetPluginBypassesApproval(Plugin);
        set => _context.SetPluginBypassApproval(Plugin, value);
    }

    public bool CanEditBypassesApproval => _context.CanEditBypassesApproval && Plugin is McpChatPlugin;

    public int EnabledFunctionCount => Functions.Count(static function => function.IsEnabled);

    public IDynamicLocaleKey ToolSummaryKey => Functions.Count == 0
        ? new DynamicLocaleKey(LocaleKey.ChatPluginPage_McpToolSummary_Empty)
        : new FormattedDynamicLocaleKey(
            LocaleKey.ChatPluginPage_McpToolSummary,
            new DirectLocaleKey(Functions.Count),
            new DirectLocaleKey(EnabledFunctionCount));

    public bool IsRunning => Plugin is McpChatPlugin { IsRunning: true };

    private readonly ToolSettingsContext _context;
    private readonly IDisposable _functionsSubscription;

    public ToolPluginPresentation(ChatPlugin plugin, ToolSettingsContext context)
    {
        Plugin = plugin;
        _context = context;
        Functions = plugin.Functions
            .ToObservableChangeSet<IReadOnlyBindableList<ChatFunction>, ChatFunction>()
            .Transform(function => new ToolFunctionPresentation(this, function, context))
            .BindEx(out _functionsSubscription);
        _context.Changed += HandleSettingsChanged;
        Plugin.PropertyChanged += HandlePluginPropertyChanged;
        Functions.CollectionChanged += HandleFunctionsCollectionChanged;
    }

    public void Dispose()
    {
        _context.Changed -= HandleSettingsChanged;
        Plugin.PropertyChanged -= HandlePluginPropertyChanged;
        Functions.CollectionChanged -= HandleFunctionsCollectionChanged;
        _functionsSubscription.Dispose();
    }

    private void HandleSettingsChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(IsEnabled));
        OnPropertyChanged(nameof(CanEdit));
        OnPropertyChanged(nameof(BypassesApproval));
        OnPropertyChanged(nameof(CanEditBypassesApproval));
        OnPropertyChanged(nameof(EnabledFunctionCount));
        OnPropertyChanged(nameof(ToolSummaryKey));
        foreach (var function in Functions) function.Refresh();
    }

    private void HandleFunctionsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(EnabledFunctionCount));
        OnPropertyChanged(nameof(ToolSummaryKey));
    }

    private void HandlePluginPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(McpChatPlugin.IsRunning))
        {
            OnPropertyChanged(nameof(IsRunning));
        }
    }
}

public sealed class ToolFunctionPresentation(ToolPluginPresentation plugin, ChatFunction function, ToolSettingsContext context) : ObservableObject
{
    public ChatFunction Function { get; } = function;

    public bool HasPermissions => Function.Permissions != ChatFunctionPermissions.None;

    public bool IsEnabled
    {
        get => context.GetFunctionEnabled(plugin.Plugin, Function);
        set => context.SetFunctionEnabled(plugin.Plugin, Function, value);
    }

    public bool CanEdit => context.CanEdit && (!context.IsGlobal || plugin.IsMcpPlugin);

    public bool BypassesApproval
    {
        get => context.GetFunctionBypassesApproval(plugin.Plugin, Function);
        set => context.SetFunctionBypassesApproval(plugin.Plugin, Function, value);
    }

    public bool CanEditBypassesApproval => context.CanEditBypassesApproval && Function.CanBypassApproval;

    public bool UsesApprovalPolicyOptions => context.CanEditBypassesApproval && Function.CanBypassApproval && !plugin.BypassesApproval;

    public int SelectedPolicyIndex
    {
        get
        {
            if (!IsEnabled)
            {
                return 0;
            }

            if (!UsesApprovalPolicyOptions)
            {
                return 3;
            }

            return BypassesApproval ? 2 : 1;
        }
        set
        {
            if (!CanEdit)
            {
                return;
            }

            switch (value)
            {
                case 0:
                    if (IsEnabled)
                    {
                        IsEnabled = false;
                    }
                    break;
                case 1 when UsesApprovalPolicyOptions:
                    if (!IsEnabled)
                    {
                        IsEnabled = true;
                    }
                    if (BypassesApproval)
                    {
                        BypassesApproval = false;
                    }
                    break;
                case 2 when UsesApprovalPolicyOptions:
                    if (!IsEnabled)
                    {
                        IsEnabled = true;
                    }
                    if (!BypassesApproval)
                    {
                        BypassesApproval = true;
                    }
                    break;
                case 3 when !UsesApprovalPolicyOptions:
                    if (!IsEnabled)
                    {
                        IsEnabled = true;
                    }
                    break;
            }
        }
    }

    public void Refresh()
    {
        OnPropertyChanged(nameof(IsEnabled));
        OnPropertyChanged(nameof(CanEdit));
        OnPropertyChanged(nameof(BypassesApproval));
        OnPropertyChanged(nameof(CanEditBypassesApproval));
        OnPropertyChanged(nameof(UsesApprovalPolicyOptions));
        OnPropertyChanged(nameof(SelectedPolicyIndex));
    }
}