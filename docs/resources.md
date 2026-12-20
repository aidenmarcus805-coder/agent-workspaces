# Resource management

## Allocation

Use workspace_catalog to inspect availability. workspace_acquire takes a reason, optional workspace ID, mode (pooled or dedicated), wait and allowProvision. Each agent holds one display. Pooled means sequential exclusive use. The allocator reuses an assignment first, then searches connected, active displays in position order. Project mappings are reserved. Executable routes require an explicit ID. Live claims, in-flight actions and windows reported by CUA block reuse.

With wait enabled, retry in the same MCP session after retryAfterSeconds. Earlier compatible requests have priority. Tickets expire after 90 seconds, disconnect or workspace_cancel. There are up to 64 tickets. The caller controls retries.

Acquisition checks for dead pooled owners. Recovery requires 30 seconds since observed loss, an empty workspace, matching generation, no live claims or outstanding lease, and no pause, route, takeover or project reservation. Dedicated reservations and operator assignments survive disconnects. Restore a dedicated session with the same stable AGENT_WORKSPACES_AGENT_ID. Agent IDs coordinate trusted clients on one PC.

## Display provider

The optional MikeTheTech provider uses the [driver's SETDISPLAYCOUNT command](https://github.com/VirtualDrivers/Virtual-Display-Driver/blob/master/Virtual%20Display%20Driver%20(HDR)/MttVDD/Driver.cpp), which can reinitialize the adapter. It expects the standard C:\VirtualDisplayDriver installation and a running switcher. Expansion defaults off. Set settings.allowAdapterReload to true and settings.maxVirtualDisplays to a total up to eight in state.json to enable it.

An untargeted request with wait and allowProvision must lead the queue for 30 seconds. Expansion requires 4 GiB free RAM, matching driver and switcher counts, no available general display, and idle, unassigned workspaces. One display is added at a time with a ten-minute cooldown. A pending request prevents further expansion until the switcher sees the new display. After a driver failure verify the actual count and layout before clearing displayRequest with clients stopped. Screens remain available for reuse. Removal would also reload the adapter.

## Headless Android

Create a fresh AW_Test device with Android SDK avdmanager using a dedicated ANDROID_AVD_HOME under the workspace data directory in the android subfolder. Use an installed image compatible with hardware acceleration.

Call workspace_vm with provider android, action start and a reason. Wait for status to report ready. Address only the returned serial with adb -s. Stop with action stop. One slot uses port 5584, two cores, 3072 MiB RAM and read-only AVD mode. Test changes are ephemeral. A live orphan remains reserved for the original agent ID. Dead VM cleanup checks the process, emulator inventory and ADB. Other running emulators can delay cleanup.

## Hyper-V

Set settings.hypervTemplate to an absolute path to an offline bootable Generation 2 VHDX prepared for cloning. The caller needs Hyper-V management permission. Use workspace_vm with provider hyperv and action start, status or stop. A single dedicated guest uses a differencing disk, two cores, 4 GiB RAM and no configured external switch. Start requires 8 GiB free. Stop saves the guest. Its disk and reservation persist for the same owner. Use the returned machine name with host VM management tools. Guest GUI automation requires a separate guest-side installation. Hyper-V support is experimental and requires validation on a permitted host.
