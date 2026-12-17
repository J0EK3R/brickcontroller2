# MCP outputs extension

Block `featureblock/mcp-outputs` (needs `featureblock/mcp` and the core hook `PR/vicocz/output-observer`).

`get_outputs` additionally reports the last value the playback applied to every channel
(`source=playback`, clamped to [-1, 1]). Source: `DeviceOutputObservers.GetLastValues`.

* Only the playback of creations, controller input and sequences passes the hook. Values set by the manual
  test sliders and by `stop_all` do not; a differing MCP value is added as `mcpValue`.
* The core stores values only while an observer is registered: `PlaybackOutputObserver` registers while the MCP
  server is enabled and unregisters when it is switched off. Values are empty until the first playback value.
* Wiring: `McpOutputsModule` (one line in each platform head, after `McpServerModule`) decorates the `get_outputs`
  tool; no file of the MCP block is changed.
