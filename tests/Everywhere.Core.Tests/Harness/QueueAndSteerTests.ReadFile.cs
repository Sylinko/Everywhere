using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia.Headless.NUnit;
using Everywhere.Chat;
using Everywhere.Chat.Plugins.BuiltIn.FileSystem;
using Everywhere.Harness;
using Everywhere.Prompting;

namespace Everywhere.Core.Tests.Harness;

public sealed partial class QueueAndSteerTests
{
    [AvaloniaTest]
    public async Task ReadFile_WhenTwoLargeReadsShareABatch_ResumesAfterEachVisibleLineRange()
    {
        using var harness = new TestChatHarness(fileHandlers: [new TextFileHandler()]);
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.md");
        try
        {
            await File.WriteAllLinesAsync(path, Enumerable.Repeat("release notes", 2500));
            // The handler stops at its line limit for the first call and at EOF for the second.
            harness.ConfigureHandler((number, _, _) => Task.FromResult(number == 1
                ? CreateToolBatchSseResponse(
                    ("start", "read_file", JsonSerializer.Serialize(new { path })),
                    ("middle", "read_file", JsonSerializer.Serialize(new { path, offset = 1001 })))
                : CreateTextSseResponse("Done.")));

            await harness.ChatService.SendMessageAsync(harness.Root, new UserChatMessage("Read the release notes.", []), harness.Assistant);
            await WaitUntilAsync(() => !harness.Root.IsBusy, TimeSpan.FromSeconds(10));

            var results = harness.Requests[1].GetProperty("input").EnumerateArray()
                .Where(step => step.GetProperty("type").GetString() == "function_result")
                .ToArray();
            Assert.That(results, Has.Length.EqualTo(2));
            foreach (var result in results)
            {
                var page = result.GetProperty("result").GetString() ?? throw new AssertionException("Missing read_file result.");
                var first = result.GetProperty("call_id").GetString() == "start" ? 1 : 1001;
                var lines = Regex.Matches(page, @"(?m)^(\d+): release notes");
                Assert.That(TokenHelper.EstimateTokenCount(page), Is.LessThanOrEqualTo(ToolOutputWriter.DefaultMaxInlineTokens / 2));
                Assert.That(lines, Is.Not.Empty);
                Assert.That(lines.Select(match => int.Parse(match.Groups[1].Value)), Is.EqualTo(Enumerable.Range(first, lines.Count)));
                Assert.That(page, Does.Contain($"Continue with offset={first + lines.Count}."));
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task ReadFile_WhenALogLineHasNoWhitespace_ReturnsEveryCharacterAcrossPages(bool shouldBatch)
    {
        using var harness = new TestChatHarness(fileHandlers: [new TextFileHandler()]);
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.log");
        var line = string.Concat(Enumerable.Repeat("123456789🚀", 3300));
        // The two initial pages must cross the batch's elastic ceiling to exercise repagination.
        var shortLine = string.Concat(Enumerable.Repeat(" event", 2500));
        try
        {
            await File.WriteAllTextAsync(path, shouldBatch ? $"{line}\n{shortLine}" : line);
            harness.ConfigureHandler((number, request, _) =>
            {
                if (number == 1 && shouldBatch)
                {
                    // The shorter read leaves more than half the batch budget for the first
                    // fragment. Its final column must still join exactly with the next page.
                    return Task.FromResult(CreateToolBatchSseResponse(
                        ("short", "read_file", JsonSerializer.Serialize(new { path, offset = 2 })),
                        ("read-1", "read_file", JsonSerializer.Serialize(new { path, limit = 1 }))));
                }

                var column = 1;
                if (number > 1)
                {
                    var page = request.GetProperty("input").EnumerateArray().Last().GetProperty("result").GetString() ?? string.Empty;
                    var cursor = Regex.Match(page, @"Continue with offset=1, column=(\d+)\.");
                    if (!cursor.Success || number > 10) return Task.FromResult(CreateTextSseResponse("Done."));
                    column = int.Parse(cursor.Groups[1].Value);
                }

                var arguments = JsonSerializer.Serialize(new { path, column, limit = 1 });
                return Task.FromResult(CreateToolBatchSseResponse(($"read-{number}", "read_file", arguments)));
            });

            await harness.ChatService.SendMessageAsync(harness.Root, new UserChatMessage("Read the log.", []), harness.Assistant);
            await WaitUntilAsync(() => !harness.Root.IsBusy, TimeSpan.FromSeconds(10));

            var reconstructed = new StringBuilder();
            Assert.That(harness.Requests.Count, Is.GreaterThan(2));
            if (shouldBatch)
            {
                var pages = harness.Requests[1].GetProperty("input").EnumerateArray()
                    .Where(step => step.GetProperty("type").GetString() == "function_result")
                    .Select(step => step.GetProperty("result").GetString())
                    .ToArray();
                Assert.That(pages, Has.Length.EqualTo(2));
                using var assertions = Assert.EnterMultipleScope();
                Assert.That(pages[0], Does.Contain(shortLine));
                Assert.That(TokenHelper.EstimateTokenCount(pages[1]), Is.GreaterThan(ToolOutputWriter.DefaultMaxInlineTokens / 2));
                Assert.That(pages.Sum(TokenHelper.EstimateTokenCount), Is.LessThanOrEqualTo(ToolOutputWriter.DefaultMaxInlineTokens));
            }

            foreach (var request in harness.Requests.Skip(1))
            {
                var page = request.GetProperty("input").EnumerateArray().Last().GetProperty("result").GetString() ?? string.Empty;
                Assert.That(TokenHelper.EstimateTokenCount(page), Is.LessThanOrEqualTo(ToolOutputWriter.DefaultMaxInlineTokens));
                var fragment = Regex.Match(page, @"(?m)^1: ([^\r\n]+)").Groups[1].Value;
                Assert.That(fragment, Is.Not.Empty);
                reconstructed.Append(fragment);
            }

            Assert.That(reconstructed.ToString(), Is.EqualTo(line));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
