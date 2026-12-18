using System.Diagnostics;
using System.IO.Compression;
using System.Security;
using System.Text.Json;
using Everywhere.Modding.Abstractions;
using Everywhere.Modding.Hosting;
using Everywhere.Modding.Hosting.Installation;
using Everywhere.Modding.Hosting.Loading;
using Everywhere.Modding.Hosting.Services;
using Everywhere.Modding.Packaging;

namespace Everywhere.Modding.Tests;

/// <summary>
/// Verifies compile-time and stage-time resolution of <c>EverywhereModDependency</c> declarations
/// across built-in embedded repositories, explicit packages, and source hosts.
/// </summary>
public sealed class ModSdkDependencyTests
{
    private string _root = "";
    private string _repository = "";
    private string _configuration = "";

    /// <summary>
    /// Creates an isolated author workspace outside repository build property inheritance.
    /// </summary>
    [SetUp]
    public void SetUp()
    {
        var tempRoot = ResolveCanonicalDirectoryPath(Path.GetTempPath());
        _root = Path.Combine(tempRoot, "Everywhere.Modding.SdkDeps.Tests", Guid.NewGuid().ToString("N"));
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
    /// Deletes the temporary author workspace owned by the current test.
    /// </summary>
    [TearDown]
    public void TearDown() => Directory.Delete(_root, recursive: true);

    /// <summary>
    /// Built-in mods embedded in a binary host's entry assembly must resolve via <c>PEReader</c>
    /// without loading host binaries, infer version ranges and assemblies, preserve API XML docs,
    /// strip dependency payloads from the consumer archive, and unload cleanly at runtime.
    /// </summary>
    [Test]
    public async Task Pack_BuiltInEmbeddedModDependency_ResolvesViaPeReaderInfersMetadataAndPreservesXmlDocs()
    {
        var sdk = Path.Combine(_repository, "src", "Everywhere.Modding.Sdk");
        var tools = Path.Combine(sdk, "bin", _configuration, "net11.0");
        var hostProject = Path.Combine(_repository, "tests", "Everywhere.Modding.Tests", "Fixtures", "Host", "ModFixture.Host.csproj");
        var baseHostDir = await ExportHostDirectoryAsync(hostProject);

        // 1. Build an API library mod with XML documentation enabled against the base binary host.
        var apiDir = Path.Combine(_root, "api-mod");
        Directory.CreateDirectory(apiDir);
        await File.WriteAllTextAsync(
            Path.Combine(apiDir, "ApiGreeter.cs"),
            """
            using Everywhere.Modding.Abstractions;

            namespace Fixture.Api;

            /// <summary>
            /// Official greeting API helper exported for downstream consumer mods.
            /// </summary>
            public static class ApiGreeter
            {
                /// <summary>
                /// Formats a friendly greeting for <paramref name="name"/>.
                /// </summary>
                public static string Greet(string name) => $"Official greeting, {name}!";
            }

            /// <summary>
            /// Entry point for the fixture API library mod.
            /// </summary>
            public sealed class ApiModEntry : IMod
            {
                /// <inheritdoc />
                public ValueTask InitializeAsync(IModContext context, CancellationToken cancellationToken) =>
                    ValueTask.CompletedTask;
            }
            """);

        var apiOutDir = Path.Combine(_root, "api-out");
        var apiProject = Path.Combine(apiDir, "Fixture.Api.csproj");
        await File.WriteAllTextAsync(
            apiProject,
            $"""
             <Project>
               <Import Project="{Escape(Path.Combine(sdk, "Sdk", "Sdk.props"))}" />
               <PropertyGroup>
                 <ImplicitUsings>enable</ImplicitUsings>
                 <Nullable>enable</Nullable>
                 <Version>1.2.0</Version>
                 <AssemblyName>Fixture.Api</AssemblyName>
                 <EverywhereHost>{Escape(baseHostDir)}</EverywhereHost>
                 <EverywhereModToolsDirectory>{Escape(tools)}</EverywhereModToolsDirectory>
                 <EverywhereModId>fixture.api</EverywhereModId>
                 <EverywhereModEntryType>Fixture.Api.ApiModEntry</EverywhereModEntryType>
                 <EverywhereModIncludeXmlDocumentation>true</EverywhereModIncludeXmlDocumentation>
                 <AppendTargetFrameworkToOutputPath>false</AppendTargetFrameworkToOutputPath>
                 <OutputPath>{Escape(apiOutDir)}/</OutputPath>
               </PropertyGroup>
               <Import Project="{Escape(Path.Combine(sdk, "Sdk", "Sdk.targets"))}" />
             </Project>
             """);

        var packApi = await RunAsync(apiDir, "msbuild", apiProject, "-restore", "-target:EverywherePack", "-nologo", "-verbosity:minimal");
        Assert.That(packApi.ExitCode, Is.Zero, packApi.Output);
        var apiZip = Path.Combine(apiOutDir, "fixture.api-1.2.0.zip");
        Assert.That(File.Exists(apiZip), Is.True, "API mod ZIP should exist.");

        // 2. Build a format-2 built-in repository index and embed it into a host entry assembly.
        var stagedRepoInput = Path.Combine(_root, "repo-input");
        Directory.CreateDirectory(stagedRepoInput);
        File.Copy(apiZip, Path.Combine(stagedRepoInput, Path.GetFileName(apiZip)));

        var specPath = Path.Combine(_root, "builtin-spec.json");
        await File.WriteAllTextAsync(
            specPath,
            $$"""
              {
                "format": 2,
                "id": "builtin",
                "title": { "en": "Built-in Test Mods" },
                "layout": "directory",
                "packages": [
                  { "path": "{{EscapeJson(Path.Combine(stagedRepoInput, Path.GetFileName(apiZip)))}}", "isDefaultEnabled": true }
                ]
              }
              """);
        var builtInRepoDir = Path.Combine(_root, "builtin-repo");
        var buildIndex = await RunAsync(
            _root,
            "exec",
            Path.Combine(tools, "Everywhere.Modding.Sdk.dll"),
            "build-index",
            specPath,
            Path.Combine(builtInRepoDir, "index.json"));
        Assert.That(buildIndex.ExitCode, Is.Zero, buildIndex.Output);

        var embeddedHostDir = Path.Combine(_root, "embedded-host");
        Directory.CreateDirectory(embeddedHostDir);
        await File.WriteAllTextAsync(Path.Combine(embeddedHostDir, "Program.cs"), "public static class EmbeddedHostEntry { public static void Main() {} }");
        var embeddedHostProject = Path.Combine(embeddedHostDir, "EmbeddedHost.csproj");
        var abstractionsProject = Path.Combine(_repository, "src", "Everywhere.Modding.Abstractions", "Everywhere.Modding.Abstractions.csproj");
        var hostingTargets = Path.Combine(_repository, "src", "Build.Modding.Hosting.targets");
        await File.WriteAllTextAsync(
            embeddedHostProject,
            $"""
             <Project Sdk="Microsoft.NET.Sdk">
               <PropertyGroup>
                 <TargetFramework>net11.0</TargetFramework>
                 <Nullable>enable</Nullable>
                 <ImplicitUsings>enable</ImplicitUsings>
               </PropertyGroup>
               <ItemGroup>
                 <ProjectReference Include="{Escape(abstractionsProject)}" />
                 <EmbeddedResource Include="{Escape(builtInRepoDir)}/**/*" Link="%(RecursiveDir)%(Filename)%(Extension)">
                   <Type>Non-Resx</Type>
                   <WithCulture>false</WithCulture>
                   <LogicalName>Everywhere.BuiltInMods/$([System.String]::Copy('%(RecursiveDir)').Replace('\','/'))%(Filename)%(Extension)</LogicalName>
                 </EmbeddedResource>
               </ItemGroup>
               <Import Project="{Escape(hostingTargets)}" />
             </Project>
             """);

        var embeddedHostBinDir = await ExportHostDirectoryAsync(embeddedHostProject);

        // 3. Build and pack a consumer mod declaring only <EverywhereModDependency Include="fixture.api" />.
        var consumerDir = Path.Combine(_root, "consumer-mod");
        Directory.CreateDirectory(consumerDir);
        await File.WriteAllTextAsync(
            Path.Combine(consumerDir, "ConsumerEntry.cs"),
            """
            using Everywhere.Modding.Abstractions;
            using Fixture.Api;

            namespace Consumer.Mod;

            public sealed class ConsumerEntry : IMod
            {
                public ValueTask InitializeAsync(IModContext context, CancellationToken cancellationToken)
                {
                    var message = ApiGreeter.Greet(context.ModId);
                    if (!message.Contains("Official greeting", StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException("Unexpected API greeting.");
                    }

                    return ValueTask.CompletedTask;
                }
            }
            """);

        var consumerOutDir = Path.Combine(_root, "consumer-out");
        var consumerProject = Path.Combine(consumerDir, "Consumer.csproj");
        await File.WriteAllTextAsync(
            consumerProject,
            $"""
             <Project>
               <Import Project="{Escape(Path.Combine(sdk, "Sdk", "Sdk.props"))}" />
               <PropertyGroup>
                 <ImplicitUsings>enable</ImplicitUsings>
                 <Nullable>enable</Nullable>
                 <Version>1.0.0</Version>
                 <AssemblyName>Consumer.Mod</AssemblyName>
                 <EverywhereHost>{Escape(embeddedHostBinDir)}</EverywhereHost>
                 <EverywhereModToolsDirectory>{Escape(tools)}</EverywhereModToolsDirectory>
                 <EverywhereModId>consumer.hello</EverywhereModId>
                 <EverywhereModEntryType>Consumer.Mod.ConsumerEntry</EverywhereModEntryType>
                 <AppendTargetFrameworkToOutputPath>false</AppendTargetFrameworkToOutputPath>
                 <OutputPath>{Escape(consumerOutDir)}/</OutputPath>
               </PropertyGroup>
               <ItemGroup>
                 <EverywhereModDependency Include="fixture.api" />
               </ItemGroup>
               <Import Project="{Escape(Path.Combine(sdk, "Sdk", "Sdk.targets"))}" />
             </Project>
             """);

        var packConsumer = await RunAsync(consumerDir, "msbuild", consumerProject, "-restore", "-target:EverywherePack", "-nologo", "-verbosity:minimal");
        Assert.That(packConsumer.ExitCode, Is.Zero, packConsumer.Output);

        var extractedXmlPath = Directory.GetFiles(Path.Combine(consumerDir, "obj"), "Fixture.Api.xml", SearchOption.AllDirectories)
            .FirstOrDefault(path => path.Contains("everywhere-mod-deps", StringComparison.OrdinalIgnoreCase));
        Assert.That(extractedXmlPath, Is.Not.Null, "Extracted built-in API dependency should preserve XML documentation.");
        if (extractedXmlPath is null) return;
        var xmlText = await File.ReadAllTextAsync(extractedXmlPath);
        Assert.That(xmlText, Does.Contain("Official greeting API helper"));

        var consumerZip = Path.Combine(consumerOutDir, "consumer.hello-1.0.0.zip");
        var consumerUnpacked = Path.Combine(_root, "consumer-unpacked");
        await ZipFile.ExtractToDirectoryAsync(consumerZip, consumerUnpacked);
        var consumerManifest = ModManifestFile.Read(consumerUnpacked);
        var consumerEntry = (UniversalModEntry)consumerManifest.Entry;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.Exists(Path.Combine(consumerUnpacked, "Consumer.Mod.dll")), Is.True);
            Assert.That(File.Exists(Path.Combine(consumerUnpacked, "Fixture.Api.dll")), Is.False);
            Assert.That(File.Exists(Path.Combine(consumerUnpacked, "Fixture.Api.xml")), Is.False);
            Assert.That(consumerEntry.Dependencies, Has.Length.EqualTo(1));
            Assert.That(consumerEntry.Dependencies[0].Id, Is.EqualTo("fixture.api"));
            Assert.That(consumerEntry.Dependencies[0].Version, Is.EqualTo("[1.2.0,2.0.0-0)"));
            Assert.That(consumerEntry.Dependencies[0].IsOptional, Is.False);
            Assert.That(consumerEntry.Dependencies[0].Assemblies, Is.EqualTo(new[] { "Fixture.Api" }));
        }

        // 4. Verify runtime loading + hot unload with HostServiceContainer and ModEngine.
        var apiUnpacked = Path.Combine(_root, "api-unpacked");
        await ZipFile.ExtractToDirectoryAsync(apiZip, apiUnpacked);

        var hostDescriptor = new HostAssemblyCatalog([typeof(IMod).Assembly.Location]);
        await using var hostServices = new HostServiceContainer(new Microsoft.Extensions.DependencyInjection.ServiceCollection());
        var engine = new ModEngine(
            hostDescriptor,
            hostServices,
            new ModEngineOptions
            {
                CallbackTimeout = TimeSpan.FromSeconds(5),
                CollectionAttempts = 12,
                CollectionDelay = TimeSpan.FromMilliseconds(15)
            });

        var definitions = new[]
        {
            new ModDefinition(
                new ModInstallation { InstallationId = "api", Directory = apiUnpacked, Manifest = ModManifestFile.Read(apiUnpacked) },
                Path.Combine(_root, "data-api"),
                "win-x64",
                "1.0.0",
                "1.0.0",
                "net11.0"),
            new ModDefinition(
                new ModInstallation { InstallationId = "consumer", Directory = consumerUnpacked, Manifest = consumerManifest },
                Path.Combine(_root, "data-consumer"),
                "win-x64",
                "1.0.0",
                "1.0.0",
                "net11.0")
        };

        var applyResult = await engine.ApplyAsync(definitions);
        Assert.That(applyResult.Status, Is.EqualTo(ModApplyStatus.Applied), string.Join("; ", applyResult.Diagnostics.Select(d => d.Detail)));

        var unloadResult = await engine.ApplyAsync([]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(unloadResult.Status, Is.EqualTo(ModApplyStatus.Applied), string.Join("; ", unloadResult.Diagnostics.Select(d => d.Detail)));
            Assert.That(unloadResult.ResidentAssemblyNames, Is.Empty);
        }
    }

    /// <summary>
    /// Explicit <c>Package</c> resolution must handle both archive and unpacked directories
    /// and reject missing or incompatible dependencies with clear validation diagnostics.
    /// </summary>
    [Test]
    public async Task Pack_ExplicitPackageDependencies_ResolvesZipAndUnpackedAndRejectsIncompatible()
    {
        var sdk = Path.Combine(_repository, "src", "Everywhere.Modding.Sdk");
        var tools = Path.Combine(sdk, "bin", _configuration, "net11.0");
        var hostProject = Path.Combine(_repository, "tests", "Everywhere.Modding.Tests", "Fixtures", "Host", "ModFixture.Host.csproj");
        var baseHostDir = await ExportHostDirectoryAsync(hostProject);

        var packagesDir = Path.Combine(_root, "packages");
        Directory.CreateDirectory(packagesDir);

        var zip110 = await BuildBaseLibraryModAsync(sdk, tools, baseHostDir, "base-110", "1.1.0", packagesDir);
        var unpacked110 = Path.Combine(_root, "unpacked-110");
        await ZipFile.ExtractToDirectoryAsync(zip110, unpacked110);

        // Explicit Package="path/to/zip" picks 1.1.0 directly and infers Version & Assemblies.
        var explicitZipResult = await PackConsumerAsync(
            sdk,
            tools,
            baseHostDir,
            "consumer-explicit-zip",
            "<EverywhereModDependency Include=\"fixture.base\" Package=\"" + Escape(zip110) + "\" />",
            extraProperties: "");
        Assert.That(explicitZipResult.ExitCode, Is.Zero, explicitZipResult.Output);
        var explicitZipManifest = await ReadPackedManifestAsync(Path.Combine(_root, "consumer-explicit-zip", "out", "consumer.test-1.0.0.zip"));
        var explicitZipDep = ((UniversalModEntry)explicitZipManifest.Entry).Dependencies[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(explicitZipDep.Version, Is.EqualTo("[1.1.0,2.0.0-0)"));
            Assert.That(explicitZipDep.Assemblies, Is.EqualTo(new[] { "Fixture.Base" }));
        }

        // Explicit Package="path/to/unpacked-dir" resolves directly without archive extraction.
        var explicitDirResult = await PackConsumerAsync(
            sdk,
            tools,
            baseHostDir,
            "consumer-explicit-dir",
            "<EverywhereModDependency Include=\"fixture.base\" Package=\"" + Escape(unpacked110) + "\" />",
            extraProperties: "");
        Assert.That(explicitDirResult.ExitCode, Is.Zero, explicitDirResult.Output);
        var explicitDirManifest = await ReadPackedManifestAsync(Path.Combine(_root, "consumer-explicit-dir", "out", "consumer.test-1.0.0.zip"));
        Assert.That(((UniversalModEntry)explicitDirManifest.Entry).Dependencies[0].Assemblies, Is.EqualTo(new[] { "Fixture.Base" }));

        // Incompatible range [2.0.0,3.0.0) fails cleanly with IncompatibleModDependency.
        var incompatibleResult = await PackConsumerAsync(
            sdk,
            tools,
            baseHostDir,
            "consumer-incompatible",
            "<EverywhereModDependency Include=\"fixture.base\" Version=\"[2.0.0,3.0.0)\" Package=\"" + Escape(zip110) + "\" />",
            extraProperties: "");
        Assert.That(incompatibleResult.ExitCode, Is.Not.Zero);
        Assert.That(incompatibleResult.Output, Does.Contain("IncompatibleModDependency"));

        // Unresolvable dependency without an explicit range fails cleanly with MissingModDependency.
        var missingResult = await PackConsumerAsync(
            sdk,
            tools,
            baseHostDir,
            "consumer-missing",
            "<EverywhereModDependency Include=\"missing.mod\" />",
            extraProperties: "");
        Assert.That(missingResult.ExitCode, Is.Not.Zero);
        Assert.That(missingResult.Output, Does.Contain("MissingModDependency"));
    }

    /// <summary>
    /// Building against a source host (<c>Everywhere.Core.csproj</c>) with a built-in dependency
    /// such as <c>everywhere.themes</c> must resolve its assembly at compile time and expose
    /// its staged directory in <c>TransitiveStagePaths</c> on <c>EverywhereStage</c>.
    /// </summary>
    [Test]
    public async Task Stage_SourceHostBuiltInDependency_ResolvesThemesAndPopulatesTransitiveStagePaths()
    {
        var sdk = Path.Combine(_repository, "src", "Everywhere.Modding.Sdk");
        var tools = Path.Combine(sdk, "bin", _configuration, "net11.0");
        var coreProject = Path.Combine(_repository, "src", "Everywhere.Core", "Everywhere.Core.csproj");

        var consumerDir = Path.Combine(_root, "source-consumer");
        Directory.CreateDirectory(consumerDir);
        await File.WriteAllTextAsync(
            Path.Combine(consumerDir, "ConsumerMod.cs"),
            """
            using Everywhere.Modding.Abstractions;
            using Everywhere.Mods.Api;
            using Everywhere.Mods.Themes;

            namespace SourceConsumer;

            public sealed class ConsumerMod : IMod
            {
                public ValueTask InitializeAsync(IModContext context, CancellationToken cancellationToken)
                {
                    _ = EverywhereApi.IsActive;
                    _ = ThemeRegistry.GetThemes();
                    return ValueTask.CompletedTask;
                }
            }
            """);

        var consumerProject = Path.Combine(consumerDir, "SourceConsumer.csproj");
        await File.WriteAllTextAsync(
            consumerProject,
            $"""
             <Project>
               <Import Project="{Escape(Path.Combine(sdk, "Sdk", "Sdk.props"))}" />
               <PropertyGroup>
                 <ImplicitUsings>enable</ImplicitUsings>
                 <Nullable>enable</Nullable>
                 <ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>
                 <Version>1.0.0</Version>
                 <EverywhereHost>{Escape(coreProject)}</EverywhereHost>
                 <EverywhereModToolsDirectory>{Escape(tools)}</EverywhereModToolsDirectory>
                 <EverywhereModId>fixture.themes-consumer</EverywhereModId>
                 <EverywhereModEntryType>SourceConsumer.ConsumerMod</EverywhereModEntryType>
               </PropertyGroup>
               <ItemGroup>
                 <EverywhereModDependency Include="everywhere.api" />
                 <EverywhereModDependency Include="everywhere.themes" />
               </ItemGroup>
               <Import Project="{Escape(Path.Combine(sdk, "Sdk", "Sdk.targets"))}" />
             </Project>
             """);

        var stageOutputJson = Path.Combine(consumerDir, "stage-result.json");
        var stageResult = await RunAsync(
            consumerDir,
            "msbuild",
            consumerProject,
            "-restore",
            "-m",
            "-nodeReuse:false",
            "-p:UseSharedCompilation=false",
            "-target:EverywhereStage",
            "-getTargetResult:EverywhereStage",
            "-getResultOutputFile:" + stageOutputJson,
            "-nologo",
            "-verbosity:quiet",
            "-property:Configuration=" + _configuration);
        Assert.That(stageResult.ExitCode, Is.Zero, stageResult.Output);

        using var resultJson = JsonDocument.Parse(await File.ReadAllTextAsync(stageOutputJson));
        var stageItems = resultJson.RootElement
            .GetProperty("TargetResults")
            .GetProperty("EverywhereStage")
            .GetProperty("Items");
        Assert.That(stageItems.GetArrayLength(), Is.EqualTo(1));

        var stageItem = stageItems[0];
        var stageDirectory = stageItem.GetProperty("Identity").GetString() ?? "";
        var transitivePaths = stageItem.GetProperty("TransitiveStagePaths").GetString() ?? "";
        var manifest = ModManifestFile.Read(stageDirectory);
        var entry = (UniversalModEntry)manifest.Entry;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(entry.Dependencies, Has.Length.EqualTo(2));
            Assert.That(entry.Dependencies.Select(static d => d.Id), Is.EquivalentTo(new[] { "everywhere.api", "everywhere.themes" }));
            Assert.That(
                entry.Dependencies.Single(static d => d.Id == "everywhere.api").Assemblies,
                Does.Contain("Everywhere.Mods.Api"));
            Assert.That(
                entry.Dependencies.Single(static d => d.Id == "everywhere.themes").Assemblies,
                Does.Contain("Everywhere.Mods.Themes"));
            Assert.That(File.Exists(Path.Combine(stageDirectory, "Everywhere.Mods.Api.dll")), Is.False);
            Assert.That(File.Exists(Path.Combine(stageDirectory, "Everywhere.Mods.Themes.dll")), Is.False);
            Assert.That(transitivePaths, Does.Contain("Everywhere.Mods.Api"));
            Assert.That(transitivePaths, Does.Contain("Everywhere.Mods.Themes"));
        }

        // Verify ModTest.targets surfaces transitive dependency stage directories before the tested mod itself.
        var testDir = Path.Combine(_root, "source-consumer-tests");
        Directory.CreateDirectory(testDir);
        var testProject = Path.Combine(testDir, "SourceConsumer.Tests.csproj");
        await File.WriteAllTextAsync(
            testProject,
            $"""
             <Project>
               <Import Project="{Escape(Path.Combine(sdk, "Sdk", "Sdk.props"))}" />
               <PropertyGroup>
                 <TargetFramework>net11.0</TargetFramework>
                 <ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>
                 <EverywhereModRole>Test</EverywhereModRole>
                 <EverywhereModToolsDirectory>{Escape(tools)}</EverywhereModToolsDirectory>
                 <EverywhereHost>{Escape(coreProject)}</EverywhereHost>
                 <EverywhereTestedMod>{Escape(consumerProject)}</EverywhereTestedMod>
               </PropertyGroup>
               <Import Project="{Escape(Path.Combine(sdk, "Sdk", "Sdk.targets"))}" />
             </Project>
             """);

        var testMetaJsonPath = Path.Combine(testDir, "test-meta.json");
        var testMetaResult = await RunAsync(
            testDir,
            "msbuild",
            testProject,
            "-restore",
            "-m",
            "-nodeReuse:false",
            "-p:UseSharedCompilation=false",
            "-target:_EverywhereGenerateTestMetadata",
            "-getItem:AssemblyAttribute",
            "-getResultOutputFile:" + testMetaJsonPath,
            "-nologo",
            "-verbosity:quiet",
            "-property:Configuration=" + _configuration);
        Assert.That(testMetaResult.ExitCode, Is.Zero, testMetaResult.Output);

        using var testMetaJson = JsonDocument.Parse(await File.ReadAllTextAsync(testMetaJsonPath));
        var stagedAttributes = testMetaJson.RootElement
            .GetProperty("Items")
            .GetProperty("AssemblyAttribute")
            .EnumerateArray()
            .Where(static item => item.GetProperty("Identity").GetString() == "System.Reflection.AssemblyMetadataAttribute" &&
                                  item.GetProperty("_Parameter1").GetString() == "Everywhere.Modding.StagedMod")
            .Select(static item => item.GetProperty("_Parameter2").GetString() ?? "")
            .ToArray();
        var apiIndex = Array.FindIndex(stagedAttributes, path => path.Contains("Everywhere.Mods.Api", StringComparison.OrdinalIgnoreCase));
        var themesIndex = Array.FindIndex(stagedAttributes, path => path.Contains("Everywhere.Mods.Themes", StringComparison.OrdinalIgnoreCase));
        var consumerIndex = Array.FindIndex(stagedAttributes, path => path.Contains("source-consumer", StringComparison.OrdinalIgnoreCase));
        Assert.That(apiIndex, Is.GreaterThanOrEqualTo(0), "Transitive everywhere.api stage directory should be emitted.");
        Assert.That(themesIndex, Is.GreaterThanOrEqualTo(0), "Transitive everywhere.themes stage directory should be emitted.");
        Assert.That(consumerIndex, Is.GreaterThan(apiIndex), "Dependency stage directory must precede tested consumer mod.");
        Assert.That(consumerIndex, Is.GreaterThan(themesIndex), "Dependency stage directory must precede tested consumer mod.");
    }

    private async Task<string> BuildBaseLibraryModAsync(
        string sdk,
        string tools,
        string hostDir,
        string folderName,
        string version,
        string outputDirectory
    )
    {
        var dir = Path.Combine(_root, folderName);
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(
            Path.Combine(dir, "BaseApi.cs"),
            $$"""
              using Everywhere.Modding.Abstractions;

              namespace Fixture.Base;

              public static class BaseApi
              {
                  public static string Version => "{{version}}";
              }

              public sealed class BaseEntry : IMod
              {
                  public ValueTask InitializeAsync(IModContext context, CancellationToken cancellationToken) =>
                      ValueTask.CompletedTask;
              }
              """);

        var project = Path.Combine(dir, "Fixture.Base.csproj");
        await File.WriteAllTextAsync(
            project,
            $"""
             <Project>
               <Import Project="{Escape(Path.Combine(sdk, "Sdk", "Sdk.props"))}" />
               <PropertyGroup>
                 <ImplicitUsings>enable</ImplicitUsings>
                 <Nullable>enable</Nullable>
                 <Version>{version}</Version>
                 <AssemblyName>Fixture.Base</AssemblyName>
                 <EverywhereHost>{Escape(hostDir)}</EverywhereHost>
                 <EverywhereModToolsDirectory>{Escape(tools)}</EverywhereModToolsDirectory>
                 <EverywhereModId>fixture.base</EverywhereModId>
                 <EverywhereModEntryType>Fixture.Base.BaseEntry</EverywhereModEntryType>
                 <AppendTargetFrameworkToOutputPath>false</AppendTargetFrameworkToOutputPath>
                 <OutputPath>{Escape(outputDirectory)}/</OutputPath>
               </PropertyGroup>
               <Import Project="{Escape(Path.Combine(sdk, "Sdk", "Sdk.targets"))}" />
             </Project>
             """);

        var result = await RunAsync(dir, "msbuild", project, "-restore", "-target:EverywherePack", "-nologo", "-verbosity:minimal");
        Assert.That(result.ExitCode, Is.Zero, result.Output);
        return Path.Combine(outputDirectory, $"fixture.base-{version}.zip");
    }

    private async Task<ProcessResult> PackConsumerAsync(
        string sdk,
        string tools,
        string hostDir,
        string folderName,
        string dependencyXml,
        string extraProperties
    )
    {
        var dir = Path.Combine(_root, folderName);
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(
            Path.Combine(dir, "Entry.cs"),
            """
            using Everywhere.Modding.Abstractions;
            using Fixture.Base;

            namespace Consumer.Test;

            public sealed class Entry : IMod
            {
                public ValueTask InitializeAsync(IModContext context, CancellationToken cancellationToken)
                {
                    _ = BaseApi.Version;
                    return ValueTask.CompletedTask;
                }
            }
            """);

        var outDir = Path.Combine(dir, "out");
        var project = Path.Combine(dir, "Consumer.Test.csproj");
        await File.WriteAllTextAsync(
            project,
            $"""
             <Project>
               <Import Project="{Escape(Path.Combine(sdk, "Sdk", "Sdk.props"))}" />
               <PropertyGroup>
                 <ImplicitUsings>enable</ImplicitUsings>
                 <Nullable>enable</Nullable>
                 <Version>1.0.0</Version>
                 <AssemblyName>Consumer.Test</AssemblyName>
                 <EverywhereHost>{Escape(hostDir)}</EverywhereHost>
                 <EverywhereModToolsDirectory>{Escape(tools)}</EverywhereModToolsDirectory>
                 <EverywhereModId>consumer.test</EverywhereModId>
                 <EverywhereModEntryType>Consumer.Test.Entry</EverywhereModEntryType>
                 <AppendTargetFrameworkToOutputPath>false</AppendTargetFrameworkToOutputPath>
                 <OutputPath>{Escape(outDir)}/</OutputPath>
                 {extraProperties}
               </PropertyGroup>
               <ItemGroup>
                 {dependencyXml}
               </ItemGroup>
               <Import Project="{Escape(Path.Combine(sdk, "Sdk", "Sdk.targets"))}" />
             </Project>
             """);

        return await RunAsync(dir, "msbuild", project, "-restore", "-target:EverywherePack", "-nologo", "-verbosity:minimal");
    }

    private async Task<string> ExportHostDirectoryAsync(string projectPath)
    {
        var exported = await RunAsync(
            Path.GetDirectoryName(projectPath) ?? _repository,
            "msbuild",
            projectPath,
            "-restore",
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
        return Path.GetDirectoryName(descriptor) ?? throw new AssertionException("Missing host export directory.");
    }

    private async Task<ModManifest> ReadPackedManifestAsync(string archivePath)
    {
        var extractDir = Path.Combine(_root, "inspect-" + Guid.NewGuid().ToString("N"));
        await ZipFile.ExtractToDirectoryAsync(archivePath, extractDir);
        return ModManifestFile.Read(extractDir);
    }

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

    private static string Escape(string value) => SecurityElement.Escape(value);

    private static string EscapeJson(string value) => value.Replace("\\", "\\\\");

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

        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        if (arguments.Length > 0 &&
            string.Equals(arguments[0], "msbuild", StringComparison.OrdinalIgnoreCase) &&
            !arguments.Contains("-nodeReuse:false", StringComparer.OrdinalIgnoreCase))
        {
            start.ArgumentList.Add("-nodeReuse:false");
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

    private sealed record ProcessResult
    {
        public required int ExitCode { get; init; }
        public required string Output { get; init; }
    }
}
