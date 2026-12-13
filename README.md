# JellyGuard

JellyGuard gives WireGuard clients private access to a Jellyfin server. It runs
inside Jellyfin 12.4 and manages a bundled Go helper that forwards TCP to the
configured Jellyfin destination. Jellyfin still authenticates each user.

Current packages support **Windows x64, Linux x64, and Linux ARM64**. Follow the
[installation instructions](https://github.com/irctrakz/jellyguard-releases#installation)
to add the catalog, install JellyGuard, and restart Jellyfin.

## Review the code

Start with [ServiceRegistration.cs](src/Jellyfin.Plugin.Wgslirp/ServiceRegistration.cs)
to see how Jellyfin starts the plugin and owns the helper lifecycle. From there,
follow the code for the behavior you want to review.

| Area | Where to start |
| --- | --- |
| Administrator API and dashboard | [AdminController.cs](src/Jellyfin.Plugin.Wgslirp/AdminController.cs), [AdminService.cs](src/Jellyfin.Plugin.Wgslirp/AdminService.cs), [Configuration](src/Jellyfin.Plugin.Wgslirp/Configuration) |
| Saved settings, keys, and peers | [DesiredStateStore.cs](src/Wgslirp.Runtime/DesiredStateStore.cs), [DesiredStateController.cs](src/Wgslirp.Runtime/DesiredStateController.cs), [ClientProvisioning.cs](src/Wgslirp.Runtime/ClientProvisioning.cs) |
| Helper discovery and process ownership | [HelperBundle.cs](src/Wgslirp.Runtime/HelperBundle.cs), [HelperPlatform.cs](src/Wgslirp.Runtime/HelperPlatform.cs), [HelperSupervisor.cs](src/Wgslirp.Runtime/HelperSupervisor.cs) |
| Control protocol and compatibility fixtures | [HelperClient.cs](src/Wgslirp.Protocol/HelperClient.cs), [v1 fixtures](fixtures/v1), [protocol checks](tests/Wgslirp.Protocol.Checks) |
| WireGuard and TCP forwarding | [wgslirp Go repository](https://github.com/irctrakz/wgslirp), with release revisions and executable checksums in [helper-release.json](packaging/helper-release.json) |
| Packages and catalog | [package.py](tools/package.py), [catalog.py](tools/catalog.py), [packaging checks](tests/test_packaging.py) |

When an administrator applies settings or changes a peer, the plugin saves the
desired state and reconciles it with the helper over its stdin/stdout control
protocol. Settings, server identity, and peer history live under
`<Jellyfin DataPath>/JellyGuard`. Jellyfin manages the plugin binaries separately.

## Develop and test locally

Use the .NET SDK pinned in [global.json](global.json), Python 3.12 or later, and
Node.js. Run these commands from the repository root.

```sh
dotnet restore --locked-mode
dotnet build --no-restore -c Release
dotnet run --no-build -c Release --project tests/Wgslirp.Protocol.Checks
dotnet run --no-build -c Release --project tests/Wgslirp.Admin.Checks
python -m unittest discover -s tests -p "test_*.py"
node --test tests/Wgslirp.Dashboard.Checks/dashboard.test.cjs
```

The console checks cover protocol framing, process lifecycle, persistence, and
the administrator API. The Python suite covers packaging and acceptance tooling.
The Node suite exercises dashboard behavior. To run the native helper smoke test,
append `-- --helper <absolute-path-to-verified-helper>` to the protocol-check
command. Use the helper archive for your platform from the
[pinned helper manifest](packaging/helper-release.json).

Use [Issues](https://github.com/irctrakz/jellyguard/issues) for bug reports and
feature requests. Open pull requests against `main` and include the local checks
you ran.

## Releases and license

The [release repository](https://github.com/irctrakz/jellyguard-releases) serves
the Jellyfin catalog, installable ZIPs, and checksums. The
[`v1.0.0.4` tag](https://github.com/irctrakz/jellyguard/tree/v1.0.0.4) pins the
source shipped with that release. See its
[build and packaging instructions](https://github.com/irctrakz/jellyguard/blob/v1.0.0.4/SOURCE.md)
to rebuild the package from source.

The C# plugin is [GPL-3.0-only](LICENSE). The Go helper and imported protocol
fixtures are Apache-2.0. [Third-party notices](THIRD_PARTY_NOTICES.md) cover the
remaining dependencies.
