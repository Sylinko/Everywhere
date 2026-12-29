using System.Text.Json;
using Avalonia.Headless.NUnit;
using Everywhere.AI;
using Everywhere.Chat;
using Everywhere.Chat.Permissions;
using Everywhere.Core.Tests.Chat;
using Everywhere.Storage;

namespace Everywhere.Core.Tests.Harness;

public sealed partial class QueueAndSteerTests
{
    [AvaloniaTest]
    public async Task QueuedApproval_AfterForegroundEnds_UsesOriginalSessionAndOnlyStartedPredecessors()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var plugin = new SteerTestPlugin(onConsentTool: async (_, execution, ct) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                execution.TryMoveToBackground();
                await release.Task.WaitAsync(ct);
            }

            return "done";
        });

        using var harness = new TestChatHarness(plugin, ToolApprovalMode.Auto);
        harness.Settings.SystemAssistant.ToolApproval = new AutoHybridAssistant();
        var root = harness.Root;
        harness.ConfigureHandler((number, request, _) =>
        {
            if (number == 1)
            {
                return Task.FromResult(CreateToolBatchSseResponse(
                    ("a", "consent_probe", """{"title":"First"}"""),
                    ("b", "consent_probe", """{"title":"Pending"}"""),
                    ("c", "consent_probe", """{"title":"Canceled"}"""),
                    ("d", "consent_probe", """{"title":"Last"}""")));
            }

            return Task.FromResult(IsReview(request) ? CreateApprovalDecisionSseResponse("allow") : CreateTextSseResponse("Noted."));
        });

        await harness.ChatService.SendMessageAsync(root, new UserChatMessage("Run in order", []), harness.Assistant);
        try
        {
            await WaitUntilAsync(() => !root.HasForegroundOperation && root.BackgroundJobs.ActiveJobs.Count == 4, TimeSpan.FromSeconds(10));
            harness.Assistant.Configuration.ModelId = "gemini-next";
            root.BackgroundJobs.ActiveJobs.Single(job => job.Label == "Canceled").RequestStop();
        }
        finally
        {
            release.TrySetResult();
        }

        await WaitUntilAsync(() => !root.IsBusy && root.CanChangeBranch, TimeSpan.FromSeconds(10));
        var reviews = harness.Requests.Where(IsReview).ToArray();
        Assert.That(reviews, Has.Length.EqualTo(3));
        await harness.ContextManager.FlushPendingChatAsync(root, CancellationToken.None);
        await using var reopened = await new ChatTurnStorage(harness.DbFactory).LoadContextAsync(root.Data.Metadata.Id);
        foreach (var turn in reopened.Data.SelectedTurns) await reopened.EnsureTurnLoadedAsync(turn);
        var unstarted = reopened.Data.SelectedNodes.Select(node => node.Message)
            .OfType<AssistantChatMessage>()
            .SelectMany(message => message.Items.OfType<AssistantChatMessageFunctionCallSpan>())
            .SelectMany(span => span.Items)
            .Where(message => message.IsUnstarted)
            .Select(message => message.Calls.Single().Id);

        using var assertions = Assert.EnterMultipleScope();
        Assert.That(calls, Is.EqualTo(3));
        Assert.That(unstarted, Is.EqualTo(new[] { "c" }));
        Assert.That(reviews.Select(request => request.GetProperty("model").GetString()), Is.All.EqualTo("gemini-test"));
        Assert.That(PriorTitles(reviews[1]), Is.EqualTo(new[] { "First" }));
        Assert.That(PriorTitles(reviews[2]), Is.EqualTo(new[] { "First", "Pending" }));

        static bool IsReview(JsonElement request) => request.GetProperty("input").ToString().Contains("EFFECTIVE_HISTORY", StringComparison.Ordinal);

        static string?[] PriorTitles(JsonElement request)
        {
            var input = request.GetProperty("input")[0].GetProperty("content")[0].GetProperty("text").GetString();
            using var json = JsonDocument.Parse(input ?? throw new AssertionException("Missing review input."));
            return json.RootElement.GetProperty("EFFECTIVE_HISTORY").EnumerateArray()
                .Where(entry => entry.GetProperty("Role").GetString() == "fact")
                .Select(entry => entry.GetProperty("Arguments").GetProperty("title").GetString())
                .ToArray();
        }
    }
}
