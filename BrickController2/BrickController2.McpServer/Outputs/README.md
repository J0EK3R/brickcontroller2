# MCP outputs extension

Part of the block `featureblock/mcp` (code in this folder, module `DI/McpOutputsModule.cs`); it needs the core hook `PR/vicocz/output-observer`.

`get_outputs` additionally reports the last value the playback applied to every channel
(`source=playback`, clamped to [-1, 1]). Source: `DeviceOutputObservers.GetLastValues`.

* The playback of creations, controller input and sequences and the manual test controls of the device page and the
  channel setup page pass the hook (`Device.ApplyOutput`). Values set by MCP (`set_output`) and by `stop_all` do not;
  a differing MCP value is added as `mcpValue`.
* The core stores values only while an observer is registered: `PlaybackOutputObserver` registers while the MCP
  server is enabled and unregisters when it is switched off. Values are empty until the first playback value.
* Wiring: `McpOutputsModule` (one line in each platform head, after `McpServerModule`) decorates the `get_outputs`
  tool; it adds no BLE decorator.
