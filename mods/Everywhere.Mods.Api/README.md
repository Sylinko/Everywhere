# Everywhere API (`everywhere.api`)

Provides the official standard extension API layer for Everywhere mods, analogous to Fabric API for Minecraft.

## Key Capabilities

- **Chrome-Style TitleBar Extensions (`titlebar.extensions`)**: Managed extension drawer (`Extensions`), persisted user pin toggles for mod extensions and secondary built-in controls, and width-adaptive overflow.
- **Four-Level Reversible Chat UI Slots (`IChatUIRegistry`)**:
  1. `Contribute` — relative ordering (`Before`/`After`/`AtOrder`) across `titlebar.extensions`, `titlebar.actions`, `left-sidebar.header`, `left-sidebar.footer`, `right-sidebar.actions`, `right-sidebar.footer`, `composer.above`, `composer.leading`, `composer.trailing`, `stage.overlay`, `empty-state.footer`, and `transcript.message.footer`.
  2. `ContributeMenuItem` / `ContributeFlyoutSection` — extend `composer.attachments.menu` and `composer.context-usage.flyout`.
  3. `OverrideSlot` — priority-stacked replacement with non-destructive restoration of the underlying built-in control.
  4. `DecorateSlot` — live realized-control decoration with symmetric detach/unload cleanup (also inspect host controls directly via `TryGetSlotControl` / `TryGetZoneHost`).
- **Full-Height Dual Sidebars (`IChatRightSidebar`, `RegisterLeftSidebarPanel`)**: Symmetrical full-height left navigation sidebar (`left-sidebar.content`) and right multi-tab workbench (`right-sidebar.tabs`, supporting closable/keep-alive tabs, `+` templates, and inline/overlay responsive switching).
- **Companion Surface Projection (`IChatSurfaceProjector`)**: Project registered zones live onto external floating/capsule mod shells without custom cross-mod messaging.

## For Mod Authors (C# API)

Add a one-line dependency on `everywhere.api` in your `.csproj` (the SDK resolves the assembly and bundled `Everywhere.Mods.Api.xml` doc comments automatically at compile time):

```xml
<ItemGroup>
  <EverywhereModDependency Include="everywhere.api" />
</ItemGroup>
```

Await `Dispatcher.UIThread.InvokeAsync(...)` inside `InitializeAsync` so returned handles are registered deterministically with `context.Register(...)` before startup completes:

```csharp
await Dispatcher.UIThread.InvokeAsync(() =>
{
    if (!EverywhereApi.TryGetChat(out var chat))
    {
        return;
    }

    context.Register(chat.UI.Contribute(
        ChatSlotIds.TitleBarExtensions,
        new ChatActionContribution
        {
            Id = "my.mod.quick-action",
            TitleKey = new DirectLocaleKey("Quick Action"),
            IconKind = TablerIconKind.Sparkles,
            Command = myCommand
        }));

    context.Register(chat.RightSidebar.OpenTab(
        new ChatRightSidebarTabDescriptor(
            "my.mod.inspector",
            new DirectLocaleKey("Inspector"),
            _ => new ChatSurfaceViewLease(new MyInspectorView()),
            IconKind: TablerIconKind.LayoutSidebarRight),
        shouldActivate: false));
}, DispatcherPriority.Normal, cancellationToken);
```

The right sidebar is hosted by Everywhere. Mod tabs share its tab strip with built-in tabs, such as Subagents. Disposing a registration removes only the tabs it owns.

See `Everywhere.Mods.Api.xml` (restored alongside `Everywhere.Mods.Api.dll` under `obj/.../everywhere-mod-deps/`) and `ChatSlotIds` for complete XML documentation of every interface, slot ID, and option.

## Evolving `everywhere.api`

`everywhere.api` grows iteratively based on real mod-ecosystem needs. If a missing slot, control context, or hook forces low-level visual-tree lookups or runtime detours, please open an Issue or PR on `Sylinko/Everywhere`.
