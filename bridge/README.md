# AutoChisel MCP stdio bridge

A standalone net10 stdio MCP server that forwards the seven AutoChisel tools to the game's
loopback MCP server. It reads the per-user discovery file written by the game:
`%LOCALAPPDATA%\AutoChisel\mcp\private\discovery.json` on Windows, or the equivalent
`.../private/discovery.json` under the runtime/state root on Unix. `AUTOCHISEL_MCP_HOME`
overrides the root; `private` is always appended. The bridge never creates the discovery
directory, never follows redirects, never logs the token, and answers `initialize`,
`tools/list` and `get_status` while the game is offline. The game writes discovery first
when it starts; the bridge only reads it and reconnects on its own after a game restart or
token rotation. Each HTTP attempt has a 5-second deadline covering request send, response
headers and body read, so a stalled socket falls back to offline instead of blocking stdio.

Desktop MSIX can virtualize new folders under `LocalAppData`, so keep the bridge and game in the
same profile or point both at the same `AUTOCHISEL_MCP_HOME` if the default path is redirected.
This environment does not exercise MSIX virtualization.

## Build and deploy

Run the build from the repository root. Replace the example project path in the client configuration with your own.

```powershell
dotnet build .\bridge\AutoChisel.McpBridge.csproj -c Release `
  --nologo --artifacts-path "$env:TEMP\autochisel-mcp-bridge" `
  -p:NuGetAudit=false
```

### Packaged setup (recommended)

The mod package ships these fixed assets at
`assets/chiselreborn/mcp/bridge/v1/` (DLL, runtimeconfig and deps; no PDB or launcher):

- `AutoChisel.McpBridge.dll`
- `AutoChisel.McpBridge.runtimeconfig.json`
- `AutoChisel.McpBridge.deps.json`

Use `AutomaticChiselling.VoxMcpSetup.InstallAndVerify(modSourcePath, isZip)` (in
`VoxMcpSetup.cs`) to validate the packaged assets, copy them atomically into the private
stable install directory (`%LOCALAPPDATA%\AutoChisel\mcp\bridge\v1\` on Windows),
re-check owner-only permissions and run the installed bridge's self-check. It returns a
`VoxMcpClientSetup` with `Ready`, `Error`, `BridgePath`, `Command`, `Args` and the
secret-free `ConfigJson`; `VerifyInstalled()` revalidates an existing install without
modifying it. The client config always runs `dotnet <installed DLL>` with no token or API key.
Error codes: `source_unavailable`, `asset_missing`, `asset_invalid`, `install_failed`,
`dotnet_missing`, `self_check_failed`.

Upgrading an older installed bridge: `VerifyInstalled()` re-runs the installed bridge's
self-check, which validates the current `serverVersion` and exact tool count. An older
installed bridge (for example the 1.1.0 six-tool bridge) therefore returns
`self_check_failed`, never a silently stale ready config. UI must treat `self_check_failed`
as installable and call `InstallAndVerify(...)`; it compares bytes and atomically replaces
differing packaged files, then verifies and rolls back on failure. The installed layout
directory stays `bridge/v1` and the packaged asset path stays `assets/chiselreborn/mcp/bridge/v1/`;
the packaged DLL, runtimeconfig and deps must be rebuilt from the current sources together
when the contract version or tool set changes.

The install directory is owner-only and separate from the discovery directory; existing
discovery roots and neighboring files are never re-permissioned. No game process, world,
progress, settings or autochisel user data is touched by setup.

### Self-check contract

```powershell
dotnet <installed bridge.dll> --self-check
```

Exits `0` with one JSON line on stdout:
`{"ok":true,"layoutVersion":1,"serverName":"autochisel-vox","serverVersion":"1.2.0","protocolVersion":"2025-11-25","toolCount":7,"offlineStatus":true}`.
Failure exits `1` with `{"ok":false,"error":"<code>"}` (validated setup maps this to
`self_check_failed`). The check runs the full stdio handshake in-process against a
temporary offline home, prints no token to stdout or stderr and does not touch user data.

Manual deployment alternative: copy the three build outputs (DLL, runtimeconfig and deps)
to a folder and use it in the client config; no configuration, API key or token belongs
in the client config, because discovery is automatic and rotates whenever the game restarts.

```json
{
  "mcpServers": {
    "autochisel": {
      "command": "dotnet",
      "args": ["C:\\Apps\\AutoChisel\\bridge\\AutoChisel.McpBridge.dll"]
    }
  }
}
```

Development alternative (builds on launch, no separate publish step):

```json
{
  "mcpServers": {
    "autochisel": {
      "command": "dotnet",
      "args": ["run", "--project", "C:\\Projects\\AutoChisel\\bridge\\AutoChisel.McpBridge.csproj", "-c", "Release", "--no-launch-profile", "--"]
    }
  }
}
```

## Behavior and checks

Read-only tools may retry once after `401` only when discovery rotated to a new session.
Mutating tools (`submit_dsl`, `push_model`) are never retried, so a stale session cannot
duplicate a pending or accepted model. `get_generator_kit` is read-only, takes no arguments
and has no extra opt-in; it is forwarded like the other read-only tools. If the game is
offline, `get_status` succeeds with `connected:false`, while other tools return a tool
error (`game_offline` or `game_restarted`).
Request and push IDs are scoped to the owning game session, so a late ID from another host
returns `stale_request_id` and cannot complete the active host's task.

Run the isolated offline test suite (temporary hosts/bridges and extracted setup assets only;
never touches real saves):

```sh
dotnet build tests/mcp/AutoChisel.McpTests.csproj -c Release --nologo \
  --artifacts-path "$TEMP/autochisel-mcp-tests" -p:NuGetAudit=false
dotnet "$TEMP/autochisel-mcp-tests/bin/AutoChisel.McpTests/release/AutoChisel.McpTests.dll"
```
