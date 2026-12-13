using System.Diagnostics;
using Everywhere.Interop;
using Everywhere.Windows.Interop;

namespace Everywhere.Windows.Tests.Interop;

[Platform("Win")]
public sealed class InstallationIdentityTests
{
    [Test]
    public void IsScoopInstallation_WithModernScoopMetadata_ReturnsTrueForDirectAndJunctionPaths()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"everywhere-scoop-modern-{Guid.NewGuid():N}");
        var versionDir = Path.Combine(tempRoot, "0.9.0");
        var currentDir = Path.Combine(tempRoot, "current");
        Directory.CreateDirectory(versionDir);

        try
        {
            File.WriteAllText(
                Path.Combine(versionDir, "scoop-install.json"),
                """
                {
                    "bucket": "extras",
                    "architecture": "64bit"
                }
                """);
            File.WriteAllText(Path.Combine(versionDir, "scoop-manifest.json"), "{}");
            CreateDirectoryJunction(currentDir, versionDir);

            var directExecutable = Path.Combine(versionDir, "Everywhere.exe");
            var junctionExecutable = Path.Combine(currentDir, "Everywhere.exe");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(InstallationIdentity.IsScoopInstallation(directExecutable), Is.True);
                Assert.That(InstallationIdentity.GetDistributionChannel(directExecutable), Is.EqualTo(DistributionChannels.Scoop));
                Assert.That(
                    InstallationIdentity.Resolve(directExecutable),
                    Is.EqualTo(new WindowsInstallationInfo(false, DistributionChannels.Scoop)));
                Assert.That(InstallationIdentity.IsScoopInstallation(junctionExecutable), Is.True);
                Assert.That(InstallationIdentity.GetDistributionChannel(junctionExecutable), Is.EqualTo(DistributionChannels.Scoop));
                Assert.That(
                    InstallationIdentity.Resolve(junctionExecutable),
                    Is.EqualTo(new WindowsInstallationInfo(false, DistributionChannels.Scoop)));
            }
        }
        finally
        {
            if (Directory.Exists(currentDir))
            {
                Directory.Delete(currentDir, recursive: false);
            }

            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Test]
    public void IsScoopInstallation_WithClassicScoopMetadata_ReturnsTrue()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"everywhere-scoop-classic-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            File.WriteAllText(
                Path.Combine(tempRoot, "install.json"),
                """
                {
                    "url": "https://example.invalid/everywhere.json",
                    "architecture": "64bit"
                }
                """);
            File.WriteAllText(Path.Combine(tempRoot, "manifest.json"), "{}");

            var executablePath = Path.Combine(tempRoot, "Everywhere.exe");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(InstallationIdentity.IsScoopInstallation(executablePath), Is.True);
                Assert.That(InstallationIdentity.GetDistributionChannel(executablePath), Is.EqualTo("scoop"));
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Test]
    public void IsScoopInstallation_WhenMetadataMissingOrIncomplete_ReturnsFalseAndPortableChannel()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"everywhere-scoop-invalid-{Guid.NewGuid():N}");
        var plainDir = Path.Combine(tempRoot, "plain");
        var missingManifestDir = Path.Combine(tempRoot, "no-manifest");
        var invalidJsonDir = Path.Combine(tempRoot, "invalid-json");
        var incompleteFieldsDir = Path.Combine(tempRoot, "incomplete");
        Directory.CreateDirectory(plainDir);
        Directory.CreateDirectory(missingManifestDir);
        Directory.CreateDirectory(invalidJsonDir);
        Directory.CreateDirectory(incompleteFieldsDir);

        try
        {
            File.WriteAllText(
                Path.Combine(missingManifestDir, "scoop-install.json"),
                """{"bucket":"extras","architecture":"64bit"}""");

            File.WriteAllText(Path.Combine(invalidJsonDir, "scoop-install.json"), "{invalid");
            File.WriteAllText(Path.Combine(invalidJsonDir, "scoop-manifest.json"), "{}");

            File.WriteAllText(
                Path.Combine(incompleteFieldsDir, "scoop-install.json"),
                """{"architecture":"64bit"}""");
            File.WriteAllText(Path.Combine(incompleteFieldsDir, "scoop-manifest.json"), "{}");

            foreach (var directory in new[] { plainDir, missingManifestDir, invalidJsonDir, incompleteFieldsDir })
            {
                var executablePath = Path.Combine(directory, "Everywhere.exe");
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(InstallationIdentity.IsScoopInstallation(executablePath), Is.False, directory);
                    Assert.That(InstallationIdentity.GetDistributionChannel(executablePath), Is.EqualTo(DistributionChannels.Portable), directory);
                    Assert.That(
                        InstallationIdentity.Resolve(executablePath),
                        Is.EqualTo(new WindowsInstallationInfo(false, DistributionChannels.Portable)),
                        directory);
                }
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    private static void CreateDirectoryJunction(string junctionDirectory, string targetDirectory)
    {
        using var process = Process.Start(
            new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                Arguments = $"/c mklink /J \"{junctionDirectory}\" \"{targetDirectory}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }) ?? throw new AssertionException("Failed to start cmd.exe to create directory junction.");

        process.WaitForExit(5000);
        if (process.ExitCode != 0)
        {
            throw new AssertionException(
                $"mklink /J failed with exit code {process.ExitCode}: {process.StandardError.ReadToEnd()}");
        }
    }
}
