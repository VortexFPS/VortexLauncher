# Running a Vortex Arena dedicated server

For someone standing up a game server on a box they rent. The launcher's README covers the whole tool;
this is the fifteen lines of it a host operator needs.

Two ways in. **Pin a published build** if you want to run the game; **build from source** if you want to
run a specific branch. The first needs no toolchain at all.

```bash
vortex host init
```

That is the first command to run either way. It checks every prerequisite at once and prints what is
missing with the command to install it on your distro, rather than failing one step at a time.

---

## The short way: pin a published build

Every release publishes a dedicated server for **Linux and Windows**
(`VortexArena-<ver>-linux-dedicated-x86_64.zip`, `…-windows-dedicated-x86_64.zip`). Pinning one needs no
Godot, no .NET SDK, and no compiler.

```bash
vortex builds list
vortex builds pin <build-id>
vortex server create duel --map xoylent --gametype duel --port 26000
```

There is no macOS dedicated build, deliberately: a dedicated server runs on a host somebody rents, and
nobody rents macOS.

## The longer way: build a branch from source

Use this when you want a ref that has not been released.

```bash
vortex source set arena --repo https://github.com/VortexFPS/VortexArena.git --ref main
vortex source build arena
```

**Do not install Godot by hand.** If the build finds no editor, it runs the checkout's own
`vx setup --profile launcher`, which reads the version *and channel* pinned per-ref in the game repo's
`tools/godot.lock.json`, verifies the download's sha256, and unpacks into that checkout's `.godot-bin/` —
where the resolver looks ahead of `PATH`. The `ci` profile never prompts and refuses system installs, so
it sets up the clone without reshaping the host.

A hand-installed editor is still accepted, but it is checked against the pin and refused if it disagrees:
"4.6.3-stable versus 4.6.3-rc1" are different engines with the same version number, and the plain
non-mono build cannot export C# at all. Letting the checkout install its own is the option that gets the
version right by construction rather than by a check.

Two checkouts on one box can legitimately pin different engines, which is why the editor belongs to the
checkout and not the machine, and why `vortex host init` does not check for one.

A source build runs the release pipeline step for step: read the engine pin, version-check the editor,
import, fetch the **pinned** export template, verify the preset actually points at it, `dotnet build`,
export, verify the exported binary, fetch maps, package, stage. The two verification steps are not
ceremony — an empty `custom_template/release` makes Godot export a complete, launchable binary from the
**stock** engine without failing, so "it built and it runs" does not mean the right engine went in.

Built and downloaded builds land in the same store, so `builds pin`, update and rollback behave
identically either way.

## Run it

```bash
vortex server create duel --map xoylent --gametype duel --port 26000
vortex runner run                 # foreground, to watch it work
```

Then as services. **They are two units on purpose**: the runner supervises the game servers, the panel
serves the web UI, and restarting the panel must not risk a match in progress.

```bash
vortex runner install-service > /etc/systemd/system/vortex-runner.service
vortex web    install-service > /etc/systemd/system/vortex-web.service
systemctl enable --now vortex-runner vortex-web
```

`vortex web install-service` prints a **control-plane token once** and stores only its hash. Copy it then;
`vortex runner new-token` mints another if it is lost. The token goes to stderr and the unit to stdout, so
redirecting into a file does not write a live credential into `/etc/systemd/system`.

The runner's unit carries `KillMode=process`, which is load-bearing: stopping or upgrading the runner must
not stop the game servers it supervises, and the next runner adopts them from their pidfiles. The panel's
unit has no such line because it supervises nothing.

## Day to day

```bash
vortex server list
vortex server console duel --follow      # stream the server console
vortex server exec duel "status"         # one console command over srcon
vortex server restart duel
```

The panel is on `http://127.0.0.1:7777`, loopback only until you give it a certificate or declare a
reverse proxy. Do not publish it without one; every request carries the bearer token, and a token in a URL
is a token in a proxy log.

## Ports

One UDP port per server for the game, plus **one** for the out-of-band socket that answers `getinfo` and
`rcon`. The out-of-band port is the first free one in `gamePort+1 .. gamePort+8`, so a server on 26000
normally takes 26000 and 26001.

**Both must be reachable from the internet.** The master will not list a server until it answers a
`getinfo` challenge, and that challenge lands on the out-of-band socket — firewalling it off means never
appearing in the browser. rcon shares that socket, so rcon is protected by `rcon_password` and
`rcon_secure`, never by the firewall. Set a password before the server is public.

## When something is wrong

`vortex source status <name>` and `vortex host init` both print what is missing and what to install; every
build failure carries a machine-readable code (`editor_missing`, `engine_skew`, `verification_failed`, …)
and `--json` puts it in the envelope, so a provisioning script can tell "install Godot" apart from "this
ref does not build".
