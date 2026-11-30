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
    public void ToolPatternRulesets_WhenPatternsOverlap_MoreSpecificRulesWin()
    {
        using var plugin = new TestPlugin("web", isDefaultEnabled: false, "web_search", "web_extract");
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
        using var builtInPlugin = new TestPlugin("test", isDefaultEnabled: true, "alpha", "beta");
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
        using var builtInPlugin = new TestPlugin("built_in", isDefaultEnabled: true, "alpha", "beta");
        using var context = ToolSettingsContext.CreateGlobal(new ObservableToolRulesets(), new ObservableToolRulesets());
        using var mcpPresentation = new ToolPluginPresentation(mcpPlugin, context);
        using var builtInPresentation = new ToolPluginPresentation(builtInPlugin, context);

        mcpPresentation.Functions[0].IsEnabled = false;
        mcpPresentation.IsEnabled = false;

        Assert.Multiple(() =>
        {
            Assert.That(mcpPresentation.IsMcpPlugin, Is.True);
            Assert.That(mcpPresentation.IsEnabled, Is.False);
            Assert.That(mcpPresentation.Functions[0].IsEnabled, Is.False);
            Assert.That(mcpPresentation.Functions[1].IsEnabled, Is.True);
            Assert.That(mcpPresentation.Functions.All(static function => function.CanEdit), Is.True);
            Assert.That(mcpPresentation.Functions.All(static function => function.CanEditBypassesApproval), Is.True);

            Assert.That(builtInPresentation.IsMcpPlugin, Is.False);
            Assert.That(builtInPresentation.Functions.All(static function => !function.CanEdit), Is.True);
            Assert.That(builtInPresentation.Functions.All(static function => function.IsEnabled), Is.True);
        });

        mcpPresentation.Functions[1].IsEnabled = false;
        Assert.That(mcpPresentation.Functions[1].IsEnabled, Is.False);
    }

    [Test]
    public void AssistantContext_WhenNotCustomizing_UsesGlobalValuesAndCannotEdit()
    {
        using var plugin = new TestPlugin("test", isDefaultEnabled: false, "function");
        var global = new ObservableToolRulesets
        {
            [ToolSettingsKey.ForPlugin(plugin)] = true
        };
        using var context = ToolSettingsContext.CreateAssistant(global, assistantOverrides: null);

        Assert.Multiple(() =>
        {
            Assert.That(context.IsCustomizingTools, Is.False);
            Assert.That(context.CanEdit, Is.False);
            Assert.That(context.GetPluginEnabled(plugin), Is.True);
        });
    }

    [Test]
    public void BypassApproval_WhenFunctionOverridesPlugin_UsesFunctionRule()
    {
        using var plugin = new TestPlugin("test", isDefaultEnabled: true, "first", "second");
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
        using var plugin = new TestPlugin("test", isDefaultEnabled: true, "function");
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
        using var plugin = new TestPlugin("test", isDefaultEnabled: true, "function");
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
        using var plugin = new TestPlugin("web~1", isDefaultEnabled: true, "read_file");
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

        using var plugin = new TestPlugin("terminal", isDefaultEnabled: true, "run_command");
        var function = plugin.GetChatFunctions()[0];

        var builtIns = new BindableList<BuiltInChatPlugin> { plugin };
        var mcps = new BindableList<McpChatPlugin>();
        var manager = Substitute.For<IChatPluginManager>();
        manager.BuiltInPlugins.Returns([plugin]);
        manager.VisibleBuiltInPlugins.Returns(builtIns);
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
    public async Task ChatPluginManager_AlwaysAllowsHiddenBuiltIns_AndIgnoresStaleBuiltInFunctionRules()
    {
        var services = Substitute.For<IServiceProvider>();
        var settings = new Settings(services);
        using var hiddenPlugin = new HiddenTestPlugin("core_hidden", "core_op");
        using var visiblePlugin = new TestPlugin("visible_tool", isDefaultEnabled: true, "op_one", "op_two");

        settings.Plugin.ToolEnablementRulesets[ToolSettingsKey.ForPlugin(hiddenPlugin)] = false;
        settings.Plugin.ToolEnablementRulesets[ToolSettingsKey.ForFunction(visiblePlugin, visiblePlugin.GetChatFunctions()[0])] = false;

        await using var manager = new ChatPluginManager(
            services,
            [hiddenPlugin, visiblePlugin],
            settings,
            Substitute.For<IRuntimeManager>(),
            NullLogger<ChatPluginManager>.Instance);

        await using var root = new RootChatContext(new ChatData(), null);
        var scope = await manager.CreateScopeAsync(
            new AdvancedAssistantConfiguration(),
            root,
            root.Data.RootNode,
            toolRulesets: null,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(manager.BuiltInPlugins, Contains.Item(hiddenPlugin));
            Assert.That(manager.VisibleBuiltInPlugins, Does.Not.Contain(hiddenPlugin));
            Assert.That(manager.VisibleBuiltInPlugins, Contains.Item(visiblePlugin));

            var scopedHidden = scope.Plugins.Single(p => p.Key == hiddenPlugin.Key);
            Assert.That(scopedHidden.Functions.Select(static f => f.Name), Is.EqualTo(["core_op"]));

            var scopedVisible = scope.Plugins.Single(p => p.Key == visiblePlugin.Key);
            Assert.That(scopedVisible.Functions.Select(static f => f.Name), Is.EquivalentTo(["op_one", "op_two"]));
        });
    }

    [AvaloniaTest]
    public async Task AssistantToolRulesets_ExposeHiddenBuiltInsAndPerFunctionToggles()
    {
        var services = Substitute.For<IServiceProvider>();
        var settings = new Settings(services);
        using var hiddenPlugin = new HiddenTestPlugin("core_hidden", "core_op");
        using var visiblePlugin = new TestPlugin("visible_tool", isDefaultEnabled: true, "op_one", "op_two");

        await using var manager = new ChatPluginManager(
            services,
            [hiddenPlugin, visiblePlugin],
            settings,
            Substitute.For<IRuntimeManager>(),
            NullLogger<ChatPluginManager>.Instance);

        // Stale global rules for hidden built-in plugins must not affect either global baseline or assistant overrides.
        settings.Plugin.ToolEnablementRulesets[ToolSettingsKey.ForPlugin(hiddenPlugin)] = false;

        var assistantRulesets = new ObservableToolRulesets();
        using var globalPresentation = new ToolSettingsPresentation(
            manager,
            ToolSettingsContext.CreateGlobal(settings.Plugin.ToolEnablementRulesets, settings.Plugin.ToolBypassApprovalRulesets));
        using var assistantPresentation = new ToolSettingsPresentation(
            manager,
            ToolSettingsContext.CreateAssistant(settings.Plugin.ToolEnablementRulesets, assistantRulesets));

        Assert.Multiple(() =>
        {
            Assert.That(globalPresentation.BuiltInPlugins.Select(static p => p.Plugin.Key), Does.Not.Contain(hiddenPlugin.Key));
            Assert.That(globalPresentation.BuiltInPlugins.Single(p => p.Plugin.Key == visiblePlugin.Key).Functions.All(static f => !f.CanEdit), Is.True);

            Assert.That(assistantPresentation.Context.IsCustomizingTools, Is.True);
            Assert.That(assistantPresentation.BuiltInPlugins.Select(static p => p.Plugin.Key), Does.Contain(hiddenPlugin.Key));
            Assert.That(assistantPresentation.BuiltInPlugins.Select(static p => p.Plugin.Key), Does.Contain(visiblePlugin.Key));
        });

        var assistantHidden = assistantPresentation.BuiltInPlugins.Single(p => p.Plugin.Key == hiddenPlugin.Key);
        var assistantVisible = assistantPresentation.BuiltInPlugins.Single(p => p.Plugin.Key == visiblePlugin.Key);
        Assert.Multiple(() =>
        {
            Assert.That(assistantHidden.IsEnabled, Is.True);
            Assert.That(assistantVisible.Functions.All(static f => f.CanEdit), Is.True);
        });

        assistantHidden.IsEnabled = false;
        assistantVisible.Functions[0].IsEnabled = false;

        Assert.Multiple(() =>
        {
            Assert.That(assistantHidden.IsEnabled, Is.False);
            Assert.That(assistantVisible.EnabledFunctionCount, Is.EqualTo(1));
            Assert.That(assistantVisible.Functions[0].IsEnabled, Is.False);
            Assert.That(assistantVisible.Functions[1].IsEnabled, Is.True);
            Assert.That(assistantRulesets.ContainsKey(ToolSettingsKey.ForPlugin(hiddenPlugin)), Is.True);
            Assert.That(assistantRulesets.ContainsKey(ToolSettingsKey.ForFunction(visiblePlugin, visiblePlugin.GetChatFunctions()[0])), Is.True);
        });

        await using var root = new RootChatContext(new ChatData(), null);
        var customizedScope = await manager.CreateScopeAsync(
            new AdvancedAssistantConfiguration(),
            root,
            root.Data.RootNode,
            assistantRulesets,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(customizedScope.Plugins.Select(static p => p.Key), Does.Not.Contain(hiddenPlugin.Key));
            var scopedVisible = customizedScope.Plugins.Single(p => p.Key == visiblePlugin.Key);
            Assert.That(scopedVisible.Functions.Select(static f => f.Name), Is.EqualTo(["op_two"]));
        });

        assistantVisible.Functions[0].IsEnabled = true;
        Assert.That(assistantRulesets.ContainsKey(ToolSettingsKey.ForFunction(visiblePlugin, visiblePlugin.GetChatFunctions()[0])), Is.False);
    }

    [AvaloniaTest]
    public void CustomAssistantPageViewModel_OnNavigatedTo_WithTabSegment_SelectsAssistantAndTab()
    {
        var services = Substitute.For<IServiceProvider>();
        var settings = new Settings(services);
        var assistant = new CustomAssistant { Name = "Tester" };
        settings.Model.CustomAssistants.Add(assistant);

        var toolsRoute = MainViewNavigateMessage.ToCustomAssistant(assistant.Id, MainViewNavigateMessage.CustomAssistantToolsTab);
        Assert.That(toolsRoute, Is.EqualTo($"CustomAssistantPage/{assistant.Id:D}/tools"));

        var viewModel = new CustomAssistantPageViewModel(Substitute.For<IModelSessionFactory>(), settings);
        var onNavigatedTo = typeof(CustomAssistantPageViewModel)
                .GetMethod("OnNavigatedTo", BindingFlags.Instance | BindingFlags.NonPublic) ??
            throw new AssertionException("Missing OnNavigatedTo method.");

        onNavigatedTo.Invoke(viewModel, [(IReadOnlyList<string>)[assistant.Id.ToString("D"), MainViewNavigateMessage.CustomAssistantToolsTab]]);
        Assert.Multiple(() =>
        {
            Assert.That(viewModel.SelectedCustomAssistant, Is.SameAs(assistant));
            Assert.That(viewModel.SelectedTabIndex, Is.EqualTo(2));
        });

        onNavigatedTo.Invoke(viewModel, [(IReadOnlyList<string>)[assistant.Id.ToString("D"), MainViewNavigateMessage.CustomAssistantAdvancedTab]]);
        Assert.Multiple(() =>
        {
            Assert.That(viewModel.SelectedCustomAssistant, Is.SameAs(assistant));
            Assert.That(viewModel.SelectedTabIndex, Is.EqualTo(3));
        });

        onNavigatedTo.Invoke(viewModel, [(IReadOnlyList<string>)[assistant.Id.ToString("D"), "unknown"]]);
        Assert.Multiple(() =>
        {
            Assert.That(viewModel.SelectedCustomAssistant, Is.SameAs(assistant));
            Assert.That(viewModel.SelectedTabIndex, Is.EqualTo(3));
        });
    }

    [AvaloniaTest]
    public void EssentialAndFileSystemPlugins_AreHiddenFromToolCards_AndAggregatePermissionSettings()
    {
        var services = Substitute.For<IServiceProvider>();
        var settings = new Settings(services);
        var persistentState = new PersistentState(new InMemoryKeyValueStorage());
        var catalog = new AssistantCatalog(Substitute.For<IPresetModelProvider>(), Substitute.For<IOfficialModelProvider>());
        var resolver = new AssistantSpecializationResolver(catalog, settings);
        using var essentialPlugin = new EssentialPlugin(settings, resolver, Substitute.For<IBlobStorage>());
        using var fileSystemPlugin = new FileSystemPlugin(
            settings,
            new FileHandlerContextFactory([]),
            NullLogger<FileSystemPlugin>.Instance);

        var visibleBuiltIns = new BindableList<BuiltInChatPlugin>();
        var mcps = new BindableList<McpChatPlugin>();
        var manager = Substitute.For<IChatPluginManager>();
        manager.BuiltInPlugins.Returns([essentialPlugin, fileSystemPlugin]);
        manager.VisibleBuiltInPlugins.Returns(visibleBuiltIns);
        manager.McpPlugins.Returns(mcps);

        var readFileFunction = fileSystemPlugin.GetChatFunctions().Single(static f => f.Name == "read_file");
        var bypassKey = ToolSettingsKey.ForPermission(fileSystemPlugin, readFileFunction, "C:/repo");
        settings.Plugin.ToolBypassApprovalRulesets[bypassKey] = true;

        using var viewModel = new ChatPluginPageViewModel(manager, settings, persistentState);

        Assert.Multiple(() =>
        {
            Assert.That(essentialPlugin.IsVisible, Is.False);
            Assert.That(fileSystemPlugin.IsVisible, Is.False);
            Assert.That(fileSystemPlugin.SettingsItems, Is.Null);
            Assert.That(fileSystemPlugin.PermissionSettingsItems, Is.Not.Null.And.Not.Empty);

            Assert.That(viewModel.HasPermissionSettingsItems, Is.True);
            Assert.That(viewModel.PermissionSettingsItems, Is.EquivalentTo(fileSystemPlugin.PermissionSettingsItems));
            Assert.That(viewModel.ApprovedBypassRules.Single().SourceKey, Is.EqualTo(fileSystemPlugin.HeaderKey));
            Assert.That(viewModel.ApprovedBypassRules.Single().TargetKey, Is.EqualTo(readFileFunction.HeaderKey));
        });
    }

    [AvaloniaTest]
    public void MasonryPanel_ArrangesChildrenIntoFixedColumnsAndCollapsesWhenNarrow()
    {
        var panel = new MasonryPanel
        {
            MinColumnWidth = 200,
            MaxColumns = 2,
            ColumnSpacing = 12,
            RowSpacing = 10
        };

        var card0 = new Border { Height = 80 };
        var card1 = new Border { Height = 160 };
        var card2 = new Border { Height = 60 };
        var card3 = new Border { Height = 90 };
        panel.Children.AddRange([card0, card1, card2, card3]);

        // Wide layout: 500px fits 2 columns -> (500 - 12) / 2 = 244px each.
        // Fixed-column assignment puts card0 & card2 in column 0, card1 & card3 in column 1.
        panel.Measure(new Size(500, double.PositiveInfinity));
        panel.Arrange(new Rect(0, 0, 500, panel.DesiredSize.Height));

        Assert.Multiple(() =>
        {
            Assert.That(panel.DesiredSize.Height, Is.EqualTo(160 + 10 + 90).Within(0.1));
            Assert.That(card0.Bounds, Is.EqualTo(new Rect(0, 0, 244, 80)));
            Assert.That(card1.Bounds, Is.EqualTo(new Rect(256, 0, 244, 160)));
            Assert.That(card2.Bounds, Is.EqualTo(new Rect(0, 90, 244, 60)));
            Assert.That(card3.Bounds, Is.EqualTo(new Rect(256, 170, 244, 90)));
        });

        // Narrow layout: 320px collapses to 1 column.
        panel.Measure(new Size(320, double.PositiveInfinity));
        panel.Arrange(new Rect(0, 0, 320, panel.DesiredSize.Height));

        Assert.Multiple(() =>
        {
            Assert.That(panel.DesiredSize.Height, Is.EqualTo(80 + 160 + 60 + 90 + 3 * 10).Within(0.1));
            Assert.That(card0.Bounds.Width, Is.EqualTo(320));
            Assert.That(card1.Bounds.Y, Is.EqualTo(90));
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
                Is.EqualTo(new ChatPluginBeautifulIcon.Image(svg.Source)));
            Assert.That(
                ManagedMcpClient.SelectServerIcon([smallPng, largePng]),
                Is.EqualTo(new ChatPluginBeautifulIcon.Image(largePng.Source)));
            Assert.That(
                ManagedMcpClient.SelectServerIcon([smallPng]),
                Is.EqualTo(new ChatPluginBeautifulIcon.BadgedImage(smallPng.Source)));
            Assert.That(
                ManagedMcpClient.SelectServerIcon([unsizedPng]),
                Is.EqualTo(new ChatPluginBeautifulIcon.BadgedImage(unsizedPng.Source)));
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
                Is.EqualTo(new ChatPluginBeautifulIcon.Image(validHttps)));
            Assert.That(
                ManagedMcpClient.SelectServerIcon([new Icon { Source = validDataPng }]),
                Is.EqualTo(new ChatPluginBeautifulIcon.BadgedImage(validDataPng)));
            Assert.That(
                ManagedMcpClient.SelectServerIcon([new Icon { Source = validDataSvg }]),
                Is.EqualTo(new ChatPluginBeautifulIcon.Image(validDataSvg)));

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
    public void ToolFunctionPresentation_PolicyOptions_SwitchesBetweenThreeAndTwoStatesWithoutMutatingEnablement()
    {
        using var plugin = CreateMcpPlugin("tool_a", "tool_b");
        using var context = ToolSettingsContext.CreateGlobal(new ObservableToolRulesets(), new ObservableToolRulesets());
        using var pluginPresentation = new ToolPluginPresentation(plugin, context);

        var firstFunction = pluginPresentation.Functions[0];
        var secondFunction = pluginPresentation.Functions[1];

        var (listBox0, items0) = CreateInlinePolicyListBox(firstFunction);
        var (listBox1, items1) = CreateInlinePolicyListBox(secondFunction);

        var window = new Window
        {
            Width = 600,
            Height = 400,
            Content = new StackPanel { Children = { listBox0, listBox1 } }
        };
        window.Show();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        try
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(firstFunction.UsesApprovalPolicyOptions, Is.True);
                Assert.That(firstFunction.SelectedPolicyIndex, Is.EqualTo(1));
                Assert.That(listBox0.SelectedIndex, Is.EqualTo(1));
                Assert.That(items0[1].IsSelected, Is.True);
                Assert.That(items0[1].IsVisible, Is.True);
                Assert.That(items0[3].IsVisible, Is.False);
            }

            listBox0.SelectedIndex = 2;
            Dispatcher.UIThread.RunJobs();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(firstFunction.IsEnabled, Is.True);
                Assert.That(firstFunction.BypassesApproval, Is.True);
                Assert.That(firstFunction.SelectedPolicyIndex, Is.EqualTo(2));
                Assert.That(listBox0.SelectedIndex, Is.EqualTo(2));
                Assert.That(items0[2].IsSelected, Is.True);
            }

            listBox1.SelectedIndex = 0;
            Dispatcher.UIThread.RunJobs();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(secondFunction.IsEnabled, Is.False);
                Assert.That(secondFunction.SelectedPolicyIndex, Is.EqualTo(0));
                Assert.That(listBox1.SelectedIndex, Is.EqualTo(0));
                Assert.That(items1[0].IsSelected, Is.True);
            }

            // Enabling server-wide trust hides options 1/2 and shows option 3 while keeping visual selection alive.
            pluginPresentation.BypassesApproval = true;
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(firstFunction.UsesApprovalPolicyOptions, Is.False);
                Assert.That(firstFunction.IsEnabled, Is.True);
                Assert.That(firstFunction.SelectedPolicyIndex, Is.EqualTo(3));
                Assert.That(listBox0.SelectedIndex, Is.EqualTo(3));
                Assert.That(items0[1].IsVisible, Is.False);
                Assert.That(items0[2].IsVisible, Is.False);
                Assert.That(items0[3].IsVisible, Is.True);
                Assert.That(items0[3].IsSelected, Is.True);

                Assert.That(secondFunction.IsEnabled, Is.False);
                Assert.That(listBox1.SelectedIndex, Is.EqualTo(0));
                Assert.That(items1[0].IsSelected, Is.True);
            }

            // Disabling server-wide trust restores 3-option selection without losing per-tool bypass or enablement state.
            pluginPresentation.BypassesApproval = false;
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(firstFunction.UsesApprovalPolicyOptions, Is.True);
                Assert.That(firstFunction.IsEnabled, Is.True);
                Assert.That(firstFunction.BypassesApproval, Is.True);
                Assert.That(firstFunction.SelectedPolicyIndex, Is.EqualTo(2));
                Assert.That(listBox0.SelectedIndex, Is.EqualTo(2));
                Assert.That(items0[1].IsVisible, Is.True);
                Assert.That(items0[2].IsVisible, Is.True);
                Assert.That(items0[3].IsVisible, Is.False);
                Assert.That(items0[2].IsSelected, Is.True);

                Assert.That(secondFunction.IsEnabled, Is.False);
                Assert.That(listBox1.SelectedIndex, Is.EqualTo(0));
                Assert.That(items1[0].IsSelected, Is.True);
            }

            listBox0.SelectedIndex = 1;
            Dispatcher.UIThread.RunJobs();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(firstFunction.IsEnabled, Is.True);
                Assert.That(firstFunction.BypassesApproval, Is.False);
                Assert.That(listBox0.SelectedIndex, Is.EqualTo(1));
                Assert.That(items0[1].IsSelected, Is.True);
            }
        }
        finally
        {
            window.Close();
        }
    }

    private static (ListBox ListBox, ListBoxItem[] Items) CreateInlinePolicyListBox(ToolFunctionPresentation presentation)
    {
        var listBox = new ListBox();
        listBox.BeginInit();
        listBox.DataContext = presentation;
        listBox.ItemsPanel = new FuncTemplate<Panel?>(() => new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 });

        var item0 = new ListBoxItem { Content = "Disabled" };
        var item1 = new ListBoxItem
        {
            Content = "Require approval",
            [!Visual.IsVisibleProperty] = new Binding(nameof(ToolFunctionPresentation.UsesApprovalPolicyOptions))
        };
        var item2 = new ListBoxItem
        {
            Content = "No approval",
            [!Visual.IsVisibleProperty] = new Binding(nameof(ToolFunctionPresentation.UsesApprovalPolicyOptions))
        };
        var item3 = new ListBoxItem
        {
            Content = "Enabled",
            [!Visual.IsVisibleProperty] = new Binding(nameof(ToolFunctionPresentation.UsesApprovalPolicyOptions))
            {
                Converter = BoolConverters.Not
            }
        };

        listBox.Items.Add(item0);
        listBox.Items.Add(item1);
        listBox.Items.Add(item2);
        listBox.Items.Add(item3);
        listBox[!SelectingItemsControl.SelectedIndexProperty] = new Binding(nameof(ToolFunctionPresentation.SelectedPolicyIndex))
        {
            Mode = BindingMode.TwoWay
        };
        listBox.EndInit();

        return (listBox, [item0, item1, item2, item3]);
    }

    [AvaloniaTest]
    public void WebSearchEngineQuickSettingsControl_WhenSwitchingToUnconfiguredProvider_DoesNotRecurseAndShowsValidationError()
    {
        var services = Substitute.For<IServiceProvider>();
        var settings = new Settings(services).Plugin.WebSearchEngine;
        var control = new WebSearchEngineQuickSettingsControl(settings);
        var comboBox = control.Children.OfType<ComboBox>().Single();
        var window = new Window { Content = control };
        window.Show();
        try
        {
            settings.SelectedProviderId = WebSearchEngineProviderId.Bocha;
            Dispatcher.UIThread.RunJobs();
            Assert.That(DataValidationErrors.GetHasErrors(comboBox), Is.True);

            settings.SelectedProviderId = WebSearchEngineProviderId.Official;
            Dispatcher.UIThread.RunJobs();
            Assert.That(DataValidationErrors.GetHasErrors(comboBox), Is.False);
        }
        finally
        {
            window.Close();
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

    private sealed class HiddenTestPlugin : BuiltInChatPlugin
    {
        public override IDynamicLocaleKey HeaderKey { get; } = new DirectLocaleKey("Hidden");

        public override IDynamicLocaleKey DescriptionKey { get; } = new DirectLocaleKey("Hidden");

        public override bool IsVisible => false;

        public HiddenTestPlugin(string name, params string[] functionNames) : base(name)
        {
            var functions = functionNames.Select(functionName => new NativeChatFunction(
                    (Func<string>)(static () => string.Empty),
                    ChatFunctionPermissions.AllAccess,
                    functionName: functionName))
                .ToArray();
            _functionsSource.Edit(list => list.AddRange(functions));
        }
    }

    private sealed class TestPlugin : BuiltInChatPlugin
    {
        public override IDynamicLocaleKey HeaderKey { get; } = new DirectLocaleKey("Test");

        public override IDynamicLocaleKey DescriptionKey { get; } = new DirectLocaleKey("Test");

        public override bool IsDefaultEnabled { get; }

        public TestPlugin(string name, bool isDefaultEnabled, params string[] functionNames) : base(name)
        {
            IsDefaultEnabled = isDefaultEnabled;
            var functions = functionNames.Select(functionName => new NativeChatFunction(
                    (Func<string>)(static () => string.Empty),
                    ChatFunctionPermissions.AllAccess,
                    functionName: functionName))
                .ToArray();
            _functionsSource.Edit(list => list.AddRange(functions));
        }
    }
}
