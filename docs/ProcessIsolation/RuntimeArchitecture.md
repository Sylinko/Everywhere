# Process-isolation runtime architecture

## Process roles

On Windows and macOS, Everywhere uses the same executable for three long-lived roles and one short-lived command mode. Linux has not yet migrated to this role model.

| Role | Entry argument | Responsibility |
| --- | --- | --- |
| Main | no role argument, or `--process-role main` | UI, application state, Host lifecycle, Agent orchestration, and remote proxies |
| Input Host | `--process-role input` | global shortcuts and shortcut recording, including their native hooks |
| Automation Host | `--process-role automation` | accessibility backend, visual Contexts, queries, picking, capture, actions, and text-selection monitoring |
| Hosts controller | `--hosts-control <operation>` | fixed launch, stop, application shutdown, install, and uninstall operations, then immediate exit |

[Text-selection monitoring](../Automation/11-TextSelectionMonitoring.md) runs entirely in Automation Host: gesture observation, debounce, accessibility reads, and clipboard fallback. Main controls enablement and consumes results over its Automation connection. Each Host owns the native hooks required by its features; reusable hook infrastructure does not determine process ownership.

Role and controller dispatch occurs before Main's single-instance arbitration, Entrance, dependency injection, Avalonia, databases, or the ordinary application graph. Each platform entry point owns its single-instance claim and secondary-launch policy; only a primary calls `Entrance.Initialize` for the shared runtime. Host processes use `ProcessRoleHostRunner` and construct only their platform session. The controller receives a small platform implementation directly from the platform entry point.

Main uses the caller's token and requests neither elevation nor UIAccess in its manifest. On Windows, service mode elevates only the Input and Automation Hosts through the registered scheduled task. Starting Main as administrator is allowed but produces a user warning because drag-and-drop interoperability may fail and Agent actions inherit broader authority.

## Startup sequence

Main registers `INamedPipePeerVerifier`, the optional Windows `IHostsServiceModeManager`, and then calls `AddProcessIsolation()` without platform callbacks. `HostProcessCoordinator` receives those services directly. macOS registers no service-mode manager, so it always selects direct launch.

For each generation Main performs this sequence:

1. Read service-mode status. Windows requests service mode only when the registered task belongs to the current executable; platforms without a manager select direct launch.
2. Invoke the current executable as `--hosts-control start` for service mode or `--hosts-control launch` for direct mode.
3. The controller starts exactly the Input and Automation roles and exits. A scheduled-task failure starts both roles directly and reports whether the fallback has equivalent or reduced capability.
4. Each Host acquires its session-scoped endpoint, constructs its role session, and waits up to 15 seconds for one Main connection and handshake.
5. Main connects, verifies the OS-reported peer process, completes the protocol handshake, and publishes the connection to consumers.

Task Scheduler acceptance, controller exit, process creation, and authenticated Host readiness are distinct states. Only the authenticated role connection makes a Host available.

## Endpoint ownership and identity

Endpoints are derived from role plus the current user/session identity; Windows uses the token user SID rather than a display or account name. Independent interactive sessions can therefore run independent Main and Host pairs. Windows uses the first-pipe-instance flag for ownership; macOS uses an additional endpoint lease because its named-pipe implementation does not expose equivalent ownership.

A Host accepts one Main connection. That connection owns the role session lifetime, and the Host does not listen again after it ends. Competing late candidates may start, but endpoint ownership decides which process can become the live Host.

Peer verification precedes the application handshake:

- Windows obtains the peer PID from the pipe with CsWin32 `GetNamedPipeClientProcessId` or `GetNamedPipeServerProcessId`, opens it with limited query access, queries the native kernel image path (`QueryFullProcessImageName` with `PROCESS_NAME_NATIVE`) for both the peer and the current process, and compares them case-insensitively so canonical images match even when launched through directory junctions or symlinks (such as Scoop's `current` junction).
- macOS obtains the peer effective user and PID from the Unix-domain socket, resolves the process image with `proc_pidpath`, canonicalizes both paths with `realpath`, and requires an exact match.

The handshake then checks role, build identity, and desktop-session identity. Claimed PID or path values are not treated as peer authentication.

On Windows and Linux, Main additionally owns an early, session-scoped activation listener for secondary launches and URL callbacks. Its stable endpoint claim replaces the named application mutex, and its short RPC sessions do not own Main's lifetime. The shared Windows pipe factory applies a current-user DACL and medium integrity label for communication across UAC elevation. macOS uses native application events and retains a separate named-object claim for direct executable starts; it does not create an activation RPC listener. A direct macOS secondary prints a console message and exits. Windows interprets `--autorun` only for a secondary, which exits without activation; primary window policy is unchanged. Shared runtime initialization and App shutdown do not require the activation service. See [Application activation](ApplicationActivation.md) for platform routing, acceptance, startup delivery, and shutdown ownership.

## Host generation and recovery

`HostProcessCoordinator` owns one independently stoppable generation containing the two role supervisors. A generation records the requested launch route and its controller outcome. Each role then reports its own connection state:

| State | Meaning |
| --- | --- |
| `Starting` | launch, connection, or automatic reconnection is in progress |
| `Connected` | the role is authenticated with the requested or equivalent capability |
| `Degraded` | service-mode launch failed and an ordinary direct fallback connected |
| `Unavailable` | bounded startup/recovery or the controller failed without a connected fallback |

An unexpected disconnect triggers immediate reconnection/relaunch within the same generation. Three failures inside five minutes open that role's recovery circuit and publish an unavailable state. The shared Retry action stops the generation and creates a fresh one; successful service-mode installation or removal uses the same stop/restart boundary.

Main exposes independent Input and Automation status. A healthy role stays healthy when the other fails. Controller stderr is diagnostic input for logs and status classification, not a structured UI message contract.

## Shutdown

Main requests graceful role shutdown through the lifecycle RPC and waits for acknowledgement with a bounded deadline. `--hosts-control stop` connects to Main's session-scoped control endpoint rather than stealing a role endpoint, requests both roles to stop, and then checks that the role endpoints disappeared.

On Windows, `--hosts-control shutdown` requests normal application exit through that
same Main-control endpoint. Main drains the acceptance response before dispatching
UI shutdown and DI cleanup. The installed controller retains Main's process handle
before requesting exit and waits for actual termination. Setup separately checks exact
installation image paths, including other-session instances, before removing files.
See [Windows installation and Hosts control](WindowsInstallationAndHosts.md#cooperative-application-shutdown)
for legacy-version handling and installer interaction.

Host cleanup is also bounded. The role session drains first, then the RPC connection and endpoint are disposed. Failure to drain or dispose within the deadline produces a distinct Host exit failure.

The current stop protocol is session-local and exact-build. Installation-wide, cross-session shutdown remains installer work; endpoint disappearance alone is not proof that every process holding installation files has exited.

## Platform composition

The platform entry point constructs early objects because Host and controller paths intentionally do not initialize Main's DI graph.

- Windows constructs `WindowsHostsControlPlatform` and `WindowsNamedPipePeerVerifier`. The platform object implements both early controller operations and Main's service-mode management surface; Main registers the same instance in DI.
- macOS constructs `DirectHostsControlPlatform` and `MacNamedPipePeerVerifier`. Install and uninstall are no-op successes, while start requests direct launch.

`AddProcessIsolation()` registers the coordinator, connection source, Main control server, chat visual service, debugger visual Context, and their initialization hooks. Platform selection is expressed by registered services rather than delegates passed through the registration method.

Platform entry points supply a narrow native text-selection monitoring implementation directly to the Automation session, sharing its Backend and the draft acquisition Context used by picker flows. Main controls acknowledged enable/disable and filter configuration, and restores saved intent after connection replacement. Setup rejection is a feature failure, not a reason to close healthy Automation operations. Start, stop, and drain share a completed cleanup handoff; monitoring stops before Context/Backend teardown. Unsent retention cleanup follows the Context operation queue. Native hook and application loops operate independently of Main's DI graph and Avalonia application.
