# Agent integration

## MCP configuration

All clients use the same executable and tool definitions. No model vendor SDK is needed.

For Codex, run from the repository root:

```powershell
codex mcp add agent_workspaces -- node "$PWD/packages/mcp/server.cjs"
```

For Claude Code:

```powershell
claude mcp add --scope user agent-workspaces -- node "$PWD/packages/mcp/server.cjs"
```

For Gemini CLI, merge the following into `~/.gemini/settings.json` under `mcpServers`. Other MCP clients can use the same command and arguments.

```json
{
  "mcpServers": {
    "agent-workspaces": {
      "command": "node",
      "args": ["C:/path/to/agent-workspaces/packages/mcp/server.cjs"]
    }
  }
}
```

Restart or refresh the client MCP connection. An optional `AGENT_WORKSPACES_AGENT_ID` environment variable identifies a persistent task/agent. Give independent agents distinct identities. When omitted, a connection receives a unique identity from the service. Codex may supply its thread ID. Retain the returned agent ID if a task needs to resume after reconnecting.

## Agent workflow

1. Use APIs and the CLI for operations that do not require GUI interaction.
2. Call `workspace_catalog` to inspect existing screens.
3. Call `workspace_acquire` with `reason` and optionally `workspace`. Do this only if the task needs a desktop app. If unavailable, continue with independent non-GUI work or ask the operator to provision a display.
4. Call `workspace_status`, `list_windows`, and then the scoped read/action tools using window IDs returned by the server. Respect pause and takeover immediately.
5. To launch a GUI process from the shell, set `AGENT_WORKSPACES_AGENT_ID` to the returned agent ID and run `node packages/cli/index.cjs run -- <command> <args>`. The installed desktop switcher places windows belonging to the claimed process tree on its display.
6. Close or return task windows and call `workspace_release`. Use dedicated mode for persistence. The allocator can reclaim empty pooled reservations after a disconnect. See [resource management](resources.md).

The server currently exposes individual scoped CUA tools. The extracted native launch and batch implementations are retained pending validation of the portable interface. Use the process launcher for new GUI processes. Treat the shared state as local coordination, not a security boundary.

## Existing Codex++ adapter

The optional source in `integrations/codex-plusplus` provides the existing Codex thread controls and uses the common state module. It is not required to install or use the MCP service. Adapter packaging and a safe live owner migration still need to be tested. Avoid concurrent use of the old and new controllers on the same display outside the compatibility mode.
