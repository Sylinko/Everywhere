using System.Runtime.Loader;
using Everywhere.Modding.Packaging;

namespace Everywhere.Core.Tests.Modding;

/// <summary>
/// Verifies repository-level built-in index metadata for <c>everywhere.creator</c> embedded in the Windows host binary.
/// Runtime mod tests live in <c>Everywhere.Mods.Creator.Tests</c>.
/// </summary>
public sealed class CreatorModTests
{
    [Test]
    [Platform("Win")]
    public void BuiltInEmbeddedIndex_ExposesCreatorAsDevelopmentCategoryAndDisabledByDefault()
    {
        var repoRoot = FindRepositoryRoot();
        var configuration = DetectBuildConfiguration();
        var hostDll = LocateSingleFile(
            Path.Combine(repoRoot, "src", "Everywhere.Windows", "bin", configuration),
            "Everywhere.dll");
        if (hostDll is null)
        {
            Assert.Fail("Everywhere.Windows must be built before inspecting embedded built-in mod index.");
            return;
        }

        var alc = new AssemblyLoadContext("BuiltInIndexProbe", isCollectible: true);
        try
        {
            var assembly = alc.LoadFromAssemblyPath(hostDll);
            using var stream = assembly.GetManifestResourceStream("Everywhere.BuiltInMods/index.json");
            Assert.That(stream, Is.Not.Null, "Embedded built-in index.json resource was not found.");
            if (stream is null) return;

            var index = ModIndexFile.Read(stream);
            var creator = index.Mods.SingleOrDefault(static m => m.Id == "everywhere.creator");
            Assert.That(creator, Is.Not.Null);
            if (creator is null) return;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(creator.IsDefaultEnabled, Is.False);
                Assert.That(creator.Metadata.Category, Is.EqualTo("development"));
                Assert.That(creator.Versions, Is.Not.Empty);
            }
        }
        finally
        {
            alc.Unload();
        }
    }

    private static string FindRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "global.json")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Could not locate repository root.");
    }

    private static string DetectBuildConfiguration()
    {
#if DEBUG
        return "Debug";
#else
        return "Release";
#endif
    }

    private static string? LocateSingleFile(string rootDirectory, string searchPattern)
    {
        if (!Directory.Exists(rootDirectory))
        {
            return null;
        }

        return Directory.EnumerateFiles(rootDirectory, searchPattern, SearchOption.AllDirectories)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
    }
}
