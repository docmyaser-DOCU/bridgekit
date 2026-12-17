# Bridge Kit (وصلة)

Bridge Kit is the desktop end of the bridge between the ENGAZ worker and OpenCode on this
machine. It polls the worker for queued work, runs each task through OpenCode inside a
sandbox, and posts the result back. Nothing listens on this machine: every exchange is an
outbound HTTPS POST.

Version 0.4.0 is a rebuild of the 0.3.6 app whose source was lost. It keeps the screens and
the behaviour, and it removes two things for good:

* the **APK analysis** field, and
* the **tools install** section (JADX, android-platform-tools, apktool).

## The worker contract

The app speaks the contract implemented by `public/_worker.js` in the ENGAZ worker. All three
endpoints are `POST`, all of them need the header `x-oc-key` equal to the worker secret
`OC_RUN_KEY`, and all of them only answer on the worker's own host.

| Endpoint | Body | Answer |
| --- | --- | --- |
| `/api/oc/claim` | — | `{ ok, paused, job }` — `job` is `null` when the queue is empty |
| `/api/oc/result` | `{ id, state, out }` | `{ ok, id, state, ask }` |
| `/api/oc/drop` | `{ id }` | `{ ok, id, dropped, replyDropped }` |

A queued job looks like `{ id, prompt, at, state, attempt }`. On a claim the worker marks it
`running`, stamps `claimed_at`, and writes the heartbeat key `oc.hb.v1` with an ISO timestamp.
That heartbeat is how the phone app knows the bridge is alive. The queue itself lives in KV
under `oc.req.v1`, results under `oc.reply.v1`, and the pause flag under `oc.flag.v1`.

**The 400-second rule.** If a job stays `running` for more than 400 seconds the worker puts it
back in the queue once (`attempt` becomes 1) and, if it happens again, closes it as `failed`
with a message. The app therefore stops any run at its own limit (390 seconds by default, see
Preparation) and publishes `failed` with a clear reason, so a dead machine never blocks the
queue.

`state` in a result is a short string; the worker stores `done` or `failed` and the app sends
exactly one of those two.

## Screens

* **Status** — worker URL, run key (masked until Show), seconds between claims, a key check
  that claims nothing, the encrypted saved sign-in, and the update card.
* **Preparation** — runner command and arguments, work directory, the per-task limit, the
  bubblewrap switch, and the checks that report what this machine is missing.
* **Run** — start/stop polling, drop the current task, the live state, the task text and the
  run log.
* **Tasks** — every task this machine has claimed, with state, duration and prompt.
* **Advanced** — *Run my own prompt* (prompt, a folder it may read, Check folder, Run
  read-only, result box) and the *Log* tail (last 500 lines).

## Build

Needs the .NET 8 SDK. No root, no extra system packages.

```bash
./build.sh                 # publishes publish/linux-x64 and the release tarball
publish/linux-x64/BridgeKit
```

`build.sh` runs `dotnet publish -r linux-x64 --self-contained true`, which bundles the .NET
runtime: the folder runs on a stock Linux Mint with no installs. Set `VERSION=0.4.1 ./build.sh`
to build a different version.

The release tarball carries one top-level `bridgekit/` folder, so installing is:

```bash
tar -xzf bridgekit-0.4.1-linux-x64.tar.gz     # gives ./bridgekit/
./bridgekit/BridgeKit
```

Keep that folder as it is: the updater replaces the whole application folder, so nothing of
yours belongs inside it. Settings and the vault live in `~/.config/bridgekit`.

## Sign-in and the passphrase lock

The run key is the only credential the app holds, and it is never written in plain text.

* On first use, paste the run key and choose a passphrase (at least 8 characters). The app
  stretches the passphrase with **PBKDF2-HMAC-SHA256, 210,000 rounds**, over a random 16-byte
  salt, and seals the sign-in JSON with **AES-256-GCM** under a fresh 12-byte nonce.
* What lands on disk is `~/.config/bridgekit/signin.vault.json`: version, KDF name, iteration
  count, salt, nonce and ciphertext — mode `600`. **The passphrase is never stored anywhere**,
  and neither is the plaintext run key.
* On start the app shows the lock screen: *"Locked. Type your passphrase to open the saved
  sign-in."* A wrong passphrase fails the GCM authentication tag, so the app says
  *"The passphrase did not open it, or the file is damaged."* and changes nothing.
* *Forgot it? Sign in again* deletes the vault file and returns to a fresh sign-in, so a
  forgotten passphrase costs one paste of the run key and nothing else.
* *Lock now* closes the vault and clears the key from the window without deleting the file.

`settings.json` holds no secrets: the run key and the optional update token are marked
`[JsonIgnore]` and live only in the vault.

## Sandbox

With bubblewrap (`bwrap`) installed the runner starts as:

```
bwrap --ro-bind / / --dev /dev --proc /proc --tmpfs /tmp \
      --bind <work dir> <work dir> --chdir <work dir> \
      --die-with-parent --new-session --setenv HOME <work dir> -- <runner> <args>
```

The whole filesystem is read-only except the work directory, `/tmp` is private, and the run
dies with the app. Network stays available because the runner needs it for its model — this is
a filesystem sandbox, not a network jail. When `bwrap` is missing the task still runs,
unsandboxed, and the Preparation screen says so instead of pretending.

## Updates

The Update card shows the running version, the installed path and whether this is the newest
release. Pressing **Check for updates** asks
`https://api.github.com/repos/<UpdateRepo>/releases/latest`:

* older or equal → *"This is the newest version on the update channel."*
* newer → the button turns into **Install vX**. It downloads the `linux-x64` tarball from the
  release, checks its SHA-256 against the asset digest GitHub reports, unpacks it next to the
  running copy, and hands the swap to a small script that waits for this process to exit,
  replaces the directory and starts the new binary.

The repo is private today, so put a read-only token in the vault (Update token) and the check
and the download will use it. The token is a credential, so it is never written to
`settings.json`: it goes into the encrypted vault, which means **Save** writes the vault when a
token is typed (and says so), and the field is empty while the app is locked. A failed check
now names the HTTP status and the exact path it asked for, so a 404 from a private repo reads
as *"HTTP 404 on GET /repos/owner/repo/releases/latest (the repo is private, and GitHub answers
404 to an anonymous request)"* instead of a vague "no release found". Releasing is: `VERSION=0.4.1 ./build.sh`, then create a release
tagged `v0.4.1` and attach `publish/bridgekit-0.4.1-linux-x64.tar.gz`.

## What is different from 0.3.6

* Version 0.4.0, rebuilt from scratch; the old binary was the only copy of 0.3.6.
* APK analysis removed, tools install removed.
* Sign-in now targets the ENGAZ worker (`/api/oc/*`) instead of the GitHub Issues mailbox.
* The saved sign-in is encrypted with a passphrase (PBKDF2 + AES-GCM) rather than stored as
  the old app did.
