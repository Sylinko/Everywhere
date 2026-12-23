# Everywhere 标准扩展 API (`everywhere.api`)

为 Everywhere 模组提供官方标准扩展层（定位类似于 Minecraft 的 Fabric API），负责承载高频聊天窗口扩展、面板调度与跨形态投射能力。

## 核心特性

- **类浏览器标题栏扩展抽屉 (`titlebar.extensions`)**：提供统一的扩展抽屉入口、模组及次级内置控制按钮的持久化置顶管理，并在窄窗口下自适应右向左折叠收纳。
- **四级可逆聊天界面插槽引擎 (`IChatUIRegistry`)**：
  1. `Contribute`：支持按 `Before` / `After` / `AtOrder` 向 `titlebar.extensions`、`titlebar.actions`、`left-sidebar.header`、`left-sidebar.footer`、`right-sidebar.actions`、`right-sidebar.footer`、`composer.above`、`composer.leading`、`composer.trailing`、`stage.overlay`、`empty-state.footer` 与 `transcript.message.footer` 插入动作或视图。
  2. `ContributeMenuItem` / `ContributeFlyoutSection`：直接扩展附件菜单（`composer.attachments.menu`）与上下文用量弹层（`composer.context-usage.flyout`）。
  3. `OverrideSlot`：基于优先级的插槽替换栈，弹出或卸载时无损恢复底层原生控件及其绑定。
  4. `DecorateSlot`：对真实渲染控件挂载可逆装饰器与交互行为，保证卸载时对称清理（也可通过 `TryGetSlotControl` / `TryGetZoneHost` 获取宿主控件与区域容器）。
- **全高对称双侧边栏 (`IChatRightSidebar` / `RegisterLeftSidebarPanel`)**：左侧栏聚焦导航（`left-sidebar.content`），右侧栏升级为通顶多标签 `TabControl` 工作区（`right-sidebar.tabs`，支持可关闭标签、切换保活、顶部 `+` 新建模板及宽窄屏自适应）。
- **跨形态表面投射 (`IChatSurfaceProjector`)**：允许悬浮胶囊等第三方壳层模组直接挂载指定扩展区并实时同步。

## 给 Mod 开发者

在 `.csproj` 中声明一行依赖（编译期由 `Everywhere.Modding.Sdk` 自动解析并附带 `Everywhere.Mods.Api.xml` 文档注释）：

```xml
<ItemGroup>
  <EverywhereModDependency Include="everywhere.api" />
</ItemGroup>
```

在 `InitializeAsync` 中使用 `await Dispatcher.UIThread.InvokeAsync(...)` 调用 `EverywhereApi`，确保返回句柄在启动完成前稳定交给 `context.Register(...)` 管理热卸载恢复：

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
            TitleKey = new DirectLocaleKey("快捷操作"),
            IconKind = TablerIconKind.Sparkles,
            Command = myCommand
        }));

    context.Register(chat.RightSidebar.OpenTab(
        new ChatRightSidebarTabDescriptor
        {
            Id = "my.mod.inspector",
            TitleKey = new DirectLocaleKey("工作台"),
            IconKind = TablerIconKind.LayoutSidebarRight,
            ContentFactory = _ => ChatSurfaceViewLease.Create(new MyInspectorView())
        },
        shouldActivate: false));
}, DispatcherPriority.Normal, cancellationToken);
```

所有接口、参数与 `ChatSlotIds` 常量的完整说明均已随 `Everywhere.Mods.Api.xml` 打包（位于 `obj/.../everywhere-mod-deps/` 中），可在 IDE 智能提示中直接查阅。

## 演进与共建

`everywhere.api` 会结合生态高频扩展需求持续迭代。若现有插槽、控件上下文或生命周期钩子尚无法满足你的模组需求，欢迎在 `Sylinko/Everywhere` 仓库提交 Issue 或 PR 共建官方扩展点。
