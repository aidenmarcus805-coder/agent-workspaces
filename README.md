# Agent Workspaces

Windows-first workspace management and background GUI access for AI agents. The same MCP server works with Codex, Claude Code, Gemini CLI and other MCP clients.

## Quick start (new installation)

Install Visual Studio C++ Build Tools with the Windows SDK, Node.js 20+, [CUA Driver](https://github.com/trycua/cua) and a compatible Windows virtual display driver (for example, [Virtual Display Driver](https://github.com/VirtualDrivers/Virtual-Display-Driver)). Configure an extended virtual display using the driver's own supported controls. Keep the primary monitor available for yourself.

```powershell
npm run build
node packages/cli/index.cjs init
node packages/cli/index.cjs desktop
npm run status
npm test
powershell -NoProfile -File tests/desktop.ps1
```

The C# switcher uses Direct2D and DirectWrite for controls, Windows.UI.Composition for selection motion, DWM for live previews and Mica, and GDI+ for images and fallback drawing. See the [desktop design system](docs/design.md). The tray switcher discovers connected virtual displays and provides preview, pause, takeover, and moving a window to the primary display and back. Configure extra displays only when a task needs them. The switcher and server share state under `%APPDATA%/AgentWorkspaces`. These tools run in your existing Windows session and do not establish an RDP session.

Only run one switcher on a Windows desktop. If upgrading from the original Quartz installation, see [migration](docs/migration.md) first.

## Customize a layout

Open the dock from the tray and select the arrow leaving a square to bring a window to Main. One available window moves immediately. With multiple windows you can choose one. Right-click the tray icon to rename a workspace or choose a window to bring to Main. Labels can change while an agent works. IDs stay stable. Ctrl+Alt+1 through 9 select connected displays from left to right, then top to bottom. When Windows reserves a number shortcut, the switcher tries Ctrl+Alt+F1 through F9 for the corresponding slot. Add Shift to the number shortcut to send the focused window from Main. Use the arrow shortcuts with Ctrl+Alt or the tray for larger layouts.

The CLI accepts IDs from `npm run status`. Substitute your own display and ID in these examples.

```powershell
node packages/cli/index.cjs displays
node packages/cli/index.cjs rename display3 "Mobile QA"
node packages/cli/index.cjs route display3 example.exe "Another App.exe"
node packages/cli/index.cjs route display3
```

Each route command replaces the list of executable names for that workspace. The final command clears it. A route applies to newly created windows of every matching executable. Use an absolute Windows executable path to match one installation of a shared runtime. Use the process launcher to target a specific task within the same installation. Explicit process claims take priority. The automatic allocator skips routed displays and project defaults. Request a routed display by ID. Project defaults remain reserved for their owners.

The switcher discovers virtual displays. To use an additional unassigned secondary display, run `node packages/cli/index.cjs create DISPLAY "Workspace name"` with the exact device name from the display list.

## Connect an agent

Point each stdio MCP client at build/WorkspaceRelay.exe using its absolute path. Clients in one Windows session and data directory share a Node.js host and a CUA driver. The host exits 15 seconds after its last client disconnects. Full client setup and task workflow are in [agent integration](docs/agents.md).

The agent discovers available displays, explains its GUI task, reserves an available empty workspace, and obtains scoped window tools. Release is explicit and requires an empty screen. The desktop switcher can move GUI windows back to the user. An agent can launch a process tree via the workspace launcher and have its windows placed by the switcher.

## Repository

| Directory | Role |
| --- | --- |
| `apps/desktop` | Windows tray switcher, preview, takeover, bring/return and process-window placement |
| `packages/manager` | Shared workspace state, reservations and execution leases |
| `packages/mcp` | Model-independent MCP workspace and CUA interface |
| `packages/cli` | Status, initialization, desktop startup and workspace process launcher |
| `integrations/codex-plusplus` | Extracted optional Codex++ adapter source |
| `integrations/agent-workspaces` | Portable agent skill |
| `installers` | Local build and setup scripts |
| `tests` | MCP reservation and ownership integration tests |

## Current capabilities

- Windows extended-display discovery, independent of the AI client.
- Existing empty display reservation, stable agent ownership, explicit release and workspace-scoped input.
- Human pause, takeover, preview and window transfer controls inherited from the existing switcher.
- Compatibility catalog for existing workspace layouts.

The allocator supports queued pooled reservations, dedicated assignments, guarded virtual display expansion, a headless Android test device and an optional Hyper-V guest. See [resource management](docs/resources.md) for configuration, recovery and limitations. Same-session workspaces are a GUI routing mechanism; they share the OS, files and processes. A VM backend will be needed for isolation of untrusted tasks.

Licensed under [MPL 2.0](LICENSE). See [third-party components](NOTICE.md).
