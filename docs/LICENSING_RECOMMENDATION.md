# JellyGuard licensing and release source

JellyGuard's project-owned plugin code, including its managed runtime and
protocol libraries, is licensed under [GPL-3.0-only](../LICENSE). The plugin
uses the Jellyfin APIs in the server process. The pinned Jellyfin.Controller
and Jellyfin.Model 12.4.0 packages declare GPL-3.0-only.

The Go helper runs as a separate executable and carries its own Apache-2.0
license. Imported protocol fixtures carry their upstream [Apache-2.0
license](../fixtures/LICENSE). The bundled browser and managed dependencies
retain their upstream terms. The [third-party notices](../THIRD_PARTY_NOTICES.md)
include the json-everything Open Source Maintenance Fee Agreement for the
bundled NuGet binaries and the MIT notices for their source.

## Corresponding source

Use the package's `pluginSourceCommit` in the ZIP provenance sidecar to locate
the exact C# source, embedded dashboard, dependency locks and build scripts.
The [local build instructions](../README.md#offline-linux-packages-j6) describe
the pinned SDK, locked restore and package commands. Run them from the
identified source revision with the package's version. The corresponding Go
source revision and executable checksum are recorded per platform in the
bundled `helpers/<platform>/SOURCE.json`.

| Published Linux version | Plugin source commit |
| --- | --- |
| [1.0.0.2](../packaging/linux-release-1.0.0.2.json) | `209f17b3afb2b47f9f21b12372d803e6c53b720a` |
| [1.0.0.1](../packaging/linux-release-1.0.0.1.json) | `16c45e5952fe58778f7b6b40dd7d56121c367dd8` |
| [1.0.0.0](../packaging/linux-release-1.0.0.0.json) | `9579e45175a72dac17f21c5583340eebd324b56e` |

Provide recipients with the matching source and build instructions alongside
the binary downloads. Source distributions for the earlier ZIPs should
include this license notice and the full GPLv3 text. The release pins
identify the original build inputs.
