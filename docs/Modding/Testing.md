# Mod Testing Architecture (`Everywhere.Modding.Testing` & `EverywhereStage`)

## 1. Overview & Motivation

The initial mod testing pipeline launched a full desktop host binary (`Everywhere.exe` / `Everywhere` / `Everywhere.app`) via `--run-tests`, hijacked MSBuild's `VSTest` target in `ModTest.targets`, and implemented a custom discovery/filtering/assertion runner (`ModDevTestRunner`, `ModTestLauncher`, `ModDevAssert`, `ModDevTestAttribute`).

In practice, using the desktop executable as the test runner introduces avoidable coupling and complexity:

1. **Source-host vs. runnable-host split**: Most mods target `Everywhere.Core` (`net11.0`) and do not depend on platform entry projects (`Everywhere.Windows`, `Everywhere.Linux`, `Everywhere.Mac`). Requiring a platform desktop binary forces cross-TFM MSBuild invocations (`net11.0` vs. `net11.0-windows` / `net11.0-macos`), risks `BuiltInMods` circular dependencies, and triggers expensive bundle/code-signing builds (15–20 s on macOS) even when only mod or test code changed.
2. **Platform bootstrapper differences**: Desktop entry binaries can diverge from standard .NET `apphost` hosts (for example, `Microsoft.macOS.Sdk` embeds CoreCLR directly without running `hostpolicy`'s `corehost_main`, breaking `AssemblyDependencyResolver`).
3. **Duplicated test infrastructure**: Re-implementing test discovery, VSTest filter parsing, assertion helpers, and process output forwarding duplicates standard `dotnet test` / `Microsoft.NET.Test.Sdk` / NUnit functionality while sacrificing IDE Test Explorer integration, debugging, and standard loggers (`trx`, coverage, blame).

### Core Architectural Inversion

Instead of embedding a test runner inside Everywhere's desktop executable (`Everywhere --run-tests`), **standard `dotnet test` (`testhost`) becomes the test host process**, and Everywhere provides an in-process testing harness (`Everywhere.Modding.Testing` + `Everywhere.Modding.Testing.NUnit`) with an `[EverywhereModTest]` attribute modeled on `Avalonia.Headless.NUnit`'s `[AvaloniaTest]`:

- **`dotnet test` owns process hosting, test discovery, filtering, reporting, and assertions** via standard NUnit (`Assert.That`, `[TestCase]`, `[SetUp]`, `[TearDown]`, `Microsoft.NET.Test.Sdk`).
- **`Everywhere.Modding.Testing` owns the isolated Everywhere runtime environment** inside the test process: Avalonia Headless + Skia setup, isolated temporary data/user/cache directories, core host services with headless platform stubs, `ModEngine` / `IModManager` staging loading, and installed-host assembly/native resolution.
- **`--dev-host` (`Everywhere.exe` / `Everywhere.app --dev-host`) remains focused exclusively on its true job**: launching an isolated sandbox instance for interactive/Agent debugging (`Everywhere.Mods.Creator`'s `manage_mod_dev_host`) and running repository-level platform bundle smoke tests (`ModDevHostTests`).

---

## 2. Test Stratification by Dependency & TFM

Mod tests are stratified according to what the tested mod actually depends on:

| Layer | Target Audience | Test Project TFM | Host Execution Model |
| --- | --- | --- | --- |
| **1. Universal Mod Tests** | Mods targeting `Everywhere.Modding.Abstractions` / `Everywhere.Core` / Avalonia UI | `net11.0` | In-process inside `dotnet test` via `Everywhere.Modding.Testing` (`Avalonia.Headless` + Skia) |
| **2. Platform-Entry Mod Tests** | Mods targeting platform-specific APIs (`Everywhere.Windows`, `Everywhere.Linux`, `Everywhere.Mac`) | Matching platform TFM (e.g. `net11.0-windows10.0.19041.0`, `net11.0`, `net11.0-macos`) | Windows & Linux: in-process isolated DI composition (`ConfigureCommonServices` without single-instance mutex); macOS AppKit/AX: out-of-process `.app` bundle via `ModDevHostService` |
| **3. Platform Bundle Smoke Tests** | Everywhere repository CI / packaging verification | `net11.0` (`Everywhere.Core.Tests`) | Out-of-process `ModDevHostService` launching real `Everywhere.exe` / `Everywhere` / `Everywhere.app` (`ModDevHostTests`) |

> [!NOTE]
> Even though Windows and Linux desktop executables are standard `.NET` apphosts, macOS `Everywhere.app` is a `Microsoft.macOS.Sdk` bundle required for AppKit (`NSApplication` / `CGInterop` / `UNUserNotificationCenter`). Keeping Layer 1 (`net11.0`) decoupled from Layer 2/3 ensures universal mods run fast and uniformly across Windows, Linux, and macOS without touching `.app` bundles.

---

## 3. Architecture & Module Boundaries

### 3.1 `src/Everywhere.Modding.Testing` (Framework-Agnostic Core)

A `net11.0` library providing the runtime harness, independent of NUnit/xUnit:

- **`ModTestHost` & `ModTestHostOptions`**:
  - Configures isolated ephemeral directories (`EVERYWHERE_DATA_DIR`, `EVERYWHERE_USER_DIR`, `EVERYWHERE_CACHE_DIR` / `RuntimeConstants` overrides) with automatic cleanup on disposal.
  - Builds the `Everywhere.Core` service container with lightweight headless no-op stubs for the platform-provided services required by `App` (`IWindowHelper`, `INativeHelper`, `IScreenSelectionService`, `IOverlayInputWatcher`, `ILinkFileOperations`, `IChatPluginDisplaySink` via `HeadlessChatPluginDisplaySink`) and registers `Avalonia.Headless` + Skia (`UseHeadlessDrawing = false` when rendering is needed). `ModTestAvaloniaAppBuilder` merges core resources, data templates, styles, and the `SettingsGroupPanel` / `SettingsItemControl` / `SettingsItemsControl` ControlThemes so `IModSettingsRegistry.CreateView(modId)` renders cleanly inside plain headless `Window` instances.
  - Configures `ModManagerOptions` with `OnlyDevMods = true` (or optional built-in mods when requested), supports deferring initial loading via `ShouldAutoLoadStagedMods = false` and overriding `ModEngineOptions` via `EngineOptions`, and loads staged mod directories via `IModManager.ImportDirectoryAsync` / `ModEngine` without creating ZIP archives.
  - Captures and restores `Application.Current.RequestedThemeVariant` and `SystemAccentColors.ColorOverride` safely on `Dispatcher.UIThread` during setup/teardown.
  - Never acquires the production single-instance `Mutex` or `ApplicationActivationServer` endpoint.
- **`IModTestContext`** (hosted in `Everywhere.Modding.Testing`):
  - `IServiceProvider Services { get; }`
  - `IModCatalog Mods { get; }`
  - `IModManager ModManager { get; }`
  - `string DataDirectory { get; }`
  - `IReadOnlyList<string> StagedModPaths { get; }`
  - `string GetModDataDirectory(string modId)` (validates identifier and returns/creates the active per-mod data directory before or after mod activation)
  - `Task DrainUIAsync(CancellationToken cancellationToken = default)` and `InvokeOnUIThreadAsync(...)` dispatch helpers.
- **`HostAssemblyBootstrap`** (for Installed-Host mode):
  - Reads `[AssemblyMetadata("Everywhere.Modding.HostDirectory", ...)]` and `[AssemblyMetadata("Everywhere.Modding.StagedMods", ...)]` emitted by `Everywhere.Modding.Sdk`.
  - When `EverywhereHost` points to an installed host directory (or `.app` bundle on macOS) rather than `Everywhere.Core.csproj`, a generated `[ModuleInitializer]` invokes `HostAssemblyBootstrap.Initialize()` before test discovery/execution begins.
  - Uses `HostReferenceSet` (`Everywhere.Modding.Packaging`) to register `AssemblyLoadContext.Default.Resolving` and `ResolvingUnmanagedDll` against the installed host's declared managed references and native libraries (`Contents/MonoBundle/` on macOS, install root on Windows/Linux).
- **MonoMod Patches in Source-Host Mode**:
  - When running against `Everywhere.Core.csproj` in-repository, tests either import `Build.Patches.targets` or run against the patched `Everywhere.Core` output graph so patched dependencies (`AvaloniaEdit`, `Svg.Controls.Skia.Avalonia`, `Anthropic`, `OllamaSharp`, `Microsoft.Extensions.AI.OpenAI`) match production runtime behavior.

### 3.2 `src/Everywhere.Modding.Testing.NUnit` (Thin NUnit Adapter)

Modeled directly on `Avalonia.Headless.NUnit`'s `[AvaloniaTest]`, without re-implementing a test framework:

- **`EverywhereModTestAttribute` (`[EverywhereModTest]`)**:
  - Inherits `NUnit.Framework.TestAttribute` and implements `NUnit.Framework.Interfaces.IWrapTestMethod`.
  - Properties:
    - `bool RunOnUIThread { get; init; } = true` (defaulting to UI thread like `[AvaloniaTest]`, with opt-out for pure background tests).
    - `bool OnlyDevMods { get; init; } = true`
    - `bool AllowModLoadFailure { get; init; } = false`
    - `string[]? DevModPaths { get; init; }` (defaults to staged mods declared via MSBuild metadata).
  - Execution behavior:
    1. Ensures the shared/scoped `ModTestHost` and Avalonia Headless session are initialized.
    2. Captures unhandled `Dispatcher.UIThread` exceptions during the test execution window and fails the NUnit test cleanly if any occur.
    3. Invokes the test method (on `Dispatcher.UIThread` when `RunOnUIThread` is `true`, injecting `IModTestContext` or `ModTestHost` if declared as a parameter, or exposing `ModTestHost.Current`).
    4. Drains pending UI dispatcher work and cleans up transient windows opened during the test.
- Standard NUnit `[Test]`, `[TestCase]`, `[SetUp]`, `[TearDown]`, `Assert.That`, `--filter`, `--logger trx`, and IDE debugging all work unchanged.

### 3.3 Distribution Strategy

`Everywhere.Modding.Testing` and `Everywhere.Modding.Testing.NUnit` should be distributed as **NuGet packages alongside `Everywhere.Modding.Sdk`**—**not** bundled inside `Everywhere.Mods.Creator` or end-user Everywhere installers:

1. **Lean end-user installers**: `Build.BuiltInMods.targets` embeds `Everywhere.Mods.Creator` into every user's desktop binary; shipping test harness binaries inside `Creator` would bloat every end-user installation.
2. **CI reproducibility**: External mod CI pipelines (e.g., GitHub Actions) run `dotnet test` without installing desktop Everywhere or enabling the Creator mod.
3. **In-repository ergonomics**: Repository projects (`tests/Everywhere.Core.Tests`, mod sample test projects) use `<ProjectReference>` to `Everywhere.Modding.Testing(.NUnit)` directly, with zero manual prebuild steps.
4. **Offline / Creator integration**: If offline authoring via `Everywhere.Modding.Sdk` is desired, `Everywhere.Modding.Testing*.dll` can optionally be packed under `Everywhere.Modding.Sdk`'s `bundled/` tools layout (same pattern as `StageBundledModSdkAssets` in `Everywhere.Modding.Sdk.csproj`) and referenced automatically when `<EverywhereModRole>Test</EverywhereModRole>`. `Creator` (`prepare_mod_dev_env`) remains responsible only for SDK provisioning and emitting project/test scaffolding hints.

---

## 4. SDK & MSBuild Pipeline (`EverywhereStage` + Standard `dotnet test`)

### 4.1 Split `EverywherePack` into `EverywhereStage` + `EverywherePack`

Currently, `EverywherePack` in `src/Everywhere.Modding.Sdk/Sdk/Sdk.targets` runs `ModPackager.Pack` to filter host-owned assemblies, generate `mod.json`, copy files to a temporary folder, and immediately compress a `.zip` archive.

Refactoring `ModPackager` and `Sdk.targets`:

1. **`EverywhereStage` target** (`mod-stage` CLI subcommand):
   - Performs the exact same host/dependency exclusion (`HostReferenceSet`), manifest generation (`mod.json`), localization/README resolution, and input-fingerprint incrementality check as `Pack`.
   - Materializes the final unpacked mod layout into a deterministic staging directory (e.g., `$(IntermediateOutputPath)everywhere-stage/` or `$(OutputPath)mod-stage/`) and returns that directory path as `TargetOutputs` (`_EverywhereStageOutput`).
   - Skips creating `.zip` archives and avoids re-extracting on the host during tests.
2. **`EverywherePack` target** (`DependsOnTargets="EverywhereStage"`):
   - Archives the staged directory into `$(EverywhereModPackagePath)` (`.zip`) with the existing input-fingerprint up-to-date check.

### 4.2 Replace `VSTest` Hijack in `ModTest.targets`

Remove `<Target Name="VSTest">` and `ModTestLauncher` from `Everywhere.Modding.Sdk`. Instead, when `<EverywhereModRole>Test</EverywhereModRole>`:

1. **Automatic tested-mod staging during `Build`**:
   - Before `CoreCompile` / `Build`, invoke `<MSBuild Projects="@(_EverywhereTestedModProject)" Targets="EverywhereStage" RemoveProperties="$(_EverywhereHostPropertiesToRemove);TargetFramework" />` to obtain staged mod directory paths.
   - Because `EverywhereStage` uses input fingerprinting, unchanged mods are no-ops and edited mods restage automatically on `dotnet test` with no manual `EverywherePack` step.
2. **Emit MSBuild assembly metadata**:
   - Emit `[assembly: AssemblyMetadata("Everywhere.Modding.HostDirectory", "$(_EverywhereEffectiveHostDirectory)")]` (empty in pure source mode where assemblies are already in the bin folder, or pointing to the installed host directory / `.app` bundle).
   - Emit `[assembly: AssemblyMetadata("Everywhere.Modding.StagedMods", "...")]` listing staged mod directories from `@(_EverywhereTestedModProject)` and `@(EverywhereTestDevMod)`.
3. **Installed-Host `[ModuleInitializer]` generation**:
   - When `_EverywhereIsSourceHost != true`, generate a small C# source file in `$(IntermediateOutputPath)` containing `[ModuleInitializer]` that calls `HostAssemblyBootstrap.Initialize(hostDirectory)`.
   - When `_EverywhereIsSourceHost == true` (`EverywhereHost` points to `Everywhere.Core.csproj`), standard `<ProjectReference>` copy-local / MSBuild graph puts all host dependencies directly in the test project's output directory; `dotnet test` compiles `Everywhere.Core`, the mod, and the test project together in one incremental graph with **zero manual prebuilds**.

### 4.3 Summary of Both Developer Workflows

- **Workflow A — Source Host (Repository / Contributor)**
  1. Edit `Everywhere.Core`, mod code, and test code (`[EverywhereModTest]`).
  2. Run `dotnet test MyMod.Tests.csproj` (or `dotnet test` from IDE/CLI).
  3. MSBuild incrementally compiles `Everywhere.Core` → compiles & stages `MyMod` (`EverywhereStage`) → compiles `MyMod.Tests` → `testhost` executes `[EverywhereModTest]` in-process on `Avalonia.Headless`.

- **Workflow B — Installed Host (External Mod Author)**
  1. Set `<EverywhereHost>/path/to/Everywhere</EverywhereHost>` (or `.app` on macOS) in `Everywhere.local.props`.
  2. Edit mod code and test code.
  3. Run `dotnet test MyMod.Tests.csproj`.
  4. MSBuild imports compile references via `EverywhereImportHost` (`Private="false"`), stages `MyMod`, generates the `[ModuleInitializer]`, and `testhost` resolves host managed/native binaries from the installed host directory and runs `[EverywhereModTest]` in-process.

---

## 5. White-Box vs. Black-Box ALC Semantics

- **Default (Black-Box / Contract Testing)**:
  - The test project declares `<EverywhereTestedMod>../MyMod/MyMod.csproj</EverywhereTestedMod>` without a direct `<ProjectReference>` (or with `ReferenceOutputAssembly="false"`).
  - `ModTestHost` imports the staged mod directory into `ModEngine`'s collectible `AssemblyLoadContext`. Tests verify behavior through `IModTestContext.Services`, `IModTestContext.Mods`, chat plugins, navigation routes, and Avalonia UI trees.
- **Optional White-Box Testing**:
  - If a test project adds a compile-time `<ProjectReference Include="../MyMod/MyMod.csproj" Private="false" />` to reference internal/public mod types directly, `ModTest.targets` can ensure `Private="false"` (preventing a duplicate copy of `MyMod.dll` in the test output folder) and `ModTestHost` hooks `AssemblyLoadContext.Default.Resolving` (or a dedicated test-ALC bridge) to resolve the tested mod assembly from `ModEngine`'s active mod ALC.
  - Because `ModEngine` runs inside the same `dotnet test` process and is owned by `ModTestHost`, both contexts share the exact runtime `System.Type` identity without `InvalidCastException` or split static state.

---

## 6. Migration & Retirement Plan

### 6.1 Components to Retire

- **CLI flags** in [EverywhereCommandLine.cs](file:///Volumes/T7/Source/Everywhere/src/Everywhere.Core/CommandLine/EverywhereCommandLine.cs):
  - `--run-tests` (`RunTestsOption`)
  - `--test-filter` (`TestFilterOption`)
  - `--list-tests` (`ListTestsOption`)
  - `--allow-mod-load-failure` (`AllowModLoadFailureOption`)
  - Corresponding properties on `ModDevHostRuntimeOptions`.
- **In-host test runner & launcher**:
  - `src/Everywhere.Core/Modding/DevHost/ModDevTestRunner.cs`
  - `src/Everywhere.Modding.Sdk/ModTestLauncher.cs`
  - `src/Everywhere.Modding.Abstractions/ModDevAssert.cs`
  - `src/Everywhere.Modding.Abstractions/ModDevTestAttribute.cs` (superseded by `EverywhereModTestAttribute` in `Everywhere.Modding.Testing.NUnit`)
  - `src/Everywhere.Modding.Abstractions/IModDevTestContext.cs` (superseded by `IModTestContext` in `Everywhere.Modding.Testing`)
  - `VSTest` target override in `src/Everywhere.Modding.Sdk/Sdk/ModTest.targets`
  - `ModDevTestRunnerTests.cs` (replaced by tests covering `Everywhere.Modding.Testing`, `EverywhereStage`, and `[EverywhereModTest]`).

### 6.2 Components to Retain

- `--dev-host`, `--headless`, `--control-pipe`, `--only-dev-mods`, `--dev-mod` in `EverywhereCommandLine` and platform `Program.cs` entry points.
- `ModDevHostService`, `ModDevHostRpcServer`, and `CreatorChatPlugin`'s `manage_mod_dev_host` / `manage_mod` tools.
- Platform bundle smoke tests (`ModDevHostTests`) verifying real packaged binaries (`Everywhere.exe`, `Everywhere`, `Everywhere.app`) launch cleanly in isolated `--dev-host --headless` mode and handle IPC/loading.
- All macOS build/bundle/IPC/native-resolver fixes (`LinkMode=None`, `mod-host.json` + `Everywhere.deps.json` bundling, compact `ew.dh.*` pipe names, `ModNativeResolver` `hostpolicy` fallback).

### 6.3 Phased Implementation Roadmap

1. **Phase 1 — `EverywhereStage`**:
   - Refactor `ModPackager` to support staging without ZIP compression, add `mod-stage` in `Everywhere.Modding.Sdk`, and expose `EverywhereStage` in `Sdk.targets` (`EverywherePack` depends on `EverywhereStage`).
   - Update `ModDevHostTests` to use MSBuild-staged/injected paths (or `ProjectReference` targets like `PackThemesModForTests`) instead of fragile recursive `bin/` scanning where appropriate.
2. **Phase 2 — `Everywhere.Modding.Testing` & `Everywhere.Modding.Testing.NUnit`**:
   - Create `src/Everywhere.Modding.Testing` (`ModTestHost`, `IModTestContext`, headless platform stubs, `HostAssemblyBootstrap`, isolated data directories).
   - Create `src/Everywhere.Modding.Testing.NUnit` (`[EverywhereModTest]` attribute inheriting `TestAttribute` + `IWrapTestMethod`, UI-thread execution, dispatcher exception capture).
   - Validate static state isolation across multiple `[EverywhereModTest]` cases in one `dotnet test` process.
3. **Phase 3 — SDK `ModTest.targets` Rewrite**:
   - Replace the `VSTest` override with `EverywhereStage` automation, `[AssemblyMetadata]` emission, installed-host `[ModuleInitializer]` generation, and white-box `Private="false"` protection.
   - Test both Source Host (`Everywhere.Core.csproj`) and Installed Host (`.exe`, Linux dir, macOS `.app`) flows end-to-end.
4. **Phase 4 — Test Migration & Cleanup**:
   - Port sample/mod tests to NUnit + `[EverywhereModTest]`.
   - Remove `--run-tests` CLI flags, `ModDevTestRunner`, `ModTestLauncher`, `ModDevAssert`, and legacy documentation; update `docs/Modding.md` and `everywhere-mod` skill references.

---

## 7. Key Technical Risks & Verification Gates

1. **Installed-Host Native Library Resolution**:
   - On Windows/Linux/macOS, `Avalonia.Headless` + `SkiaSharp` + `SQLite` require native binaries (`libSkiaSharp`, `libHarfBuzzSharp`, `libe_sqlite3`, etc.). `HostAssemblyBootstrap` must resolve both managed assemblies from `HostReferenceSet` and native binaries from the installed host root / `Contents/MonoBundle/` / `runtimes/{rid}/native/` (including macOS `lib*.dylib` naming).
2. **MonoMod-Patched Dependencies in Source-Host Mode**:
   - `Everywhere.Core` depends on assemblies woven by `Everywhere.BuildTask.Patcher` (`Build.Patches.targets`). Test projects referencing `Everywhere.Core.csproj` must preserve those patched binaries cleanly without pulling unpatched copies from NuGet.
3. **Static State Isolation Across Sequential Tests**:
   - `App`, `ServiceLocator`, `AppearanceManager`, `ShadUI.Themes.SystemAccentColors`, and `RuntimeConstants` hold process-wide static state (currently reset via reflection in `AvaloniaHeadlessTestApp`). `ModTestHost` should initialize the Avalonia Headless application once per test assembly/session (matching `Avalonia.Headless.NUnit` semantics) while isolating `HostServiceContainer`, `RuntimeConstants` writable folders, and `ModEngine` per test or explicit host scope, avoiding static reset races.
4. **Verification Matrix**:
   - Source Host (`Everywhere.Core.csproj`): `dotnet test` after clean build, after editing mod code only, and after editing test code only—all with zero manual prebuild/pack commands.
   - Installed Host (Windows folder, Linux folder, macOS `Everywhere.app` and parent dir): `dotnet test` resolving host binaries from install location with no source repo dependency.
   - Bundle Smoke (`ModDevHostTests`): continues passing against real packaged desktop binaries on Windows, Linux, and macOS.

---

## 8. Dogfooding Lessons & Practical Testing Conventions

Migrating the built-in mods (`Everywhere.Mods.Sample`, `Everywhere.Mods.Themes`, `Everywhere.Mods.Creator`, `Everywhere.Mods.Everything`) into standalone `<EverywhereModRole>Test</EverywhereModRole>` projects surfaced several important runtime and authoring conventions:

1. **Pump the UI Dispatcher for Manual `ModTestHost` Calls**:
   `Avalonia.Headless.HeadlessUnitTestSession` only pumps `Dispatcher.UIThread` while executing inside `session.Dispatch(...)`. Tests using `[EverywhereModTest]` run inside `Dispatch` automatically; tests using plain `[Test]` + `ModTestHost.CreateAsync(...)` directly must wrap `ModManager` lifecycle calls (`ImportDirectoryAsync`, `ImportLocalBatchAsync`, `SetEnabledAsync`) inside `await host.InvokeOnUIThreadAsync(...)` whenever the mod (e.g. `ThemesMod`, `CreatorMod`, `EverythingMod`, navigation mods) dispatches work onto `Dispatcher.UIThread` during startup or retirement.
2. **Filter `NativePlugins` by `Key` Rather Than Assuming an Empty Host**:
   Full `ModTestHost` composition (`ShouldRegisterCoreServices = true`) registers Everywhere's built-in `BuiltInChatPlugin` implementations via `AddChatEssentials()`. Mod tests should locate their plugin by `Key` (for example `p.Key == "mod.creator"`) rather than asserting `NativePlugins.Single()` or `Is.Empty` after unloading.
3. **Keep Synthetic Dependent-Mod Fixtures Free of Test-Runner Assemblies**:
   Never copy the test assembly itself into a synthetic dependent-mod fixture directory: test assemblies reference `Everywhere.Modding.Testing.NUnit` / `NUnit`, which are excluded from `HostAssemblyCatalog` and fail `ModReferenceValidator` with `UndeclaredDependency`. Emit minimal throwaway fixture assemblies with `System.Reflection.Emit.PersistedAssemblyBuilder` (or reference another staged mod via `<EverywhereTestedMod>`) instead.
4. **Distinguish Pure Service Unload from Custom Avalonia `Control` Unload**:
   Pure service/resource mods (`Themes`, `Creator`, `Everything`) are verified for deterministic collectible hot unload (`ModOperationStatus.Applied` and `IsRestartRequired == false`). Mods registering custom Avalonia `Control` / `UserControl` subclasses (`Sample`) may trigger Avalonia internal type/property caches and report `ModOperationStatus.RestartRequired` (`CollectionUnconfirmed`) while cleanly detaching UI navigation items and `LocaleManager` providers.
5. **Pre-Warm Reactive & Built-In Plugin Statics Outside Collectible Contexts**:
   `ModActivation` runs mod initialization inside `AssemblyLoadContext.EnterContextualReflection()`. If the first `System.Reactive` / `DynamicData` subscription (`SourceList` / `SourceCache` + `ObserveOnAvaloniaDispatcher`) or lazy `IChatPluginManager` construction occurs inside a mod callback, static schedulers or caches can capture the mod's collectible `AssemblyLoadContext` and cause `CollectionUnconfirmed` on unload. `ModManager` invokes `AvaloniaSchedulerExtension.EnsureReactiveRuntimeInitialized()` and materializes optional `IChatPluginManager` before creating `ModEngine`.
6. **MSBuild Ordering & Portable Testing of Platform-Specific Mods**:
   `_EverywhereStageTestedMods` in `ModTest.targets` depends on `ResolveProjectReferences` so host/SDK tool outputs are always built before `EverywhereStage` runs. In addition, a portable `net11.0` test project (such as `Everywhere.Mods.Everything.Tests`) can cleanly build and stage a platform-targeted mod (`Everywhere.Mods.Everything`, `win-x64`) on non-Windows hosts to validate `mod.json`, localized `README` resolution, and clean non-Windows `ModState.Skipped` handling without RID conflicts.
