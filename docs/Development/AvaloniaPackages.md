# Avalonia packages and the NuGet overlay

## Restore without replacing the shared cache

Open the platform solution in your IDE, or build from the repository root with
the SDK selected by `global.json`. No separate seed command is required:

```sh
dotnet build src/Everywhere.Windows/Everywhere.Windows.csproj
```

Use the appropriate platform project on macOS or Linux. Ordinary `dotnet restore`
also seeds automatically, and the packaging CI uses the same path. During restore
graph preparation, an MSBuild target restores any missing private packages.
A warm overlay skips the seed restore entirely. `SeedPackages.props` owns the
versions and inventory for both central package references and `PackageDownload`:

- `Avalonia`, `Avalonia.Native`, and `Avalonia.Win32`;
- `Microsoft.ML.Tokenizers` and `Microsoft.ML.Tokenizers.Data.O200kBase`;
- `OfficeCLI`, `Porta.Pty`, `Porta.Pty.Native`, and `EverythingNetCore`;
- `MessagePack`, `MessagePack.Annotations`, and `MessagePackAnalyzer`.

Seeding downloads these packages without expanding their dependency graphs. All
private packages must be in the overlay, even when their versions differ from
upstream. An official package with the same future version cannot be selected
from the shared fallback instead.

The inventory is also recorded as `PackageDownload` restore inputs in host
projects. Adopting or changing the inventory therefore refreshes old assets and
generated package imports that previously pointed into fallback, without clearing
the shared cache. These entries do not become transitive package dependencies.

### Builds without restore never seed

`dotnet build`, `run`, `test`, and `publish` normally perform an implicit restore;
that phase prepares the private packages automatically. With `--no-restore`,
the build checks existing package metadata but does not start a seed restore.
A missing package produces `EVERYWHERENUGET001`: run a normal `dotnet restore`
with the same configuration and overlay, then retry. A wrong source produces
`EVERYWHERENUGET002` rather than silently using the conflicting package.
IDE design-time asset resolution is also read-only.

Automatic downloads are attached to NuGet's classic restore graph and static-graph
restore-input targets, not the shared `CollectPackageReferences` or
`ResolvePackageAssets` targets. IDEs must invoke MSBuild restore to run these
hooks. In Rider, select the MSBuild restore engine if the embedded engine bypasses
custom targets; do not add a separate seed command. First-open Rider restore has
not yet been validated for this migration.

### Keep the shared cache as a read-only fallback

The repository `.nuget/packages` directory is the writable overlay. The shared
cache is a read-only NuGet fallback: existing ordinary packages are used in place,
while missing versions go into the overlay. `EverywhereSharedPackagesPath` defaults
to `NUGET_PACKAGES`, or the user's `.nuget/packages` directory if unset. If your
shared cache is configured elsewhere, pass its actual location explicitly:

```powershell
dotnet restore Everywhere.Windows.slnx -p:EverywhereSharedPackagesPath=D:/Caches/NuGet
```

When overriding `RestorePackagesPath` (or `--packages`), the automatic seed uses
that same overlay. The seed disables fallback and uses only the private source,
independently of the application's framework, runtime, and source overrides.
A failed seed restore stops the build with the NuGet error; retry the normal
restore after resolving network or feed access. A guard rejects overlay entries
whose NuGet source metadata is not the private feed. If it finds an official
package in the overlay, stop builds, remove only the named package/version
directory, and restore normally. Do not clear the shared cache.
Source metadata is a provenance check, not a cryptographic content attestation.

The automatic seed still runs if the shared cache already contains the private
fork: fallback alone cannot distinguish it from an official package with the same
ID/version. Add private IDs and versions to `SeedPackages.props` and route them
in the repository's `nuget.config`; neither developers nor CI need a new command.
The offline Mod SDK regression reads the actual restored package folders rather
than assuming every dependency is stored in the overlay.

## Three distinct Avalonia package revisions

`Directory.Packages.props` keeps upstream `AvaloniaVersion=12.2.1` separate from
`AvaloniaForkVersion=12.2.1.1` in `SeedPackages.props`. `Avalonia`, `Avalonia.Native`,
and `Avalonia.Win32` use the latter. Desktop entry projects reference both platform packages explicitly,
so the official Desktop dependency graph cannot select an old platform backend.
The SVG patch explicitly references the fork main package for the same reason.
Exact package source mappings route these three IDs to Sylinko; other Avalonia
packages retain their existing source and independent versioning rules.

The fourth package-version component distinguishes the fork release from official 12.2.1;
seeding provides isolation even if the same version appears on another source.
Assemblies retain upstream 12.2.1.0. A new published fork needs a new fourth component;
do not republish different bytes at an existing version. Existing compiled mods
implementing the old Everywhere Win32 interfaces must be rebuilt for
`Avalonia.Win32.Interop`; no obsolete interface shim remains.

## Build and consume unpublished packages

The producer `Sylinko/Avalonia` has one version manifest (`build/SylinkoRelease.props`)
and one workflow (`.github/workflows/sylinko-avalonia.yml`). It builds the main package
on Linux, Win32 on Windows, and Native on macOS; checks the complete set; and only
publishes when explicitly requested. Default dispatch is build-only. Local scripts
and checks are documented in the producer's `docs/sylinko/release.md`.

For local application validation, create a temporary NuGet configuration outside
this repository. Add the producer artifact directories and map the three exact IDs
to those local sources instead of the private source. Retain the other mappings.
Create an external MSBuild props file that sets `EverywhereSeedConfigFile` to that
configuration and updates the `Source` metadata of the corresponding
`EverywhereSeedPackage` items to those artifact directories. Pass its absolute path
as `EverywherePrivatePackagesOverride` to both restore and builds without restore,
and pass the temporary NuGet configuration to the application restore as well.
The seed explicitly forwards the override file and overlay to its child project.

The override can update `Version` metadata when testing a different package revision;
central references and downloads then use the same version. Sources remain checked
per package, and fallback remains disabled for the seed. Without an explicit override,
all private packages must come from the Sylinko feed. Use a fresh isolated overlay
when repacking an unpublished version so old cache entries cannot hide changed bytes.
Do not add workstation paths to committed configuration.

`Avalonia.Native` requires a matching macOS universal dylib. Building its managed
project on Windows is useful but is not a distributable Native package. The published
12.2.1.1 package includes the x64/arm64 universal dylib; application behavior on macOS
still needs validation on a Mac with that managed/native pair. For a new package ID,
merge its `bucket/<id>/package.yml` feed registration before publication; the Win32
registration is already present.

## Validate the resolved result

Run `pwsh -File scripts/NuGetSeed/Test-Seed.ps1` to exercise the restore contract
with local fixture feeds, without downloading published forks. It covers conflicting
public fallback, migration of old generated imports, read-only no-restore/design-time
builds, warm-cache skips, invalid source rejection, and classic/static-graph restore.

Inspect `obj/project.assets.json` for the selected package versions and ordered
`packageFolders`, then inspect each resolved package's `.nupkg.metadata` for its
source. All twelve private packages must resolve from the overlay and their declared source;
unchanged ordinary packages may resolve from the shared fallback. Four-part fork
versions must appear exactly once in the application graph, with no NU1107 conflict.
Check output assembly versions and confirm that `Avalonia.Win32.dll` is no longer
listed in the application's MonoMod patch output.

Native acceptance includes passive panels, popup focus, IME, hide/reuse, and
fullscreen spaces. Windows acceptance includes click-focus policy, IME commits,
custom corner clips, and composition resource lifetime. Color/brush transitions
and RGB Composition interpolation use premultiplied linear sRGB; transparent hidden
RGB no longer causes light/dark flashes. Composition's previous encoded-space
opaque midpoint intentionally changes; HSL interpolation is unchanged.
