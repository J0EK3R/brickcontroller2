# BrickController2.GitStorage

Keeps **creations and sequences** in a folder of a GitHub repository: upload / update per item, a state mark per item,
a repository browser to import items on another device, delete locally and/or in the repository, and a conflict dialog.
A bolt-on module (feature block `featureblock/git-storage`), only in our `main`.

## Repository layout

Everything BC2 owns lives below `bc2/`; the repository may be shared with other apps.

```
bc2/
  bc2.json                       marker { "format": 1, "app": "brickcontroller2" }  (created with the first upload)
  creations/<slug>.bc2c.json     one creation (the sharing JSON {"ct":"bc2c","p":{...}}, indented)
  sequences/<slug>.bc2s.json     one sequence ({"ct":"bc2s","p":{...}})
  creations/<slug>.qr.png        share QR code image of the creation (sequences/<slug>.qr.png the same way)
```

* Not stored: the device list, device settings, app preferences, tokens, local ids.
* Files are the existing sharing JSON, indented with two spaces, LF, UTF-8 without BOM, one trailing newline, so git
  diffs are readable and the bytes are deterministic (export, import, export is byte identical). The reader also
  accepts the compact gzip form and BOM / CRLF.
* The path is the identity. The slug of the name is chosen once at the first upload and then stays (renaming an item
  changes the name inside the file, not the path). Collisions, also case-insensitive ones, get `-2`, `-3`.
* Items refer to sequences by name and to devices by id (same limitation as the sharing code): importing on another
  device may need the sequences first; the import tells which are missing.

* The QR image (`<slug>.qr.png`) is generated, never read: it shows the same code as the share page, so scanning it
  in BC2 imports the item. It is written in the same commit as the JSON on every upload/update (only when the JSON
  changes, or when the image is missing) and deleted together with the JSON in one commit. It takes no part in sync
  state, conflicts or the repository browser. Items uploaded before images existed get theirs on the next upload, or
  by pressing the Repository action on an "up to date" item (one commit with the image only). Items whose share code is
  too large for a QR code are stored without image (a stale image is removed in the same commit) and the user is told.
  The PNG is a 1-bit image, 8 pixels per module, four modules quiet zone, written without any platform image API.

## Safety rules (shared repositories)

* Reading, writing and deleting only below `bc2/`. A guard in front of every commit rejects any other path
  (tested with `README.md`, `espblocks/...`, `bc2/../x`). Root files and other prefixes are never created, edited or deleted.
* Every action is ONE normal commit on top of the current head: Git Data API with `base_tree` (foreign files stay
  byte identical) and a ref update with `force:false`. Never force, never history rewriting.
* The branch head may move between our read and our write. The client re-reads, checks only OUR files and retries up to
  four times; when our own file changed in the meantime the conflict dialog opens instead.
* Nothing is overwritten silently: conflicts always ask (keep both / use mine / use the repository version), deleting a
  linked item asks whether the repository file goes too. Deleted files stay in the git history.
* No polling, no timers: the repository is only contacted when the user opens the browser, uses the Repository swipe
  action or the check in the settings.
* Tokens live in the platform secure storage (Keychain / Keystore) only. Only where it does not exist (unpackaged WinUI,
  hosts without MAUI) the settings row says "stored without encryption". Tokens never appear in logs, dialogs,
  commit messages, the sync state file, exports or MCP output (everything passes through `Redactor`).
* Public repositories are allowed; the connection check warns that everyone can read the creations (including device addresses).

## Using it

Settings -> **Git storage**: Repository (`owner/name` or a pasted GitHub URL), Branch (empty = default branch),
Login, Check connection, Repository browser. Creation and sequence lists show a mark per item (up to date, changed
locally, changed in repository, conflict, deleted in repository, not in repository, state unknown) and a
**Repository** swipe action that does the one sensible thing for the state. The browser lists the repository and offers
import, update, resolve and delete in repository per file.

### Login A: fine-grained personal access token

1. github.com -> Settings -> Developer settings -> Personal access tokens -> **Fine-grained tokens** -> Generate new token.
2. Resource owner: your account. Expiration: e.g. 90 days.
3. Repository access: **Only select repositories** -> the one repository for BC2 data.
4. Repository permissions: **Contents: Read and write** (Metadata read-only is added automatically). Nothing else.
5. Generate, copy the token, paste it in Settings -> Git storage -> Login -> "Use an access token".

Classic tokens (`ghp_...`) are accepted only after a warning (far more power than needed).

### Login B: Sign in with GitHub (GitHub App, device flow)

No server, no client secret, no private key in the app. The Client ID is the public constant
`GitHubAppDefaults.ClientId` (App `brickcontroller2-storage`; there is no override setting). The App is public and can
be installed on any GitHub account. Each user installs it once on their OWN repository (step 1) and only the selected
repositories are accessible; installing it gives nobody access to the repositories of the App owner (J0EK3R). The App
asks for Contents read/write and Metadata read-only. Signing in with an account other than the owner's has not been
tested yet. Steps for the user:

1. Install the App on the repository: https://github.com/apps/brickcontroller2-storage/installations/new -> only select
   repositories -> the BC2 repository. (Without this the sign-in works but the repository answers 404.)
2. Settings -> Git storage -> Login -> **Sign in with GitHub** -> the code is shown and the app polls from that
   moment on: enter it on github.com on any device (the "Open GitHub" button copies it and opens the browser of the phone; the
   app may go to the background meanwhile) -> the dialog closes by itself with the result. Polling respects GitHub's interval
   (`slow_down` adds 5 s) and survives network breaks until the code expires; only Cancel, expiry or a refusal end it.
3. Access tokens of the App expire after 8 hours and are renewed with the refresh token before expiry (the new pair is
   stored before the next call; refreshes are serialized). If GitHub refuses to refresh without a client secret, untick
   **Expire user authorization tokens** in the App settings: the token then does not expire and no refresh is needed.
   A dead refresh token signs the user out ("Sign in with GitHub again"); local items are never touched.

Disconnect (Login row) removes the credentials and the repository settings; the local items and the sync state stay.

## Verified behaviour (against a real private repository, 2026-12-29)

* Tree with `base_tree` and nested paths works; foreign files stay identical.
* `{"sha": null}` removes a file; deleting a path that does not exist is a 422 (`GitRPC::BadObjectState`), so the
  client only deletes paths present in the head.
* Ref update with `force:false` after another client committed: **422 "Update is not a fast forward"**; re-reading the
  head and building the commit again on it succeeds (this is the retry path).
* Case-variant paths (`Car` / `car`) can both exist in the repository, hence the case-insensitive collision rule.
* `permissions.push` is reported for a token on its own repository; `X-RateLimit-*` headers are present.
* The root tree is read flat and only the `bc2` subtree recursively (`truncated:false`).
* A blob hash computed locally (`sha1("blob <len>\0" + bytes)`) equals the hash GitHub reports, so local and remote
  content are compared without downloading.
* Not verified (needs an empty repository): the answer of the ref endpoint for a repository without commits. The client
  treats HTTP 409 as "empty repository" (documented GitHub behaviour) and creates the first commit with the contents API.
* Device flow: `POST github.com/login/device/code` with the App's Client ID returns a user code.

## Tests

`dotnet test BrickController2/BrickController2.Tests --filter "FullyQualifiedName~GitStorage"` (in-memory fake GitHub
with real git semantics, real creation manager, scripted dialogs). Two manual tests run against real GitHub and are
skipped unless their environment variables are set (see `Tests/GitStorage/LiveTests.cs`):

```
# repository flow on a scratch branch of the test repository (branch is deleted again)
BC2_GIT_LIVE_TOKEN=$(gh auth token) BC2_GIT_LIVE_REPO=owner/name dotnet test BrickController2.Tests --filter "FullyQualifiedName~LiveRepository"

# interactive sign-in: prints the user code, polls, then probes the refresh without client secret
BC2_GIT_LIVE_SIGNIN=1 BC2_GIT_LIVE_OUT=/tmp/signin.txt dotnet test BrickController2.Tests --filter "FullyQualifiedName~LiveDeviceFlow"
```

## Manual checklist (phone / tablet)

1. Prepare a private repo with a README and a foreign folder; create a token (Contents rw, only this repo).
2. Settings: repository, token, Check connection (private, writable); a wrong token gives a clear error.
3. Create a creation with two profiles and a sequence; upload both; verify `bc2/...`, one commit each, foreign files untouched.
4. Edit, upload; rename, upload (path unchanged). Second device: browser -> import; marks up to date; edit on both
   sides -> conflict dialog, all three choices, nothing lost.
5. Delete locally -> both answers; delete an "only in repository" file from the browser; history shows the deletes.
6. Push a foreign commit between check and upload -> upload still works (one retry). Airplane mode -> clear message.
7. Sign in with GitHub on the phone; wait for the 8 h expiry or revoke the App -> refresh / signed-out state.
8. Revoke the token and remove the throwaway repository afterwards.
