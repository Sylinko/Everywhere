# Mod Creator (`everywhere.creator`)

Built-in opt-in developer mod that exposes the high-leverage mod creation and verification tools for AI agents without cluttering default installations.

## Exposed Tools

1. **`manage_mod_dev_host`** (`Launch` | `Stop` | `Status`) — Launches, inspects, and shuts down Watchdog-supervised isolated Mod Dev Host instances (`--dev-host`), with named/ephemeral sessions under `~/.everywhere/sessions/mod-dev-host/` and non-exclusive shared logs (`devhost.log`, `process.log`). `Status` also returns read-only host environment paths (`hostDirectory`, `hostDescriptorPath` / `mod-host.json`, `everywhereExecutablePath`, `userFolderPath`, and `modSessionsDirectory`).
2. **`manage_mod`** (`List` | `ImportOrReload` | `Enable` | `Disable` | `Uninstall` targeting `DevHost` or `Main`) — Manages mod lifecycles and verifies collectible hot-unload behavior inside an isolated Dev Host session or (with explicit user approval) installs and toggles verified mods in the primary Everywhere instance.
