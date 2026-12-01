using Everywhere.Common;

namespace Everywhere.Abstractions.Tests.Common;

[TestFixture]
public sealed class RuntimeConstantsTests
{
    [Test]
    public void EnsureSessionFolderPath_ValidCategoryAndSessionId_CreatesExpectedDirectoryUnderUserFolder()
    {
        var path = RuntimeConstants.EnsureSessionFolderPath("mod-dev-host", "session-123");
        var expected = Path.GetFullPath(Path.Combine(RuntimeConstants.UserFolderPath, "sessions", "mod-dev-host", "session-123"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(path, Is.EqualTo(expected));
            Assert.That(Directory.Exists(path), Is.True);
        }
    }

    [TestCase("")]
    [TestCase("   ")]
    [TestCase(".")]
    [TestCase("..")]
    [TestCase("a/b")]
    [TestCase(@"a\b")]
    public void EnsureSessionFolderPath_InvalidSegment_ThrowsArgumentException(string invalidSegment)
    {
        Assert.That(
            () => RuntimeConstants.EnsureSessionFolderPath("mod-dev-host", invalidSegment),
            Throws.InstanceOf<ArgumentException>());
        Assert.That(
            () => RuntimeConstants.EnsureSessionFolderPath(invalidSegment, "session-123"),
            Throws.InstanceOf<ArgumentException>());
    }

    [Test]
    public void GetBundledAssetPath_ResolvesUnderBaseDirectoryAssetsInNonBundleEnvironment()
    {
        var expectedAssetsFolder = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "Assets"));
        var skillsPath = RuntimeConstants.GetBundledAssetPath("Skills");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(RuntimeConstants.BundledAssetsFolderPath, Is.EqualTo(expectedAssetsFolder));
            Assert.That(skillsPath, Is.EqualTo(Path.Combine(expectedAssetsFolder, "Skills")));
        }
    }
}
