# Mod Testing Architecture (`Everywhere.Modding.Testing` & `EverywhereStage`)

## 1. Overview & Architecture

Everywhere mod testing uses standard **`dotnet test` (`testhost`)** as the test host process paired with the in-process **`Everywhere.Modding.Testing`** runtime harness and test-framework adapters (starting with **`Everywhere.Modding.Testing.NUnit`**).

- **`dotnet test` owns process hosting, test discovery, filtering, reporting, and assertions** via standard NUnit (`Assert.That`, `[TestCase]`, `[SetUp]`, `[TearDown]`, `Microsoft.NET.Test.Sdk`), supporting IDE Test Explorer, debugging, `--filter`, and standard loggers (`trx`, coverage, blame).
- **`Everywhere.Modding.Testing` owns the isolated Everywhere runtime environment** inside the test process: Avalonia Headless + Skia setup (`Avalonia.Headless` + `Avalonia.HarfBuzz`), isolated ephemeral data/user/cache directories, core host services with headless platform stubs, `ModEngine` / `IModManager` staging loading, and installed-host assembly/native resolution (`HostAssemblyBootstrap`).
- **`Everywhere.Modding.Sdk` owns `EverywhereStage` and test MSBuild wiring** (`<EverywhereModRole>Test</EverywhereModRole>`): automatically staging `<EverywhereTestedMod>` / `@(EverywhereTestedModProject)` dependencies, emitting `[AssemblyMetadata]` entries, generating the Installed-Host `[ModuleInitializer]`, and importing `Build.Patches.targets` in Source-Host mode.
- **`--dev-host` (`Everywhere.exe` / `Everywhere` / `Everywhere.app --dev-host`)** remains focused exclusively on interactive/Agent sandbox debugging (`Everywhere.Mods.Creator`'s `manage_mod_dev_host`) and repository-level platform bundle smoke tests (`ModDevHostTests`).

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

## 3. Packaging & NuGet Distribution Strategy

Mod authoring and testing are split into three NuGet packages with clean dependency boundaries:

1. **`Everywhere.Modding.Sdk`** (aligned with host / Avalonia release):
   - `MSBuildSdk` package containing `Sdk/Sdk.props`, `Sdk/Sdk.targets`, `Sdk/ModTest.targets`, `Everywhere.Modding.Sdk.dll` CLI (`import`, `stage`, `pack`, `check`, `keygen`, `build-index`), Sylinko's `Avalonia.Build.Tasks.dll`, and all 7 bundled Roslyn analyzers/generators (`Avalonia.Generators`, `Avalonia.Analyzers`, `CommunityToolkit.Mvvm.SourceGenerators`, `Everywhere.Configuration.SourceGenerator`, `Everywhere.I18N.SourceGenerator`).
   - Does **not** bundle test runtime libraries or NUnit.
2. **`Everywhere.Modding.Testing`** (aligned with host / Avalonia release, test-framework agnostic):
   - Contains `Everywhere.Modding.Testing.dll` plus the host-aligned `Avalonia.Headless.dll` and `Avalonia.HarfBuzz.dll` assemblies inside `lib/net11.0/`.
   - Suppresses transitive NuGet package dependencies (`SuppressDependenciesWhenPacking = true`) on `Everywhere.Core`, `Avalonia`, and `SkiaSharp` because the Everywhere host supplies those binaries at runtime.
   - **Why this matters**: Upstream `nuget.org` ships stock `Avalonia`, whereas Everywhere builds against Sylinko's custom `Avalonia` (`12.2.1.1`) on `https://nuget.sylinko.com/v3/index.json`. If `Everywhere.Modding.Testing` declared a normal NuGet dependency on `Avalonia.Headless`, external test projects would pull upstream `Avalonia` from `nuget.org` and collide with the host. Bundling the host-aligned `Avalonia.Headless` + `Avalonia.HarfBuzz` binaries directly gives external authors a **zero-config** experience without needing custom NuGet feeds by default.
3. **`Everywhere.Modding.Testing.NUnit`** (independently versioned; future `.XUnit` / `.TUnit` siblings follow the same pattern):
   - Thin NUnit adapter exposing `[EverywhereModTest]`.
   - Declares NuGet dependencies only on `Everywhere.Modding.Testing` and `NUnit (>= 5.0.0)` (aligned with Everywhere's NUnit version).

### Manual References & `sylinko-nuget-feed`

- **Default zero-config**: External mod and test projects referencing `Everywhere.Modding.Sdk` + `Everywhere.Modding.Testing.NUnit` need **no** `nuget.sylinko.com` feed and **no** manual `Avalonia` / `MessagePack` `<PackageReference>` items.
  - The host repository's automatic private-package seed is not shipped or imported by the Mod SDK. Binary-host authoring continues to use host references and bundled SDK tools, without downloading the host's private package inventory.
  - Source-host development builds the referenced Everywhere project through its normal restore graph, so the host performs its own seed. This does not configure the external mod project's package sources or cache. Builds without restore only validate the host's existing overlay.
- **Explicit manual references (supported)**: If a mod or mod test project explicitly adds `<PackageReference>` to host-customized packages (such as `Avalonia`, `MessagePack`, `Porta.Pty`, `EverythingNetCore`, `OfficeCLI`, or `SkiaSharp`), you MUST:
  1. Configure `https://nuget.sylinko.com/v3/index.json` alongside `nuget.org` in your `NuGet.Config` with appropriate `<packageSourceMapping>`.
  2. Align the package versions with those shipped by the target Everywhere host.
  3. Configure a project-local package cache when isolating those explicit private package references. The SDK does not silently change the external project's NuGet cache or apply the host repository's seed policy.
  - `Everywhere.Modding.Sdk` automatically detects explicit `Avalonia` / `CommunityToolkit.Mvvm` / generator references (`BundledAvalonia.targets`, `_EverywhereAttachBundledAnalyzers`) and skips attaching its bundled copies, and `ModPackager` excludes host-owned assemblies from mod packages automatically.

---

## 4. Runtime API & Module Boundaries

### 4.1 `Everywhere.Modding.Testing`

- **`ModTestHost` & `ModTestHostOptions`**:
  - Configures isolated ephemeral directories (`EVERYWHERE_DATA_DIR`, `EVERYWHERE_USER_DIR`, `EVERYWHERE_CACHE_DIR` / `RuntimeConstants` overrides) with automatic cleanup on disposal.
  - Builds the `Everywhere.Core` service container with lightweight headless no-op stubs for platform-provided services (`IWindowHelper`, `INativeHelper`, `IScreenSelectionService`, `IOverlayInputWatcher`, `ILinkFileOperations`, `IChatPluginDisplaySink` via `HeadlessChatPluginDisplaySink`) and registers `Avalonia.Headless` + Skia (`UseHeadlessDrawing = false` when rendering is needed).
  - `ModTestAvaloniaAppBuilder` merges core resources, data templates, styles, and the `SettingsGroupPanel` / `SettingsItemControl` / `SettingsItemsControl` ControlThemes so `IModSettingsRegistry.CreateView(modId)` renders cleanly inside plain headless `Window` instances.
  - Configures `ModManagerOptions` with `OnlyDevMods = true` (overridable via `IsOnlyDevMods = false`), supports deferring initial loading via `ShouldAutoLoadStagedMods = false` (for assembly-discovered staged paths) or `ShouldAutoLoadDevModPaths = false` (for explicit `DevModPaths`), and overriding `ModEngineOptions` via `EngineOptions`, loading staged mod directories via `IModManager.ImportDirectoryAsync` / `ModEngine` without creating ZIP archives.
  - Captures and restores `Application.Current.RequestedThemeVariant` and `SystemAccentColors.ColorOverride` safely on `Dispatcher.UIThread` during setup/teardown.
  - Never acquires the production single-instance `Mutex` or `ApplicationActivationServer` endpoint.
- **Managed entry points**:
  - `[EverywhereModTest]` (recommended default — handles host lifecycle, UI dispatcher session, unhandled exception capture, and disposal).
  - `ModTestHost.RunAsync(Func<ModTestHost, Task> body, ModTestHostOptions? options = null, CancellationToken cancellationToken = default)` (recommended for `[Test]` methods needing custom `ConfigureServices` mocks, e.g. replacing `IWatchdogManager` or `IModManager` — creates host, dispatches `body` on `Dispatcher.UIThread`, binds `ModTestHost.Current`, captures unhandled UI exceptions, drains UI, and disposes host).
  - `ModTestHost.CreateAsync(...)` (low-level manual lifetime control — see Section 7 warning about UI Dispatcher pumping!).
- **`IModTestContext`** (`ModTestHost.Current`):
  - `IServiceProvider Services { get; }`
  - `IModCatalog Mods { get; }`
  - `IModManager ModManager { get; }`
  - `bool IsHeadless { get; }`
  - `string DataDirectory { get; }`
  - `IReadOnlyList<string> StagedModPaths { get; }`
  - `string GetModDataDirectory(string modId)` (validates identifier and returns/creates the per-mod data directory before or after activation)
  - `Task InvokeOnUIThreadAsync(...)` and `Task DrainUIAsync(CancellationToken cancellationToken = default)`.
- **`HostAssemblyBootstrap`** (Installed-Host mode):
  - Reads `[AssemblyMetadata("Everywhere.Modding.HostDirectory", ...)]` and `[AssemblyMetadata("Everywhere.Modding.StagedMod", ...)]` emitted by `Everywhere.Modding.Sdk`.
  - When `EverywhereHost` points to an installed host directory (or `.app` bundle on macOS) rather than `Everywhere.Core.csproj`, a generated `[ModuleInitializer]` (plus optional `STARTUP_HOOKS` fallback) invokes `HostAssemblyBootstrap.Initialize()` before JIT loads `Everywhere.Core` or Avalonia types.
  - Uses `HostReferenceSet` (`Everywhere.Modding.Packaging`) to register `AssemblyLoadContext.Default.Resolving` and `ResolvingUnmanagedDll` against the installed host's managed references and native libraries (`Contents/MonoBundle/` on macOS, install root on Windows/Linux).

### 4.2 `Everywhere.Modding.Testing.NUnit`

- **`EverywhereModTestAttribute` (`[EverywhereModTest]`)**:
  - Inherits `NUnit.Framework.TestAttribute` and implements `NUnit.Framework.Interfaces.IWrapTestMethod`.
  - Properties:
    - `bool RunOnUIThread { get; init; } = true` (executes the test method inside `HeadlessUnitTestSession.Dispatch` so `Dispatcher.UIThread` is pumped continuously).
    - `bool OnlyDevMods { get; init; } = true`
    - `bool AutoLoadStagedMods { get; init; } = true` (applies to both assembly-discovered staged mods and explicit `DevModPaths`; set to `false` when pre-seeding files under `GetModDataDirectory(modId)` or batch-importing dependent mods before activation, while still keeping the test inside the UI Dispatcher pump).
    - `bool AllowModLoadFailure { get; init; } = false`
    - `string[]? DevModPaths { get; init; }` (defaults to staged mods declared via MSBuild metadata).
  - Captures unhandled `Dispatcher.UIThread` exceptions during test execution, drains pending UI dispatcher work, and disposes `ModTestHost` cleanly.

---

## 5. SDK & MSBuild Pipeline (`EverywhereStage` + `ModTest.targets`)

### 5.1 `EverywhereStage` and `EverywherePack`

In [Sdk.targets](../../src/Everywhere.Modding.Sdk/Sdk/Sdk.targets):
1. **`EverywhereStage`** (`mod-stage` CLI subcommand):
   - Performs host/dependency exclusion (`HostReferenceSet`), manifest generation (`mod.json`), localization/README resolution, and input-fingerprint incrementality checks.
   - Materializes the unpacked mod directory (`obj/.../everywhere-stage`) and returns staged directory paths via `TargetOutputs`, skipping `.zip` compression.
2. **`EverywherePack`** (`DependsOnTargets="EverywhereStage"`):
   - Archives the staged directory into `$(EverywhereModPackagePath)` (`.zip`).

### 5.2 Test Wiring (`<EverywhereModRole>Test</EverywhereModRole>`)

1. **Automatic tested-mod staging**:
   - `_EverywhereStageTestedMods` (depending on `ResolveProjectReferences`) runs `EverywhereStage` on `$(EverywhereTestedMod)` and `@(EverywhereTestedModProject)`. Because `EverywhereStage` is incremental, unchanged mods are no-ops and edited mods restage automatically on `dotnet test`.
2. **Metadata & `[ModuleInitializer]` generation** (`_EverywhereGenerateTestMetadata`):
   - Emits `[AssemblyMetadata("Everywhere.Modding.StagedMod", ...)]` for every staged or `@(EverywhereTestDevMod)` directory.
   - When `_EverywhereIsSourceHost != true`, emits `[AssemblyMetadata("Everywhere.Modding.HostDirectory", ...)]`, `RuntimeHostConfigurationOption` entries, and `EverywhereModTestBootstrap.g.cs` (`[ModuleInitializer]` calling `HostAssemblyBootstrap.EnsureInitializedFromAssembly`).
3. **White-box protection**:
   - If the test project adds `<ProjectReference Include="../MyMod/MyMod.csproj" Private="false" />`, `_EverywhereMarkTestedModReferences` enforces `Private="false"` so the mod DLL is not copied beside the test assembly, and `ModTestHost` hooks `AssemblyLoadContext.Default.Resolving` to bridge type identity into `ModEngine`'s active collectible ALC.
4. **Source-Host MonoMod patches (`Build.Patches.targets`)**:
   - When `_EverywhereIsSourceHost == 'true' And '$(EverywhereModRole)' == 'Test'` and `$(EverywhereEnableSourceHostPatches) == 'true'` (default `true`), `Sdk.targets` automatically imports `Build.Patches.targets` from the parent directory of `$(EverywhereHost)` if present.
   - Because `WeaveAssembliesTask` is incremental (`obj/.../Patched/*.inputs`), unchanged runs complete in milliseconds while ensuring `EverywhereEdit`, `Svg.Controls.Skia.Avalonia`, `Anthropic`, `OllamaSharp`, and `Microsoft.Extensions.AI.OpenAI` match production runtime behavior.

### 5.3 Developer Workflows Summary

- **Workflow A — Source Host (Repository / Built-In Mods)**
  1. Edit `Everywhere.Core`, mod code, and test code (`mods/<Mod>.Tests/*.csproj`).
  2. Run `dotnet test mods/Everywhere.Mods.Themes.Tests/Everywhere.Mods.Themes.Tests.csproj` (set `DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER=1 -nr:false` in scripted/CI runs as needed).
  3. MSBuild incrementally builds `Everywhere.Core` (with patches) → stages the mod (`EverywhereStage`) → builds the test project → executes in-process under `Avalonia.Headless`.

- **Workflow B — Installed Host (External Mod Authors)**
  1. Point `<EverywhereHost>` in `Everywhere.local.props` to an installed Everywhere directory (or `Everywhere.app` on macOS).
  2. Reference `Everywhere.Modding.Sdk` as the SDK, `EverywhereTestedMod` for the mod `.csproj`, and `Everywhere.Modding.Testing.NUnit` (plus `NUnit`, `NUnit3TestAdapter`, `Microsoft.NET.Test.Sdk`).
  3. Run `dotnet test`. MSBuild imports host compile references (`Private="false"`), stages the mod, generates `EverywhereModTestBootstrap.g.cs`, and runs in-process against the installed host's assemblies and native libraries.

---

## 6. White-Box vs. Black-Box ALC Semantics

- **Default (Black-Box / Contract Testing)**:
  - Declare `<EverywhereTestedMod>../MyMod/MyMod.csproj</EverywhereTestedMod>` without a direct `<ProjectReference>` (or with `ReferenceOutputAssembly="false"`).
  - Tests interact through `host.Services`, `host.Mods`, chat plugins, navigation routes, and Avalonia UI trees.
- **Optional White-Box Testing**:
  - Add `<ProjectReference Include="../MyMod/MyMod.csproj" Private="false" />`. `_EverywhereMarkTestedModReferences` keeps `Private="false"` and `ModTestHost` resolves the mod assembly from `ModEngine`'s active ALC, preserving exact runtime `System.Type` identity.

---

## 7. Critical Pitfalls & Dogfooding Lessons

1. **UI Dispatcher Pump Deadlock (`[Test]` + `ModTestHost.CreateAsync(...)`)**:
   - `Avalonia.Headless.HeadlessUnitTestSession` **only pumps `Dispatcher.UIThread` while executing inside `session.Dispatch(...)`** (unlike a desktop app with a permanent main message loop).
   - If you use plain `[Test]` + `await ModTestHost.CreateAsync(...)`, `CreateAsync` enters and *exits* `Dispatch(...)`. Once `CreateAsync` returns, NUnit resumes on a thread-pool thread and **no thread is pumping `Dispatcher.UIThread` anymore**. Calling `host.ModManager.ImportLocalBatchAsync(...)` or `SetEnabledAsync(...)` afterward on a UI-dispatching mod (`Themes`, `Creator`, `Everything`, navigation mods) causes `ModEngine`'s activation/retirement worker to `await Dispatcher.UIThread.InvokeAsync(...)` until `ModEngineOptions.CallbackTimeout` (10s) expires (`ModInitializeFailed` / `ModRetirementFailed`).
   - **Rule**: Always prefer **`[EverywhereModTest]`** (including **`[EverywhereModTest(AutoLoadStagedMods = false)]`** when you need to seed `GetModDataDirectory` or batch-import dependent mods before activation) or **`ModTestHost.RunAsync(...)`** (when customizing `ModTestHostOptions.ConfigureServices`). Both keep the test body inside `HeadlessUnitTestSession.Dispatch` automatically. Only use low-level `ModTestHost.CreateAsync(...)` directly if you explicitly wrap every UI/lifecycle section in `await host.InvokeOnUIThreadAsync(...)`.
2. **Filter `NativePlugins` by `Key` Rather Than Assuming an Empty Host**:
   - Full `ModTestHost` composition registers Everywhere's built-in `BuiltInChatPlugin` implementations via `AddChatEssentials()`. Locate mod plugins by `Key` (e.g. `p.Key == "mod.creator"`) rather than asserting `NativePlugins.Single()` or `Is.Empty` after unloading.
3. **Keep Synthetic Dependent-Mod Fixtures Free of Test-Runner Assemblies**:
   - Never copy the test assembly itself into a synthetic dependent-mod fixture directory: test assemblies reference `Everywhere.Modding.Testing.NUnit` / `NUnit`, which are excluded from `HostAssemblyCatalog` and fail `ModReferenceValidator` with `UndeclaredDependency`. Emit minimal throwaway fixture assemblies with `System.Reflection.Emit.PersistedAssemblyBuilder` (or reference another staged mod via `<EverywhereTestedMod>`) instead.
4. **Distinguish Pure Service Unload from Custom Avalonia `Control` Unload**:
   - Pure service/resource mods (`Themes`, `Creator`, `Everything`) verify deterministic collectible hot unload (`ModOperationStatus.Applied` and `IsRestartRequired == false`). Mods registering custom Avalonia `Control` / `UserControl` subclasses (`Sample`) may trigger Avalonia internal type/property caches and report `ModOperationStatus.RestartRequired` (`CollectionUnconfirmed`) while cleanly detaching UI navigation items and `LocaleManager` providers.
5. **Pre-Warm Reactive & Built-In Plugin Statics Outside Collectible Contexts**:
   - `ModActivation` runs mod initialization inside `AssemblyLoadContext.EnterContextualReflection()`. If the first `System.Reactive` / `DynamicData` subscription (`SourceList` / `SourceCache` + `ObserveOnAvaloniaDispatcher`) or lazy `IChatPluginManager` construction occurs inside a mod callback, static schedulers or caches capture the mod's collectible ALC and cause `CollectionUnconfirmed` on unload. `ModManager.PrepareHostRuntimeBeforeModActivation()` invokes `AvaloniaSchedulerExtension.EnsureReactiveRuntimeInitialized()` and materializes optional `IChatPluginManager` before creating `ModEngine`.
6. **Diagnosing `CollectionUnconfirmed` Roots (`dotnet-gcdump` / `dotnet-dump`)**:
   - Both `dotnet-gcdump` and `dotnet-dump` run on Windows, Linux, and macOS (`dotnet tool install -g dotnet-gcdump dotnet-dump`) and can inspect live `ModTestHost` processes paused before disposal to trace exact GC retention paths holding a retired `AssemblyOwner`.
7. **Portable Testing of Platform-Specific Mods**:
   - `_EverywhereStageTestedMods` depends on `ResolveProjectReferences` so SDK tools are built before `EverywhereStage`. A portable `net11.0` test project (such as `Everywhere.Mods.Everything.Tests`) can build and stage a platform-targeted mod (e.g., `Everywhere.Mods.Everything`, `win-x64`) on non-Windows hosts to verify `mod.json`, localized `README` bundling, and clean `ModState.Skipped` handling without RID conflicts.
