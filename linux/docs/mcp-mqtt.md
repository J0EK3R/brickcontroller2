# MCP server, MQTT client and git storage on the Linux host

The glue project `src/BrickController2.Linux.Ext` (branch `wip/linux-web-ext`) brings three bolt-on blocks of the fork into
the Linux host: the **MCP server** (`featureblock/mcp`), the **MQTT client** (`featureblock/mqtt`) and the **git storage**
(`featureblock/git-storage`). The host finds the assembly `BrickController2.Linux.Ext.dll` next to the executable
(`--no-extensions` skips it). MCP and MQTT are **off by default**, the git storage does nothing until a repository and a login
are set. All three are configured on the *Settings* page of the web UI through the same generic settings rows the app uses.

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

## Git storage

The third bolt-on block of the glue project, `featureblock/git-storage`, keeps creations and sequences in a folder (`bc2/`) of a
GitHub repository. It is configured under *Settings, Git storage* (repository, branch, login, check, repository browser); the
full description is `BrickController2/BrickController2.GitStorage/README.md`.

* **Login**: a fine-grained access token (paste it), or *Sign in with GitHub* (device flow). The sign-in dialog shows the code
  and the GitHub address as a link; the code is copied to the clipboard of your browser. Open the link in any browser, enter the
  code there, the host finishes by itself.
* **Secrets**: the credentials are kept in `secrets.json` (mode 0600) next to the MCP token and the MQTT password. This host has
  no encrypted storage, so the *Login* row says "Stored without encryption on this device.".
* **Creations and sequences** show a state mark and a *Repository* button (upload, update, resolve a conflict); the
  *Repository* page (*More*, or the settings row *Repository browser*) lists the repository and offers import, update and
  delete in the repository. Deleting a linked item asks whether the repository file goes too (also when it is deleted
  through MCP).
* **Use the web login** (*Settings, Access token*, or `--require-token`) on a host that is reachable in the LAN once the git storage
  is connected: without it everybody in the network can upload, delete (also in the repository) or disconnect the repository.
  The token of the repository itself never leaves the host.
* Dialogs (questions, progress, the sign-in code) open in the browser session that registered last; with several browsers open,
  a click in one can show its dialog in another.
* The repository is only contacted on demand (opening the browser, the *Repository* button, the check); no timer, no polling.
* Needs the block in the build, like MCP and MQTT: the web pages talk to the core seam `IItemSyncService`, which only exists with
  `featureblock/git-storage`.

## Build and test

```sh
linux/scripts/run-tests-ext.sh              # Linux tests, glue tests (MCP over HTTP, MQTT against an in-process broker), core tests
linux/scripts/publish-linux-ext-arm64.sh    # tarball with the extension
```
