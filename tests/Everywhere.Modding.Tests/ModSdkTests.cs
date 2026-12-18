using System.Diagnostics;
using System.IO.Compression;
using System.Security;
using System.Text.Json;
using System.Xml.Linq;
using Everywhere.Modding.Abstractions;
using Everywhere.Modding.Packaging;

namespace Everywhere.Modding.Tests;

/// <summary>
/// Builds real author projects through SDK imports and checks their generated distribution artifacts.
/// </summary>
public sealed class ModSdkTests
{
    private string _root = "";
    private string _repository = "";
    private string _configuration = "";

    /// <summary>
    /// Creates an independent author workspace outside the repository's build property inheritance.
    /// </summary>
    [SetUp]
    public void SetUp()
    {
        var tempRoot = ResolveCanonicalDirectoryPath(Path.GetTempPath());
        _root = Path.Combine(tempRoot, "Everywhere.Modding.Sdk.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent?.Name
            ?? throw new AssertionException("Cannot identify the test build configuration.");
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (!File.Exists(Path.Combine(directory.FullName, "Everywhere.slnx")))
        {
            directory = directory.Parent ?? throw new AssertionException("Cannot locate the repository.");
        }

        _repository = directory.FullName;
    }

    /// <summary>
    /// Deletes only the independent author workspace owned by this test.
    /// </summary>
    [TearDown]
    public void TearDown() => Directory.Delete(_root, recursive: true);

    /// <summary>
    /// Both compilation paths honor standard NuGet Pack/PackagePath semantics and exclude host assemblies and opt-out files.
    /// Source references must also keep command-line mod identity and output paths out of the host build.
    /// </summary>
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task Pack_HostImport_PreservesPresentationAndExcludesHostFiles(bool isSourceImport, bool hasImplementationReference)
    {
        var hostProject = Path.Combine(_repository, "tests", "Everywhere.Modding.Tests", "Fixtures", "Host", "ModFixture.Host.csproj");
        var sdk = Path.Combine(_repository, "src", "Everywhere.Modding.Sdk");
        var tools = Path.Combine(sdk, "bin", _configuration, "net11.0");
        Assert.That(File.Exists(Path.Combine(tools, "NuGet.Frameworks.dll")), Is.True, "SDK tools directory must include NuGet.Frameworks.dll.");

        var exported = await RunAsync(
            _repository,
            "msbuild",
            hostProject,
            "-target:EverywhereExportModHost",
            "-property:Configuration=" + _configuration,
            "-getTargetResult:EverywhereExportModHost",
            "-nologo",
            "-verbosity:quiet");
        Assert.That(exported.ExitCode, Is.Zero, exported.Output);
        using var export = JsonDocument.Parse(exported.Output);
        var descriptor = export.RootElement.GetProperty("TargetResults")
            .GetProperty("EverywhereExportModHost")
            .GetProperty("Items")[0]
            .GetProperty("Identity")
            .GetString();
        var hostDirectory = Path.GetDirectoryName(descriptor) ?? throw new AssertionException("Missing host export directory.");
        var host = isSourceImport ? hostProject : hostDirectory;
        var project = $"""
                       <Project>
                         <Import Project="{Escape(Path.Combine(sdk, "Sdk", "Sdk.props"))}" />
                         <PropertyGroup>
                           <ImplicitUsings>enable</ImplicitUsings>
                           <Nullable>enable</Nullable>
                           <EverywhereHost>{Escape(host)}</EverywhereHost>
                           <EverywhereModToolsDirectory>{Escape(tools)}</EverywhereModToolsDirectory>
                           <EverywhereModId>fixture.sdk</EverywhereModId>
                           <EverywhereModEntryType>SdkFixture.Entry</EverywhereModEntryType>
                           <EverywhereHostVersion>{(hasImplementationReference ? "[0.9.0,0.10.0)" : "")}</EverywhereHostVersion>
                         </PropertyGroup>
                         <ItemGroup>
                           <EverywhereModLocalization Include="EN" Name="{(hasImplementationReference ? "Tools &amp; Search" : "")}" Description="A &amp; B | C; &quot;quoted&quot; &apos;text&apos; it&apos;s (fine)&#10;Second line" />
                           <EverywhereModLocalization Include="zh-Hans" Description="搜索本地文件" Readme="docs/中文指南.md" />
                           <Content Include="shared/中文指南.md" PackagePath="docs/中文指南.md" />
                           <Content Include="docs/images/example.txt" />
                           <Content Include="docs/sample.dll" />
                           <Content Include="local-debug.json" CopyToOutputDirectory="PreserveNewest" Pack="false" />
                           <None Update="README.draft.md" Pack="false" />
                           <Reference Include="ModFixture.B" HintPath="{Escape(Path.Combine(_repository, "tests", "Everywhere.Modding.Tests", "Fixtures", "B", "bin", _configuration, "net11.0", "ModFixture.B.dll"))}" />
                         </ItemGroup>
                         <Import Project="{Escape(Path.Combine(sdk, "Sdk", "Sdk.targets"))}" />
                         <Target Name="CorruptEntryForPackaging" AfterTargets="Build" Condition="'$(CorruptEntry)' == 'true'">
                           <WriteLinesToFile File="$(TargetPath)" Lines="truncated build output" Overwrite="true" />
                         </Target>
                       </Project>
                       """;
        await File.WriteAllTextAsync(Path.Combine(_root, "Mod.csproj"), project);
        Directory.CreateDirectory(Path.Combine(_root, "docs", "images"));
        Directory.CreateDirectory(Path.Combine(_root, "shared"));
        await File.WriteAllTextAsync(Path.Combine(_root, "README.md"), "# English");
        await File.WriteAllTextAsync(Path.Combine(_root, "README.zh-Hans.md"), "# Conventional Chinese");
        await File.WriteAllTextAsync(Path.Combine(_root, "README.draft.md"), "# Draft notes");
        await File.WriteAllTextAsync(Path.Combine(_root, "local-debug.json"), "{\"debug\":true}");
        await File.WriteAllTextAsync(Path.Combine(_root, "shared", "中文指南.md"), "# 中文\n![example](images/example.txt)");
        await File.WriteAllTextAsync(Path.Combine(_root, "docs", "images", "example.txt"), "attachment");
        await File.WriteAllTextAsync(Path.Combine(_root, "docs", "sample.dll"), "A documentation sample, not a loadable library.");
        await File.WriteAllTextAsync(Path.Combine(_root, "Strings.resx"), "<root><data name=\"Greeting\"><value>Hello</value></data></root>");
        await File.WriteAllTextAsync(Path.Combine(_root, "Strings.fr.resx"), "<root><data name=\"Greeting\"><value>Bonjour</value></data></root>");
        var body = hasImplementationReference ? "GC.KeepAlive(ModFixture.Host.HostApi.Name); GC.KeepAlive(new DiffPlex.Differ());" : "";
        await File.WriteAllTextAsync(
            Path.Combine(_root, "Entry.cs"),
            $$"""
              using Everywhere.Modding.Abstractions;
              namespace SdkFixture;
              public sealed class Entry : IMod
              {
                  public ValueTask InitializeAsync(IModContext context, CancellationToken cancellationToken)
                  {
                      {{body}}
                      return ValueTask.CompletedTask;
                  }
              }
              """);
        var outputDirectory = Path.Combine(_root, "mod-output");
        var result = await RunAsync(
            _root,
            "msbuild",
            "Mod.csproj",
            "-restore",
            "-target:EverywherePack",
            "-nologo",
            "-verbosity:minimal",
            "-property:Version=1.2.3",
            "-property:OutputPath=" + outputDirectory,
            "-property:EverywhereHost=" + host);
        Assert.That(result.ExitCode, Is.Zero, result.Output);
        var packageResult = result.Output.Split('\n')
            .Select(line => line.Trim())
            .Single(line => line.StartsWith("{\"code\":\"PackageCreated\"", StringComparison.Ordinal));
        using var packageDocument = JsonDocument.Parse(packageResult);
        Assert.That(packageDocument.RootElement.EnumerateObject().Select(property => property.Name), Is.EqualTo(new[] { "code", "path" }));
        Assert.That(
            packageDocument.RootElement.GetProperty("path").GetString(),
            Is.EqualTo(Path.Combine(outputDirectory, "fixture.sdk-1.2.3.zip")));

        var unpacked = Path.Combine(_root, "unpacked-main");
        await ZipFile.ExtractToDirectoryAsync(Path.Combine(outputDirectory, "fixture.sdk-1.2.3.zip"), unpacked);
        var parsedManifest = ModManifestFile.Read(unpacked);

        await using (var archive = await ZipFile.OpenReadAsync(Path.Combine(outputDirectory, "fixture.sdk-1.2.3.zip")))
        {
            Assert.That(archive.Entries.Select(entry => entry.FullName), Does.Contain("Mod.dll"));
            Assert.That(archive.Entries.Select(entry => entry.FullName), Does.Contain("fr/Mod.resources.dll"));
            Assert.That(archive.Entries.Select(entry => entry.FullName), Does.Contain("fr/ModFixture.B.resources.dll"));
            Assert.That(archive.Entries.Select(entry => entry.FullName), Does.Contain("docs/sample.dll"));
            Assert.That(archive.Entries.Select(entry => entry.FullName), Does.Contain("docs/中文指南.md"));
            Assert.That(archive.Entries.Select(entry => entry.FullName), Does.Contain("docs/images/example.txt"));
            Assert.That(archive.Entries.Select(entry => entry.FullName), Does.Not.Contain("Everywhere.Modding.Abstractions.dll"));
            Assert.That(archive.Entries.Select(entry => entry.FullName), Does.Not.Contain("Everywhere.Versioning.dll"));
            Assert.That(archive.Entries.Select(entry => entry.FullName), Does.Not.Contain("Everywhere.Modding.Packaging.dll"));
            Assert.That(archive.Entries.Select(entry => entry.FullName), Does.Not.Contain("ModFixture.Host.dll"));
            Assert.That(archive.Entries.Select(entry => entry.FullName), Does.Not.Contain("DiffPlex.dll"));
            Assert.That(archive.Entries.Select(entry => entry.FullName), Does.Not.Contain("host-content.txt"));
            Assert.That(archive.Entries.Select(entry => entry.FullName), Does.Not.Contain("Everywhere.Modding.Abstractions.pdb"));
            Assert.That(archive.Entries.Select(entry => entry.FullName), Does.Not.Contain("Everywhere.Modding.Abstractions.xml"));
            Assert.That(archive.Entries.Select(entry => entry.FullName), Does.Not.Contain("local-debug.json"));
            Assert.That(archive.Entries.Select(entry => entry.FullName), Does.Not.Contain("README.draft.md"));
            Assert.That(archive.GetEntry("README.md"), Is.Not.Null);
            Assert.That(archive.GetEntry("README.zh-Hans.md"), Is.Null);
        }

        Assert.That(File.Exists(Path.Combine(outputDirectory, "local-debug.json")), Is.True);

        using var importedHost = JsonDocument.Parse(
            await File.ReadAllTextAsync(
                Path.Combine(_root, "obj", "Debug", "net11.0", "everywhere-host-references.txt.host.json")));
        Assert.That(importedHost.RootElement.GetProperty("HostVersion").GetString(), Is.EqualTo("0.9.2"));
        Assert.That(File.Exists(Path.Combine(outputDirectory, "mod-host.json")), Is.False);

        var selectedEntry = ModPlatformSelector.Select(parsedManifest, "win-x64");
        Assert.Multiple(() =>
        {
            Assert.That(parsedManifest.Entry, Is.TypeOf<UniversalModEntry>());
            Assert.That(
                selectedEntry?.Assemblies,
                Does.Contain("ModFixture.B.dll").And.Contain("fr/ModFixture.B.resources.dll").And.Not.Contain("docs/sample.dll"));
            Assert.That(selectedEntry?.ModApiVersion, Is.EqualTo("[1.0.0,2.0.0-0)"));
            Assert.That(selectedEntry?.HostVersion, Is.EqualTo(hasImplementationReference ? "[0.9.0,0.10.0)" : null));
            Assert.That(File.Exists(Path.Combine(hostDirectory, "ModFixture.Host.xml")), Is.True);
            Assert.That(parsedManifest.Name.Count, Is.EqualTo(hasImplementationReference ? 1 : 0));
            if (hasImplementationReference) Assert.That(parsedManifest.Name["EN"], Is.EqualTo("Tools & Search"));
            Assert.That(parsedManifest.Description["ZH-HANS"], Is.EqualTo("搜索本地文件"));
            Assert.That(parsedManifest.Description["EN"], Is.EqualTo("A & B | C; \"quoted\" 'text' it's (fine)\nSecond line"));
            Assert.That(parsedManifest.Readme["EN"], Is.EqualTo("README.md"));
            Assert.That(parsedManifest.Readme["zh-hans"], Is.EqualTo("docs/中文指南.md"));
            Assert.That(parsedManifest.Readme.ContainsKey("draft"), Is.False);
            Assert.That(File.ReadAllText(Path.Combine(unpacked, parsedManifest.Readme["EN"])), Is.EqualTo("# English"));
        });

        if (!isSourceImport && !hasImplementationReference)
        {
            await File.WriteAllTextAsync(Path.Combine(_root, "README.en.md"), "# Other English");
            var ambiguous = await RunAsync(_root, "msbuild", "Mod.csproj", "-target:EverywherePack", "-nologo", "-verbosity:minimal");
            Assert.That(ambiguous.ExitCode, Is.Not.Zero);
            Assert.That(ambiguous.Output, Does.Contain("DuplicateTranslation"));

            await File.WriteAllTextAsync(
                Path.Combine(_root, "Mod.csproj"),
                project.Replace(
                    "Include=\"EN\" Name=",
                    "Include=\"EN\" Readme=\"README.en.md\" Name=",
                    StringComparison.Ordinal));
            var explicitReadme = await RunAsync(_root, "msbuild", "Mod.csproj", "-target:EverywherePack", "-nologo", "-verbosity:minimal");
            Assert.That(explicitReadme.ExitCode, Is.Zero, explicitReadme.Output);

            // A project with no localization declarations still packages its conventional READMEs (honoring Pack=false).
            File.Delete(Path.Combine(_root, "README.en.md"));
            var plainProject = XDocument.Parse(project);
            plainProject.Descendants("EverywhereModLocalization").Remove();
            await File.WriteAllTextAsync(Path.Combine(_root, "Mod.csproj"), plainProject.ToString());
            var plain = await RunAsync(_root, "msbuild", "Mod.csproj", "-target:EverywherePack", "-nologo", "-verbosity:minimal");
            Assert.That(plain.ExitCode, Is.Zero, plain.Output);
            var defaultArchive = Path.Combine(_root, "bin", "Debug", "net11.0", "fixture.sdk-1.0.0.zip");
            var plainDirectory = Path.Combine(_root, "plain");
            await ZipFile.ExtractToDirectoryAsync(defaultArchive, plainDirectory);
            var plainManifest = ModManifestFile.Read(plainDirectory);
            Assert.That(plainManifest.Name, Is.Empty);
            Assert.That(plainManifest.Description, Is.Empty);
            Assert.That(plainManifest.Readme.Keys, Is.EquivalentTo(new[] { "en", "zh-hans" }));

            // Explicitly mapping README.md to Chinese must not also infer an English mapping.
            plainProject.Root?.Add(
                new XElement(
                    "ItemGroup",
                    new XElement("EverywhereModLocalization", new XAttribute("Include", "zh-Hans"), new XAttribute("Readme", "README.md"))));
            await File.WriteAllTextAsync(Path.Combine(_root, "Mod.csproj"), plainProject.ToString());
            var remapped = await RunAsync(_root, "msbuild", "Mod.csproj", "-target:EverywherePack", "-nologo", "-verbosity:minimal");
            Assert.That(remapped.ExitCode, Is.Zero, remapped.Output);
            var remappedDirectory = Path.Combine(_root, "remapped");
            await ZipFile.ExtractToDirectoryAsync(defaultArchive, remappedDirectory);
            var remappedManifest = ModManifestFile.Read(remappedDirectory);
            Assert.That(remappedManifest.Name, Is.Empty);
            Assert.That(remappedManifest.Readme.Keys, Is.EquivalentTo(new[] { "zh-hans" }));
            Assert.That(remappedManifest.Readme["zh-hans"], Is.EqualTo("README.md"));

            // PackagePath can rename the same source file inside the package without creating an English translation.
            plainProject.Descendants("EverywhereModLocalization").Single().SetAttributeValue("Readme", "docs/guide.md");
            plainProject.Root?.Add(
                new XElement(
                    "ItemGroup",
                    new XElement(
                        "Content",
                        new XAttribute("Include", "README.md"),
                        new XAttribute("PackagePath", "docs/guide.md"))));
            await File.WriteAllTextAsync(Path.Combine(_root, "Mod.csproj"), plainProject.ToString());
            var linked = await RunAsync(_root, "msbuild", "Mod.csproj", "-target:EverywherePack", "-nologo", "-verbosity:minimal");
            Assert.That(linked.ExitCode, Is.Zero, linked.Output);
            var linkedDirectory = Path.Combine(_root, "linked");
            await ZipFile.ExtractToDirectoryAsync(defaultArchive, linkedDirectory);
            var linkedManifest = ModManifestFile.Read(linkedDirectory);
            Assert.That(linkedManifest.Readme.Keys, Is.EquivalentTo(new[] { "zh-hans" }));
            Assert.That(linkedManifest.Readme["zh-hans"], Is.EqualTo("docs/guide.md"));
            Assert.That(await File.ReadAllTextAsync(Path.Combine(linkedDirectory, "docs", "guide.md")), Is.EqualTo("# English"));

            // A damaged compiler output must fail as managed input, not become a passive package file.
            var damaged = await RunAsync(
                _root,
                "msbuild",
                "Mod.csproj",
                "-target:EverywherePack",
                "-property:CorruptEntry=true",
                "-nologo",
                "-verbosity:minimal");
            Assert.That(damaged.ExitCode, Is.Not.Zero);
            Assert.That(damaged.Output, Does.Contain("SdkOperationFailed"));
        }
    }

    /// <summary>
    /// A real SDK command and runtime compatibility helper agree on prerelease host ranges and exact API defaults.
    /// </summary>
    [Test]
    public async Task Pack_PrereleaseHostAndContract_AgreesWithCompatibility()
    {
        var tools = Path.Combine(_repository, "src", "Everywhere.Modding.Sdk", "bin", _configuration, "net11.0", "Everywhere.Modding.Sdk.dll");
        var references = Path.Combine(_root, "references.txt");
        var packDirectory = Path.Combine(_root, "pack-input");
        Directory.CreateDirectory(packDirectory);
        var archivePath = Path.Combine(_root, "mod.zip");
        var assembly = Path.Combine(AppContext.BaseDirectory, "fixtures", "ModFixture.B.dll");
        var contract = typeof(IMod).Assembly.Location;
        var host = new ModHostDescriptor
        {
            HostVersion = "0.9.0-canary.20261016.10",
            ModApiVersion = "1.1.0-preview.10",
            Framework = "net11.0",
            RuntimeIdentifier = "win-x64",
            EntryAssembly = "Host.dll"
        };
        await File.WriteAllLinesAsync(references, [contract]);
        await File.WriteAllLinesAsync(references + ".runtime.txt", [contract]);
        await File.WriteAllTextAsync(references + ".host.json", JsonSerializer.Serialize(host));
        await File.WriteAllTextAsync(Path.Combine(packDirectory, "payload.txt"), string.Empty);
        await WritePackPropertiesAsync(
            Path.Combine(packDirectory, "properties.txt"),
            assembly,
            references,
            "fixture.preview",
            "1.0.0-preview.2+commit",
            "ModFixture.Entry",
            "[0.9.0-canary.20261016.2,0.9.0)",
            archivePath);

        var result = await RunAsync(_root, tools, "pack", packDirectory);
        Assert.That(result.ExitCode, Is.Zero, result.Output);

        var directory = Path.Combine(_root, "unpacked");
        await ZipFile.ExtractToDirectoryAsync(archivePath, directory);
        var manifest = ModManifestFile.Read(directory);
        var entry = ModPlatformSelector.Select(manifest, host.RuntimeIdentifier);
        Assert.Multiple(() =>
        {
            Assert.That(entry, Is.Not.Null);
            Assert.That(entry?.ModApiVersion, Is.EqualTo("[1.1.0-preview.10]"));
            Assert.That(manifest.Version, Is.EqualTo("1.0.0-preview.2+commit"));
            Assert.That(entry?.HostVersion, Is.EqualTo("[0.9.0-canary.20261016.2,0.9.0)"));
            Assert.That(ModCompatibility.IsSatisfied(entry!.ModApiVersion, host.ModApiVersion), Is.True);
            Assert.That(ModCompatibility.IsSatisfied(entry.ModApiVersion, "1.1.0-preview.11"), Is.False);
            Assert.That(ModCompatibility.IsSatisfied(entry.HostVersion!, host.HostVersion), Is.True);
        });

        await WritePackPropertiesAsync(
            Path.Combine(packDirectory, "properties.txt"),
            assembly,
            references,
            "fixture.preview",
            "1.0.0-preview.2",
            "ModFixture.Entry",
            "[0.9.0,0.10.0)",
            Path.Combine(_root, "invalid.zip"));
        var invalid = await RunAsync(_root, tools, "pack", packDirectory);
        Assert.That(invalid.ExitCode, Is.Not.Zero);
        Assert.That(invalid.Output, Does.Contain("BuildHostOutsideRange"));
    }

    /// <summary>
    /// Unchanged pack inputs skip re-zipping and preserve archive timestamps, while changed inputs regenerate the package.
    /// </summary>
    [Test]
    public async Task Pack_WhenInputsAreUnchanged_PreservesArchiveAndRegeneratesOnChange()
    {
        var tools = Path.Combine(_repository, "src", "Everywhere.Modding.Sdk", "bin", _configuration, "net11.0", "Everywhere.Modding.Sdk.dll");
        var references = Path.Combine(_root, "references.txt");
        var packDirectory = Path.Combine(_root, "incremental-pack");
        Directory.CreateDirectory(packDirectory);
        var archivePath = Path.Combine(_root, "incremental.zip");
        var assembly = Path.Combine(AppContext.BaseDirectory, "fixtures", "ModFixture.B.dll");
        var readmePath = Path.Combine(_root, "README.md");
        await File.WriteAllTextAsync(readmePath, "# Initial");
        var contract = typeof(IMod).Assembly.Location;
        var host = new ModHostDescriptor
        {
            HostVersion = "0.9.0",
            ModApiVersion = "1.0.0",
            Framework = "net11.0",
            RuntimeIdentifier = "win-x64",
            EntryAssembly = "Host.dll"
        };
        await File.WriteAllLinesAsync(references, [contract]);
        await File.WriteAllLinesAsync(references + ".runtime.txt", [contract]);
        await File.WriteAllTextAsync(references + ".host.json", JsonSerializer.Serialize(host));
        await File.WriteAllTextAsync(Path.Combine(packDirectory, "payload.txt"), $"{readmePath}|README.md|pack-file||");
        await File.WriteAllTextAsync(Path.Combine(packDirectory, "readmes.txt"), "README.md");
        await WritePackPropertiesAsync(
            Path.Combine(packDirectory, "properties.txt"),
            assembly,
            references,
            "fixture.incremental",
            "1.0.0",
            "ModFixture.Entry",
            "[0.9.0,0.10.0)",
            archivePath);

        var first = await RunAsync(_root, tools, "pack", packDirectory);
        Assert.That(first.ExitCode, Is.Zero, first.Output);

        var preservedTimestamp = DateTime.UtcNow.AddDays(-10);
        File.SetLastWriteTimeUtc(archivePath, preservedTimestamp);
        var expectedTimestamp = File.GetLastWriteTimeUtc(archivePath);

        var second = await RunAsync(_root, tools, "pack", packDirectory);
        Assert.That(second.ExitCode, Is.Zero, second.Output);
        Assert.That(File.GetLastWriteTimeUtc(archivePath), Is.EqualTo(expectedTimestamp));

        await File.WriteAllTextAsync(readmePath, "# Updated content");
        File.SetLastWriteTimeUtc(readmePath, DateTime.UtcNow.AddMinutes(1));
        var third = await RunAsync(_root, tools, "pack", packDirectory);
        Assert.That(third.ExitCode, Is.Zero, third.Output);
        Assert.That(File.GetLastWriteTimeUtc(archivePath), Is.GreaterThan(expectedTimestamp));

        var unpacked = Path.Combine(_root, "incremental-unpacked");
        await ZipFile.ExtractToDirectoryAsync(archivePath, unpacked);
        Assert.That(await File.ReadAllTextAsync(Path.Combine(unpacked, "README.md")), Is.EqualTo("# Updated content"));
    }

    /// <summary>
    /// Universal mods can bundle multi-platform native files in runtimes/{rid}/native/, strip declared dependency assemblies,
    /// and generate signed static indexes across both layouts.
    /// </summary>
    [TestCase("directory")]
    [TestCase("release")]
    public async Task Pack_AuthorLicenseDependenciesAndBuildIndex_GeneratesSignedRepository(string layout)
    {
        var hostProject = Path.Combine(_repository, "tests", "Everywhere.Modding.Tests", "Fixtures", "Host", "ModFixture.Host.csproj");
        var sdk = Path.Combine(_repository, "src", "Everywhere.Modding.Sdk");
        var toolsDir = Path.Combine(sdk, "bin", _configuration, "net11.0");
        var tools = Path.Combine(toolsDir, "Everywhere.Modding.Sdk.dll");
        var exported = await RunAsync(
            _repository,
            "msbuild",
            hostProject,
            "-target:EverywhereExportModHost",
            "-property:Configuration=" + _configuration,
            "-getTargetResult:EverywhereExportModHost",
            "-nologo",
            "-verbosity:quiet");
        Assert.That(exported.ExitCode, Is.Zero, exported.Output);
        using var export = JsonDocument.Parse(exported.Output);
        var descriptor = export.RootElement.GetProperty("TargetResults")
            .GetProperty("EverywhereExportModHost")
            .GetProperty("Items")[0]
            .GetProperty("Identity")
            .GetString();
        var hostDirectory = Path.GetDirectoryName(descriptor) ?? throw new AssertionException("Missing host export directory.");

        Directory.CreateDirectory(Path.Combine(_root, "Assets"));
        Directory.CreateDirectory(Path.Combine(_root, "Licenses"));
        Directory.CreateDirectory(Path.Combine(_root, "native"));
        Directory.CreateDirectory(Path.Combine(_root, "extra"));
        Directory.CreateDirectory(Path.Combine(_root, "OtherCore"));

        await File.WriteAllTextAsync(Path.Combine(_root, "Assets", "icon.svg"), "<svg xmlns=\"http://www.w3.org/2000/svg\"/>");
        await File.WriteAllTextAsync(Path.Combine(_root, "LICENSE"), "Proprietary test license.");
        await File.WriteAllTextAsync(Path.Combine(_root, "Licenses", "DependencyA.txt"), "MIT dependency notice.");
        await File.WriteAllTextAsync(Path.Combine(_root, "native", "hook.dll"), "win-native");
        await File.WriteAllTextAsync(Path.Combine(_root, "native", "libhook.so.1"), "linux-native");
        await File.WriteAllTextAsync(Path.Combine(_root, "native", "custom_bridge.pyd"), "osx-native-extension");
        await File.WriteAllTextAsync(Path.Combine(_root, "extra", "manual.txt"), "manual content");
        await File.WriteAllTextAsync(Path.Combine(_root, "README.md"), "# Guide");

        await File.WriteAllTextAsync(
            Path.Combine(_root, "OtherCore", "Other.Core.csproj"),
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
                <GenerateDocumentationFile>true</GenerateDocumentationFile>
              </PropertyGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(
            Path.Combine(_root, "OtherCore", "CoreApi.cs"),
            "namespace Other.Core; public static class CoreApi { public static string Ping() => \"pong\"; }");

        await File.WriteAllTextAsync(
            Path.Combine(_root, "Entry.cs"),
            """
            using Everywhere.Modding.Abstractions;
            namespace SdkMetaFixture;
            public sealed class Entry : IMod
            {
                public ValueTask InitializeAsync(IModContext context, CancellationToken cancellationToken)
                {
                    GC.KeepAlive(ModFixture.Host.HostApi.Name);
                    GC.KeepAlive(Other.Core.CoreApi.Ping());
                    return ValueTask.CompletedTask;
                }
            }
            """);

        var extraAssembly = Path.Combine(AppContext.BaseDirectory, "fixtures", "ModFixture.B.dll");
        var project = $"""
                       <Project>
                         <Import Project="{Escape(Path.Combine(sdk, "Sdk", "Sdk.props"))}" />
                         <PropertyGroup>
                           <ImplicitUsings>enable</ImplicitUsings>
                           <Nullable>enable</Nullable>
                           <EverywhereHost>{Escape(hostDirectory)}</EverywhereHost>
                           <EverywhereModToolsDirectory>{Escape(toolsDir)}</EverywhereModToolsDirectory>
                           <EverywhereModId>fixture.meta</EverywhereModId>
                           <EverywhereModEntryType>SdkMetaFixture.Entry</EverywhereModEntryType>
                           <EverywhereHostVersion>[0.9.0,0.10.0)</EverywhereHostVersion>
                           <EverywhereModAuthor>O'Connor; Sons</EverywhereModAuthor>
                           <EverywhereModHomepage>https://example.com/fixture</EverywhereModHomepage>
                           <EverywhereModRepository>https://github.com/example/fixture?ref=main</EverywhereModRepository>
                           <EverywhereModRepositoryDirectory>mods/fixture</EverywhereModRepositoryDirectory>
                           <EverywhereModIcon>Assets/icon.svg</EverywhereModIcon>
                           <EverywhereModLicense>LicenseRef-TestProprietary</EverywhereModLicense>
                           <EverywhereModLicenseFile>LICENSE</EverywhereModLicenseFile>
                           <EverywhereModRequireLicenseAcceptance>true</EverywhereModRequireLicenseAcceptance>
                         </PropertyGroup>
                         <ItemGroup>
                           <ProjectReference Include="OtherCore/Other.Core.csproj" />
                           <Reference Include="ModFixture.B" HintPath="{Escape(extraAssembly)}" />
                           <EverywhereModLocalization Include="en" Name="Meta Fixture" Description="Fixture description" />
                           <EverywhereModDependency Include="other.core" Version="[1.0.0,2.0.0)" Optional="true" Assemblies="Other.Core;Other.Extra" />
                           <None Include="native/hook.dll" Pack="true" PackagePath="runtimes/win-x64/native/" />
                           <None Include="native/libhook.so.1" Pack="true" PackagePath="runtimes/linux-x64/native/" />
                           <None Include="native/custom_bridge.pyd" Pack="true" PackagePath="runtimes/osx-arm64/native/" />
                           <None Include="LICENSE" Pack="true" PackagePath="LICENSE" />
                           <None Include="Licenses/DependencyA.txt" Pack="true" PackagePath="Licenses/" />
                           <None Include="extra/manual.txt" Pack="true" PackagePath="Docs/manual.txt" />
                         </ItemGroup>
                         <Import Project="{Escape(Path.Combine(sdk, "Sdk", "Sdk.targets"))}" />
                       </Project>
                       """;
        await File.WriteAllTextAsync(Path.Combine(_root, "Mod.csproj"), project);

        var outputDirectory = Path.Combine(_root, "mod-output");
        var packResult = await RunAsync(
            _root,
            "msbuild",
            "Mod.csproj",
            "-restore",
            "-target:EverywherePack",
            "-nologo",
            "-verbosity:minimal",
            "-property:Version=1.0.0",
            "-property:OutputPath=" + outputDirectory);
        Assert.That(packResult.ExitCode, Is.Zero, packResult.Output);

        var packageZip = Path.Combine(outputDirectory, "fixture.meta-1.0.0.zip");
        var unpacked = Path.Combine(_root, "unpacked");
        await ZipFile.ExtractToDirectoryAsync(packageZip, unpacked);
        var manifest = ModManifestFile.Read(unpacked);

        Assert.Multiple(() =>
        {
            Assert.That(manifest.Author, Is.EqualTo("O'Connor; Sons"));
            Assert.That(manifest.Icon, Is.EqualTo("Assets/icon.svg"));
            Assert.That(manifest.Homepage, Is.EqualTo("https://example.com/fixture"));
            Assert.That(manifest.Repository?.Url, Is.EqualTo("https://github.com/example/fixture?ref=main"));
            Assert.That(manifest.Repository?.Directory, Is.EqualTo("mods/fixture"));
            Assert.That(manifest.License?.Spdx, Is.EqualTo("LicenseRef-TestProprietary"));
            Assert.That(manifest.License?.File, Is.EqualTo("LICENSE"));
            Assert.That(manifest.License?.IsAcceptanceRequired, Is.True);
            Assert.That(manifest.License?.ThirdPartyFiles, Is.EqualTo(["Licenses/DependencyA.txt"]));

            Assert.That(manifest.Entry, Is.TypeOf<UniversalModEntry>());
            var universal = (UniversalModEntry)manifest.Entry;
            Assert.That(universal.Assemblies, Does.Contain("ModFixture.B.dll"));
            Assert.That(universal.Assemblies, Does.Not.Contain("Other.Core.dll"));
            Assert.That(File.Exists(Path.Combine(unpacked, "Other.Core.dll")), Is.False);
            Assert.That(File.Exists(Path.Combine(unpacked, "Other.Core.pdb")), Is.False);
            Assert.That(File.Exists(Path.Combine(unpacked, "Other.Core.xml")), Is.False);

            Assert.That(File.Exists(Path.Combine(unpacked, "runtimes", "win-x64", "native", "hook.dll")), Is.True);
            Assert.That(File.Exists(Path.Combine(unpacked, "runtimes", "linux-x64", "native", "libhook.so.1")), Is.True);
            Assert.That(File.Exists(Path.Combine(unpacked, "runtimes", "osx-arm64", "native", "custom_bridge.pyd")), Is.True);
            Assert.That(File.Exists(Path.Combine(unpacked, "Docs", "manual.txt")), Is.True);

            var dependency = universal.Dependencies.Single();
            Assert.That(dependency.Id, Is.EqualTo("other.core"));
            Assert.That(dependency.Version, Is.EqualTo("[1.0.0,2.0.0)"));
            Assert.That(dependency.IsOptional, Is.True);
            Assert.That(dependency.Assemblies, Is.EqualTo(["Other.Core", "Other.Extra"]));
        });

        var keysDir = Path.Combine(_root, "keys");
        var privateKeyPath = Path.Combine(keysDir, "signing.pem");
        var publicKeyPath = Path.Combine(keysDir, "signing.pub");
        var keygenResult = await RunAsync(_root, tools, "keygen", privateKeyPath, publicKeyPath);
        Assert.That(keygenResult.ExitCode, Is.Zero, keygenResult.Output);

        var siteDir = Path.Combine(_root, "site");
        var indexPath = Path.Combine(siteDir, "index.json");
        var specPath = Path.Combine(_root, "index-spec.json");
        var specJson = $$"""
                         {
                           // Index build specification supports comments and trailing commas.
                           "format": 2,
                           "id": "fixture.repo",
                           "title": { "en": "Fixture Repo" },
                           "mirrors": ["https://gitee.com/example/fixture-mods/releases/download/index/index.json"],
                           "metadata": {
                             "categories": {
                               "utilities": { "title": { "en": "Utilities" } }
                             }
                           },
                           "layout": "{{layout}}",
                           "packages": [
                             {
                               "path": {{JsonSerializer.Serialize(packageZip)}},
                               "category": "utilities",
                               "keywords": ["sample"],
                               "isDefaultEnabled": true,
                               "channels": ["stable"],
                             }
                           ]
                         }
                         """;
        await File.WriteAllTextAsync(specPath, specJson);

        var buildIndexResult = await RunAsync(_root, tools, "build-index", specPath, indexPath, privateKeyPath);
        Assert.That(buildIndexResult.ExitCode, Is.Zero, buildIndexResult.Output);

        var index = ModIndexFile.Read(indexPath);
        var entry = index.Mods.Single();
        var version = entry.Versions.Single();
        var expectedPublicKey = await File.ReadAllTextAsync(publicKeyPath);

        Assert.Multiple(() =>
        {
            Assert.That(index.PublicKey, Is.EqualTo(expectedPublicKey));
            Assert.That(index.Signature, Does.StartWith(ModSignature.AlgorithmPrefix));
            Assert.That(ModSignature.VerifyIndex(index, expectedPublicKey), Is.True);
            Assert.That(entry.Id, Is.EqualTo("fixture.meta"));
            Assert.That(entry.Author, Is.EqualTo("O'Connor; Sons"));
            Assert.That(entry.License?.IsAcceptanceRequired, Is.True);
            Assert.That(entry.Channels["stable"], Is.EqualTo("1.0.0"));
            if (layout == "directory")
            {
                Assert.That(entry.Icon, Is.EqualTo("icons/fixture.meta.svg"));
                Assert.That(File.Exists(Path.Combine(siteDir, "icons", "fixture.meta.svg")), Is.True);
                Assert.That(version.Artifact.Url, Is.EqualTo("packages/fixture.meta/1.0.0/fixture.meta-1.0.0.zip"));
                Assert.That(File.Exists(Path.Combine(siteDir, "packages", "fixture.meta", "1.0.0", "fixture.meta-1.0.0.zip")), Is.True);
                Assert.That(version.LicenseUrl, Is.EqualTo("details/fixture.meta/1.0.0/LICENSE"));
                Assert.That(version.ThirdPartyLicenseUrls, Is.EqualTo(["details/fixture.meta/1.0.0/Licenses/DependencyA.txt"]));
                Assert.That(version.Readme["en"], Is.EqualTo("details/fixture.meta/1.0.0/README.md"));
            }
            else
            {
                Assert.That(entry.Icon, Is.EqualTo("../fixture.meta-1.0.0/icon.svg"));
                Assert.That(File.Exists(Path.Combine(siteDir, "release-assets", "fixture.meta-1.0.0", "icon.svg")), Is.True);
                Assert.That(version.Artifact.Url, Is.EqualTo("../fixture.meta-1.0.0/fixture.meta-1.0.0.zip"));
                Assert.That(version.Readme["en"], Is.EqualTo("../fixture.meta-1.0.0/readme.en.md"));
                Assert.That(
                    File.ReadAllText(Path.Combine(siteDir, "release-assets", "fixture.meta-1.0.0", "readme.en.md")),
                    Is.EqualTo("# Guide"));
                Assert.That(version.LicenseUrl, Is.EqualTo("../fixture.meta-1.0.0/license.txt"));
                Assert.That(
                    File.ReadAllText(Path.Combine(siteDir, "release-assets", "fixture.meta-1.0.0", "license.txt")),
                    Is.EqualTo("Proprietary test license."));
                Assert.That(version.ThirdPartyLicenseUrls, Is.EqualTo(["../fixture.meta-1.0.0/third-party-1.txt"]));
                Assert.That(
                    File.ReadAllText(Path.Combine(siteDir, "release-assets", "fixture.meta-1.0.0", "third-party-1.txt")),
                    Is.EqualTo("MIT dependency notice."));
            }
        });
    }

    /// <summary>
    /// RID builds normalize NuGet NativeCopyLocalItems into runtimes/{rid}/native/, while universal builds reject RID-specific managed DLLs.
    /// </summary>
    [Test]
    public async Task Pack_NativeCopyLocalAndRuntimeTargets_EnforcesNuGetRuntimeLayout()
    {
        var hostProject = Path.Combine(_repository, "tests", "Everywhere.Modding.Tests", "Fixtures", "Host", "ModFixture.Host.csproj");
        var sdk = Path.Combine(_repository, "src", "Everywhere.Modding.Sdk");
        var toolsDir = Path.Combine(sdk, "bin", _configuration, "net11.0");
        var exported = await RunAsync(
            _repository,
            "msbuild",
            hostProject,
            "-target:EverywhereExportModHost",
            "-property:Configuration=" + _configuration,
            "-getTargetResult:EverywhereExportModHost",
            "-nologo",
            "-verbosity:quiet");
        Assert.That(exported.ExitCode, Is.Zero, exported.Output);
        using var export = JsonDocument.Parse(exported.Output);
        var descriptor = export.RootElement.GetProperty("TargetResults")
            .GetProperty("EverywhereExportModHost")
            .GetProperty("Items")[0]
            .GetProperty("Identity")
            .GetString();
        var hostDirectory = Path.GetDirectoryName(descriptor) ?? throw new AssertionException("Missing host export directory.");

        Directory.CreateDirectory(Path.Combine(_root, "native"));
        await File.WriteAllTextAsync(Path.Combine(_root, "native", "nuget_native.dll"), "native-payload");
        await File.WriteAllTextAsync(
            Path.Combine(_root, "Entry.cs"),
            """
            using Everywhere.Modding.Abstractions;
            namespace RidLayoutFixture;
            public sealed class Entry : IMod
            {
                public ValueTask InitializeAsync(IModContext context, CancellationToken cancellationToken) => ValueTask.CompletedTask;
            }
            """);

        var ridProject = $"""
                          <Project>
                            <Import Project="{Escape(Path.Combine(sdk, "Sdk", "Sdk.props"))}" />
                            <PropertyGroup>
                              <ImplicitUsings>enable</ImplicitUsings>
                              <Nullable>enable</Nullable>
                              <RuntimeIdentifier>win-x64</RuntimeIdentifier>
                              <EverywhereHost>{Escape(hostDirectory)}</EverywhereHost>
                              <EverywhereModToolsDirectory>{Escape(toolsDir)}</EverywhereModToolsDirectory>
                              <EverywhereModId>fixture.rid</EverywhereModId>
                              <EverywhereModPlatform>win-x64</EverywhereModPlatform>
                              <EverywhereModEntryType>RidLayoutFixture.Entry</EverywhereModEntryType>
                            </PropertyGroup>
                            <Import Project="{Escape(Path.Combine(sdk, "Sdk", "Sdk.targets"))}" />
                            <Target Name="InjectNuGetNative" AfterTargets="Build" BeforeTargets="_EverywherePrepareStageInputs">
                              <ItemGroup>
                                <NativeCopyLocalItems Include="$(MSBuildProjectDirectory)/native/nuget_native.dll" CopyLocal="true" AssetType="native" />
                                <ReferenceCopyLocalPaths Include="$(MSBuildProjectDirectory)/native/nuget_native.dll" AssetType="native" />
                              </ItemGroup>
                            </Target>
                          </Project>
                          """;
        await File.WriteAllTextAsync(Path.Combine(_root, "Mod.csproj"), ridProject);

        var ridOutput = Path.Combine(_root, "rid-out");
        var ridResult = await RunAsync(
            _root,
            "msbuild",
            "Mod.csproj",
            "-restore",
            "-target:EverywherePack",
            "-nologo",
            "-verbosity:minimal",
            "-property:Version=1.0.0",
            "-property:OutputPath=" + ridOutput);
        Assert.That(ridResult.ExitCode, Is.Zero, ridResult.Output);

        await using (var archive = await ZipFile.OpenReadAsync(Path.Combine(ridOutput, "fixture.rid-1.0.0.zip")))
        {
            Assert.That(archive.Entries.Select(e => e.FullName), Does.Contain("runtimes/win-x64/native/nuget_native.dll"));
        }

        // Direct CLI check: platform-specific managed runtime targets require EverywhereModPlatform.
        var packDir = Path.Combine(_root, "managed-rid-pack");
        Directory.CreateDirectory(packDir);
        var assembly = Path.Combine(AppContext.BaseDirectory, "fixtures", "ModFixture.B.dll");
        var contract = typeof(IMod).Assembly.Location;
        var refs = Path.Combine(_root, "refs.txt");
        await File.WriteAllLinesAsync(refs, [contract]);
        await File.WriteAllLinesAsync(refs + ".runtime.txt", [contract]);
        await File.WriteAllTextAsync(
            refs + ".host.json",
            JsonSerializer.Serialize(
                new ModHostDescriptor
                {
                    HostVersion = "1.0.0",
                    ModApiVersion = "1.0.0",
                    Framework = "net11.0",
                    RuntimeIdentifier = "win-x64",
                    EntryAssembly = "Host.dll"
                }));
        await File.WriteAllTextAsync(
            Path.Combine(packDir, "payload.txt"),
            $"{assembly}|runtimes/win-x64/lib/net11.0/ModFixture.B.dll|runtime||");
        await WritePackPropertiesAsync(
            Path.Combine(packDir, "properties.txt"),
            assembly,
            refs,
            "fixture.universal",
            "1.0.0",
            "ModFixture.Entry",
            "",
            Path.Combine(_root, "universal-invalid.zip"));

        var tools = Path.Combine(toolsDir, "Everywhere.Modding.Sdk.dll");
        var invalidResult = await RunAsync(_root, tools, "pack", packDir);
        Assert.That(invalidResult.ExitCode, Is.Not.Zero);
        Assert.That(invalidResult.Output, Does.Contain("PlatformRequiredForManagedRuntimeTargets"));
    }

    private Task WritePackPropertiesAsync(
        string path,
        string assemblyPath,
        string referenceList,
        string modId,
        string version,
        string entryType,
        string hostRange,
        string outputPath
    )
    {
        return File.WriteAllLinesAsync(
            path,
            [
                $"AssemblyPath={assemblyPath}",
                $"ReferenceList={referenceList}",
                $"ModId={modId}",
                $"Version={version}",
                $"EntryType={entryType}",
                "Framework=net11.0",
                $"HostRange={hostRange}",
                "ApiRange=",
                "Platform=universal",
                $"OutputPath={outputPath}",
                $"ProjectDirectory={_root}"
            ]);
    }

    /// <summary>
    /// Verifies that a packed <c>Everywhere.Modding.Sdk</c> package compiles an offline standalone mod using bundled
    /// Avalonia XAML, CommunityToolkit.Mvvm, Configuration, and I18N generators without external NuGet access,
    /// and skips bundled Avalonia tasks/analyzers cleanly when an external Avalonia package is referenced.
    /// </summary>
    [Test]
    public async Task OfflinePackedSdk_CompilesXamlMvvmConfigAndI18N_WithoutExternalNuGet()
    {
        var feedDirectory = Path.Combine(_root, "sdk-feed");
        var sdkNuGetCache = Path.Combine(_root, "mod-nuget-cache");
        var sdkProject = Path.Combine(_repository, "src", "Everywhere.Modding.Sdk", "Everywhere.Modding.Sdk.csproj");
        Directory.CreateDirectory(feedDirectory);
        Directory.CreateDirectory(sdkNuGetCache);

        var packSdk = await RunAsync(
            _repository,
            "pack",
            sdkProject,
            "-c", _configuration,
            "-p:Version=1.0.0-test",
            "-o", feedDirectory,
            "--no-dependencies",
            "--disable-build-servers",
            "-p:UseSharedCompilation=false");
        Assert.That(packSdk.ExitCode, Is.Zero, packSdk.Output);

        var nupkgPath = Path.Combine(feedDirectory, "Everywhere.Modding.Sdk.1.0.0-test.nupkg");
        Assert.That(File.Exists(nupkgPath), Is.True, "Expected packed Everywhere.Modding.Sdk nupkg.");
        await using (var nupkgArchive = await ZipFile.OpenReadAsync(nupkgPath))
        {
            var entryNames = nupkgArchive.Entries.Select(static e => e.FullName.Replace('\\', '/')).ToArray();
            Assert.That(entryNames, Does.Contain("LICENSE"));
            Assert.That(entryNames, Does.Contain("THIRD-PARTY-NOTICES.txt"));
            Assert.That(entryNames, Does.Contain("Sdk/BundledAvalonia.targets"));
            Assert.That(entryNames, Does.Contain("Sdk/AvaloniaItemSchema.xaml"));
            Assert.That(entryNames, Does.Contain("Sdk/AvaloniaRules.Project.xml"));
            Assert.That(entryNames, Does.Contain("Sdk/BundledI18N.targets"));
            Assert.That(entryNames, Does.Contain("tools/net11.0/bundled/avalonia/Avalonia.Build.Tasks.dll"));
            Assert.That(entryNames, Does.Contain("tools/net11.0/bundled/avalonia/AvaloniaVersion.props"));
            Assert.That(entryNames, Does.Contain("tools/net11.0/bundled/analyzers/cs/Avalonia.Generators.dll"));
            Assert.That(entryNames, Does.Contain("tools/net11.0/bundled/analyzers/cs/CommunityToolkit.Mvvm.SourceGenerators.dll"));
            Assert.That(entryNames, Does.Contain("tools/net11.0/bundled/analyzers/cs/Everywhere.Configuration.SourceGenerator.dll"));
            Assert.That(entryNames, Does.Contain("tools/net11.0/bundled/analyzers/cs/Everywhere.I18N.SourceGenerator.dll"));
        }

        // Build a minimal self-contained host export containing Avalonia, Mvvm, Configuration, I18N, and Modding abstractions.
        var hostDir = Path.Combine(_root, "host");
        Directory.CreateDirectory(hostDir);
        var hostCsproj = Path.Combine(hostDir, "OfflineTestHost.csproj");
        // Reuse the SDK's actual restored package folders for the offline consumer.
        using var sdkAssets = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(_repository, "src", "Everywhere.Modding.Sdk", "obj", "project.assets.json")));
        var packageFolders = sdkAssets.RootElement.GetProperty("packageFolders").EnumerateObject().Select(property => property.Name).ToArray();
        var repoPackages = string.Join(";", packageFolders);
        var repoPackagesArgument = repoPackages.Replace(";", "%3B", StringComparison.Ordinal);
        var packageSources = string.Join(Environment.NewLine, packageFolders.Select((path, index) => $"<add key=\"cache-{index}\" value=\"{Escape(path)}\" />"));
        var avaloniaVersion = sdkAssets.RootElement.GetProperty("libraries").EnumerateObject()
            .Single(property => property.Name.StartsWith("Avalonia/", StringComparison.Ordinal)).Name["Avalonia/".Length..];
        await File.WriteAllTextAsync(
            Path.Combine(hostDir, "nuget.config"),
            $"""
            <configuration>
              <packageSources>
                <clear />
                {packageSources}
              </packageSources>
            </configuration>
            """);
        await File.WriteAllTextAsync(
            hostCsproj,
            $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
                <OutputType>Exe</OutputType>
                <Version>0.9.5</Version>
                <ImplicitUsings>enable</ImplicitUsings>
                <CopyLocalLockFileAssemblies>true</CopyLocalLockFileAssemblies>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Avalonia" Version="{avaloniaVersion}" />
                <PackageReference Include="CommunityToolkit.Mvvm" Version="8.4.2" />
                <ProjectReference Include="{Escape(Path.Combine(_repository, "src", "Everywhere.Modding.Abstractions", "Everywhere.Modding.Abstractions.csproj"))}" />
                <ProjectReference Include="{Escape(Path.Combine(_repository, "src", "Everywhere.Abstractions", "Everywhere.Abstractions.csproj"))}" />
                <ProjectReference Include="{Escape(Path.Combine(_repository, "src", "Everywhere.I18N.Abstractions", "Everywhere.I18N.Abstractions.csproj"))}" />
              </ItemGroup>
              <Import Project="{Escape(Path.Combine(_repository, "src", "Build.Modding.Hosting.targets"))}" />
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(hostDir, "Program.cs"), "Console.WriteLine(\"host\");");

        var buildHost = await RunAsync(
            hostDir,
            "build",
            hostCsproj,
            "-c", _configuration,
            "-m:1",
            "--disable-build-servers",
            "-p:UseSharedCompilation=false",
            "-p:RestoreSources=" + repoPackagesArgument);
        Assert.That(buildHost.ExitCode, Is.Zero, buildHost.Output);
        var hostBinDir = Path.Combine(hostDir, "bin", _configuration, "net11.0");
        Assert.That(File.Exists(Path.Combine(hostBinDir, "mod-host.json")), Is.True);

        // Create an isolated external workspace consuming ONLY Everywhere.Modding.Sdk from feedDirectory.
        var modDir = Path.Combine(_root, "standalone-mod");
        Directory.CreateDirectory(Path.Combine(modDir, "I18N"));
        await File.WriteAllTextAsync(
            Path.Combine(modDir, "nuget.config"),
            $"""
            <configuration>
              <packageSources>
                <clear />
                <add key="local-sdk" value="{Escape(feedDirectory)}" />
              </packageSources>
            </configuration>
            """);
        await File.WriteAllTextAsync(
            Path.Combine(modDir, "StandaloneMod.csproj"),
            """
            <Project Sdk="Everywhere.Modding.Sdk/1.0.0-test">
              <PropertyGroup>
                <Version>1.0.0</Version>
                <EverywhereModId>offline.standalone</EverywhereModId>
                <EverywhereModEntryType>OfflineStandalone.ModEntry</EverywhereModEntryType>
                <EverywhereHostVersion>[0.9.5,0.10.0)</EverywhereHostVersion>
              </PropertyGroup>
              <ItemGroup>
                <EverywhereModLocalization Include="en" Name="Offline Standalone" Description="Tests all bundled generators." />
              </ItemGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(
            Path.Combine(modDir, "I18N", "Strings.resx"),
            """
            <?xml version="1.0" encoding="utf-8"?>
            <root>
              <resheader name="resmimetype"><value>text/microsoft-resx</value></resheader>
              <resheader name="version"><value>2.0</value></resheader>
              <resheader name="reader"><value>System.Resources.ResXResourceReader, System.Windows.Forms, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089</value></resheader>
              <resheader name="writer"><value>System.Resources.ResXResourceWriter, System.Windows.Forms, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089</value></resheader>
              <data name="OfflineMod_Title" xml:space="preserve"><value>Hello Offline Mod</value></data>
            </root>
            """);
        await File.WriteAllTextAsync(
            Path.Combine(modDir, "ModEntry.cs"),
            """
            using Avalonia.Controls;
            using CommunityToolkit.Mvvm.ComponentModel;
            using Everywhere.Configuration;
            using Everywhere.I18N;
            using Everywhere.Modding.Abstractions;

            namespace OfflineStandalone;

            public sealed partial class ModSettings : ObservableObject
            {
                [ObservableProperty]
                public partial string Greeting { get; set; } = "Ready";
            }

            [GeneratedSettingsDescriptor(typeof(ModSettings))]
            public partial class ModSettingsDescriptors;

            public sealed class ModEntry : IMod
            {
                public static string LocalizedTitle => LocaleKey.OfflineMod_Title.I18N();
                public static Type ViewType => typeof(SampleView);
                public static Type DescriptorType => typeof(ModSettingsDescriptors);

                public ValueTask InitializeAsync(IModContext context, CancellationToken cancellationToken) => ValueTask.CompletedTask;
            }

            public sealed partial class SampleView : UserControl
            {
                public SampleView() => InitializeComponent();

                public TextBlock GreetingControl => GreetingTextBlock;
            }
            """);
        await File.WriteAllTextAsync(
            Path.Combine(modDir, "SampleView.axaml"),
            """
            <UserControl xmlns="https://github.com/avaloniaui"
                         xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                         xmlns:local="using:OfflineStandalone"
                         x:Class="OfflineStandalone.SampleView"
                         x:DataType="local:ModSettings">
              <TextBlock x:Name="GreetingTextBlock" Text="{Binding Greeting}" />
            </UserControl>
            """);

        var prevNugetPackages = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
        try
        {
            Environment.SetEnvironmentVariable("NUGET_PACKAGES", sdkNuGetCache);
            var standaloneProject = Path.Combine(modDir, "StandaloneMod.csproj");
            var packStandalone = await RunAsync(
                modDir,
                "msbuild",
                standaloneProject,
                "-restore",
                "-t:EverywherePack",
                "-nodeReuse:false",
                "-m:1",
                "-v:minimal",
                "-p:UseSharedCompilation=false",
                "-p:Configuration=" + _configuration,
                "-p:EverywhereHost=" + hostBinDir,
                "-p:RestoreSources=" + feedDirectory,
                "-p:RestoreIgnoreFailedSources=true",
                "-p:NuGetPackageFolders=" + repoPackagesArgument);
            Assert.That(packStandalone.ExitCode, Is.Zero, packStandalone.Output);

            var createdPackagePath = Path.Combine(modDir, "bin", _configuration, "net11.0", "offline.standalone-1.0.0.zip");
            Assert.That(File.Exists(createdPackagePath), Is.True, packStandalone.Output);

            await using var modPackage = await ZipFile.OpenReadAsync(createdPackagePath);
            var modFiles = modPackage.Entries.Select(static e => e.FullName).ToArray();
            Assert.That(modFiles, Does.Contain("StandaloneMod.dll"));
            Assert.That(modFiles, Does.Not.Contain("Avalonia.Generators.dll"));
            Assert.That(modFiles, Does.Not.Contain("Everywhere.I18N.SourceGenerator.dll"));
            Assert.That(modFiles, Does.Not.Contain("CommunityToolkit.Mvvm.SourceGenerators.dll"));

            var builtAssembly = Path.Combine(modDir, "bin", _configuration, "net11.0", "StandaloneMod.dll");
            await using var peStream = File.OpenRead(builtAssembly);
            using var module = new System.Reflection.PortableExecutable.PEReader(peStream);
            var mdReader = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(module);
            var resourceNames = mdReader.ManifestResources
                .Select(h => mdReader.GetString(mdReader.GetManifestResource(h).Name))
                .ToArray();
            Assert.That(resourceNames, Does.Contain("!AvaloniaResources"));

            var evalResult = await RunAsync(
                modDir,
                "msbuild",
                standaloneProject,
                "-nologo",
                "-nodeReuse:false",
                "-m:1",
                "-p:Configuration=" + _configuration,
                "-p:EverywhereHost=" + hostBinDir,
                "-getProperty:UsedAvaloniaProducts",
                "-getProperty:AvaloniaMainPackageVersion",
                "-getItem:ProjectCapability",
                "-getItem:AvailableItemName",
                "-getItem:PropertyPageSchema");
            Assert.That(evalResult.ExitCode, Is.Zero, evalResult.Output);
            using var evalDoc = JsonDocument.Parse(evalResult.Output);
            var evalProps = evalDoc.RootElement.GetProperty("Properties");
            var evalItems = evalDoc.RootElement.GetProperty("Items");
            var capabilities = evalItems.GetProperty("ProjectCapability").EnumerateArray().Select(static e => e.GetProperty("Identity").GetString()).ToArray();
            var availableItems = evalItems.GetProperty("AvailableItemName").EnumerateArray().Select(static e => e.GetProperty("Identity").GetString()).ToArray();
            var schemas = evalItems.GetProperty("PropertyPageSchema").EnumerateArray().Select(static e => e.GetProperty("Identity").GetString() ?? "").ToArray();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(evalProps.GetProperty("UsedAvaloniaProducts").GetString(), Does.Contain("AvaloniaUI"));
                Assert.That(evalProps.GetProperty("AvaloniaMainPackageVersion").GetString(), Is.EqualTo(avaloniaVersion));
                Assert.That(capabilities, Does.Contain("Avalonia"));
                Assert.That(availableItems, Does.Contain("AvaloniaXaml").And.Contain("AvaloniaResource"));
                Assert.That(schemas, Has.Some.EndsWith("AvaloniaItemSchema.xaml"));
            }

            // Adding an external Avalonia package reference must automatically disable bundled Avalonia targets/analyzers.
            var dedupDir = Path.Combine(_root, "standalone-mod-external-avalonia");
            Directory.CreateDirectory(Path.Combine(dedupDir, "I18N"));
            File.Copy(Path.Combine(modDir, "I18N", "Strings.resx"), Path.Combine(dedupDir, "I18N", "Strings.resx"));
            File.Copy(Path.Combine(modDir, "ModEntry.cs"), Path.Combine(dedupDir, "ModEntry.cs"));
            File.Copy(Path.Combine(modDir, "SampleView.axaml"), Path.Combine(dedupDir, "SampleView.axaml"));

            var externalAvaloniaCsproj = Path.Combine(dedupDir, "StandaloneMod.csproj");
            await File.WriteAllTextAsync(
                externalAvaloniaCsproj,
                $"""
                <Project Sdk="Everywhere.Modding.Sdk/1.0.0-test">
                  <PropertyGroup>
                    <Version>1.0.1</Version>
                    <EverywhereModId>offline.standalone.external</EverywhereModId>
                    <EverywhereModEntryType>OfflineStandalone.ModEntry</EverywhereModEntryType>
                    <EverywhereHostVersion>[0.9.5,0.10.0)</EverywhereHostVersion>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="Avalonia" Version="{avaloniaVersion}" />
                    <EverywhereModLocalization Include="en" Name="Offline Standalone" Description="Tests external Avalonia deduplication." />
                  </ItemGroup>
                </Project>
                """);
            await File.WriteAllTextAsync(
                Path.Combine(dedupDir, "nuget.config"),
                $"""
                <configuration>
                  <packageSources>
                    <clear />
                    <add key="local-sdk" value="{Escape(feedDirectory)}" />
                    {packageSources}
                  </packageSources>
                </configuration>
                """);
            var dedupPack = await RunAsync(
                dedupDir,
                "msbuild",
                externalAvaloniaCsproj,
                "-restore",
                "-t:EverywherePack",
                "-nodeReuse:false",
                "-m:1",
                "-v:minimal",
                "-p:UseSharedCompilation=false",
                "-p:Configuration=" + _configuration,
                "-p:EverywhereHost=" + hostBinDir,
                $"-p:RestoreSources={feedDirectory}%3B{repoPackagesArgument}",
                "-p:RestoreIgnoreFailedSources=true",
                "-p:NuGetPackageFolders=" + repoPackagesArgument);
            Assert.That(dedupPack.ExitCode, Is.Zero, dedupPack.Output);
        }
        finally
        {
            Environment.SetEnvironmentVariable("NUGET_PACKAGES", prevNugetPackages);
        }
    }

    /// <summary>
    /// Release-layout builds flatten localized READMEs (deduplicating aliases pointing to the same file)
    /// and number duplicate-basename third-party notices cleanly while keeping GitHub and CNB relative URLs symmetric.
    /// </summary>
    [Test]
    public async Task BuildIndex_ReleaseLayout_FlattensMultilingualReadmesAndDuplicateThirdPartyNames()
    {
        var tools = Path.Combine(_repository, "src", "Everywhere.Modding.Sdk", "bin", _configuration, "net11.0", "Everywhere.Modding.Sdk.dll");
        var packagePath = Path.Combine(_root, "acme.i18n-1.2.0.zip");

        var manifest = new ModManifest
        {
            SchemaVersion = 1,
            Id = "acme.i18n",
            Version = "1.2.0",
            Name = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["en"] = "I18N Fixture",
                ["zh-Hans"] = "国际化测试"
            },
            Description = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["en"] = "Validates release layout document flattening."
            },
            Author = "Acme",
            Readme = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["en"] = "docs/README.md",
                ["zh-Hans"] = "docs/README.zh.md",
                ["zh-CN"] = "docs/README.zh.md"
            },
            License = new ModLicense
            {
                Spdx = "Apache-2.0",
                File = "LICENSE",
                IsAcceptanceRequired = true,
                ThirdPartyFiles = ["notices/a/LICENSE", "notices/b/LICENSE.md"]
            },
            Entry = new UniversalModEntry
            {
                Assembly = "Acme.I18N.dll",
                Type = "Acme.I18N.Entry",
                Assemblies = ["Acme.I18N.dll"],
                Framework = "net11.0",
                ModApiVersion = "[1.0.0,2.0.0)"
            }
        };

        using (var zip = ZipFile.Open(packagePath, ZipArchiveMode.Create))
        {
            await WriteZipEntryAsync(zip, ModManifestFile.FileName, JsonSerializer.Serialize(manifest));
            await WriteZipEntryAsync(zip, "Acme.I18N.dll", "fake-pe");
            await WriteZipEntryAsync(zip, "docs/README.md", "# English README");
            await WriteZipEntryAsync(zip, "docs/README.zh.md", "# 中文说明");
            await WriteZipEntryAsync(zip, "LICENSE", "Apache 2.0 text");
            await WriteZipEntryAsync(zip, "notices/a/LICENSE", "Notice A");
            await WriteZipEntryAsync(zip, "notices/b/LICENSE.md", "Notice B");
        }

        var siteDir = Path.Combine(_root, "site");
        var indexPath = Path.Combine(siteDir, "index.json");
        var specPath = Path.Combine(_root, "spec.json");
        var specJson = $$"""
                         {
                           "format": 2,
                           "id": "everywhere.official",
                           "title": { "en": "Official Registry", "zh-Hans": "官方源" },
                           "mirrors": ["https://cnb.cool/sylinko/everywhere-mod-registry/-/releases/download/index/index.json"],
                           "layout": "release",
                           "packages": [
                             {
                               "path": {{JsonSerializer.Serialize(packagePath)}}
                             }
                           ]
                         }
                         """;
        await File.WriteAllTextAsync(specPath, specJson);

        var buildResult = await RunAsync(_root, tools, "build-index", specPath, indexPath);
        Assert.That(buildResult.ExitCode, Is.Zero, buildResult.Output);

        var githubIndexUri = new Uri("https://github.com/Sylinko/everywhere-mod-registry/releases/download/index/index.json");
        var cnbIndexUri = new Uri("https://cnb.cool/sylinko/everywhere-mod-registry/-/releases/download/index/index.json");
        var index = ModIndexFile.Read(indexPath, cnbIndexUri);
        var version = index.Mods.Single().Versions.Single();
        var releaseAssetsDir = Path.Combine(siteDir, "release-assets", "acme.i18n-1.2.0");

        Assert.Multiple(() =>
        {
            Assert.That(version.Readme["en"], Is.EqualTo("../acme.i18n-1.2.0/readme.en.md"));
            Assert.That(version.Readme["zh-CN"], Is.EqualTo("../acme.i18n-1.2.0/readme.zh-cn.md"));
            Assert.That(version.Readme["zh-Hans"], Is.EqualTo("../acme.i18n-1.2.0/readme.zh-cn.md"));
            Assert.That(Directory.GetFiles(releaseAssetsDir, "readme.*").Length, Is.EqualTo(2));
            Assert.That(File.ReadAllText(Path.Combine(releaseAssetsDir, "readme.en.md")), Is.EqualTo("# English README"));
            Assert.That(File.ReadAllText(Path.Combine(releaseAssetsDir, "readme.zh-cn.md")), Is.EqualTo("# 中文说明"));

            Assert.That(version.LicenseUrl, Is.EqualTo("../acme.i18n-1.2.0/license.txt"));
            Assert.That(File.ReadAllText(Path.Combine(releaseAssetsDir, "license.txt")), Is.EqualTo("Apache 2.0 text"));

            Assert.That(
                version.ThirdPartyLicenseUrls,
                Is.EqualTo(["../acme.i18n-1.2.0/third-party-1.txt", "../acme.i18n-1.2.0/third-party-2.md"]));
            Assert.That(File.ReadAllText(Path.Combine(releaseAssetsDir, "third-party-1.txt")), Is.EqualTo("Notice A"));
            Assert.That(File.ReadAllText(Path.Combine(releaseAssetsDir, "third-party-2.md")), Is.EqualTo("Notice B"));

            Assert.That(
                ModIndexFile.ResolveAssetUri(githubIndexUri, version.Artifact.Url).AbsoluteUri,
                Is.EqualTo("https://github.com/Sylinko/everywhere-mod-registry/releases/download/acme.i18n-1.2.0/acme.i18n-1.2.0.zip"));
            Assert.That(
                ModIndexFile.ResolveAssetUri(cnbIndexUri, version.Readme["zh-Hans"]).AbsoluteUri,
                Is.EqualTo("https://cnb.cool/sylinko/everywhere-mod-registry/-/releases/download/acme.i18n-1.2.0/readme.zh-cn.md"));
        });

        static async Task WriteZipEntryAsync(ZipArchive archive, string entryName, string content)
        {
            var entry = archive.CreateEntry(entryName);
            await using var writer = new StreamWriter(entry.Open());
            await writer.WriteAsync(content);
        }
    }

    /// <summary>
    /// Ensures <c>release</c> layout index generation rejects duplicate effective release tags
    /// before extracting flattened documentation files, while allowing distinct custom tags.
    /// </summary>
    [Test]
    public async Task BuildIndex_ReleaseLayout_RejectsDuplicateReleaseTagsAcrossModsAndVersions()
    {
        var tools = Path.Combine(_repository, "src", "Everywhere.Modding.Sdk", "bin", _configuration, "net11.0", "Everywhere.Modding.Sdk.dll");
        var zipA1 = Path.Combine(_root, "acme.alpha-1.0.0.zip");
        var zipA2 = Path.Combine(_root, "acme.alpha-2.0.0.zip");
        var zipB1 = Path.Combine(_root, "acme.beta-1.0.0.zip");

        await CreateMinimalZipAsync(zipA1, "acme.alpha", "1.0.0", "# Alpha v1");
        await CreateMinimalZipAsync(zipA2, "acme.alpha", "2.0.0", "# Alpha v2");
        await CreateMinimalZipAsync(zipB1, "acme.beta", "1.0.0", "# Beta v1");

        // 1. Duplicate custom tag across different mods fails without extracting colliding files.
        var crossModSite = Path.Combine(_root, "site-cross-mod");
        var crossModSpec = Path.Combine(_root, "spec-cross-mod.json");
        await WriteReleaseSpecAsync(
            crossModSpec,
            (zipA1, "shared-tag"),
            (zipB1, "SHARED-TAG"));
        var crossModResult = await RunAsync(_root, tools, "build-index", crossModSpec, Path.Combine(crossModSite, "index.json"));
        Assert.Multiple(() =>
        {
            Assert.That(crossModResult.ExitCode, Is.Not.Zero);
            Assert.That(crossModResult.Output, Does.Contain("DuplicateReleaseTag"));
            Assert.That(Directory.Exists(Path.Combine(crossModSite, "release-assets")), Is.False);
        });

        // 2. Duplicate custom tag across different versions of the same mod fails.
        var sameModSite = Path.Combine(_root, "site-same-mod");
        var sameModSpec = Path.Combine(_root, "spec-same-mod.json");
        await WriteReleaseSpecAsync(
            sameModSpec,
            (zipA1, "alpha-latest"),
            (zipA2, "alpha-latest"));
        var sameModResult = await RunAsync(_root, tools, "build-index", sameModSpec, Path.Combine(sameModSite, "index.json"));
        Assert.Multiple(() =>
        {
            Assert.That(sameModResult.ExitCode, Is.Not.Zero);
            Assert.That(sameModResult.Output, Does.Contain("DuplicateReleaseTag"));
        });

        // 3. Distinct custom tags succeed cleanly without overwriting either mod's README.
        var validSite = Path.Combine(_root, "site-valid");
        var validSpec = Path.Combine(_root, "spec-valid.json");
        await WriteReleaseSpecAsync(
            validSpec,
            (zipA1, "custom-alpha-v1"),
            (zipB1, "custom-beta-v1"));
        var validResult = await RunAsync(_root, tools, "build-index", validSpec, Path.Combine(validSite, "index.json"));
        Assert.That(validResult.ExitCode, Is.Zero, validResult.Output);
        Assert.Multiple(() =>
        {
            Assert.That(
                File.ReadAllText(Path.Combine(validSite, "release-assets", "custom-alpha-v1", "readme.en.md")),
                Is.EqualTo("# Alpha v1"));
            Assert.That(
                File.ReadAllText(Path.Combine(validSite, "release-assets", "custom-beta-v1", "readme.en.md")),
                Is.EqualTo("# Beta v1"));
        });

        static async Task CreateMinimalZipAsync(string path, string id, string version, string readmeText)
        {
            var manifest = new ModManifest
            {
                SchemaVersion = 1,
                Id = id,
                Version = version,
                Name = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = id },
                Description = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Fixture" },
                Readme = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "README.md" },
                Entry = new UniversalModEntry
                {
                    Assembly = "Mod.dll",
                    Type = "Mod.Entry",
                    Assemblies = ["Mod.dll"],
                    Framework = "net11.0",
                    ModApiVersion = "[1.0.0,2.0.0)"
                }
            };

            using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
            await WriteZipAsync(zip, ModManifestFile.FileName, JsonSerializer.Serialize(manifest));
            await WriteZipAsync(zip, "Mod.dll", "fake");
            await WriteZipAsync(zip, "README.md", readmeText);
        }

        static async Task WriteZipAsync(ZipArchive archive, string entryName, string content)
        {
            var entry = archive.CreateEntry(entryName);
            await using var writer = new StreamWriter(entry.Open());
            await writer.WriteAsync(content);
        }

        static Task WriteReleaseSpecAsync(string specPath, params (string Path, string ReleaseTag)[] entries)
        {
            var payload = new
            {
                format = 2,
                id = "fixture.repo",
                title = new Dictionary<string, string> { ["en"] = "Fixture" },
                layout = "release",
                packages = entries.Select(item => new { path = item.Path, releaseTag = item.ReleaseTag }).ToArray()
            };
            return File.WriteAllTextAsync(specPath, JsonSerializer.Serialize(payload));
        }
    }

    /// <summary>
    /// Format-2 index builds emit external icons, default <c>inlineVersionLimit</c> to 1,
    /// shard older versions into hash-anchored catalogs, and carry provenance, revocations, and abuse reporting metadata.
    /// </summary>
    [TestCase("release")]
    [TestCase("directory")]
    public async Task BuildIndex_Format2ColdShardsAndExternalIcons_EmitsValidIndexAndShards(string layout)
    {
        var tools = Path.Combine(_repository, "src", "Everywhere.Modding.Sdk", "bin", _configuration, "net11.0", "Everywhere.Modding.Sdk.dll");
        var keyDir = Path.Combine(_root, "keys");
        var privateKeyPath = Path.Combine(keyDir, "signing.key.pem");
        var publicKeyPath = Path.Combine(keyDir, "signing.pub");
        var keygenResult = await RunAsync(_root, tools, "keygen", privateKeyPath, publicKeyPath);
        Assert.That(keygenResult.ExitCode, Is.Zero, keygenResult.Output);
        var publicKey = (await File.ReadAllTextAsync(publicKeyPath)).Trim();

        var zip100 = Path.Combine(_root, "acme.shard-1.0.0.zip");
        var zip110 = Path.Combine(_root, "acme.shard-1.1.0.zip");
        var zip200 = Path.Combine(_root, "acme.shard-2.0.0.zip");
        await CreateShardedModZipAsync(zip100, "1.0.0");
        await CreateShardedModZipAsync(zip110, "1.1.0");
        await CreateShardedModZipAsync(zip200, "2.0.0");

        var siteDir = Path.Combine(_root, $"site-{layout}");
        var indexPath = Path.Combine(siteDir, ModIndexFile.FileName);
        var specPath = Path.Combine(_root, $"spec-{layout}.json");
        var specPayload = new
        {
            format = 2,
            id = "everywhere.official",
            title = new Dictionary<string, string> { ["en"] = "Official Feed", ["zh-hans"] = "官方扩展源" },
            layout,
            revocations = new { url = "revocations.json", minGeneratedAt = 1795300000L },
            abuseReportUrl = "https://github.com/Sylinko/everywhere-mod-registry/issues/new?mod={modId}&version={version}",
            packages = new object[]
            {
                new { path = zip100, publishedAt = 1795300100L },
                new { path = zip110, publishedAt = 1795300200L },
                new
                {
                    path = zip200,
                    publishedAt = 1795300300L,
                    channels = new[] { "stable" },
                    provenance = new
                    {
                        type = "github-attestation-slsa-v1",
                        repository = "acme/everywhere-shard",
                        commit = "0123456789abcdef0123456789abcdef01234567",
                        workflow = ".github/workflows/release.yml",
                        verifiedAt = 1795300305L
                    }
                }
            }
        };
        await File.WriteAllTextAsync(specPath, JsonSerializer.Serialize(specPayload));

        var buildResult = await RunAsync(_root, tools, "build-index", specPath, indexPath, privateKeyPath);
        Assert.That(buildResult.ExitCode, Is.Zero, buildResult.Output);

        var indexUri = layout == "release"
            ? new Uri("https://github.com/Sylinko/everywhere-mod-registry/releases/download/index/index.json")
            : new Uri("https://example.com/mods/index.json");
        var index = ModIndexFile.Read(indexPath, indexUri);
        var entry = index.Mods.Single();

        Assert.Multiple(() =>
        {
            Assert.That(index.Format, Is.EqualTo(2));
            Assert.That(index.Revocations?.Url, Is.EqualTo("revocations.json"));
            Assert.That(index.Revocations?.MinGeneratedAt, Is.EqualTo(1795300000L));
            Assert.That(index.AbuseReportUrl, Does.Contain("{modId}"));
            Assert.That(entry.Icon, Does.Not.StartWith("data:"));
            Assert.That(entry.TotalVersionCount, Is.EqualTo(3));
            Assert.That(entry.Versions.Select(v => v.Version), Is.EqualTo(new[] { "2.0.0" }));
            Assert.That(entry.Versions[0].Provenance?.Repository, Is.EqualTo("acme/everywhere-shard"));
            Assert.That(entry.VersionsUrl, Is.Not.Null);
            Assert.That(entry.VersionsSha256, Has.Length.EqualTo(64));
        });

        string expectedShardFile;
        string expectedIconFile;
        if (layout == "release")
        {
            var sha8 = entry.VersionsSha256![..8];
            Assert.That(entry.VersionsUrl, Is.EqualTo($"../acme.shard/versions.{sha8}.json"));
            Assert.That(entry.Icon, Is.EqualTo("../acme.shard-2.0.0/icon.svg"));
            expectedShardFile = Path.Combine(siteDir, "release-assets", "acme.shard", $"versions.{sha8}.json");
            expectedIconFile = Path.Combine(siteDir, "release-assets", "acme.shard-2.0.0", "icon.svg");
        }
        else
        {
            Assert.That(entry.VersionsUrl, Is.EqualTo("versions/acme.shard.json"));
            Assert.That(entry.Icon, Is.EqualTo("icons/acme.shard.svg"));
            expectedShardFile = Path.Combine(siteDir, "versions", "acme.shard.json");
            expectedIconFile = Path.Combine(siteDir, "icons", "acme.shard.svg");
        }

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(expectedIconFile), Is.True);
            Assert.That(File.Exists(expectedShardFile), Is.True);
        });

        var shardBytes = await File.ReadAllBytesAsync(expectedShardFile);
        var shard = ModVersionCatalogFile.Read(
            shardBytes,
            expectedModId: "acme.shard",
            expectedSha256: entry.VersionsSha256!,
            effectivePublicKey: publicKey,
            isSignatureRequired: true,
            catalogUri: ModIndexFile.ResolveAssetUri(indexUri, entry.VersionsUrl!));
        Assert.That(shard.Versions.Select(v => v.Version), Is.EqualTo(new[] { "2.0.0", "1.1.0", "1.0.0" }));

        static async Task CreateShardedModZipAsync(string path, string version)
        {
            var manifest = new ModManifest
            {
                SchemaVersion = 1,
                Id = "acme.shard",
                Version = version,
                Name = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Sharded Mod" },
                Description = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Shard test" },
                Icon = "Assets/icon.svg",
                Entry = new UniversalModEntry
                {
                    Assembly = "Shard.dll",
                    Type = "Shard.Entry",
                    Assemblies = ["Shard.dll"],
                    Framework = "net11.0",
                    ModApiVersion = "[1.0.0,2.0.0)"
                }
            };

            using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
            await WriteZipEntryAsync(zip, ModManifestFile.FileName, JsonSerializer.Serialize(manifest));
            await WriteZipEntryAsync(zip, "Shard.dll", $"binary-{version}");
            await WriteZipEntryAsync(zip, "Assets/icon.svg", $"<svg id=\"v{version}\"/>");
        }

        static async Task WriteZipEntryAsync(ZipArchive archive, string entryName, string content)
        {
            var entry = archive.CreateEntry(entryName);
            await using var writer = new StreamWriter(entry.Open());
            await writer.WriteAsync(content);
        }
    }

    /// <summary>
    /// Verifies that <c>build-index</c> rejects legacy format-1 specs now that format 2 is mandatory for generation.
    /// </summary>
    [Test]
    public async Task BuildIndex_Format1Spec_FailsWithUnsupportedFormatError()
    {
        var tools = Path.Combine(_repository, "src", "Everywhere.Modding.Sdk", "bin", _configuration, "net11.0", "Everywhere.Modding.Sdk.dll");
        var packagePath = Path.Combine(_root, "acme.legacy-1.0.0.zip");
        var legacyManifest = new ModManifest
        {
            SchemaVersion = 1,
            Id = "acme.legacy",
            Version = "1.0.0",
            Name = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Legacy Mod" },
            Description = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Legacy test" },
            Entry = new UniversalModEntry
            {
                Assembly = "Legacy.dll",
                Type = "Legacy.Entry",
                Assemblies = ["Legacy.dll"],
                Framework = "net11.0",
                ModApiVersion = "[1.0.0,2.0.0)"
            }
        };

        using (var zip = ZipFile.Open(packagePath, ZipArchiveMode.Create))
        {
            var manifestEntry = zip.CreateEntry(ModManifestFile.FileName);
            await using (var writer = new StreamWriter(manifestEntry.Open()))
            {
                await writer.WriteAsync(JsonSerializer.Serialize(legacyManifest));
            }

            var dllEntry = zip.CreateEntry("Legacy.dll");
            await using (var writer = new StreamWriter(dllEntry.Open()))
            {
                await writer.WriteAsync("binary");
            }
        }

        var specPath = Path.Combine(_root, "legacy-spec.json");
        var specPayload = new
        {
            format = 1,
            id = "fixture.legacy",
            title = new Dictionary<string, string> { ["en"] = "Legacy" },
            layout = "directory",
            packages = new[] { new { path = packagePath } }
        };
        await File.WriteAllTextAsync(specPath, JsonSerializer.Serialize(specPayload));

        var indexPath = Path.Combine(_root, "site", ModIndexFile.FileName);
        var result = await RunAsync(_root, tools, "build-index", specPath, indexPath);

        using var payloadDoc = JsonDocument.Parse(result.Output);
        var errorCode = payloadDoc.RootElement.GetProperty("code").GetString();
        var errorMessage = payloadDoc.RootElement.GetProperty("message").GetString();

        Assert.Multiple(() =>
        {
            Assert.That(result.ExitCode, Is.Not.Zero);
            Assert.That(errorCode, Is.EqualTo("UnsupportedIndexFormat"));
            Assert.That(errorMessage, Does.Contain("Update 'format' to 2"));
        });
    }

    /// <summary>
    /// Resolves intermediate symbolic links or junctions along <paramref name="path"/> to their canonical directory path.
    /// </summary>
    private static string ResolveCanonicalDirectoryPath(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root))
        {
            return fullPath;
        }

        var current = root;
        foreach (var segment in fullPath[root.Length..].Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (Directory.Exists(current) && Directory.ResolveLinkTarget(current, returnFinalTarget: true) is { } target)
            {
                current = Path.GetFullPath(target.FullName);
            }
        }

        return current;
    }

    /// <summary>
    /// Escapes fixture project values as XML data, including paths containing ampersands.
    /// </summary>
    private static string Escape(string value) => SecurityElement.Escape(value);

    /// <summary>
    /// Runs the normal SDK process entrypoint without shell argument interpolation.
    /// </summary>
    private static async Task<ProcessResult> RunAsync(string directory, params string[] arguments)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        start.Environment["AVALONIA_TELEMETRY_OPTOUT"] = "1";

        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start) ?? throw new AssertionException("Could not start dotnet.");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));

        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }

        return new ProcessResult { ExitCode = process.ExitCode, Output = await outputTask + await errorTask };
    }

    /// <summary>
    /// Captures process output after the child has released its files.
    /// </summary>
    private sealed record ProcessResult
    {
        /// <summary>
        /// Gets the process exit status.
        /// </summary>
        public required int ExitCode { get; init; }

        /// <summary>
        /// Gets standard output followed by standard error.
        /// </summary>
        public required string Output { get; init; }
    }
}
