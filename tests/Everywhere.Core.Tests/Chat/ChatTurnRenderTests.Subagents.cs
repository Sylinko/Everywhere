using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Everywhere.Chat;
using Everywhere.Chat.Plugins;
using Everywhere.Core.Tests.Statistics;
using Everywhere.I18N;
using Everywhere.Storage;
using Everywhere.Views;
using LiveMarkdown.Avalonia;
using Microsoft.EntityFrameworkCore;
using Tabler.Avalonia;

namespace Everywhere.Core.Tests.Chat;

partial class ChatTurnRenderTests
{
    [AvaloniaTest]
    public async Task SubagentSidebar_WhenMarkerOpensTheDrawer_UsesTheFirstSelectionAndReusesOnlyItsOwnViewport()
    {
        await using var root = new RootChatContext(new ChatData(), null);
        root.Data.StartTurn(new UserChatMessage("Review", []));
        var parent = root.Data.Append(new AssistantChatMessage());
        var first = root.CreateSubagent("Versions", parent.Id);
        var second = root.CreateSubagent("Links", parent.Id);
        AddCall(parent, first, "Check versions", "Versions match.");
        AddCall(parent, second, "Check links", "Links work.");
        var sidebar = new ChatSubagentSidebar { ChatContext = root };

        // A marker click can reach the newly created tab before the drawer attaches it.
        sidebar.OpenSubagent(first);
        var window = CreateWindow(sidebar, 340, 540);
        try
        {
            window.Show();
            await WaitForViewportAsync(window, () => VisibleText(sidebar).Contains("Versions match."));
            var history = sidebar.GetVisualDescendants().OfType<ChatMessageItemsControl>().Single();
            sidebar.OpenSubagent(first);
            Assert.That(sidebar.GetVisualDescendants().OfType<ChatMessageItemsControl>().Single(), Is.SameAs(history));

            sidebar.OpenSubagent(second);
            await WaitForViewportAsync(window, () => VisibleText(sidebar).Contains("Links work."));
            Assert.That(VisibleText(sidebar), Does.Not.Contain("Versions match."));
            Assert.That(sidebar.GetVisualDescendants().OfType<ChatMessageItemsControl>().Single(), Is.Not.SameAs(history));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task SubagentSidebar_WhenParentBranchChanges_OnlyShowsReachableHistoryWithoutMovingTheChild()
    {
        using var files = ChatTestDatabase.Create();
        var storage = new ChatTurnStorage(files.Factory);
        await using var root = new RootChatContext(new ChatData(), storage);
        root.Data.StartTurn(new UserChatMessage("Plan the release", []));
        var common = root.Data.Append(new AssistantChatMessage());
        var agent = root.CreateSubagent("Review the release notes", common.Id);
        AddCall(common, agent, "Check version numbers", "The versions match.");
        var fork = root.Data.StartTurn(new UserChatMessage("Check the links too", []));
        var latest = root.Data.Append(new AssistantChatMessage());
        AddCall(latest, agent, "Check the links", "All links work.");
        var other = root.CreateSubagent("Compare API changes", latest.Id);
        AddCall(latest, other, "Check API changes", "No changes.");
        await storage.SaveDataAsync(root.Data);

        await using var cold = await storage.LoadContextAsync(root.Data.Metadata.Id);
        var child = cold.GetSubagent(agent.Data.Metadata.Id);
        var endpoint = child.Data.SelectedNodes[^1];
        var sidebar = new ChatSubagentSidebar { ChatContext = cold };
        var window = CreateWindow(sidebar, 340, 540);
        try
        {
            window.Show();
            SettleLayout(window);
            var list = sidebar.FindControl<ItemsControl>("Agents") ?? throw new AssertionException("Missing agent list.");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(list.Items, Has.Count.EqualTo(2));
                Assert.That(cold.Data.SelectedNodes.Skip(1).Any(node => node.IsMessageLoaded), Is.False);
                Assert.That(child.Data.SelectedNodes.Skip(1).Any(node => node.IsMessageLoaded), Is.False);
            }
            SaveRender(window, "subagent-list.png");

            var open = list.GetVisualDescendants().OfType<Button>().Single(button =>
                button.DataContext == child && button.IsEffectivelyVisible);
            open.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForViewportAsync(window, () => VisibleText(sidebar).Contains("All links work."));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(VisibleText(sidebar), Does.Contain("The versions match."));
                Assert.That(cold.GetSubagent(other.Data.Metadata.Id).Data.SelectedNodes[^1].IsMessageLoaded, Is.False);
            }
            SaveRender(window, "subagent-thread.png");

            var parent = cold.Data.FindNode(common.Id) ?? throw new AssertionException("Missing parent.");
            Assert.That(await cold.SelectChildAsync(parent, null), Is.True);
            await WaitForViewportAsync(window, () => VisibleText(sidebar).SequenceEqual(["Check version numbers", "The versions match."]));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(list.Items, Is.EqualTo([child]));
                Assert.That(child.Data.SelectedNodes[^1], Is.SameAs(endpoint));
                Assert.That(child.Data.PersistenceDirtyState.HasChanges, Is.False);
            }
            Assert.That(await cold.SelectChildAsync(parent, cold.Data.FindNode(fork.Id)), Is.True);
            await WaitForViewportAsync(window, () => VisibleText(sidebar).Contains("All links work."));

            sidebar.ChatContext = root;
            SettleLayout(window);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(list.Items, Does.Not.Contain(child));
                Assert.That(sidebar.GetVisualDescendants().OfType<ChatMessageItemsControl>(), Is.Empty);
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task SubagentSidebar_WhenTheSelectedTurnBodyIsUnreadable_ShowsAnErrorInsteadOfThePreviousReply(bool shouldOpenBeforeSwitch)
    {
        using var files = ChatTestDatabase.Create();
        var storage = new ChatTurnStorage(files.Factory);
        await using var root = new RootChatContext(new ChatData(), storage);
        root.Data.StartTurn(new UserChatMessage("Plan the release", []));
        var common = root.Data.Append(new AssistantChatMessage());
        var agent = root.CreateSubagent("Review the release notes", common.Id);
        AddCall(common, agent, "Check version numbers", "The versions match.");
        var brokenBranch = root.Data.StartTurn(new UserChatMessage("Check the links", []));
        var brokenTurn = AddCall(root.Data.Append(new AssistantChatMessage()), agent, "Check links", "All links work.");
        var validBranch = root.Data.CreateBranchOn(brokenBranch, new UserChatMessage("Check dates", []));
        AddCall(root.Data.Append(new AssistantChatMessage()), agent, "Check dates", "Dates match.", brokenTurn);
        await storage.SaveDataAsync(root.Data);
        await using (var db = await files.Factory.CreateDbContextAsync())
        {
            // Keep the parent references and child topology intact. Only the window's body read should fail.
            var row = await db.Nodes.SingleAsync(node => node.Id == brokenTurn.Id);
            row.Payload = [0xc1];
            await db.SaveChangesAsync();
        }

        await using var cold = await storage.LoadContextAsync(root.Data.Metadata.Id);
        var sidebar = new ChatSubagentSidebar { ChatContext = cold };
        var window = CreateWindow(sidebar, 340, 540);
        try
        {
            window.Show();
            SettleLayout(window);
            var list = sidebar.FindControl<ItemsControl>("Agents") ?? throw new AssertionException("Missing agent list.");
            var open = list.GetVisualDescendants().OfType<Button>().Single(button => button.IsEffectivelyVisible);
            var error = sidebar.FindControl<TextBlock>("LoadFailed") ?? throw new AssertionException("Missing error label.");
            if (shouldOpenBeforeSwitch)
            {
                open.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitForViewportAsync(window, () => VisibleText(sidebar).Contains("Dates match."));
            }

            var parent = cold.Data.FindNode(common.Id) ?? throw new AssertionException("Missing parent.");
            Assert.That(await cold.SelectChildAsync(parent, cold.Data.FindNode(brokenBranch.Id)), Is.True);
            if (!shouldOpenBeforeSwitch) open.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForViewportAsync(window, () => error.IsEffectivelyVisible);
            Assert.That(sidebar.GetVisualDescendants().OfType<ChatMessageItemsControl>(), Is.Empty);
            SaveRender(window, "subagent-load-failed.png");

            Assert.That(await cold.SelectChildAsync(parent, cold.Data.FindNode(validBranch.Id)), Is.True);
            await WaitForViewportAsync(window, () => VisibleText(sidebar).Contains("Dates match."));
            Assert.That(error.IsEffectivelyVisible, Is.False);
        }
        finally
        {
            window.Close();
        }
    }

    private static IEnumerable<string?> VisibleText(ChatSubagentSidebar sidebar)
    {
        return sidebar.GetVisualDescendants().OfType<MarkdownTextBlock>()
            .Where(text => text is { IsEffectivelyVisible: true, Bounds.Height: > 0 } &&
                text.GetVisualAncestors().All(visual => visual.Opacity >= 0.999))
            .Select(text => text.ActualText);
    }

    private static ChatMessageNode AddCall(
        ChatMessageNode parent,
        NestedChatContext agent,
        string task,
        string output,
        ChatMessageNode? sibling = null)
    {
        var prompt = new UserChatMessage(task, []);
        var turn = sibling is null ? agent.Data.StartTurn(prompt) : agent.Data.CreateBranchOn(sibling, prompt);
        var answer = new AssistantChatMessage { FinishedAt = DateTimeOffset.UtcNow };
        answer.AddSpan(new AssistantChatMessageTextSpan(output) { FinishedAt = DateTimeOffset.UtcNow });
        agent.Data.Append(answer);
        var call = new FunctionCallChatMessage(TablerIconKind.Robot, new DirectLocaleKey(task));
        call.DisplaySink.AppendBlock(new ChatPluginSubagentReferenceBlock(agent.Data.Metadata.Id, turn.Id));
        var assistant = (AssistantChatMessage)parent.Message;
        assistant.AddSpan(new AssistantChatMessageFunctionCallSpan(call) { FinishedAt = DateTimeOffset.UtcNow });
        return turn;
    }
}
