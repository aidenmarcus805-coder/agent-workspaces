---
name: agent-workspaces
description: Reserve and operate a dedicated background Windows workspace for necessary GUI tasks through the Agent Workspaces MCP service.
---

Use the workspace MCP server when a task requires GUI interaction. Prefer APIs, CLI and files for other tasks. Start with `workspace_catalog`. If there is no assigned display, call `workspace_acquire` with a concrete reason. Use IDs returned by scoped `list_windows` and inspect the window before acting. Never take over an occupied workspace or bypass human pause and takeover. Use the workspace process launcher for new GUI processes. When finished, close or return task windows and release the empty workspace. If compatibility mode is active, use the existing owner's workspace tools or request a safe migration; the catalog is read-only.
