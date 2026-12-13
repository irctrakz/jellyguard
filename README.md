# JellyGuard for Jellyfin

JellyGuard targets Jellyfin 12.4 on .NET 10. J1Ã¢â‚¬â€œJ7 provide the approved Linux implementation.
The separate protocol library handles the v1 control pipes for the published
Go helper. It checks the protocol, platform and required capabilities before
accepting configuration requests. Requests take UTF-8 JSON bytes so oversized
parameters can be rejected before parsing or encoding. The client checks the
listener port at startup and keeps the listener identity consistent across
status replies. A canceled or broken exchange seals the session. If a peer
mutation response is late, the client checks the original reply and the
correlated peer snapshot before admitting another request. It returns both
replies and whether the desired peer state holds.

The fixtures under `fixtures/v1` are copied from the commit in
`fixtures/v1/source.json`. They include public test keys. The fixtures are
covered by the upstream license in `fixtures/LICENSE`.

```sh
dotnet restore --locked-mode
dotnet build --no-restore -c Release
dotnet run --no-build -c Release --project tests/Wgslirp.Protocol.Checks
```

The console checks run without Jellyfin. They check framing, schema outcomes
and response order for the shared data, replay controller exchanges, and test
compatibility failures, cancellation and write deadlines.

On Linux, pass `-- --helper /absolute/path/to/wgslirp-helper` to that last
command to run a smoke test with the verified `helper-v0.1.0` release binary
for the test process architecture. The smoke harness owns its test process.

J2 adds the separate runtime library and registers its supervisor as a Jellyfin
singleton with a hosted shutdown hook. StartAsync accepts transient UTF-8 desired
configuration, verifies the helper handshake, validates configuration, and waits
for runtime readiness. J3 supplies persisted desired configuration.

Packaged discovery expects helpers/linux-amd64/wgslirp-helper or
helpers/linux-arm64/wgslirp-helper beside the plugin assembly. It checks the
pinned v0.1.0 binary digest and negotiated version. Distribution of these files
belongs to plugin packaging. Trusted development callers can pass an explicit
absolute helper path to HelperDiscovery.ResolveAsync.

The supervisor owns retained process handles, drains stderr with a fixed buffer,
and exposes safe state/error codes through State. It serializes start/stop,
reaps failed helpers before restarting, and allows at most three automatic
restarts with exponential delays capped at 30 seconds. Shutdown tries protocol
stop and EOF, then forces termination after a deadline. A failed termination
retains the process handle and blocks subsequent launches until cleanup succeeds.
The platform adapter owns executable permissions and forced termination.

The console checks exercise real child processes for these lifecycle cases.
The Linux --helper check additionally runs pinned discovery, readiness, stop,
reaping and restart against the published Go binary.

J3 stores desired policy under the Jellyfin data directory in wgslirp/desired.json.
Immutable server-key files are separate from ordinary settings. Linux directories
use mode 0700 and files use 0600; the Windows adapter applies a private user ACL.
An exclusive ownership file prevents competing writers. State writes use a
flushed temporary file and atomic replacement, with directory fsync on Linux.
Initialization synchronizes the owned directory chain through an existing durable
anchor before opening the writer, including when reopening an interrupted attempt.
Jellyfin supplies its data directory as the anchor. Other callers can supply an
explicit durabilityAnchor; the default is the state directory's existing parent.
Syncs stop at the anchor. Sync failures prevent acknowledgement, and incomplete
state fails closed.

DesiredStateController serializes settings and peer changes. A peer intent and
its address reservation are committed before the helper request. Applied,
pending, failed, uncertain and superseded outcomes are persisted explicitly.
Addresses remain reserved after revocation. A fresh helper always reads current
durable policy, including during automatic recovery. Reconciliation compares the
authoritative peer snapshot before completing interrupted intents. Transient
applied status is tied to the verified helper session and stays out of storage.

The hosted service reconciles saved policy once per second. Administrative
settings endpoints and client provisioning belong to later stages. ConfigureAsync
stores server settings and a separate private key; SetEnabledAsync enables saved
policy; AddPeerAsync and RevokePeerAsync accept caller-supplied idempotency IDs.
Ordinary desired-state reads never include private keys.

The console checks inject interruptions after intent commit and before completion
persistence, crash a child after peer removal before its response, verify address
reservations and exclusive storage ownership, and reject corrupt state. The Linux
published-helper check also verifies durable startup, live revocation and restart
without restoring the revoked peer.

J4 keeps three endpoint values separate. PublicHost/PublicPort advertise the
WireGuard UDP endpoint, ListenPort selects the helper's UDP listener, and
VirtualAddress/VirtualPort select the Jellyfin service visible inside the tunnel.
HostAddress/HostPort select the numeric IPv4 destination in the helper's own
network namespace. For a container, publish the UDP listener and choose a host
destination reachable from that container, such as its bridge gateway. Loopback
selects the container itself.

Provisioning requires a fixed nonzero ListenPort; PublicPort can differ for NAT.
Service addresses cannot reuse any active or revoked client assignment. Invalid
endpoint changes are rejected before stopping the helper or updating durable state.

ConfigureEndpointsAsync stores these values and preserves existing resource
limits. ImportPeerAsync allocates a /32 from ClientSubnet, skips the network,
broadcast and virtual-service addresses, and retains every historical assignment
after revocation. Repeated operation IDs retain the original allocation.

GetClientConfigurationAsync exports only an acknowledged active policy. Its
template contains one virtual-service /32 route, MTU, optional keepalive and the
running helper's server public key. The URL uses the virtual service address.
Public IPv6 endpoints are bracketed. Public-key import uses a key pair generated
by the client's WireGuard application. Replace {{CLIENT_PRIVATE_KEY}} locally
with that tunnel's matching private key before importing the completed file.
The private key stays on the client. Template downloads repeat this workflow
and contain a placeholder each time.

The pinned v1 helper has no key-generation operation. Helper-side key generation
would require a Go protocol extension. The one-time client QR flow described below
generates its client key locally in the browser and imports only the public key.

The test-only Go client under tests/WireGuard.Client.Check consumes an exported
template completed with an RFC test key, uses the standard WireGuard Go device,
and verifies encrypted TCP forwarding and narrow routes. Linux CI builds that
client and passes --wireguard-client alongside --helper to the console checks.
The installed Jellyfin plugin depends on the bundled helper binary.

J5 exposes an administrator dashboard through Jellyfin's plugin configuration
page. Its API lives under /Wgslirp and every route requires Jellyfin's
RequiresElevation policy. The controller limits request bodies to 16 KiB and
marks administrator responses non-cacheable. Normal status explicitly projects
endpoints, public peer assignments, operation outcomes and observed telemetry;
server private keys and secret-file identifiers never appear in read responses.
Unknown errors return fixed guidance rather than raw exception or helper output.

Form edits stay local until Apply endpoint settings. Apply and enable/disable
require explicit interruption confirmation on the server as well as in the UI.
Leave the server private key field blank on first apply to generate and save a
WireGuard identity. A later blank apply keeps the saved key. Import an existing
key to use that identity. Replacing a saved key requires new client templates.
The form clears imported keys after submission and when leaving the page.
Click **IPv4** beneath **Public host** to fill in the public address that ipify
sees from the Jellyfin server's network. The lookup runs on demand. Apply the
settings to save the returned address.

The dashboard shows saved generation, verified applied generation, policy state
and helper state separately. Acknowledged import/revocation intent is distinct
from verified application of the full policy. Pending, failed, uncertain and
superseded operations remain visible, and Retry reconciliation attempts the saved
policy again. Peer activity shows observed endpoint, handshake time and exact
WireGuard byte-counter strings; it does not claim a peer is continuously online.
Exports contain the local-key placeholder and are cleared when saved policy or
server identity changes, after revocation, or when leaving the page.

Test saved TCP destination opens a bounded connection to the saved host target
from the server/helper network namespace. It sends no application payload and
does not test external UDP publication, TLS certificates or Jellyfin playback.
Diagnostics cover occupied listener ports, permissions, unsupported platforms,
incompatible or missing helpers, policy conflicts and unreachable TCP targets.

Run `dotnet run -c Release --project tests/Wgslirp.Admin.Checks` for actual HTTP
routing/authorization and state tests. The harness supplies an elevation-policy
fixture using Jellyfin's pinned policy name; Jellyfin supplies the real handler
when installed. On Linux, add `-- --helper /absolute/path/to/wgslirp-helper` for
HTTP acceptance against the published helper. Full Jellyfin boot and browser
acceptance in a running Jellyfin server remain separate integration checks.

The J5 dashboard supports both HTTPS and ordinary LAN HTTP origins. It uses the
native UUID API when available and otherwise generates operation IDs with
getRandomValues; this does not perform WireGuard key operations. Failed replies
are parsed using the API client's Fetch Response contract, with safe fallback for
empty, malformed or unexpected bodies. Page navigation invalidates outstanding
UI work: late status, exports, mutation completions and error parsing cannot
change a new or hidden view. Server mutations may still complete durably; returning
to the page always requests fresh status.

Run `node --test tests/Wgslirp.Dashboard.Checks/dashboard.test.cjs` with Node 22+
for dependency-free dashboard behavior regressions. They execute the embedded
HTML's actual script against a small DOM/API boundary and use deferred promises
to control race ordering. Both CI platforms run these tests alongside .NET checks.
They complement browser acceptance in Jellyfin rather than replacing it.

Generate client QR creates and authorizes a new client using browser-local
cryptographic randomness and X25519. The private key never crosses a plugin API:
only the public key is imported, and the ordinary exported template is completed
locally. Bundled libraries work without a CDN; see THIRD_PARTY_NOTICES.md.
The modal explicitly warns that its QR contains a private key and cannot be
shown again after closing. Scan it in WireGuard before closing. Closing or page
navigation removes the image and overwrites the retained private byte buffer.
JavaScript strings/browser memory are garbage collected, not guaranteed secure
erasure. The authorized public peer remains durable; revoke it if setup is lost
or exposed. Ordinary template downloads continue to contain a placeholder.

## License

The project-owned JellyGuard plugin code and its managed runtime and protocol
libraries are licensed under [GPL-3.0-only](LICENSE). The Go helper and imported
protocol fixtures carry Apache-2.0 licenses. The bundled browser and managed
dependencies are covered by their respective [third-party notices](THIRD_PARTY_NOTICES.md).
See [license scope and release source](docs/LICENSING_RECOMMENDATION.md).

## Offline Linux packages (J6)

`packaging/helper-release.json` is the shared source of helper release, source
commit, protocol range, platform, archive and executable checksum pins. Runtime
discovery embeds that same file. CI and the package builder authenticate both
published archives and their SOURCE.json before bundling them. The current ZIP
includes Linux x64 and ARM64 helpers together (approximately 4.1 MB compressed).
Windows/macOS helper execution remains a later deliverable; Windows can build
and validate the package format. ARM64 package execution is a separate native
acceptance gate in J7.

The package workflow builds CI artifacts only. It neither publishes a GitHub
release nor updates a Jellyfin plugin catalog. For a local reproducible package,
use Python 3.12+ and the pinned .NET SDK:

```sh
dotnet restore --locked-mode
dotnet build src/Jellyfin.Plugin.Wgslirp --no-restore -c Release -t:Rebuild -p:Version=1.0.0.0
dotnet publish src/Jellyfin.Plugin.Wgslirp --no-build --no-restore -c Release -p:Version=1.0.0.0 -o /tmp/wgslirp-publish
python3 tools/package.py build --publish-dir /tmp/wgslirp-publish --cache-dir /tmp/wgslirp-helper-cache --output artifacts --version 1.0.0.0
python3 tools/package.py verify artifacts/jellyfin-plugin-wgslirp-1.0.0.0.zip
```

Use a fresh output directory or a different version for a rebuild; existing
packages are never overwritten. `--offline` requires both pinned helper archives
already in the cache. The output ZIP has helpers, required .NET dependencies,
Jellyfin meta.json, the plugin license and third-party notices. Its SHA-256 and per-file
provenance sidecars accompany it. A local uncommitted build records no source
commit; CI records its actual checkout SHA. Verify the published checksum through
a trusted channel before deployment. Users need neither Go nor a separate helper
installation, and runtime startup makes no release-download requests.

For manual installation, stop Jellyfin and verify its wgslirp helper has exited.
Extract the ZIP contents into `<Jellyfin plugins directory>/wgslirp_<version>/`,
then restart Jellyfin and check applied/running status. Executable storage must
allow running the Go binary. Extraction tools may drop executable bits; the
existing launcher can grant owner-execute only when it owns a non-executable
helper. An already executable helper requires no permission changes.

For upgrades, stop Jellyfin and wait for its helper to exit before replacing any
executable files. Move the previous version outside the plugins directory, then
install the new version in its own directory. JellyGuard stores settings, the
private server identity and peer history in `<Jellyfin DataPath>/JellyGuard`.
The first start migrates `<Jellyfin DataPath>/wgslirp` in place. If both
directories exist, JellyGuard reports a conflict and preserves both. For rollback
to a version that expects the old name, stop Jellyfin and move the current
directory back to `wgslirp` before restarting. Do not restore
an older desired-state backup as a binary rollback: that could resurrect revoked
peers. Compatibility is currently state format 1 and helper protocol 1; future
format migrations need their own rollback acceptance.

### Uninstall

For a normal uninstall, choose **Uninstall** in Jellyfin's **My Plugins** and
restart. This preserves JellyGuard's data for a later reinstall. To delete
settings, server keys and peer history as part of removal, expand **Clean
uninstall** in JellyGuard and type **JellyGuard** to confirm. JellyGuard stops
its helper, deletes its state and asks Jellyfin to remove its installed
versions. Restart Jellyfin to finish. Client files saved or imported separately
stay on their devices.

Jellyfin owns the binary install location. Catalog installs use
`<Jellyfin PluginsPath>/JellyGuard_<version>/`.

`tests/Wgslirp.Package.Checks` verifies packaged managed dependency identities and
versions, the embedded runtime pins and both helper checksums on Windows/Linux.
Regressions reject missing/substituted dependencies and stale embedded pins. On
Linux each version runs in a fresh assembly load context using only that ZIP's
managed dependencies; fallback to the harness runtime is forbidden. It uses the
extracted Go binary to
exercise clean startup, shutdown before replacement, an upgrade and compatible
rollback, preserving identity, active/revoked assignments, reservations and intent
history. It also removes the old executable directory to prove that durable data
survives. Existing protocol/runtime/administrator/encrypted forwarding suites
remain required. `tests/test_packaging.py` checks archive corruption, mismatched
provenance, unsafe archive members, missing dependencies and checksum coverage.

See [Linux acceptance](docs/LINUX_ACCEPTANCE.md) for the native x64/ARM64 and
container test procedure, UDP/executable-storage requirements, connection
classification and measured media/deployment limits. The [coverage review](docs/TEST_COVERAGE.md)
maps automated checks to their integration boundaries.

## Cross-platform work (J8)

The reviewed release package still contains only verified Linux x64/ARM64 helpers.
J8 adds Windows x64 and macOS x64/ARM64 executable selection and packaging rules,
plus native candidate tests. Candidate test builds use the exact published Go
source commit and the existing protocol; they do not bypass release pins in the
plugin. See [cross-platform acceptance](docs/CROSS_PLATFORM_ACCEPTANCE.md) for the
matrix, signing considerations and remaining delivery gates. J8 remains in progress.

## Install JellyGuard on Linux

[JellyGuard 1.0.0.2](https://github.com/irctrakz/jellyguard-releases/releases/tag/v1.0.0.2)
is published for Linux x64/ARM64 with Jellyfin 12.4.0. Add this custom repository
in Dashboard > Plugins > Repositories:

```
https://github.com/irctrakz/jellyguard-releases/releases/latest/download/manifest.json
```

Refresh the catalog, install JellyGuard, and restart Jellyfin. See the
[installation/release guide](docs/LINUX_CATALOG_RELEASE.md) for UDP configuration,
manual-install migration and verification. The public repository contains release
assets and metadata only; implementation source/history stays private. This is
not submission to Jellyfin's official repository. J8 remains incomplete.
