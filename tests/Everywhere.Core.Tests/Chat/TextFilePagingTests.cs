using System.Text;
using System.Text.RegularExpressions;
using Everywhere.Chat.Plugins.BuiltIn;
using Everywhere.Chat.Plugins.BuiltIn.FileSystem;
using Everywhere.Configuration;
using Everywhere.Harness;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Everywhere.Core.Tests.Chat;

public sealed class TextFilePagingTests
{
    private const int CandidateLength = ToolOutputWriter.DefaultMaxInlineTokens * 4;

    [Test]
    public async Task ReadFile_WhenCrLfStraddlesBlocks_PreservesEmptyLinesAndLogicalOffsets()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.txt");
        try
        {
            // The leading LF and the final CR occupy the first and last slots of the 8 KiB block.
            var padding = new string('a', 8192 - 2);
            await File.WriteAllTextAsync(path, $"\n{padding}\r\n第三行🌍\rfourth\n\n");

            var first = await ReadPageAsync(path, 1, 2);
            var second = await ReadPageAsync(path, 3, 10);

            using var assertions = Assert.EnterMultipleScope();
            Assert.That(GetRows(first), Is.EqualTo(["1:", $"2: {padding}"]));
            Assert.That(first, Does.Contain("Continue with offset=3."));
            Assert.That(GetRows(second), Is.EqualTo(["3: 第三行🌍", "4: fourth", "5:"]));
            Assert.That(second, Does.Not.Contain("Continue with"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestCase("utf-8")]
    [TestCase("utf-16")]
    [TestCase("utf-16BE")]
    [TestCase("gb18030")]
    public async Task ReadFile_WhenCandidateSplitsASurrogatePair_PreservesLineAndUtf16OffsetsAcrossEncodings(string name)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.txt");
        try
        {
            var encoding = CodePagesEncodingProvider.Instance.GetEncoding(name) ?? Encoding.GetEncoding(name);
            // Repeated letters fit the token budget, so only the reader's character limit splits this line.
            const string start = "前🚀";
            var prefix = start + new string('a', CandidateLength - start.Length - 1);
            await File.WriteAllTextAsync(path, $"first\n{prefix}🚀尾部\r\nlast", encoding);

            var before = await ReadPageAsync(path, 1, 3);
            var after = await ReadPageAsync(path, 3, 1);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(GetRows(before), Is.EqualTo(["1: first"]));
                Assert.That(before, Does.Contain("Continue with offset=2."));
                Assert.That(before, Does.Not.Contain("lines total"));
                Assert.That(GetRows(after), Is.EqualTo(["3: last"]));
                Assert.That(after, Does.Contain("3 lines total"));
            }

            var first = await ReadPageAsync(path, 2, 2);
            var cursor = Regex.Match(first, @"Continue with offset=2, column=(\d+)\.");
            Assert.That(cursor.Success, Is.True);
            var column = int.Parse(cursor.Groups[1].Value);
            var second = await ReadPageAsync(path, 2, 2, column);

            using var assertions = Assert.EnterMultipleScope();
            Assert.That(GetRows(first), Is.EqualTo([$"2: {prefix}"]));
            Assert.That(column, Is.EqualTo(prefix.Length + 1));
            Assert.That(GetRows(second), Is.EqualTo(["2: 🚀尾部", "3: last"]));
            Assert.That(second, Does.Not.Contain("Continue with"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestCase(3)]
    [TestCase(5)]
    public async Task ReadFile_WhenColumnSplitsAPairOrExceedsTheLine_RejectsItWithoutReturningTheNextLine(int column)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.txt");
        try
        {
            await File.WriteAllTextAsync(path, "a🚀\r\nnext line");

            var page = await ReadPageAsync(path, 1, 2, column);

            using var assertions = Assert.EnterMultipleScope();
            Assert.That(page, Does.Contain($"Invalid column {column} at line 1"));
            Assert.That(page, Does.Not.Contain("next line"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestCase("", false)]
    [TestCase("\r\n", false)]
    [TestCase("\r\nnext", true)]
    public async Task ReadFile_WhenLineExactlyFillsCandidate_ContinuesOnlyAtANewLine(string suffix, bool hasNextLine)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.txt");
        try
        {
            var line = new string('a', CandidateLength);
            await File.WriteAllTextAsync(path, line + suffix);

            var page = await ReadPageAsync(path, 1, 1);

            Assert.That(GetRows(page), Is.EqualTo([$"1: {line}"]));
            if (hasNextLine)
            {
                Assert.That(page, Does.Contain("Continue with offset=2."));
            }
            else
            {
                Assert.That(page, Does.Not.Contain("Continue with"));
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static async Task<string> ReadPageAsync(string path, int offset, int limit, int column = 1)
    {
        using var plugin = new FileSystemPlugin(
            new Settings(Substitute.For<IServiceProvider>()),
            new FileHandlerContextFactory([new TextFileHandler()]),
            NullLogger<FileSystemPlugin>.Instance);
        var page = await plugin.ReadForApprovalAsync(path, Path.GetTempPath(), offset, limit, CancellationToken.None, column);
        return page.ToString();
    }

    private static IEnumerable<string> GetRows(string page)
    {
        return Regex.Matches(page, @"(?m)^\d+:[^\r\n]*").Select(match => match.Value.TrimEnd());
    }
}