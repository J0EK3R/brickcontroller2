# MCP server and MQTT client on the Linux host

The glue project `src/BrickController2.Linux.Ext` (branch `wip/linux-web-ext`) brings the two bolt-on blocks of the fork into
the Linux host: the **MCP server** (`featureblock/mcp`) and the **MQTT client** (`featureblock/mqtt`). The host finds the
assembly `BrickController2.Linux.Ext.dll` next to the executable (`--no-extensions` skips it). Both services are **off by
default** and are configured on the *Settings* page of the web UI through the same generic settings rows the app uses.

## MCP server

* Enable it under *Settings, MCP*. Default port 8765 (the URL is `http://<host>:8765/mcp`).
* The MCP token is separate from the web login token and stored in `secrets.json` (mode 0600) in the data folder. The row
  *MCP token* copies it to the clipboard of your browser, copies the complete `claude mcp add` command or regenerates it.
* *Allow control* and *Allow raw* are separate switches (off by default): without them the server is read-only.
* Not supported on this host: the tools `navigate` (open) and `get_ui_state` report an empty page stack - the web UI has no
  page stack the tools could drive. Everything else works.
* The port is plain HTTP: open it only in a trusted network (firewall it otherwise).

## MQTT client

* Enable it under *Settings, MQTT* and set broker (`host[:port]`), TLS, user, password, topic prefix, client id, log level and
  Home Assistant discovery. The password is stored in `secrets.json` (mode 0600).
* The default topic prefix is derived from the machine name.
* The *Status* page shows the state of both services under *Integrations*.

## Build and test

```sh
linux/scripts/run-tests-ext.sh              # Linux tests, glue tests (MCP over HTTP, MQTT against an in-process broker), core tests
linux/scripts/publish-linux-ext-arm64.sh    # tarball with the extension
```
