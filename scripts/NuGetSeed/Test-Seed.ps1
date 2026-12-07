# Regression coverage for private-package isolation and the no-restore contract.
# All packages and feeds are local fixtures; no published fork packages are required.
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$testParent = Join-Path $repository '.build/seed-tests'
$testRoot = Join-Path $testParent ([Guid]::NewGuid().ToString('N'))
$privateFeed = Join-Path $testRoot 'private-feed'
$publicFeed = Join-Path $testRoot 'public-feed'
$sharedCache = Join-Path $testRoot 'shared-cache'
$overlay = Join-Path $testRoot 'overlay'
$overrideFile = Join-Path $testRoot 'private-packages.props'
$configFile = Join-Path $testRoot 'nuget.config'
$projectFile = Join-Path $testRoot 'App.csproj'
$seedDirectory = [Security.SecurityElement]::Escape($PSScriptRoot.Replace('\', '/'))

function Write-FixturePackage([string] $Feed, [string] $Id, [string] $Marker) {
    $package = Join-Path $Feed "$Id.1.0.0.nupkg"
    $archive = [IO.Compression.ZipFile]::Open($package, [IO.Compression.ZipArchiveMode]::Create)
    try {
        $entries = @{
            "$Id.nuspec" = "<package><metadata><id>$Id</id><version>1.0.0</version><authors>Everywhere</authors><description>Seed regression fixture</description></metadata></package>"
            'marker.txt' = $Marker
        }
        if ($Id -eq 'Everywhere.Seed.Fixture') {
            $entries["build/$Id.props"] = "<Project><PropertyGroup><SeedFixtureOrigin>$Marker</SeedFixtureOrigin></PropertyGroup></Project>"
        }
        foreach ($name in $entries.Keys) {
            $writer = [IO.StreamWriter]::new($archive.CreateEntry($name).Open())
            try { $writer.Write($entries[$name]) } finally { $writer.Dispose() }
        }
    }
    finally { $archive.Dispose() }
}

function Invoke-DotNet([string[]] $Arguments, [string] $ExpectedError = '') {
    $start = [Diagnostics.ProcessStartInfo]::new('dotnet')
    $start.WorkingDirectory = $repository
    $start.UseShellExecute = $false
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    # Fixture configuration must not inherit a developer's local package-validation overrides.
    $start.Environment.Remove('EverywherePrivatePackagesOverride') | Out-Null
    $start.Environment.Remove('EverywhereSharedPackagesPath') | Out-Null
    foreach ($argument in $Arguments) { $start.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::Start($start)
    $stdout = $process.StandardOutput.ReadToEndAsync()
    $stderr = $process.StandardError.ReadToEndAsync()
    $process.WaitForExit()
    $output = $stdout.GetAwaiter().GetResult() + $stderr.GetAwaiter().GetResult()
    $exitCode = $process.ExitCode
    $process.Dispose()
    if ($ExpectedError) {
        if ($exitCode -eq 0 -or -not $output.Contains($ExpectedError)) {
            throw "Expected $ExpectedError, exit $exitCode`n$output"
        }
    }
    elseif ($exitCode -ne 0) { throw "dotnet exited $exitCode`n$output" }
    return $output
}

function Assert-PrivatePackages([string] $Cache) {
    foreach ($id in @('everywhere.seed.fixture', 'everywhere.seed.unused')) {
        $marker = [IO.File]::ReadAllText((Join-Path $Cache "$id/1.0.0/marker.txt"))
        if ($marker -ne 'private') { throw "Wrong package selected: $id ($marker)" }
    }
    if (Test-Path (Join-Path $Cache 'everywhere.seed.shared')) {
        throw 'An ordinary package was copied instead of reused from fallback.'
    }
    if ([IO.File]::ReadAllText((Join-Path $sharedCache 'everywhere.seed.fixture/1.0.0/marker.txt')) -ne 'public') {
        throw 'Restore modified the shared cache.'
    }
}

New-Item -ItemType Directory -Path $privateFeed, $publicFeed -Force | Out-Null
try {
    foreach ($id in @('Everywhere.Seed.Fixture', 'Everywhere.Seed.Unused')) {
        Write-FixturePackage $privateFeed $id 'private'
        Write-FixturePackage $publicFeed $id 'public'
    }
    Write-FixturePackage $publicFeed 'Everywhere.Seed.Shared' 'public'
    $privateXml = [Security.SecurityElement]::Escape($privateFeed.Replace('\', '/'))
    $publicXml = [Security.SecurityElement]::Escape($publicFeed.Replace('\', '/'))
    $sharedXml = [Security.SecurityElement]::Escape($sharedCache.Replace('\', '/'))
    $overlayXml = [Security.SecurityElement]::Escape($overlay.Replace('\', '/'))
    $overrideXml = [Security.SecurityElement]::Escape($overrideFile.Replace('\', '/'))
    $configXml = [Security.SecurityElement]::Escape($configFile.Replace('\', '/'))
    Set-Content $configFile @"
<configuration>
  <packageSources><clear /><add key="private" value="$privateXml" /><add key="public" value="$publicXml" /></packageSources>
  <fallbackPackageFolders><clear /></fallbackPackageFolders>
  <packageSourceMapping>
    <clear />
    <packageSource key="private"><package pattern="Everywhere.Seed.Fixture" /><package pattern="Everywhere.Seed.Unused" /></packageSource>
    <packageSource key="public"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
"@
    Set-Content $overrideFile @"
<Project>
  <PropertyGroup><EverywhereSeedConfigFile>$configXml</EverywhereSeedConfigFile></PropertyGroup>
  <ItemGroup>
    <EverywhereSeedPackage Remove="@(EverywhereSeedPackage)" />
    <EverywhereSeedPackage Include="Everywhere.Seed.Fixture;Everywhere.Seed.Unused" Version="1.0.0" Source="$privateXml" />
  </ItemGroup>
  <Target Name="RejectUnexpectedSeedRestore" BeforeTargets="Restore"
          Condition="'`$(EverywhereIsSeedProject)' == 'true' And '`$(SeedMustNotRestore)' == 'true'">
    <Error Text="UnexpectedSeedRestore" />
  </Target>
</Project>
"@
    # Populate a genuine NuGet fallback with conflicting public packages first.
    $publicConfig = Join-Path $testRoot 'public.config'
    Set-Content $publicConfig "<configuration><packageSources><clear /><add key=`"public`" value=`"$publicXml`" /></packageSources><packageSourceMapping><clear /></packageSourceMapping><fallbackPackageFolders><clear /></fallbackPackageFolders></configuration>"
    $publicProject = Join-Path $testRoot 'Public.csproj'
    Set-Content $publicProject @"
<Project>
  <PropertyGroup><ImportDirectoryBuildProps>false</ImportDirectoryBuildProps><ImportDirectoryBuildTargets>false</ImportDirectoryBuildTargets><ImportDirectoryPackagesProps>false</ImportDirectoryPackagesProps></PropertyGroup>
  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
  <PropertyGroup><TargetFramework>net11.0</TargetFramework><NuGetAudit>false</NuGetAudit></PropertyGroup>
  <ItemGroup><PackageDownload Include="Everywhere.Seed.Fixture;Everywhere.Seed.Unused;Everywhere.Seed.Shared" Version="[1.0.0]" /></ItemGroup>
  <Import Project="Sdk.targets" Sdk="Microsoft.NET.Sdk" />
</Project>
"@
    Invoke-DotNet @('restore', $publicProject, '--configfile', $publicConfig, '--packages', $sharedCache, '-v:quiet') | Out-Null
    Set-Content $projectFile @"
<Project>
  <PropertyGroup><ImportDirectoryBuildProps>false</ImportDirectoryBuildProps><ImportDirectoryBuildTargets>false</ImportDirectoryBuildTargets><ImportDirectoryPackagesProps>false</ImportDirectoryPackagesProps></PropertyGroup>
  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework><NuGetAudit>false</NuGetAudit>
    <OutputType>Exe</OutputType><EnableDefaultCompileItems>false</EnableDefaultCompileItems>
    <RestorePackagesPath>$overlayXml</RestorePackagesPath><EverywhereSharedPackagesPath>$sharedXml</EverywhereSharedPackagesPath>
    <EverywherePrivatePackagesOverride>$overrideXml</EverywherePrivatePackagesOverride><RestoreConfigFile>$configXml</RestoreConfigFile>
  </PropertyGroup>
  <Import Project="$seedDirectory/Overlay.props" />
  <Import Project="$seedDirectory/SeedPackages.props" />
  <ItemGroup><PackageReference Include="Everywhere.Seed.Fixture;Everywhere.Seed.Shared" Version="1.0.0" /><Compile Include="Program.cs" /></ItemGroup>
  <Import Project="Sdk.targets" Sdk="Microsoft.NET.Sdk" />
  <Import Project="$seedDirectory/VerifySeed.targets" Condition="'`$(SeedEnabled)' != 'false'" />
</Project>
"@
    Set-Content (Join-Path $testRoot 'Program.cs') 'System.Console.WriteLine("Seed fixture");'
    # No-restore and design-time work must never turn into a hidden restore.
    Invoke-DotNet @('build', $projectFile, '--no-restore', '-p:SeedMustNotRestore=true', '-v:quiet') 'EVERYWHERENUGET001' | Out-Null
    Invoke-DotNet @('publish', $projectFile, '--no-restore', '-p:SeedMustNotRestore=true', '-v:quiet') 'EVERYWHERENUGET001' | Out-Null
    Invoke-DotNet @('run', '--project', $projectFile, '--no-restore', '-p:SeedMustNotRestore=true', '-v:quiet') 'EVERYWHERENUGET001' | Out-Null
    Invoke-DotNet @('msbuild', $projectFile, '-t:CollectPackageReferences', '-p:SeedMustNotRestore=true', '-v:quiet') | Out-Null
    Invoke-DotNet @('msbuild', $projectFile, '-t:ResolvePackageAssets', '-p:DesignTimeBuild=true', '-p:SeedMustNotRestore=true', '-v:quiet') 'EVERYWHERENUGET001' | Out-Null
    if (Test-Path (Join-Path $overlay 'everywhere.seed.fixture')) { throw 'A no-restore operation downloaded packages.' }
    Write-Output 'PASS: cold no-restore and design-time operations perform no seed restore.'

    # Simulate an existing checkout whose assets and generated imports still select public fallback.
    Invoke-DotNet @('build', $projectFile, '-p:SeedEnabled=false', '-v:quiet') | Out-Null
    $oldOrigin = Invoke-DotNet @('msbuild', $projectFile, '-getProperty:SeedFixtureOrigin', '-nologo')
    if ($oldOrigin.Trim() -ne 'public') { throw "Expected a pre-seed public import, got $oldOrigin" }
    Invoke-DotNet @('build', $projectFile, '-v:quiet') | Out-Null
    Assert-PrivatePackages $overlay
    $newOrigin = Invoke-DotNet @('msbuild', $projectFile, '-getProperty:SeedFixtureOrigin', '-nologo')
    if ($newOrigin.Trim() -ne 'private') { throw "Stale fallback import survived seeding: $newOrigin" }
    Write-Output 'PASS: implicit restore migrates stale fallback imports, seeds all private packages, and reuses ordinary packages.'

    Invoke-DotNet @('build', $projectFile, '--no-restore', '-p:SeedMustNotRestore=true', '-v:quiet') | Out-Null
    Invoke-DotNet @('publish', $projectFile, '--no-restore', '-p:SeedMustNotRestore=true', '-v:quiet') | Out-Null
    Invoke-DotNet @('run', '--project', $projectFile, '--no-restore', '-p:SeedMustNotRestore=true', '-v:quiet') | Out-Null
    Invoke-DotNet @('restore', $projectFile, '-p:SeedMustNotRestore=true', '-v:quiet') | Out-Null
    Write-Output 'PASS: warm build and restore do not invoke the seed project.'

    $metadataFile = Join-Path $overlay 'everywhere.seed.unused/1.0.0/.nupkg.metadata'
    $metadata = [IO.File]::ReadAllText($metadataFile)
    [IO.File]::Delete($metadataFile)
    Invoke-DotNet @('build', $projectFile, '--no-restore', '-p:SeedMustNotRestore=true', '-v:quiet') 'EVERYWHERENUGET001' | Out-Null
    if (Test-Path $metadataFile) { throw 'No-restore repaired a missing seed package.' }
    [IO.File]::WriteAllText($metadataFile, $metadata)
    $wrongMetadata = $metadata | ConvertFrom-Json
    $wrongMetadata.source = $publicFeed
    $wrongMetadata | ConvertTo-Json | Set-Content $metadataFile
    Invoke-DotNet @('restore', $projectFile, '-v:quiet') 'EVERYWHERENUGET002' | Out-Null
    [IO.File]::WriteAllText($metadataFile, $metadata)
    Write-Output 'PASS: missing and wrong-source packages fail without silently accepting fallback.'

    $staticOverlay = Join-Path $testRoot 'static-overlay'
    Invoke-DotNet @('restore', $projectFile, '--packages', $staticOverlay, '-p:RestoreUseStaticGraphEvaluation=true', '-v:quiet') | Out-Null
    Assert-PrivatePackages $staticOverlay
    Write-Output 'PASS: static-graph restore seeds a fresh custom overlay.'

    $solution = Join-Path $testRoot 'Fixture.slnx'
    Set-Content $solution '<Solution><Project Path="App.csproj" /></Solution>'
    $solutionOverlay = Join-Path $testRoot 'solution-overlay'
    Invoke-DotNet @('restore', $solution, '--packages', $solutionOverlay, '-v:quiet') | Out-Null
    Assert-PrivatePackages $solutionOverlay
    Write-Output 'PASS: solution restore seeds a fresh custom overlay.'
}
finally {
    $resolvedRoot = [IO.Path]::GetFullPath($testRoot)
    $allowedParent = [IO.Path]::GetFullPath($testParent) + [IO.Path]::DirectorySeparatorChar
    if (-not $resolvedRoot.StartsWith($allowedParent, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing cleanup outside $allowedParent"
    }
    Remove-Item -LiteralPath $resolvedRoot -Recurse -Force
}
