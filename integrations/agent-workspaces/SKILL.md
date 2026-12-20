---
name: agent-workspaces
description: Manage Windows GUI workspaces, pooled display reservations and headless VM tasks with Agent Workspaces MCP.
---

Use APIs, CLI or files when the task can be completed without a screen. For GUI tasks inspect workspace_catalog and workspace_status. Keep existing assignments. Choose the smallest resource that meets the task.

- For Android tests call workspace_vm with provider android, action start and a reason. Poll status until ready. Address only the returned ADB serial. Stop your temporary VM after the test. A dedicated Hyper-V guest requires a configured template and host access. Never substitute a shared Windows display for required VM isolation.
- For temporary Windows GUI work call workspace_acquire with a concrete reason and mode pooled. Dedicated reservations persist across disconnects. Use dedicated only for work requiring continuity. An explicit workspace ID targets a specific display. Project and application routes reserve their displays from general allocation.
- If busy, set wait to true. When queued, continue independent work and retry the same request after retryAfterSeconds while it is needed. Cancel with workspace_cancel when abandoning a request. Only set allowProvision to true for sustained GUI work whose blocked time justifies an additional screen. Never change host settings or manually restart a display driver.
- Inspect scoped list_windows before acting. Use the workspace launcher for GUI processes. Respect pause, takeover and ownership. Close or return your windows and release temporary reservations with workspace_release. Preserve operator assignments. If a pooled owner drops, the next acquisition checks recovery automatically.
