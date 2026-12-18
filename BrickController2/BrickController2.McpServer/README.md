# BrickController2.McpServer

Bolt-on MCP (Model Context Protocol) server for diagnosing the app from Claude Code. Off by default.
Plain `net10.0` assembly, registered by the single Autofac module `DI/McpServerModule.cs` (last module of each head).

## Enable and connect
1. Settings page, group **MCP**: switch **MCP server** on (the status line of **MCP port** shows the URL or the error).
2. Row **MCP token** -> *Copy claude command*, paste it into a shell on the PC that runs Claude Code:
   `claude mcp add --transport http bc2 http://<ip>:8765/mcp --header "Authorization: Bearer <token>"`
3. Windows asks once for a firewall exception (private networks). On Android/iOS the server only answers while the app is in the foreground.

Plain HTTP with a bearer token: use it on a trusted home network only. *Regenerate token* disconnects all clients.

## Tools (stage 1)
`app_info`, `list_devices`, `get_device`, `get_trace`, `clear_trace`, `get_ble_traffic`, `get_outputs`, `stop_all`.
`get_trace` / `get_ble_traffic` are cursor based: pass `nextCursor` of the last answer as `since`.

## Versioning
`serverVersion` (`initialize` -> `serverInfo.version`, `app_info` -> `mcp.serverVersion`) is the manually maintained version of the
tool interface; the single place is `Protocol/McpServerVersion.cs`. It is not a build stamp (the app version stays the same for every rebuild).
* MAJOR: breaking change of a tool (tool or argument removed/renamed, changed meaning).
* MINOR: new tool, argument or result field.
* PATCH: behaviour fix without interface change.

Every change to MCP tools (any mcp* block) bumps the version in the same commit.

## What is captured
* Trace: `ILogger` output, `Helpers/Log` messages (any build, via the log sink), `Trace`/`Debug` output (DEBUG builds), device events, unhandled exceptions, MCP audit lines.
* BLE: everything that passes `IBluetoothLEService` (GATT write/read/notify, advertiser telegrams, connect/disconnect, throttled scan results).
  Not captured: code that talks to hardware without that service (e.g. Android infrared output).
* Capture only runs while the server is enabled; the buffers are bounded (ring buffers).
