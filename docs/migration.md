# Migrating an existing Quartz installation

The original switcher may still control active editor and engine workspaces. Keep it running until their owners have completed or returned their screens. The standalone MCP server supports a conservative compatibility catalog by setting `AGENT_WORKSPACES_DATA_DIR` to the existing `codex-plusplus/tweak-data/local.quartz.agent-workspaces` directory. In this mode the new MCP server exposes catalog and owner status only. The installed workspace tools retain GUI control.

To migrate once the screens are idle, back up the existing state, retire the original switcher and router, and start the standalone switcher with a fresh data directory. Recreate or rename the discovered workspace entries as needed. Check monitor identity, active window placement and native takeover before admitting agents. Then reconnect clients without the compatibility data directory.

The v0.1 repository does not install or reconfigure virtual display drivers, Parsec, PowerToys, BgDesk or Codex++. It includes the extracted source, common data model and standard MCP interface, while relying on the existing virtual display and CUA driver installation.
