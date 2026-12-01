# 模组创作套件 (`everywhere.creator`)

官方内置的按需启用开发工具模组，为 AI 智能体提供精简高杠杆的模组开发与验证工具，默认关闭，不占用普通用户上下文。

## 提供的工具

1. **`prepare_mod_dev_env`** —— 探测本机兼容的 .NET SDK（或按需静默下载并校验便携版 .NET SDK），一次性返回宿主目录（`mod-host.json`）、可执行文件路径、Session 根目录以及终端 `EverywherePack` 编译打包提示。
2. **`manage_mod_dev_host`**（`Launch` | `Stop` | `Status`）—— 拉起、查询并关闭受 Watchdog 监管的隔离 Mod Dev Host 实例（`--dev-host`），支持 `~/.everywhere/sessions/mod-dev-host/` 下的具名与临时 Session，以及可并发读取的共享日志（`devhost.log`、`process.log`）。
3. **`manage_mod`**（`List` | `ImportOrReload` | `Enable` | `Disable` | `Uninstall`，目标支持 `DevHost` 或 `Main`）—— 在隔离 Dev Host 中验证热导入、重载、启停与可回收 ALC 卸载，或在经用户明确审批后将已验证的模组正式安装或管理进主实例。
