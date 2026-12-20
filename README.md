# Agent Workspaces

Windows-first workspace management and background GUI access for AI agents. The same MCP server works with Codex, Claude Code, Gemini CLI and other MCP clients.

## Quick start (new installation)

Install Node.js 20+, [CUA Driver](https://github.com/trycua/cua) and a compatible Windows virtual display driver (for example, [Virtual Display Driver](https://github.com/VirtualDrivers/Virtual-Display-Driver)). Configure an extended virtual display using the driver's own supported controls. Keep the primary monitor available for yourself.

```powershell
npm run build
node packages/cli/index.cjs init
node packages/cli/index.cjs desktop
npm run status
npm test
```

The tray switcher discovers connected virtual displays and provides preview, pause, takeover, and moving a window to the primary display and back. Configure extra displays only when a task needs them. The switcher and server share state under `%APPDATA%/AgentWorkspaces`. These tools run in your existing Windows session and do not establish an RDP session.

Only run one switcher on a Windows desktop. If upgrading from the original Quartz installation, see [migration](docs/migration.md) first.

## Connect an agent

Point a standard stdio MCP client at `node <absolute-repo-path>/packages/mcp/server.cjs`. Full client setup and task workflow are in [agent integration](docs/agents.md).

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
- Compatibility catalog for the installed Quartz editor/engine layout.

Automatic display creation, a task queue for pooled displays, VM provisioning, a production installer, and live migration of existing owners are planned. Same-session workspaces are a GUI routing mechanism; they share the OS, files and processes. A VM backend will be needed for isolation of untrusted tasks.

Licensed under [MPL 2.0](LICENSE). See [third-party components](NOTICE.md).
