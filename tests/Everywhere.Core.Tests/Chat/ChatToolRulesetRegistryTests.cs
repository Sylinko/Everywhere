using Everywhere.AI;
using Everywhere.Chat;
using Everywhere.Chat.Plugins;
using Everywhere.I18N;
using Everywhere.Modding.Abstractions;
using Everywhere.StrategyEngine;
using NSubstitute;
using Tabler.Avalonia;

namespace Everywhere.Core.Tests.Chat;

[TestFixture]
public sealed class ChatToolRulesetRegistryTests
{
    [Test]
    public async Task BuildRulesets_RespectsBuiltInAndModPrecedence_WhilePreservingContextRestriction()
    {
        var registry = new ChatToolRulesetRegistry();
        var mcpA = new FakePluginKey("mcp.a");
        var mcpB = new FakePluginKey("mcp.b");
        var subagentPlugin = new FakePluginKey("builtin.subagent");

        var assistant = new CustomAssistant
        {
            ToolEnablementRulesets = new ObservableToolRulesets
            {
                [ToolSettingsKey.ForPlugin(mcpA)] = false,
                [ToolSettingsKey.ForPlugin(mcpB)] = true,
                [ToolSettingsKey.ForPlugin(subagentPlugin)] = true
            }
        };

        var strategy = new Strategy
        {
            Id = "test.strategy",
            NameKey = new DirectLocaleKey("Strategy"),
            ToolPatternRulesets = new ToolPatternRulesets
            {
                ["mcp.b"] = new ToolFunctionPatternRulesets { ["*"] = false }
            }
        };

        var chatData = new ChatData();
        var userNode = chatData.StartTurn(new UserStrategyChatMessage("run", [], strategy));
        var contextRestriction = new ToolPatternRulesets
        {
            ["builtin.subagent"] = new ToolFunctionPatternRulesets { ["*"] = false }
        };
        await using var root = new RootChatContext(chatData, null);
        var nested = new NestedChatContext(root, new ChatData(), contextRestriction, null);

        var modContext = CreateModContext("author.slash");
        await using var reg = registry.Register(
            modContext,
            _ => new ToolPatternRulesets
            {
                ["mcp.a"] = new ToolFunctionPatternRulesets { ["*"] = true },
                ["mcp.b"] = new ToolFunctionPatternRulesets { ["*"] = true },
                ["builtin.subagent"] = new ToolFunctionPatternRulesets { ["*"] = true }
            });

        var rulesets = registry.BuildRulesets(
            new ChatToolRulesetContext(new AdvancedAssistantConfiguration(), nested, userNode, assistant));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(rulesets.GetPluginRule(mcpA), Is.True, "Mod default contributor should override assistant rule.");
            Assert.That(rulesets.GetPluginRule(mcpB), Is.True, "Mod default contributor should override strategy rule.");
            Assert.That(rulesets.GetPluginRule(subagentPlugin), Is.False, "ContextRestriction must override mod default rules.");
        }
    }

    [Test]
    public async Task BuildRulesets_OrdersMultipleModContributorsByOrderAndSequence()
    {
        var registry = new ChatToolRulesetRegistry();
        var plugin = new FakePluginKey("mcp.target");
        var modContext = CreateModContext("author.order");
        var chatData = new ChatData();
        var userNode = chatData.StartTurn(new UserChatMessage("go", []));
        await using var root = new RootChatContext(chatData, null);
        var context = new ChatToolRulesetContext(new AdvancedAssistantConfiguration(), root, userNode, CustomAssistant: null);

        var highOrder = registry.Register(
            modContext,
            _ => new ToolPatternRulesets { ["mcp.target"] = new ToolFunctionPatternRulesets { ["*"] = false } },
            order: 50);
        await using var firstDefault = registry.Register(
            modContext,
            _ => new ToolPatternRulesets { ["mcp.target"] = new ToolFunctionPatternRulesets { ["*"] = true } },
            order: ChatToolRulesetOrder.Default);
        var secondDefault = registry.Register(
            modContext,
            _ => new ToolPatternRulesets { ["mcp.target"] = new ToolFunctionPatternRulesets { ["*"] = false } },
            order: ChatToolRulesetOrder.Default);

        var rulesets = registry.BuildRulesets(context);
        Assert.That(rulesets.GetPluginRule(plugin), Is.False);

        await highOrder.DisposeAsync();
        var afterHighOrderRemoved = registry.BuildRulesets(context);
        Assert.That(afterHighOrderRemoved.GetPluginRule(plugin), Is.False, "Second default contributor should override first default contributor.");

        await secondDefault.DisposeAsync();
        var afterSecondDefaultRemoved = registry.BuildRulesets(context);
        Assert.That(afterSecondDefaultRemoved.GetPluginRule(plugin), Is.True, "First default contributor should remain active.");
    }

    [Test]
    public async Task BuildRulesets_WithMcpModAttachments_FiltersOnlySelectedMcps()
    {
        var registry = new ChatToolRulesetRegistry();
        var modContext = CreateModContext("author.slash");
        await using var registration = registry.Register(
            modContext,
            context =>
            {
                var selected = context.UserMessage?.Attachments
                    .OfType<ModAttachment>()
                    .Where(item => item.TypeId == "author.slash:mcp")
                    .Select(item => item.DeduplicationKey)
                    .Where(key => !string.IsNullOrEmpty(key))
                    .ToHashSet(StringComparer.Ordinal);
                return selected is { Count: > 0 } ? new McpWhitelistRulesets(selected) : null;
            });

        var mcpSelected = new FakePluginKey("mcp.github");
        var mcpOther = new FakePluginKey("mcp.slack");
        var builtIn = new FakePluginKey("builtin.fs");

        var attachment = new ModAttachment(
            new DirectLocaleKey("GitHub MCP"),
            "author.slash:mcp",
            TablerIconKind.Hammer,
            deduplicationKey: "mcp.github");

        var chatData = new ChatData();
        var userNode = chatData.StartTurn(new UserChatMessage("check issues", [attachment]));
        await using var root = new RootChatContext(chatData, null);
        var rulesets = registry.BuildRulesets(
            new ChatToolRulesetContext(new AdvancedAssistantConfiguration(), root, userNode, CustomAssistant: null));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(rulesets.GetPluginRule(mcpSelected), Is.True);
            Assert.That(rulesets.GetPluginRule(mcpOther), Is.False);
            Assert.That(rulesets.GetPluginRule(builtIn), Is.Null);
        }
    }

    [Test]
    public async Task BuildRulesets_IsolatesThrowingContributor()
    {
        var registry = new ChatToolRulesetRegistry();
        var plugin = new FakePluginKey("mcp.safe");
        var modContext = CreateModContext("author.fault");
        await using var throwing = registry.Register(modContext, _ => throw new InvalidOperationException("boom"));
        await using var healthy = registry.Register(
            modContext,
            _ => new ToolPatternRulesets { ["mcp.safe"] = new ToolFunctionPatternRulesets { ["*"] = true } });

        var chatData = new ChatData();
        var userNode = chatData.StartTurn(new UserChatMessage("go", []));
        await using var root = new RootChatContext(chatData, null);

        var rulesets = registry.BuildRulesets(
            new ChatToolRulesetContext(new AdvancedAssistantConfiguration(), root, userNode, CustomAssistant: null));
        Assert.That(rulesets.GetPluginRule(plugin), Is.True);
    }

    [Test]
    public async Task Register_DisposeIsIdempotentAndStoppingSuppressesImmediately()
    {
        var registry = new ChatToolRulesetRegistry();
        using var stoppingCts = new CancellationTokenSource();
        var modContext = Substitute.For<IModContext>();
        modContext.ModId.Returns("author.lifecycle");
        modContext.Stopping.Returns(stoppingCts.Token);

        var plugin = new FakePluginKey("mcp.temp");
        var handle = registry.Register(
            modContext,
            _ => new ToolPatternRulesets { ["mcp.temp"] = new ToolFunctionPatternRulesets { ["*"] = true } });

        var chatData = new ChatData();
        var userNode = chatData.StartTurn(new UserChatMessage("go", []));
        await using var root = new RootChatContext(chatData, null);
        var context = new ChatToolRulesetContext(new AdvancedAssistantConfiguration(), root, userNode, CustomAssistant: null);

        Assert.That(registry.BuildRulesets(context).GetPluginRule(plugin), Is.True);

        await stoppingCts.CancelAsync();
        Assert.That(registry.BuildRulesets(context).GetPluginRule(plugin), Is.Null);

        await handle.DisposeAsync();
        await handle.DisposeAsync();
        Assert.That(registry.BuildRulesets(context).GetPluginRule(plugin), Is.Null);
    }

    private static IModContext CreateModContext(string modId)
    {
        var context = Substitute.For<IModContext>();
        context.ModId.Returns(modId);
        context.Stopping.Returns(CancellationToken.None);
        return context;
    }

    private sealed class FakePluginKey(string key) : IChatPluginKey
    {
        public string Key { get; } = key;
    }

    private sealed class McpWhitelistRulesets(HashSet<string?> selected) : IToolRulesets
    {
        public bool? GetPluginRule(IChatPluginKey plugin) =>
            plugin.Key.StartsWith("mcp.", StringComparison.Ordinal) ? selected.Contains(plugin.Key) : null;

        public bool? GetFunctionRule(IChatPluginKey plugin, ChatFunction function) => null;
    }
}
