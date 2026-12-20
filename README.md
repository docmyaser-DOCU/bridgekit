# wasla

wasla (وصلة) is the desktop end of the bridge between the ENGAZ worker and OpenCode on this
machine. It polls the worker for queued work, runs each task through OpenCode inside a sandbox,
and posts the result back. Nothing listens on this machine: every exchange is an outbound
HTTPS POST.

It was called Bridge Kit up to 0.4.6. 0.5.0 renames it, gives it its own icon, and drops the
passphrase lock: the app opens with the desktop session, like any other program.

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
`running`, stamps `claimed_at`, and writes the heartbeat key `oc.hb.v1`. The queue itself lives
in KV under `oc.req.v1`, results under `oc.reply.v1`, and the pause flag under `oc.flag.v1`.

**The 400-second rule.** If a job stays `running` for more than 400 seconds the worker puts it
back in the queue once (`attempt` becomes 1) and, if it happens again, closes it as `failed`
with a message. The app therefore stops any run at its own limit (390 seconds by default, see
Preparation) and publishes `failed` with a clear reason, so a dead machine never blocks the
queue.

`state` in a result is a short string; the worker stores `done` or `failed` and the app sends
exactly one of those two.

## Screens

* **Run** — first tab and the default. A thin strip with the state, the time of the last check
  and an update line that only appears when an update exists; then the current task, the local
  prompt box and the run log.
* **Tasks** — every task this machine has claimed, with state, duration and prompt.
* **Preparation** — worker URL, run key, Save, Test connection, start-on-launch, then the
  runner and sandbox settings and the readiness checks.
* **Advanced** — this copy (version, install path), the update token, Check for updates, and
  the read-only folder a local run may read.

## Build

Needs the .NET 8 SDK. No root, no extra system packages.

```bash
./build.sh                 # publishes publish/linux-x64 and the release tarball
publish/linux-x64/wasla
```

`build.sh` runs `dotnet publish -r linux-x64 --self-contained true`, which bundles the .NET
runtime: the folder runs on a stock Linux Mint with no installs. Set `VERSION=0.5.1 ./build.sh`
to build a different version.

The release tarball carries one top-level `wasla/` folder, so installing is:

```bash
tar -xzf wasla-0.5.0-linux-x64.tar.gz     # gives ./wasla/
./wasla/wasla
```

Keep that folder as it is: the updater replaces the whole application folder, so nothing of
yours belongs inside it. Settings, the task history and the run key live in
`~/.config/wasla`.

## Where the run key is kept

There is no passphrase and no lock screen. The run key and the optional update token are kept
in `~/.config/wasla/settings.json`, which the app writes with mode `600`: only the Linux account
that runs wasla can read it, and only while that account is logged in. Anything running as that
user can read it; anything running as another user on the same machine cannot, and cannot use
the app's copy to claim work.

If that is not enough for you, the next step is not a passphrase in the app but a secret the
app cannot read at all, such as a per-machine token issued by the worker and revocable there.

## Sandbox

With bubblewrap (`bwrap`) installed the runner starts as:

```
bwrap --ro-bind / / --dev /dev --proc /proc --tmpfs /tmp \
      --bind <work dir> <work dir> --chdir <work dir> \
      --die-with-parent --new-session --setenv HOME <work dir> -- <runner> <args>
```

The whole filesystem is read-only except the work directory, `/tmp` is private, and the run
dies with the app. Network stays available because the runner needs it for its model — this is a
filesystem sandbox, not a network jail. When `bwrap` is missing the task still runs,
unsandboxed, and the Preparation screen says so instead of pretending.

The task text is handed to the runner as a single argument after `--`, so a task whose first
word starts with a dash is read as text instead of being parsed as a flag.

## Updates

The Update card shows the running version, the installed path and whether this is the newest
release. Pressing **Check for updates** asks
`https://api.github.com/repos/<UpdateRepo>/releases/latest`:

* older or equal → *"This is the newest version on the update channel."*
* newer → the button turns into **Install vX**. It downloads the `linux-x64` tarball from the
  release, checks its SHA-256 against the asset digest GitHub reports, unpacks it next to the
  running copy, and hands the swap to a small script that waits for this process to exit,
  replaces the directory and starts the new binary.

The repo is public, so no token is needed; the field is still there for a private fork. Put a read-only token in the update token field and the check and
the download will use it. Releasing is: `VERSION=0.5.0 ./build.sh`, then create a release tagged
`v0.5.0` and attach `publish/wasla-0.5.0-linux-x64.tar.gz`.

The updater finds the executable by the name the running copy uses, so a renamed build still
installs itself.

## What changed in 0.5.0

* Renamed to wasla: window title, header, desktop entry, package, tarball and the executable
  itself.
* Its own icon (`Assets/wasla.svg`, rendered to `wasla.png` and `wasla.ico`), used for the
  window, the task switcher and the desktop entry.
* The passphrase lock is gone, with it the encrypted vault and the keyring integration: no
  unlock screen, no "Lock now", no "Save sign-in". The run key lives in `settings.json` (mode
  600) as described above.
* The first start copies `~/.config/bridgekit/settings.json` and `jobs.json` into
  `~/.config/wasla`, so the key and the task history survive the rename. The old folder is left
  untouched.
* The updater looks for and restarts whatever the running executable is called.
