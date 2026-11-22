using System.Text.RegularExpressions;
using Everywhere.AI;
using Everywhere.Chat.Plugins.BuiltIn.FileSystem;
using Everywhere.Common;
using Everywhere.Configuration;
using Everywhere.Skills;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Everywhere.Core.Tests.Skills;

public partial class BundledSkillsTests
{
    [Test]
    public void GetRoots_IncludesBundledEverywhereAndOfficeCliSkills()
    {
        var builtInRoot = SkillSource.GetRoots().FirstOrDefault(root => root.Root == SkillSourceRoot.BuiltIn);
        Assert.That(builtInRoot.DirectoryPath, Is.Not.Null.And.Not.Empty, "Expected built-in Assets/Skills directory root to exist.");
        var everywhereSkillPath = Path.Combine(builtInRoot.DirectoryPath, "everywhere", "SKILL.md");
        var everywhereModSkillPath = Path.Combine(builtInRoot.DirectoryPath, "everywhere-mod", "SKILL.md");
        var referencePath = Path.Combine(builtInRoot.DirectoryPath, "everywhere", "references", "ui-navigation-and-operations.md");
        var officeCliSkillPath = Path.Combine(builtInRoot.DirectoryPath, "OfficeCLI", "SKILL.md");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(builtInRoot.DirectoryPath, Is.EqualTo(RuntimeConstants.GetBundledAssetPath("Skills")));
            Assert.That(File.Exists(everywhereSkillPath), Is.True);
            Assert.That(File.Exists(everywhereModSkillPath), Is.True);
            Assert.That(File.Exists(referencePath), Is.True);
            Assert.That(File.Exists(officeCliSkillPath), Is.True);
        }

        var parsed = SkillParser.Parse(everywhereSkillPath, "everywhere", File.ReadAllText(everywhereSkillPath));
        Assert.That(parsed.Diagnostics, Is.Empty);
    }

    /// <summary>
    /// Protects the built-in default-enabled skill contract: bundled Everywhere and OfficeCLI skills,
    /// their physical prompt paths, and all documented reference files must load and read via local handlers.
    /// </summary>
    [Test]
    public async Task SkillManager_LoadsBundledEverywhereSkillAsDefaultEnabledAndReadableViaLocalFileHandler()
    {
        var builtInRoot = new SkillRoot(SkillSourceRoot.BuiltIn, "Built-in", RuntimeConstants.GetBundledAssetPath("Skills"));
        using var source = new SkillSource(Substitute.For<ILogger<SkillSource>>(), () => [builtInRoot]);
        var manager = new SkillManager(
            new PersistentState(new InMemoryKeyValueStorage()),
            source,
            Substitute.For<ILogger<SkillManager>>());

        await manager.RefreshAsync();

        var prompt = manager.GetPrompt(ToolCallStatus.Enabled);
        var everywhereSkillPath = Path.Combine(builtInRoot.DirectoryPath, "everywhere", "SKILL.md");
        var officeCliSkillPath = Path.Combine(builtInRoot.DirectoryPath, "OfficeCLI", "SKILL.md");
        var factory = new FileHandlerContextFactory([new TextFileHandler()]);
        var workingDirectory = Path.GetTempPath();
        var skillContext = await factory.CreateAsync(everywhereSkillPath, workingDirectory);
        var skillReadResult = await skillContext.Handler.ReadAsync(skillContext, 1, 2000, CancellationToken.None);
        var skillMarkdown = string.Join('\n', skillReadResult.Items.Select(static item => item.Content));

        var referenceMatches = ReferenceLinkRegex().Matches(skillMarkdown);
        var officeCliComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(manager.SourceGroups.Any(group => group.SourceRoot == SkillSourceRoot.BuiltIn), Is.False);
            Assert.That(prompt, Does.Contain("<name>everywhere</name>"));
            Assert.That(prompt, Does.Contain($"<file>{everywhereSkillPath}</file>"));
            Assert.That(prompt, Does.Contain("<name>officecli</name>"));
            Assert.That(prompt.Contains($"<file>{officeCliSkillPath}</file>", officeCliComparison), Is.True);
            Assert.That(prompt, Does.Not.Contain("skill://"));
            Assert.That(skillReadResult.HasMore, Is.False);
            Assert.That(referenceMatches, Is.Not.Empty);
        }

        var skillDirectory = Path.GetDirectoryName(everywhereSkillPath)
            ?? throw new AssertionException("Missing skill directory.");
        foreach (Match match in referenceMatches)
        {
            var relativePath = match.Groups["path"].Value;
            var referencePath = Path.GetFullPath(Path.Combine(skillDirectory, relativePath));
            var referenceContext = await factory.CreateAsync(referencePath, workingDirectory);
            var referenceRead = await referenceContext.Handler.ReadAsync(referenceContext, 1, 2000, CancellationToken.None);
            Assert.That(referenceRead.Items, Is.Not.Empty, $"Expected bundled skill reference '{relativePath}' to be non-empty.");
        }
    }

    [GeneratedRegex(@"\((?<path>references/[^)\s#]+\.md)(?:#[^)\s]*)?\)")]
    private static partial Regex ReferenceLinkRegex();
}
