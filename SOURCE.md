# JellyGuard 1.0.0.4 source
Plugin source revision 63b8126ca2c5d6f2038698779228db098d67d911. The pinned Go helper release and its source
commit are listed in packaging/helper-release.json.

Build on a system with the pinned .NET SDK, Python 3.12+ and network access
for the locked NuGet packages and pinned public helper archives.

    dotnet restore --locked-mode
    dotnet build src/Jellyfin.Plugin.Wgslirp --no-restore -c Release -p:Version=1.0.0.4
    dotnet publish src/Jellyfin.Plugin.Wgslirp --no-build --no-restore -c Release -p:Version=1.0.0.4 -o publish
    python3 tools/package.py build --publish-dir publish --cache-dir helper-cache --output artifacts --version 1.0.0.4 --source-commit 63b8126ca2c5d6f2038698779228db098d67d911
    python3 tools/package.py verify artifacts/jellyfin-plugin-wgslirp-1.0.0.4.zip

The package builder checks the exact helper archive and binary digests.
For installation and JellyGuard settings see README.md. The included
GPLv3 license and third-party notices cover the respective components.
