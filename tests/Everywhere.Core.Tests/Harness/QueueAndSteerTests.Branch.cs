using Avalonia.Headless.NUnit;
using Everywhere.Chat;

namespace Everywhere.Core.Tests.Harness;

public sealed partial class QueueAndSteerTests
{
    [AvaloniaTest]
    public async Task SelectChildAsync_WhenOnlyABackgroundJobIsRunning_KeepsTheWakeOnTheRetriedBranch()
    {
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var plugin = new SteerTestPlugin(onConsentTool: (_, execution, ct) =>
        {
            execution.TryMoveToBackground();
            return release.Task.WaitAsync(ct);
        });
        using var harness = new TestChatHarness(plugin);
        harness.ConfigureHandler((number, _, _) =>
        {
            return Task.FromResult(number switch
            {
                1 => CreateTextSseResponse("Original answer."),
                2 => CreateToolBatchSseResponse(("retry-probe", "consent_probe", "{}")),
                3 => CreateTextSseResponse("Checking in the background."),
                _ => CreateTextSseResponse("Updated answer.")
            });
        });

        var root = harness.Root;
        await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Check the result.", []), harness.Assistant);
        await WaitUntilAsync(() => !root.IsBusy, TimeSpan.FromSeconds(5));
        var turn = root.Data.SelectedTurns.Single();
        var original = turn.SelectedNodes.Single(node => node.Message is AssistantChatMessage);

        harness.ChatService.Retry(root, original);
        try
        {
            await WaitUntilAsync(
                () => root.BackgroundJobs.HasActiveJobs && !root.HasForegroundOperation,
                TimeSpan.FromSeconds(5));
            var retry = turn.SelectedNodes.First(node => node.Message is AssistantChatMessage);

            // A wake appends to the selected tail even after the foreground operation has ended.
            Assert.That(root.CanChangeBranch, Is.False);
            Assert.That(await root.SelectChildAsync(turn.UserNode, original), Is.False);
            var edit = new UserChatMessage("Change the request.", []);
            Assert.That(await harness.ChatService.EditAsync(root, turn.UserNode, edit), Is.False);
            harness.ChatService.Retry(root, retry);
            Assert.That(root.Data.GetCurrentChild(turn.UserNode), Is.SameAs(retry));
        }
        finally
        {
            release.TrySetResult("Confirmed.");
        }

        await WaitUntilAsync(
            () => !root.IsBusy && turn.SelectedNodes.Any(node => node.Message is BackgroundJobNotificationChatMessage),
            TimeSpan.FromSeconds(5));
        var notification = turn.SelectedNodes
            .Select(node => node.Message)
            .OfType<BackgroundJobNotificationChatMessage>()
            .Single();
        Assert.That(notification.Output, Is.EqualTo("Confirmed."));
        Assert.That(turn.UserNode.ChoiceCount, Is.EqualTo(2));
        Assert.That(turn.SelectedNodes[^1].Message.ToString(), Is.EqualTo("Updated answer."));
        Assert.That(root.CanChangeBranch, Is.True);
        Assert.That(await root.SelectChildAsync(turn.UserNode, original), Is.True);
        Assert.That(turn.SelectedNodes[^1], Is.SameAs(original));
    }
}