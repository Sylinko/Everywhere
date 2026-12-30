using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Headless.NUnit;
using Avalonia.Layout;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Everywhere.AI;
using Everywhere.Chat;
using Everywhere.Chat.Permissions;
using Everywhere.Chat.Plugins;
using Everywhere.Chat.Plugins.BuiltIn;
using Everywhere.Chat.Plugins.BuiltIn.FileSystem;
using Everywhere.Cloud;
using Everywhere.Collections;
using Everywhere.Common;
using Everywhere.Configuration;
using Everywhere.Configuration.Engine;
using Everywhere.Core.I18N;
using Everywhere.Harness;
using Everywhere.Harness.Mcp;
using Everywhere.I18N;
using Everywhere.Messages;
using Everywhere.Storage;
using Everywhere.ViewModels;
using Everywhere.Views;
using LiveMarkdown.Avalonia;
using MessagePack;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using NSubstitute;
using SkiaSharp;
using Svg;
using Tabler.Avalonia;

namespace Everywhere.Core.Tests.Chat;

public class ToolSettingsTests
{
    [Test]
    public void ToolSettingsKey_WithAmbiguousNames_ProducesDistinctKeys()
    {
        var first = ToolSettingsKey.ForFunction("plugin.part", "function");
        var second = ToolSettingsKey.ForFunction("plugin", "part.function");

        Assert.That(first, Is.Not.EqualTo(second));
        Assert.Multiple(() =>
        {
            Assert.That(ToolSettingsKey.ForPlugin("builtin.web"), Is.EqualTo("p:builtin.web"));
            Assert.That(
                ToolSettingsKey.ForFunction("plugin/~", "function/name"),
                Is.EqualTo("f:plugin~1~0/function~1name"));
        });
    }

    [Test]
    public void ObservableToolRulesets_WhenSerialized_RoundTripsExactRules()
    {
        var source = new ObservableToolRulesets
        {
            [ToolSettingsKey.ForPlugin("builtin.web")] = true,
            [ToolSettingsKey.ForFunction("builtin.web", "web_search")] = false
        };

        var json = JsonSerializer.Serialize(source);
        var result = JsonSerializer.Deserialize<ObservableToolRulesets>(json);

        Assert.That(result, Is.EqualTo(source));
    }

    [Test]
    public void SetFunctionEnabled_WhenSubagentWasDisabledBeforeRename_CanRestoreDefaultWithoutKeepingLegacyRule()
    {
        using var plugin = new TestPlugin("essential", "manage_subagent");
        var function = plugin.GetChatFunctions()[0];
        var overrides = new ObservableToolRulesets { ["f:builtin.essential/run_subagent"] = false };
        using var context = ToolSettingsContext.CreateAssistant(new ObservableToolRulesets(), overrides);

        Assert.That(context.GetFunctionEnabled(plugin, function), Is.False);
        context.SetFunctionEnabled(plugin, function, true);
        Assert.That(context.GetFunctionEnabled(plugin, function), Is.True);
        Assert.That(overrides, Is.Empty);

        context.SetFunctionEnabled(plugin, function, false);
        Assert.That(overrides["f:builtin.essential/manage_subagent"], Is.False);
    }

    [Test]
    public void GetFunctionRule_WhenSubagentHasBothNames_PrefersCurrentNameAndLeavesOtherPluginsAlone()
    {
        using var plugin = new TestPlugin("essential", "manage_subagent");
        using var other = new TestPlugin("other", "manage_subagent");
        var function = plugin.GetChatFunctions()[0];
        var overrides = new ObservableToolRulesets
        {
            ["f:builtin.essential/manage_subagent"] = false,
            ["f:builtin.essential/run_subagent"] = true
        };
        var patterns = new ToolPatternRulesets
        {
            ["builtin.*"] = new ToolFunctionPatternRulesets { ["*"] = true, ["run_subagent"] = false }
        };

        Assert.That(overrides.GetFunctionRule(plugin, function), Is.False);
        Assert.That(patterns.GetFunctionRule(plugin, function), Is.False);
        Assert.That(patterns.GetFunctionRule(other, other.GetChatFunctions()[0]), Is.True);
        patterns["builtin.*"]["manage_subagent"] = true;
        Assert.That(patterns.GetFunctionRule(plugin, function), Is.True);
    }

    [Test]
    public void ToolPatternRulesets_WhenPatternsOverlap_MoreSpecificRulesWin()
    {
        using var plugin = new TestPlugin("web", "web_search", "web_extract");
        var rulesets = new ToolPatternRulesets
        {
            ["builtin.*"] = new ToolFunctionPatternRulesets
            {
                ["*"] = true,
                ["web*"] = false
            },
            ["builtin.web"] = new ToolFunctionPatternRulesets
            {
                ["web_search"] = true
            }
        };

        Assert.Multiple(() =>
        {
            Assert.That(rulesets.GetPluginRule(plugin), Is.True);
            Assert.That(rulesets.GetFunctionRule(plugin, plugin.GetChatFunctions()[0]), Is.True);
            Assert.That(rulesets.GetFunctionRule(plugin, plugin.GetChatFunctions()[1]), Is.False);
        });
    }

    [Test]
    public void ToolPatternRulesets_WhenMessagePackSerialized_RoundTripsNestedRules()
    {
        var source = new ToolPatternRulesets
        {
            ["builtin.*"] = new ToolFunctionPatternRulesets
            {
                ["*"] = true,
                ["web*"] = false
            }
        };

        var bytes = MessagePackSerializer.Serialize(source);
        var result = MessagePackSerializer.Deserialize<ToolPatternRulesets>(bytes);

        Assert.That(result["builtin.*"], Is.EqualTo(source["builtin.*"]));
    }

    [Test]
    public void ToolPatternRulesets_WhenDeserializingLegacyMessagePack_ConvertsFlatRules()
    {
        var legacy = new Dictionary<string, bool>
        {
            ["builtin.web_browser.*"] = true,
            ["builtin.web_browser.web_search"] = false,
            ["builtin.web.web_search"] = false,
            ["mcp.server.foo.bar"] = true
        };

        var bytes = MessagePackSerializer.Serialize(legacy);
        var result = MessagePackSerializer.Deserialize<ToolPatternRulesets>(bytes);

        Assert.Multiple(() =>
        {
            Assert.That(result["builtin.web_browser"]["*"], Is.True);
            Assert.That(result["builtin.web_browser"]["web_search"], Is.False);
            Assert.That(result["builtin.web"]["web_search"], Is.False);
            Assert.That(result["mcp.server"]["foo.bar"], Is.True);
        });
    }

    [Test]
    public void SetFunctionEnabled_WhenMcp_DoesNotChangePluginEnabledState_AndIgnoresBuiltIn()
    {
        using var mcpPlugin = CreateMcpPlugin("first", "second");
        using var builtInPlugin = new TestPlugin("test", "alpha", "beta");
        using var context = ToolSettingsContext.CreateGlobal(new ObservableToolRulesets(), new ObservableToolRulesets());
        var mcpFunctions = mcpPlugin.GetChatFunctions();
        var builtInFunctions = builtInPlugin.GetChatFunctions();

        context.SetFunctionEnabled(mcpPlugin, mcpFunctions[0], false);
        context.SetFunctionEnabled(builtInPlugin, builtInFunctions[0], false);
        Assert.Multiple(() =>
        {
            Assert.That(context.GetPluginEnabled(mcpPlugin), Is.False);
            Assert.That(context.GetFunctionEnabled(mcpPlugin, mcpFunctions[0]), Is.False);
            Assert.That(context.GetFunctionEnabled(builtInPlugin, builtInFunctions[0]), Is.True);
        });

        context.SetPluginEnabled(mcpPlugin, true);
        context.SetFunctionEnabled(mcpPlugin, mcpFunctions[1], false);

        Assert.Multiple(() =>
        {
            Assert.That(context.GetPluginEnabled(mcpPlugin), Is.True);
            Assert.That(context.GetFunctionEnabled(mcpPlugin, mcpFunctions[0]), Is.False);
            Assert.That(context.GetFunctionEnabled(mcpPlugin, mcpFunctions[1]), Is.False);
        });
    }

    [Test]
    public void SetPluginEnabled_WhenMcp_DoesNotChangeFunctionValues()
    {
        using var plugin = CreateMcpPlugin("first", "second");
        using var context = ToolSettingsContext.CreateGlobal(new ObservableToolRulesets(), new ObservableToolRulesets());
        var functions = plugin.GetChatFunctions();

        context.SetFunctionEnabled(plugin, functions[0], false);
        context.SetPluginEnabled(plugin, false);

        Assert.Multiple(() =>
        {
            Assert.That(context.GetPluginEnabled(plugin), Is.False);
            Assert.That(context.GetFunctionEnabled(plugin, functions[0]), Is.False);
            Assert.That(context.GetFunctionEnabled(plugin, functions[1]), Is.True);
        });

        context.SetPluginEnabled(plugin, true);

        Assert.Multiple(() =>
        {
            Assert.That(context.GetPluginEnabled(plugin), Is.True);
            Assert.That(context.GetFunctionEnabled(plugin, functions[0]), Is.False);
            Assert.That(context.GetFunctionEnabled(plugin, functions[1]), Is.True);
        });
    }

    [AvaloniaTest]
    public void DisabledMcpPlugin_PreservesFunctionValuesAndAllowsEditing_WhileBuiltInFunctionsAreReadOnly()
    {
        using var mcpPlugin = CreateMcpPlugin("first", "second");
        using var builtInPlugin = new TestPlugin("built_in", "alpha", "beta");
        using var context = ToolSettingsContext.CreateGlobal(new ObservableToolRulesets(), new ObservableToolRulesets());
        using var mcpPresentation = new ToolPluginPresentation(mcpPlugin, context);
        using var builtInPresentation = new ToolPluginPresentation(builtInPlugin, context);

        mcpPresentation.Functions[0].IsEnabled = false;
        mcpPresentation.IsEnabled = false;
        builtInPresentation.IsEnabled = false;

        Assert.Multiple(() =>
        {
            Assert.That(mcpPresentation.IsMcpPlugin, Is.True);
            Assert.That(mcpPresentation.CanEdit, Is.True);
            Assert.That(mcpPresentation.IsEnabled, Is.False);
            Assert.That(mcpPresentation.Functions[0].IsEnabled, Is.False);
            Assert.That(mcpPresentation.Functions[1].IsEnabled, Is.True);
            Assert.That(mcpPresentation.Functions.All(static function => function.CanEdit), Is.True);
            Assert.That(mcpPresentation.Functions.All(static function => function.CanEditBypassesApproval), Is.True);

            Assert.That(builtInPresentation.IsMcpPlugin, Is.False);
            Assert.That(builtInPresentation.CanEdit, Is.False);
            Assert.That(builtInPresentation.IsEnabled, Is.True);
            Assert.That(builtInPresentation.Functions.All(static function => !function.CanEdit), Is.True);
            Assert.That(builtInPresentation.Functions.All(static function => function.IsEnabled), Is.True);
        });

        mcpPresentation.Functions[1].IsEnabled = false;
        Assert.That(mcpPresentation.Functions[1].IsEnabled, Is.False);
    }

    [Test]
    public void AssistantContext_WhenNotCustomizing_UsesGlobalValuesAndCannotEdit()
    {
        using var mcpPlugin = CreateMcpPlugin("tool");
        using var builtInPlugin = new TestPlugin("test", "function");
        var global = new ObservableToolRulesets
        {
            [ToolSettingsKey.ForPlugin(mcpPlugin)] = true,
            [ToolSettingsKey.ForPlugin(builtInPlugin)] = false
        };
        using var context = ToolSettingsContext.CreateAssistant(global, assistantOverrides: null);

        Assert.Multiple(() =>
        {
            Assert.That(context.IsCustomizingTools, Is.False);
            Assert.That(context.CanEdit, Is.False);
            Assert.That(context.GetPluginEnabled(mcpPlugin), Is.True);
            Assert.That(context.GetPluginEnabled(builtInPlugin), Is.True);
        });

        var overrides = new ObservableToolRulesets();
        context.SetAssistantOverrides(overrides);
        context.SetPluginEnabled(builtInPlugin, false);

        Assert.Multiple(() =>
        {
            Assert.That(context.IsCustomizingTools, Is.True);
            Assert.That(context.CanEdit, Is.True);
            Assert.That(context.GetPluginEnabled(builtInPlugin), Is.False);
            Assert.That(overrides.GetPluginRule(builtInPlugin), Is.False);
        });

        context.SetPluginEnabled(builtInPlugin, true);
        Assert.Multiple(() =>
        {
            Assert.That(context.GetPluginEnabled(builtInPlugin), Is.True);
            Assert.That(overrides.GetPluginRule(builtInPlugin), Is.Null);
        });
    }

    [Test]
    public void BypassApproval_WhenFunctionOverridesPlugin_UsesFunctionRule()
    {
        using var plugin = new TestPlugin("test", "first", "second");
        var rulesets = new ObservableToolRulesets
        {
            [ToolSettingsKey.ForPlugin(plugin)] = true,
            [ToolSettingsKey.ForFunction(plugin, plugin.GetChatFunctions()[0])] = false
        };

        Assert.Multiple(() =>
        {
            Assert.That(
                ToolBypassApprovalPolicy.BypassesApproval(rulesets, plugin, plugin.GetChatFunctions()[0]),
                Is.False);
            Assert.That(
                ToolBypassApprovalPolicy.BypassesApproval(rulesets, plugin, plugin.GetChatFunctions()[1]),
                Is.True);
        });
    }

    [Test]
    public void SetPluginBypassApproval_WhenFunctionRequiresApproval_ClearsFalseOverride()
    {
        using var plugin = new TestPlugin("test", "function");
        var rulesets = new ObservableToolRulesets
        {
            [ToolSettingsKey.ForFunction(plugin, plugin.GetChatFunctions()[0])] = false
        };

        ToolBypassApprovalPolicy.SetPluginRule(rulesets, plugin, true);

        Assert.Multiple(() =>
        {
            Assert.That(rulesets.GetPluginRule(plugin), Is.True);
            Assert.That(rulesets.GetFunctionRule(plugin, plugin.GetChatFunctions()[0]), Is.Null);
        });
    }

    [Test]
    public void SetPluginBypassApproval_WhenDisabled_PersistsDenyAndPreservesFunctionAllow()
    {
        using var plugin = new TestPlugin("test", "function");
        var function = plugin.GetChatFunctions()[0];
        var rulesets = new ObservableToolRulesets
        {
            [ToolSettingsKey.ForPlugin(plugin)] = true,
            [ToolSettingsKey.ForFunction(plugin, function)] = true
        };

        ToolBypassApprovalPolicy.SetPluginRule(rulesets, plugin, false);

        Assert.Multiple(() =>
        {
            Assert.That(rulesets.GetPluginRule(plugin), Is.False);
            Assert.That(rulesets.GetFunctionRule(plugin, function), Is.True);
            Assert.That(ToolBypassApprovalPolicy.BypassesApproval(rulesets, plugin, function), Is.True);
        });
    }

    [Test]
    public void ToolSettingsKey_TryParse_RoundTripsEscapedPluginFunctionAndPermissionKeys()
    {
        var pluginKey = ToolSettingsKey.ForPlugin("plugin~0/1:2");
        var functionKey = ToolSettingsKey.ForFunction("plugin/~", "fn/a:b~c");
        using var plugin = new TestPlugin("web~1", "read_file");
        var permKey = ToolSettingsKey.ForPermission(plugin, plugin.GetChatFunctions()[0], "C:/repo/~tmp");

        Assert.Multiple(() =>
        {
            Assert.That(ToolSettingsKey.TryParse(pluginKey, out var parsedPlugin), Is.True);
            Assert.That(parsedPlugin.Kind, Is.EqualTo(ToolSettingsKeyKind.Plugin));
            Assert.That(parsedPlugin.PluginKey, Is.EqualTo("plugin~0/1:2"));
            Assert.That(parsedPlugin.FunctionName, Is.Null);
            Assert.That(parsedPlugin.PermissionId, Is.Null);

            Assert.That(ToolSettingsKey.TryParse(functionKey, out var parsedFunction), Is.True);
            Assert.That(parsedFunction.Kind, Is.EqualTo(ToolSettingsKeyKind.Function));
            Assert.That(parsedFunction.PluginKey, Is.EqualTo("plugin/~"));
            Assert.That(parsedFunction.FunctionName, Is.EqualTo("fn/a:b~c"));
            Assert.That(parsedFunction.PermissionId, Is.Null);

            Assert.That(ToolSettingsKey.TryParse(permKey, out var parsedPerm), Is.True);
            Assert.That(parsedPerm.Kind, Is.EqualTo(ToolSettingsKeyKind.Permission));
            Assert.That(parsedPerm.PluginKey, Is.EqualTo("builtin.web~1"));
            Assert.That(parsedPerm.FunctionName, Is.EqualTo("read_file"));
            Assert.That(parsedPerm.PermissionId, Is.EqualTo("C:/repo/~tmp"));

            Assert.That(ToolSettingsKey.TryParse("invalid", out _), Is.False);
            Assert.That(ToolSettingsKey.TryParse("p:", out _), Is.False);
            Assert.That(ToolSettingsKey.TryParse("p:a/b", out _), Is.False);
            Assert.That(ToolSettingsKey.TryParse("f:onlyplugin", out _), Is.False);
            Assert.That(ToolSettingsKey.TryParse("f:p/fn/other/id", out _), Is.False);
        });
    }

    [AvaloniaTest]
    public void ChatPluginPageViewModel_ApprovedBypassRules_ProjectsRevokesAndClearsRules()
    {
        var provider = Substitute.For<IServiceProvider>();
        var settings = new Settings(provider);
        var persistentState = new PersistentState(new InMemoryKeyValueStorage());

        using var plugin = new TestPlugin("terminal", "run_command");
        var function = plugin.GetChatFunctions()[0];

        var natives = new BindableList<NativeChatPlugin> { plugin };
        var mcps = new BindableList<McpChatPlugin>();
        var manager = Substitute.For<IChatPluginManager>();
        manager.NativePlugins.Returns(natives);
        manager.McpPlugins.Returns(mcps);

        var pluginRuleKey = ToolSettingsKey.ForPlugin(plugin);
        var scopedRuleKey = ToolSettingsKey.ForPermission(plugin, function, "git status");
        var unparseableRuleKey = "legacy_raw_key";
        var missingPluginRuleKey = ToolSettingsKey.ForPlugin("removed_plugin");
        var deniedRuleKey = ToolSettingsKey.ForFunction(plugin, function);
        settings.Plugin.ToolBypassApprovalRulesets[pluginRuleKey] = true;
        settings.Plugin.ToolBypassApprovalRulesets[scopedRuleKey] = true;
        settings.Plugin.ToolBypassApprovalRulesets[unparseableRuleKey] = true;
        settings.Plugin.ToolBypassApprovalRulesets[missingPluginRuleKey] = true;
        settings.Plugin.ToolBypassApprovalRulesets[deniedRuleKey] = false;

        using var viewModel = new ChatPluginPageViewModel(manager, settings, persistentState);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(viewModel.HasMcpPlugins, Is.False);
            Assert.That(viewModel.HasApprovedBypassRules, Is.True);
            Assert.That(viewModel.ApprovedBypassRules, Has.Count.EqualTo(4));
            Assert.That(
                viewModel.ApprovedBypassRules.Select(static r => r.RawKey),
                Is.EquivalentTo([pluginRuleKey, scopedRuleKey, unparseableRuleKey, missingPluginRuleKey]));

            var projectedPluginRule = viewModel.ApprovedBypassRules.Single(r => r.RawKey == pluginRuleKey);
            var projectedScopedRule = viewModel.ApprovedBypassRules.Single(r => r.RawKey == scopedRuleKey);
            var projectedUnparseableRule = viewModel.ApprovedBypassRules.Single(r => r.RawKey == unparseableRuleKey);
            var projectedMissingPluginRule = viewModel.ApprovedBypassRules.Single(r => r.RawKey == missingPluginRuleKey);

            Assert.That(projectedPluginRule.IsPluginWide, Is.True);
            Assert.That(projectedPluginRule.HasHierarchy, Is.True);
            Assert.That(projectedPluginRule.IsUnresolved, Is.False);
            Assert.That(projectedPluginRule.SourceKey, Is.EqualTo(plugin.HeaderKey));
            Assert.That(projectedPluginRule.TargetKey, Is.EqualTo(new DynamicLocaleKey(LocaleKey.ChatPluginPage_BypassRules_AllTools)));
            Assert.That(projectedPluginRule.DisplayScopeText, Is.Null);

            Assert.That(projectedScopedRule.IsPluginWide, Is.False);
            Assert.That(projectedScopedRule.HasHierarchy, Is.True);
            Assert.That(projectedScopedRule.IsUnresolved, Is.False);
            Assert.That(projectedScopedRule.SourceKey, Is.EqualTo(plugin.HeaderKey));
            Assert.That(projectedScopedRule.TargetKey, Is.EqualTo(function.HeaderKey));
            Assert.That(projectedScopedRule.ScopeText, Is.EqualTo("git status"));
            Assert.That(projectedScopedRule.DisplayScopeText, Is.EqualTo("git status"));

            Assert.That(projectedUnparseableRule.HasHierarchy, Is.False);
            Assert.That(projectedUnparseableRule.IsUnresolved, Is.True);
            Assert.That(projectedUnparseableRule.SourceKey, Is.EqualTo(new DirectLocaleKey(unparseableRuleKey)));
            Assert.That(projectedUnparseableRule.Icon, Is.EqualTo(TablerIconKind.ShieldQuestion));

            Assert.That(projectedMissingPluginRule.HasHierarchy, Is.True);
            Assert.That(projectedMissingPluginRule.IsUnresolved, Is.True);
            Assert.That(projectedMissingPluginRule.SourceKey, Is.EqualTo(new DirectLocaleKey("removed_plugin")));
            Assert.That(projectedMissingPluginRule.TargetKey, Is.EqualTo(new DynamicLocaleKey(LocaleKey.ChatPluginPage_BypassRules_AllTools)));
            Assert.That(projectedMissingPluginRule.Icon, Is.EqualTo(TablerIconKind.ShieldQuestion));

            Assert.That(new ApprovedBypassRulePresentation("raw", plugin.HeaderKey, function.HeaderKey, "execute").DisplayScopeText, Is.Null);
        }

        var ruleToRevoke = viewModel.ApprovedBypassRules.Single(r => r.RawKey == pluginRuleKey);
        viewModel.RevokeBypassRuleCommand.Execute(ruleToRevoke);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(settings.Plugin.ToolBypassApprovalRulesets.ContainsKey(pluginRuleKey), Is.False);
            Assert.That(viewModel.ApprovedBypassRules, Has.Count.EqualTo(3));
        }

        viewModel.ClearAllBypassRulesCommand.Execute(null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(viewModel.HasApprovedBypassRules, Is.False);
            Assert.That(settings.Plugin.ToolBypassApprovalRulesets.ContainsKey(scopedRuleKey), Is.False);
            Assert.That(settings.Plugin.ToolBypassApprovalRulesets.ContainsKey(unparseableRuleKey), Is.False);
            Assert.That(settings.Plugin.ToolBypassApprovalRulesets.ContainsKey(missingPluginRuleKey), Is.False);
            Assert.That(settings.Plugin.ToolBypassApprovalRulesets.ContainsKey(deniedRuleKey), Is.True);
        }
    }

    [AvaloniaTest]
    public async Task SelectApprovalMode_WhenAcknowledged_UpdatesTheDefaultWithoutADialog()
    {
        var provider = Substitute.For<IServiceProvider>();
        var settings = new Settings(provider);
        var persistentState = new PersistentState(new InMemoryKeyValueStorage())
        {
            HasAcknowledgedAutoApproval = true,
            HasAcknowledgedFullAccess = true
        };

        var manager = Substitute.For<IChatPluginManager>();
        manager.NativePlugins.Returns(new BindableList<NativeChatPlugin>());
        manager.McpPlugins.Returns(new BindableList<McpChatPlugin>());

        using var viewModel = new ChatPluginPageViewModel(manager, settings, persistentState);

        var autoOption = viewModel.ApprovalModeOptions.Single(static o => o.Mode == ToolApprovalMode.Auto);
        var fullOption = viewModel.ApprovalModeOptions.Single(static o => o.Mode == ToolApprovalMode.FullAccess);

        await viewModel.SelectApprovalModeCommand.ExecuteAsync(autoOption);
        Assert.That(viewModel.SelectedApprovalOption, Is.SameAs(autoOption));
        Assert.That(settings.Plugin.ApprovalMode, Is.EqualTo(ToolApprovalMode.Auto));

        await viewModel.SelectApprovalModeCommand.ExecuteAsync(fullOption);
        Assert.That(viewModel.SelectedApprovalOption, Is.SameAs(fullOption));
        Assert.That(settings.Plugin.ApprovalMode, Is.EqualTo(ToolApprovalMode.FullAccess));
    }

    [AvaloniaTest]
    public async Task ChatPluginManager_AlwaysAllowsBuiltInsGlobally_AndRespectsAssistantOverrides()
    {
        var services = Substitute.For<IServiceProvider>();
        var settings = new Settings(services);
        using var primaryPlugin = new TestPlugin("core_primary", "core_op");
        using var secondaryPlugin = new TestPlugin("secondary_tool", "op_one", "op_two");

        // Stale global enablement rules for built-in plugins and their functions must be ignored.
        settings.Plugin.ToolEnablementRulesets[ToolSettingsKey.ForPlugin(primaryPlugin)] = false;
        settings.Plugin.ToolEnablementRulesets[ToolSettingsKey.ForPlugin(secondaryPlugin)] = false;
        settings.Plugin.ToolEnablementRulesets[ToolSettingsKey.ForFunction(secondaryPlugin, secondaryPlugin.GetChatFunctions()[0])] = false;

        await using var manager = new ChatPluginManager(
            services,
            [primaryPlugin, secondaryPlugin],
            settings,
            Substitute.For<IRuntimeManager>(),
            NullLogger<ChatPluginManager>.Instance);

        await using var root = new RootChatContext(new ChatData(), null);
        var globalScope = await manager.CreateScopeAsync(
            new AdvancedAssistantConfiguration(),
            root,
            root.Data.RootNode,
            toolRulesets: null,
            CancellationToken.None);

        var assistantRules = new ObservableToolRulesets
        {
            [ToolSettingsKey.ForPlugin(secondaryPlugin)] = false
        };
        var assistantScope = await manager.CreateScopeAsync(
            new AdvancedAssistantConfiguration(),
            root,
            root.Data.RootNode,
            toolRulesets: assistantRules,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(manager.NativePlugins, Contains.Item(primaryPlugin));
            Assert.That(manager.NativePlugins, Contains.Item(secondaryPlugin));

            var scopedPrimary = globalScope.Plugins.Single(p => p.Key == primaryPlugin.Key);
            Assert.That(scopedPrimary.Functions.Select(static f => f.Name), Is.EqualTo(["core_op"]));

            var scopedSecondary = globalScope.Plugins.Single(p => p.Key == secondaryPlugin.Key);
            Assert.That(scopedSecondary.Functions.Select(static f => f.Name), Is.EquivalentTo(["op_one", "op_two"]));

            Assert.That(assistantScope.Plugins.Select(static p => p.Key), Does.Contain(primaryPlugin.Key));
            Assert.That(assistantScope.Plugins.Select(static p => p.Key), Does.Not.Contain(secondaryPlugin.Key));
        });
    }

    [Test]
    public void BuiltInCorePlugins_ExposeBeautifulIcons_AndPermissionSettings()
    {
        var services = Substitute.For<IServiceProvider>();
        var settings = new Settings(services);
        using var fileSystem = new FileSystemPlugin(
            settings,
            new FileHandlerContextFactory([]),
            NullLogger<FileSystemPlugin>.Instance);
        using var essential = new EssentialPlugin(
            settings,
            new AssistantSpecializationResolver(
                new AssistantCatalog(
                    Substitute.For<IPresetModelProvider>(),
                    Substitute.For<IOfficialModelProvider>(),
                    new Everywhere.Authentication.AuthenticationProviderRegistry()),
                settings),
            Substitute.For<IBlobStorage>());

        Assert.Multiple(() =>
        {
            Assert.That(fileSystem.BeautifulIcon, Is.TypeOf<ChatPluginBeautifulIcon.KubaiLayered>());
            Assert.That(fileSystem.PermissionSettingsItems, Is.Not.Null.And.Not.Empty);
            Assert.That(essential.BeautifulIcon, Is.TypeOf<ChatPluginBeautifulIcon.KubaiLayered>());
        });
    }

    [Test]
    public void ManagedMcpClient_SelectServerIcon_ChoosesFullImageOrBottomRightBadgeByQuality()
    {
        var svg = new Icon { Source = "https://example.com/icon.svg", MimeType = "image/svg+xml" };
        var smallPng = new Icon { Source = "https://example.com/small.png", MimeType = "image/png", Sizes = ["16x16"] };
        var largePng = new Icon { Source = "https://example.com/large.png", MimeType = "image/png", Sizes = ["64x64"] };
        var unsizedPng = new Icon { Source = "https://example.com/unknown.png", MimeType = "image/png" };
        var localFile = new Icon { Source = "file:///C:/secret.png", MimeType = "image/png", Sizes = ["128x128"] };

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                ManagedMcpClient.SelectServerIcon([smallPng, svg]),
                Is.EqualTo(svg.Source));
            Assert.That(
                ManagedMcpClient.SelectServerIcon([smallPng, largePng]),
                Is.EqualTo(largePng.Source));
            Assert.That(
                ManagedMcpClient.SelectServerIcon([smallPng]),
                Is.EqualTo(smallPng.Source));
            Assert.That(
                ManagedMcpClient.SelectServerIcon([unsizedPng]),
                Is.EqualTo(unsizedPng.Source));
            Assert.That(
                ManagedMcpClient.SelectServerIcon([localFile]),
                Is.Null);
            Assert.That(
                ManagedMcpClient.SelectServerIcon(null),
                Is.Null);
        }
    }

    [AvaloniaTest]
    public void ToolPluginPresentation_ToolSummaryKey_ReflectsTotalAndEnabledCounts()
    {
        using var emptyPlugin = CreateMcpPlugin();
        using var twoToolsPlugin = CreateMcpPlugin("tool_a", "tool_b");
        using var context = ToolSettingsContext.CreateGlobal(new ObservableToolRulesets(), new ObservableToolRulesets());
        using var emptyPresentation = new ToolPluginPresentation(emptyPlugin, context);
        using var twoToolsPresentation = new ToolPluginPresentation(twoToolsPlugin, context);

        twoToolsPresentation.Functions[0].IsEnabled = false;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                emptyPresentation.ToolSummaryKey,
                Is.EqualTo(new DynamicLocaleKey(LocaleKey.ChatPluginPage_McpToolSummary_Empty)));
            Assert.That(
                twoToolsPresentation.ToolSummaryKey,
                Is.EqualTo(new FormattedDynamicLocaleKey(
                    LocaleKey.ChatPluginPage_McpToolSummary,
                    new DirectLocaleKey(2),
                    new DirectLocaleKey(1))));
        }
    }

    [Test]
    public void ManagedMcpClient_SelectServerIcon_RejectsUnsafeSchemesPrivateHostsAndOversizedDataUris()
    {
        const string validHttps = "https://example.com/icon.svg";
        const string validDataPng = "data:image/png;base64,iVBORw0KGgo=";
        const string validDataSvg = "data:image/svg+xml,%3Csvg/%3E";
        var oversizedData = "data:image/png;base64," + new string('A', PluginIconImageLoader.MaxDataIconUriLength);

        var unsafeSources = new[]
        {
            "http://example.com/icon.png",
            "https://127.0.0.1/icon.png",
            "https://localhost/icon.png",
            "https://192.168.1.1/icon.png",
            "https://169.254.169.254/icon.png",
            "https://printer.local/icon.png",
            "https://example.com:8443/icon.png",
            "https://user:pass@example.com/icon.png",
            "file:///C:/secret.png",
            "avares://Everywhere/Assets/Icons/Everything.svg",
            "data:image/pngfoo,abc",
            "data:text/html,<script></script>",
            "data:image/svg+xml",
            oversizedData
        };

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                ManagedMcpClient.SelectServerIcon([new Icon { Source = validHttps }]),
                Is.EqualTo(validHttps));
            Assert.That(
                ManagedMcpClient.SelectServerIcon([new Icon { Source = validDataPng }]),
                Is.EqualTo(validDataPng));
            Assert.That(
                ManagedMcpClient.SelectServerIcon([new Icon { Source = validDataSvg }]),
                Is.EqualTo(validDataSvg));

            foreach (var unsafeSource in unsafeSources)
            {
                Assert.That(
                    ManagedMcpClient.SelectServerIcon([new Icon { Source = unsafeSource }]),
                    Is.Null,
                    $"Expected unsafe icon source to be rejected: {unsafeSource[..Math.Min(64, unsafeSource.Length)]}");
            }
        }
    }

    [AvaloniaTest]
    public async Task PluginIconImageLoader_EnforcesAllowedSchemesSvgSettingsAndBitmapDimensionLimits()
    {
        PluginIconImageLoader.ConfigureSvgSecurity();

        var supportedSchemes = PluginIconImageLoader.Handlers
            .SelectMany(static handler => handler.SupportedSchemes)
            .ToArray();

        var validPngBytes = EncodeSolidPng(1, 1);
        var validDataUri = new Uri("data:image/png;base64," + Convert.ToBase64String(validPngBytes));
        var spoofedDataUri = new Uri("data:image/pngfoo;base64," + Convert.ToBase64String(validPngBytes));
        var oversizedDataUri = new Uri("data:image/png;base64," + new string('A', PluginIconImageLoader.MaxDataIconUriLength));

        var dataHandler = PluginIconImageLoader.Handlers.Single(static h => h.SupportedSchemes.Contains("data"));
        var bitmapDecoder = PluginIconImageLoader.Decoders.Last();
        var dummyImage = new Image();

        await using var validDataStream = await dataHandler.LoadAsync(validDataUri, CancellationToken.None);
        var oversizedPngBytes = EncodeSolidPng(PluginIconImageLoader.MaxBitmapDimension + 1, 1);

        using var validStream = new MemoryStream(validPngBytes);
        using var oversizedDimStream = new MemoryStream(oversizedPngBytes);
        using var overByteLimitStream = new MemoryStream(new byte[PluginIconImageLoader.MaxIconBytes + 1]);

        var decodedValid = await bitmapDecoder.TryDecodeAsync(dummyImage, validStream, validDataUri, CancellationToken.None);
        var decodedOversizedDim = await bitmapDecoder.TryDecodeAsync(dummyImage, oversizedDimStream, validDataUri, CancellationToken.None);
        var decodedOverBytes = await bitmapDecoder.TryDecodeAsync(dummyImage, overByteLimitStream, validDataUri, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(supportedSchemes, Is.EquivalentTo(["https", "data", "avares"]));
            Assert.That(SvgDocument.DisableDtdProcessing, Is.True);
            Assert.That(SvgDocument.ResolveExternalImages, Is.EqualTo(ExternalType.None));
            Assert.That(SvgDocument.ResolveExternalElements, Is.EqualTo(ExternalType.None));

            Assert.That(validDataStream.Length, Is.EqualTo(validPngBytes.Length));
            Assert.That(
                async () => await dataHandler.LoadAsync(spoofedDataUri, CancellationToken.None),
                Throws.TypeOf<InvalidDataException>());
            Assert.That(
                async () => await dataHandler.LoadAsync(oversizedDataUri, CancellationToken.None),
                Throws.TypeOf<InvalidDataException>());

            Assert.That(decodedValid, Is.Not.Null);
            Assert.That(decodedOversizedDim, Is.Null);
            Assert.That(decodedOverBytes, Is.Null);
        }
    }

    [AvaloniaTest]
    public async Task ChatPluginIcon_RendersVectorAndLargeBitmapsFullSize_AndSmallBitmapsAsCornerBadge()
    {
        var svgBytes = """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 10.08 10.08"><circle cx="5" cy="5" r="4"/></svg>"""u8.ToArray();
        using var seekableSvgStream = new MemoryStream(svgBytes);
        var seekableSvgIcon = ChatPluginBeautifulIcon.FromStream(seekableSvgStream, ChatPluginImageFormat.Svg);
        using var backingStream = new MemoryStream(svgBytes);
        using var nonSeekableSvgStream = new NonSeekableReadStream(backingStream);
        var nonSeekableSvgIcon = ChatPluginBeautifulIcon.FromStream(nonSeekableSvgStream, ChatPluginImageFormat.Svg);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(seekableSvgIcon.Format, Is.EqualTo(ChatPluginImageFormat.Svg));
            Assert.That(seekableSvgIcon.Data.ToArray(), Is.EqualTo(svgBytes));
            Assert.That(nonSeekableSvgIcon.Data.ToArray(), Is.EqualTo(svgBytes));
        }

        var smallPngBytes = EncodeSolidPng(16, 16);
        var largePngBytes = EncodeSolidPng(64, 64);
        using var largeProbeStream = new MemoryStream(largePngBytes);
        using var largeProbeBitmap = new Bitmap(largeProbeStream);
        var decodesRealBitmapSize = largeProbeBitmap.PixelSize.Width >= ChatPluginIcon.HighResolutionRasterIconThreshold;

        var iconControl = new ChatPluginIcon
        {
            Icon = TablerIconKind.Mcp,
            Size = 38
        };

        // Small-viewBox SVG EncodedImage renders full-size rather than corner-badged.
        iconControl.BeautifulIcon = seekableSvgIcon;
        AssertImageHostState(iconControl, expectFallback: false, expectFullImage: true, expectBadge: false);

        // Low-resolution bitmap EncodedImage (< 48px) shrinks into the bottom-right badge over the fallback TablerIcon.
        iconControl.BeautifulIcon = new ChatPluginBeautifulIcon.EncodedImage(ChatPluginImageFormat.Bitmap, smallPngBytes);
        AssertImageHostState(iconControl, expectFallback: true, expectFullImage: false, expectBadge: true);

        // High-resolution bitmap EncodedImage (>= 48px) renders full-size when real pixel dimensions are decoded.
        iconControl.BeautifulIcon = new ChatPluginBeautifulIcon.EncodedImage(ChatPluginImageFormat.Bitmap, largePngBytes);
        AssertImageHostState(
            iconControl,
            expectFallback: !decodesRealBitmapSize,
            expectFullImage: decodesRealBitmapSize,
            expectBadge: !decodesRealBitmapSize);

        // Malformed or oversized EncodedImage payloads fall back safely to TablerIcon.
        iconControl.BeautifulIcon = new ChatPluginBeautifulIcon.EncodedImage(ChatPluginImageFormat.Svg, "not-valid-svg"u8.ToArray());
        AssertImageHostState(iconControl, expectFallback: true, expectFullImage: false, expectBadge: false);

        iconControl.BeautifulIcon = new ChatPluginBeautifulIcon.EncodedImage(
            ChatPluginImageFormat.Bitmap,
            new byte[PluginIconImageLoader.MaxIconBytes + 1]);
        AssertImageHostState(iconControl, expectFallback: true, expectFullImage: false, expectBadge: false);

        // Detaching from and re-attaching to the visual tree disposes owned resources and re-decodes cleanly.
        iconControl.BeautifulIcon = seekableSvgIcon;
        var window = new Window
        {
            Width = 100,
            Height = 100,
            Content = iconControl
        };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        AssertImageHostState(iconControl, expectFallback: false, expectFullImage: true, expectBadge: false);

        window.Content = null;
        Dispatcher.UIThread.RunJobs();
        Assert.That(iconControl.Content, Is.Null);

        window.Content = iconControl;
        Dispatcher.UIThread.RunJobs();
        AssertImageHostState(iconControl, expectFallback: false, expectFullImage: true, expectBadge: false);
        window.Close();

        // AsyncImageSource follows the exact same resolution rules once decoded.
        var smallPngUri = "data:image/png;base64," + Convert.ToBase64String(smallPngBytes);
        iconControl.BeautifulIcon = new ChatPluginBeautifulIcon.AsyncImageSource(smallPngUri);
        await WaitForAsyncImageResolutionAsync(iconControl);
        AssertImageHostState(iconControl, expectFallback: true, expectFullImage: false, expectBadge: true);

        var largePngUri = "data:image/png;base64," + Convert.ToBase64String(largePngBytes);
        iconControl.BeautifulIcon = new ChatPluginBeautifulIcon.AsyncImageSource(largePngUri);
        await WaitForAsyncImageResolutionAsync(iconControl);
        AssertImageHostState(
            iconControl,
            expectFallback: !decodesRealBitmapSize,
            expectFullImage: decodesRealBitmapSize,
            expectBadge: !decodesRealBitmapSize);

        const string svgDataUri = "data:image/svg+xml;utf8,%3Csvg%20xmlns%3D%22http%3A%2F%2Fwww.w3.org%2F2000%2Fsvg%22%20viewBox%3D%220%200%2010.08%2010.08%22%3E%3Ccircle%20cx%3D%225%22%20cy%3D%225%22%20r%3D%224%22%2F%3E%3C%2Fsvg%3E";
        iconControl.BeautifulIcon = new ChatPluginBeautifulIcon.AsyncImageSource(svgDataUri);
        await WaitForAsyncImageResolutionAsync(iconControl);
        AssertImageHostState(iconControl, expectFallback: false, expectFullImage: true, expectBadge: false);

        // Invalid/unsupported scheme keeps the fallback TablerIcon visible without hiding behind a blank image.
        iconControl.BeautifulIcon = new ChatPluginBeautifulIcon.AsyncImageSource("file:///C:/rejected.png");
        Dispatcher.UIThread.RunJobs();
        AssertImageHostState(iconControl, expectFallback: true, expectFullImage: false, expectBadge: false);
    }

    private sealed class NonSeekableReadStream(Stream inner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static async Task WaitForAsyncImageResolutionAsync(ChatPluginIcon iconControl)
    {
        var deadline = Environment.TickCount64 + 5000;
        while (Environment.TickCount64 < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            if (iconControl.Content is Panel { Children: [_, Image fullImage, Border badgeBorder] } &&
                (fullImage.IsVisible || badgeBorder.IsVisible))
            {
                return;
            }

            await Task.Delay(15);
        }

        Assert.Fail("Timed out waiting for AsyncImageSource to resolve in ChatPluginIcon.");
    }

    private static void AssertImageHostState(
        ChatPluginIcon iconControl,
        bool expectFallback,
        bool expectFullImage,
        bool expectBadge
    )
    {
        Assert.That(iconControl.Content, Is.TypeOf<Panel>());
        if (iconControl.Content is not Panel panel || panel.Children.Count != 3)
        {
            Assert.Fail("Expected ChatPluginIcon host Panel with 3 children.");
            return;
        }

        var fallback = (TablerIcon)panel.Children[0];
        var fullImage = (Image)panel.Children[1];
        var badgeBorder = (Border)panel.Children[2];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(fallback.IsVisible, Is.EqualTo(expectFallback));
            Assert.That(fullImage.IsVisible, Is.EqualTo(expectFullImage));
            Assert.That(badgeBorder.IsVisible, Is.EqualTo(expectBadge));
        }
    }

    private static byte[] EncodeSolidPng(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(SKColors.DodgerBlue);
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static McpChatPlugin CreateMcpPlugin(params string[] functionNames)
    {
        var plugin = new McpChatPlugin(new StdioMcpTransportConfiguration { Name = "MockMCP", Command = "npx" });
        plugin.EditFunctions(list =>
        {
            foreach (var name in functionNames)
            {
                var tool = (ManagedMcpClientTool)(Activator.CreateInstance(
                        typeof(ManagedMcpClientTool),
                        BindingFlags.Instance | BindingFlags.NonPublic,
                        null,
                        [new Tool { Name = name, InputSchema = JsonElement.Parse("""{"type":"object","properties":{}}""") }, null, name],
                        null) ??
                    throw new AssertionException("Missing managed tool constructor."));
                list.Add(new McpChatFunction(tool));
            }
        });
        return plugin;
    }

    private sealed class TestPlugin : BuiltInChatPlugin
    {
        public override IDynamicLocaleKey HeaderKey { get; } = new DirectLocaleKey("Test");

        public override IDynamicLocaleKey DescriptionKey { get; } = new DirectLocaleKey("Test");

        public TestPlugin(string name, params string[] functionNames) : base(name)
        {
            var functions = functionNames.Select(functionName => new NativeChatFunction(
                    (Func<string>)(static () => string.Empty),
                    ChatFunctionPermissions.All,
                    functionName: functionName))
                .ToArray();
            _functionsSource.Edit(list => list.AddRange(functions));
        }
    }
}
