using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Everywhere.Chat.Permissions;
using Everywhere.Chat.Plugins;
using Everywhere.Collections;
using Everywhere.Common;
using Everywhere.Configuration;
using Everywhere.Extensions;
using Everywhere.Views;
using ModelContextProtocol.Client;
using ShadUI;
using Tabler.Avalonia;

namespace Everywhere.ViewModels;

/// <summary>
/// Presentation item for one persisted permanent tool approval-bypass rule in the Tools page.
/// </summary>
public sealed record ApprovedBypassRulePresentation(
    string RawKey,
    IDynamicLocaleKey SourceKey,
    IDynamicLocaleKey TargetKey,
    string? ScopeText,
    ChatPluginBeautifulIcon? BeautifulIcon = null,
    TablerIconKind? Icon = null,
    bool IsPluginWide = false,
    bool HasHierarchy = true,
    bool IsUnresolved = false)
{
    /// <summary>
    /// Returns a user-meaningful scope string, suppressing generic internal permission identifiers
    /// such as <c>execute</c> or <c>default</c> that add no information beyond the tool name.
    /// </summary>
    public string? DisplayScopeText =>
        string.IsNullOrWhiteSpace(ScopeText) ||
        string.Equals(ScopeText, "execute", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(ScopeText, "default", StringComparison.OrdinalIgnoreCase)
            ? null
            : ScopeText;
}

public partial class ChatPluginPageViewModel : BusyViewModelBase
{
    public sealed record TabItem(int Index, IDynamicLocaleKey HeaderKey, TablerIconKind Icon);

    public IReadOnlyList<TabItem> Tabs { get; } =
    [
        new(0, new DynamicLocaleKey(LocaleKey.ChatPluginPage_Tab_BuiltIn_Header), TablerIconKind.Tool),
        new(1, new DynamicLocaleKey(LocaleKey.ChatPluginPage_Tab_Permissions_Header), TablerIconKind.ShieldCheck),
        new(2, new DynamicLocaleKey(LocaleKey.ChatPluginPage_Tab_Mcp_Header), TablerIconKind.Mcp)
    ];

    [ObservableProperty]
    public partial int SelectedTabIndex { get; set; }

    public ToolSettingsPresentation ToolSettings { get; }

    public IReadOnlyList<SettingsItem> PermissionSettingsItems { get; }

    public bool HasPermissionSettingsItems => PermissionSettingsItems.Count > 0;

    public IReadOnlyList<ToolApprovalModeOption> ApprovalModeOptions { get; } =
    [
        new(
            ToolApprovalMode.Ask,
            new DynamicLocaleKey(LocaleKey.ToolApproval_Ask),
            new DynamicLocaleKey(LocaleKey.ToolApproval_AskDescription),
            TablerIconKind.UserCheck),
        new(
            ToolApprovalMode.Auto,
            new DynamicLocaleKey(LocaleKey.ToolApproval_Auto),
            new DynamicLocaleKey(LocaleKey.ToolApproval_AutoDescription),
            TablerIconKind.ShieldCheck),
        new(
            ToolApprovalMode.FullAccess,
            new DynamicLocaleKey(LocaleKey.ToolApproval_FullAccess),
            new DynamicLocaleKey(LocaleKey.ToolApproval_FullAccessDescription),
            TablerIconKind.ShieldExclamation)
    ];

    public ToolApprovalModeOption SelectedApprovalOption
    {
        get => ApprovalModeOptions.FirstOrDefault(option => option.Mode == _settings.Plugin.ApprovalMode) ?? ApprovalModeOptions[0];
        set
        {
            if (_isConfirmingApprovalMode || value is null)
            {
                Dispatcher.UIThread.PostOnDemand(() => OnPropertyChanged());
                return;
            }

            if (value.Mode == _settings.Plugin.ApprovalMode) return;

            SelectApprovalModeAsync(value).Detach(ToastExceptionHandler);
        }
    }

    public ObservableCollection<ApprovedBypassRulePresentation> ApprovedBypassRules { get; } = [];

    public bool HasApprovedBypassRules => ApprovedBypassRules.Count > 0;

    public bool HasMcpPlugins => ToolSettings.McpPlugins.Count > 0;

    private readonly IChatPluginManager _manager;
    private readonly Settings _settings;
    private readonly PersistentState _persistentState;
    private bool _isConfirmingApprovalMode;

    public ChatPluginPageViewModel(IChatPluginManager manager, Settings settings, PersistentState persistentState)
    {
        _manager = manager;
        _settings = settings;
        _persistentState = persistentState;

        ToolSettings = new ToolSettingsPresentation(
            manager,
            ToolSettingsContext.CreateGlobal(settings.Plugin.ToolEnablementRulesets, settings.Plugin.ToolBypassApprovalRulesets));
        LifetimeDisposables.Add(ToolSettings);

        PermissionSettingsItems = [.. manager.BuiltInPlugins.SelectMany(static plugin => plugin.PermissionSettingsItems ?? [])];

        settings.Plugin.PropertyChanged += HandlePluginSettingsPropertyChanged;
        settings.Plugin.ToolBypassApprovalRulesets.CollectionChanged += HandleBypassRulesetsCollectionChanged;
        ToolSettings.Plugins.CollectionChanged += HandlePluginsCollectionChanged;
        ToolSettings.McpPlugins.CollectionChanged += HandleMcpPluginsCollectionChanged;

        RebuildApprovedBypassRules();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _settings.Plugin.PropertyChanged -= HandlePluginSettingsPropertyChanged;
            _settings.Plugin.ToolBypassApprovalRulesets.CollectionChanged -= HandleBypassRulesetsCollectionChanged;
            ToolSettings.Plugins.CollectionChanged -= HandlePluginsCollectionChanged;
            ToolSettings.McpPlugins.CollectionChanged -= HandleMcpPluginsCollectionChanged;
        }

        base.Dispose(disposing);
    }

    [RelayCommand]
    private Task ShowPluginDetailAsync(ToolPluginPresentation? presentation, CancellationToken cancellationToken)
    {
        if (presentation is null) return Task.CompletedTask;

        return DialogHost
            .CreateDialog(new ChatPluginDetailView(presentation))
            .Dismissible()
            .WithMinWidth(640)
            .WithMaxWidth(800)
            .WithPrimaryButton(LocaleKey.Common_OK.I18N())
            .ShowAsync(cancellationToken);
    }

    private async Task SelectApprovalModeAsync(ToolApprovalModeOption option)
    {
        var mode = option.Mode;
        var needsConfirmation = mode == ToolApprovalMode.Auto && !_persistentState.HasAcknowledgedAutoApproval ||
            mode == ToolApprovalMode.FullAccess && !_persistentState.HasAcknowledgedFullAccess;
        if (needsConfirmation)
        {
            _isConfirmingApprovalMode = true;
            var isConfirmed = false;
            try
            {
                isConfirmed = await ToolApprovalIntroduction.ConfirmEnableAsync(DialogHost, mode, CancellationToken.None);
            }
            finally
            {
                _isConfirmingApprovalMode = false;
                if (!isConfirmed)
                {
                    Dispatcher.UIThread.PostOnDemand(() => OnPropertyChanged(nameof(SelectedApprovalOption)));
                }
            }

            if (!isConfirmed) return;

            if (mode == ToolApprovalMode.FullAccess) _persistentState.HasAcknowledgedFullAccess = true;
            else _persistentState.HasAcknowledgedAutoApproval = true;
        }

        _settings.Plugin.ApprovalMode = mode;
    }

    [RelayCommand]
    private void RevokeBypassRule(ApprovedBypassRulePresentation? rule)
    {
        if (rule is null) return;
        _settings.Plugin.ToolBypassApprovalRulesets.Remove(rule.RawKey);
    }

    [RelayCommand(CanExecute = nameof(HasApprovedBypassRules))]
    private void ClearAllBypassRules()
    {
        var keys = new List<string>();
        foreach (var (key, isGranted) in _settings.Plugin.ToolBypassApprovalRulesets)
        {
            if (isGranted) keys.Add(key);
        }

        foreach (var key in keys)
        {
            _settings.Plugin.ToolBypassApprovalRulesets.Remove(key);
        }
    }

    [RelayCommand]
    private async Task AddMcpPluginAsync(CancellationToken cancellationToken)
    {
        McpChatPlugin? createdPlugin = null;
        var form = new McpTransportConfigurationForm
        {
            Title = LocaleKey.ChatPluginPageViewModel_AddMcpPlugin_DialogTitle.I18N(),
            VerifyAndApplyAsync = async (configuration, progress, token) =>
            {
                var plugin = _manager.CreateMcpPlugin(configuration);
                createdPlugin = plugin;
                try
                {
                    await Task.Run(() => _manager.StartMcpClientAsync(plugin, progress, token), token);
                    token.ThrowIfCancellationRequested();
                }
                catch (Exception ex) when (token.IsCancellationRequested)
                {
                    createdPlugin = null;
                    await _manager.RemoveMcpPluginAsync(plugin);
                    if (ex is OperationCanceledException)
                    {
                        throw;
                    }

                    token.ThrowIfCancellationRequested();
                }
                catch (Exception ex)
                {
                    // Keep the plugin added even if initial verification fails so the user can edit or start it later.
                    ToastExceptionHandler.HandleException(ex, "Failed to start MCP Plugin");
                }
            }
        };

        var result = await DialogHost.CreateCustomDialog(form).ShowAsync(cancellationToken);
        if (result != DialogResult.Primary || createdPlugin is null) return;

        _manager.RefreshMcpRuntimeWarnings();
    }

    [RelayCommand]
    private async Task ImportMcpPluginAsync()
    {
        var form = new McpImportForm();
        var result = await DialogHost
            .CreateDialog(form, LocaleKey.ChatPluginPageViewModel_ImportMcpPlugin_DialogTitle.I18N())
            .WithPrimaryButton(LocaleKey.Common_OK.I18N())
            .WithCancelButton(LocaleKey.Common_Cancel.I18N())
            .ShowAsync();
        if (result != DialogResult.Primary) return;
        if (string.IsNullOrWhiteSpace(form.McpJson)) return;

        try
        {
            var configurations = ParseMcpConfigurations(form.McpJson);
            var count = 0;
            foreach (var configuration in configurations.AsValueEnumerable().Where(c => c.Validate()))
            {
                _manager.CreateMcpPlugin(configuration);
                count++;
            }

            if (count == 0)
            {
                ToastHost
                    .CreateToast(LocaleKey.ChatPluginPageViewModel_ImportMcpPlugin_NotFoundToast_Title.I18N())
                    .OnBottomRight()
                    .ShowWarning();
            }
            else if (count < configurations.Count)
            {
                ToastHost
                    .CreateToast(
                        LocaleKey.ChatPluginPageViewModel_ImportMcpPlugin_PartialSuccessToast_Title.I18N()
                            .Format(count, configurations.Count - count))
                    .OnBottomRight()
                    .ShowWarning();
            }
            else
            {
                ToastHost
                    .CreateToast(LocaleKey.ChatPluginPageViewModel_ImportMcpPlugin_SuccessToast_Title.I18N().Format(count))
                    .OnBottomRight()
                    .ShowSuccess();
            }
        }
        catch (Exception e)
        {
            ToastExceptionHandler.HandleException(e, LocaleKey.ChatPluginPageViewModel_ImportMcpPlugin_FailedToast_Title.I18N());
        }
    }

    [RelayCommand]
    private Task ShowMcpLogsAsync(McpChatPlugin? plugin, CancellationToken cancellationToken)
    {
        if (plugin is null) return Task.CompletedTask;

        return DialogHost
            .CreateDialog(
                new McpPluginLogsView(plugin, CopyLogsCommand),
                LocaleKey.ChatPluginPage_McpLogs_DialogTitleFormat.I18N().Format(plugin.HeaderKey))
            .WithPrimaryButton(LocaleKey.Common_OK.I18N())
            .ShowAsync(cancellationToken);
    }

    [RelayCommand(CanExecute = nameof(IsNotBusy))]
    private Task StartMcpPluginAsync(McpChatPlugin? plugin, CancellationToken cancellationToken)
    {
        if (plugin is null) return Task.CompletedTask;

        return ExecuteBusyTaskAsync(
            token => Task.Run(() => _manager.StartMcpClientAsync(plugin, progress: null, token), token),
            ToastExceptionHandler,
            cancellationToken: cancellationToken);
    }

    [RelayCommand(CanExecute = nameof(IsNotBusy))]
    private Task StopMcpPluginAsync(McpChatPlugin? plugin, CancellationToken cancellationToken)
    {
        if (plugin is null) return Task.CompletedTask;

        return ExecuteBusyTaskAsync(
            token => Task.Run(() => _manager.StopMcpClientAsync(plugin), token),
            ToastExceptionHandler,
            cancellationToken: cancellationToken);
    }

    [RelayCommand(CanExecute = nameof(IsNotBusy))]
    private Task EditMcpPluginAsync(McpChatPlugin? plugin, CancellationToken cancellationToken)
    {
        if (plugin is null) return Task.CompletedTask;

        return ExecuteBusyTaskAsync(
            async token =>
            {
                var form = new McpTransportConfigurationForm
                {
                    Title = LocaleKey.ChatPluginPageViewModel_EditMcpPlugin_DialogTitle.I18N(),
                    Configuration = JsonSerializer.Deserialize(
                        JsonSerializer.Serialize(
                            plugin.TransportConfiguration,
                            McpTransportConfigurationJsonSerializerContext.Default.McpTransportConfiguration),
                        McpTransportConfigurationJsonSerializerContext.Default.McpTransportConfiguration) ?? new StdioMcpTransportConfiguration(),
                    VerifyAndApplyAsync = async (configuration, progress, verifyToken) =>
                    {
                        await Task.Run(
                            async () =>
                            {
                                if (plugin.IsRunning)
                                {
                                    await _manager.StopMcpClientAsync(plugin);
                                }

                                await _manager.UpdateMcpPluginAsync(plugin, configuration);
                            },
                            verifyToken);

                        try
                        {
                            await Task.Run(() => _manager.StartMcpClientAsync(plugin, progress, verifyToken), verifyToken);
                        }
                        catch (OperationCanceledException) when (verifyToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            // Keep the edited configuration saved even when startup verification fails.
                            ToastExceptionHandler.HandleException(ex, "Failed to start MCP Plugin");
                        }
                    }
                };

                await DialogHost.CreateCustomDialog(form).ShowAsync(token);
            },
            ToastExceptionHandler,
            cancellationToken: cancellationToken);
    }

    [RelayCommand(CanExecute = nameof(IsNotBusy))]
    private Task RemoveMcpPluginAsync(McpChatPlugin? plugin, CancellationToken cancellationToken)
    {
        if (plugin is null) return Task.CompletedTask;

        return ExecuteBusyTaskAsync(
            async token =>
            {
                var result = await DialogHost
                    .CreateDialog(LocaleKey.ChatPluginPageViewModel_RemoveMcpPlugin_ConfirmationMessage.I18N().Format(plugin.HeaderKey))
                    .WithPrimaryButton(LocaleKey.Common_Yes.I18N())
                    .WithCancelButton(LocaleKey.Common_No.I18N())
                    .ShowAsync(token);
                if (result != DialogResult.Primary) return;

                await Task.Run(() => _manager.RemoveMcpPluginAsync(plugin), token);
            },
            ToastExceptionHandler,
            cancellationToken: cancellationToken);
    }

    private static bool CanCopyLogs([NotNullWhen(true)] IReadOnlyBindableList<McpChatPlugin.LogEntry>? logEntries)
    {
        return logEntries is { Count: > 0 };
    }

    [RelayCommand(CanExecute = nameof(CanCopyLogs))]
    private async Task CopyLogsAsync(IReadOnlyBindableList<McpChatPlugin.LogEntry>? logEntries)
    {
        if (!CanCopyLogs(logEntries)) return;
        await App.Clipboard.SetTextAsync(string.Join('\n', logEntries));
    }

    protected override void OnIsBusyChanged()
    {
        base.OnIsBusyChanged();
        StartMcpPluginCommand.NotifyCanExecuteChanged();
        StopMcpPluginCommand.NotifyCanExecuteChanged();
        EditMcpPluginCommand.NotifyCanExecuteChanged();
        RemoveMcpPluginCommand.NotifyCanExecuteChanged();
    }

    private void HandlePluginSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PluginSettings.ApprovalMode))
        {
            Dispatcher.UIThread.PostOnDemand(() => OnPropertyChanged(nameof(SelectedApprovalOption)));
        }
    }

    private void HandleBypassRulesetsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        Dispatcher.UIThread.PostOnDemand(RebuildApprovedBypassRules);

    private void HandlePluginsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        Dispatcher.UIThread.PostOnDemand(RebuildApprovedBypassRules);

    private void HandleMcpPluginsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        Dispatcher.UIThread.PostOnDemand(() => OnPropertyChanged(nameof(HasMcpPlugins)));

    private void RebuildApprovedBypassRules()
    {
        var pluginByKey = new Dictionary<string, ChatPlugin>(StringComparer.OrdinalIgnoreCase);
        foreach (var builtInPlugin in _manager.BuiltInPlugins)
        {
            pluginByKey[builtInPlugin.Key] = builtInPlugin;
        }

        foreach (var mcpPlugin in _manager.McpPlugins)
        {
            pluginByKey[mcpPlugin.Key] = mcpPlugin;
        }

        var nextRules = new List<ApprovedBypassRulePresentation>();
        foreach (var (rawKey, isGranted) in _settings.Plugin.ToolBypassApprovalRulesets)
        {
            if (!isGranted) continue;
            nextRules.Add(CreateBypassRulePresentation(rawKey, pluginByKey));
        }

        ApprovedBypassRules.Clear();
        foreach (var rule in nextRules)
        {
            ApprovedBypassRules.Add(rule);
        }

        OnPropertyChanged(nameof(HasApprovedBypassRules));
        ClearAllBypassRulesCommand.NotifyCanExecuteChanged();
    }

    private static ApprovedBypassRulePresentation CreateBypassRulePresentation(
        string rawKey,
        Dictionary<string, ChatPlugin> pluginByKey)
    {
        if (!ToolSettingsKey.TryParse(rawKey, out var parsed))
        {
            return new ApprovedBypassRulePresentation(
                rawKey,
                new DirectLocaleKey(rawKey),
                new DynamicLocaleKey(LocaleKey.ChatPluginPage_BypassRules_AllTools),
                null,
                Icon: TablerIconKind.ShieldQuestion,
                IsPluginWide: true,
                HasHierarchy: false,
                IsUnresolved: true);
        }

        pluginByKey.TryGetValue(parsed.PluginKey, out var plugin);
        var sourceKey = plugin?.HeaderKey ?? new DirectLocaleKey(parsed.PluginKey);
        var icon = plugin?.Icon ?? (plugin is McpChatPlugin ? TablerIconKind.Mcp : TablerIconKind.ShieldQuestion);
        if (parsed.Kind == ToolSettingsKeyKind.Plugin)
        {
            return new ApprovedBypassRulePresentation(
                rawKey,
                sourceKey,
                new DynamicLocaleKey(LocaleKey.ChatPluginPage_BypassRules_AllTools),
                null,
                plugin?.BeautifulIcon,
                icon,
                IsPluginWide: true,
                HasHierarchy: true,
                IsUnresolved: plugin is null);
        }

        var functionName = parsed.FunctionName ?? string.Empty;
        var function = plugin?.GetChatFunctions().FirstOrDefault(f => string.Equals(f.Name, functionName, StringComparison.OrdinalIgnoreCase));
        var targetKey = function?.HeaderKey ?? new DirectLocaleKey(functionName);
        return new ApprovedBypassRulePresentation(
            rawKey,
            sourceKey,
            targetKey,
            parsed.PermissionId,
            plugin?.BeautifulIcon,
            icon,
            IsPluginWide: false,
            HasHierarchy: true,
            IsUnresolved: plugin is null || function is null);
    }

    private static List<McpTransportConfiguration> ParseMcpConfigurations(string json)
    {
        var configurations = new List<McpTransportConfiguration>();
        var options = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
        using var document = JsonDocument.Parse(json, options);
        var root = document.RootElement;

        // Case A: Standard Format { "mcpServers": { "name": { ... } } }
        // Case B: Root node as dictionary { "server1": { ... }, "server2": { ... } }
        // Case C: Root node as array [ { "name": "...", "command": "..." }, ... ]
        // Case D: Root node as single configuration object { "command": "...", ... }
        switch (root.ValueKind)
        {
            case JsonValueKind.Array:
            {
                // Case C
                configurations.AddRange(
                    root.EnumerateArray()
                        .Select(e => ParseSingleMcpConfiguration(e, null))
                        .OfType<McpTransportConfiguration>());
                break;
            }
            case JsonValueKind.Object when root.TryGetProperty("mcpServers", out var mcpServers) && mcpServers.ValueKind == JsonValueKind.Object:
            {
                // Case A
                configurations.AddRange(
                    mcpServers.EnumerateObject()
                        .Select(p => ParseSingleMcpConfiguration(p.Value, p.Name))
                        .OfType<McpTransportConfiguration>());
                break;
            }
            case JsonValueKind.Object when IsMcpConfiguration(root):
            {
                // Case D
                var configuration = ParseSingleMcpConfiguration(root, null);
                if (configuration is not null) configurations.Add(configuration);
                break;
            }
            case JsonValueKind.Object:
            {
                // Case B
                configurations.AddRange(
                    root.EnumerateObject()
                        .Select(p => ParseSingleMcpConfiguration(p.Value, p.Name))
                        .OfType<McpTransportConfiguration>());
                break;
            }
        }

        return configurations;
    }

    private static bool IsMcpConfiguration(JsonElement element) =>
        element.TryGetProperty("command", out _) ||
        element.TryGetProperty("url", out _) ||
        element.TryGetProperty("type", out var type) && (type.GetString() == "sse" || type.GetString() == "stdio");

    private static McpTransportConfiguration? ParseSingleMcpConfiguration(JsonElement element, string? name)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;

        if (element.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String)
        {
            name = nameProp.GetString();
        }

        // Determine type
        HttpTransportMode? httpTransportMode = null;
        if (element.TryGetProperty("type", out var typeProp) && typeProp.ValueKind == JsonValueKind.String)
        {
            var typePropString = typeProp.GetString();
            if (typePropString?.Equals("sse", StringComparison.OrdinalIgnoreCase) is true)
            {
                httpTransportMode = HttpTransportMode.Sse;
            }
            else if (typePropString?.EndsWith("http", StringComparison.OrdinalIgnoreCase) is true)
            {
                httpTransportMode = HttpTransportMode.StreamableHttp;
            }
        }
        else if (element.TryGetProperty("url", out _))
        {
            httpTransportMode = HttpTransportMode.AutoDetect;
        }

        McpTransportConfiguration configuration;
        if (httpTransportMode.HasValue)
        {
            var httpConfiguration = new HttpMcpTransportConfiguration
            {
                TransportMode = httpTransportMode.Value
            };
            if (element.TryGetProperty("url", out var urlProp) && urlProp.ValueKind == JsonValueKind.String)
            {
                httpConfiguration.Endpoint = urlProp.GetString() ?? string.Empty;
            }

            if (element.TryGetProperty("headers", out var headersProp) && headersProp.ValueKind == JsonValueKind.Object)
            {
                foreach (var header in headersProp.EnumerateObject()
                             .AsValueEnumerable()
                             .Where(header => header.Value.ValueKind == JsonValueKind.String))
                {
                    httpConfiguration.Headers.Add(new ObservableKeyValuePair<string, string>(header.Name, header.Value.GetString() ?? string.Empty));
                }
            }

            configuration = httpConfiguration;
        }
        else
        {
            // Assume Stdio
            var stdioConfiguration = new StdioMcpTransportConfiguration();
            if (element.TryGetProperty("command", out var cmdProp) && cmdProp.ValueKind == JsonValueKind.String)
            {
                stdioConfiguration.Command = cmdProp.GetString() ?? string.Empty;
            }

            if ((element.TryGetProperty("args", out var argsProp) || element.TryGetProperty("arguments", out argsProp)) &&
                argsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var arg in argsProp.EnumerateArray()
                             .AsValueEnumerable()
                             .Where(arg => arg.ValueKind == JsonValueKind.String))
                {
                    stdioConfiguration.Arguments.Add(new BindingWrapper<string>(arg.GetString() ?? string.Empty));
                }
            }

            if ((element.TryGetProperty("env", out var envProp) || element.TryGetProperty("environmentVariables", out envProp)) &&
                envProp.ValueKind == JsonValueKind.Object)
            {
                foreach (var env in envProp.EnumerateObject()
                             .AsValueEnumerable()
                             .Where(env => env.Value.ValueKind == JsonValueKind.String))
                {
                    stdioConfiguration.EnvironmentVariables.Add(new ObservableKeyValuePair<string, string?>(env.Name, env.Value.GetString()));
                }
            }

            configuration = stdioConfiguration;
        }

        configuration.Name = name ?? LocaleKey.McpTransportConfiguration_DefaultName.I18N();
        return configuration;
    }
}
