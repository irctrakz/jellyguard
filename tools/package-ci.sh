#!/usr/bin/env bash
set -euo pipefail
version="${PACKAGE_VERSION:-1.0.0.0}"
work="${RUNNER_TEMP:?}/wgslirp-package"
mkdir -p "$work"
upgrade=$(python3 - "$version" <<'PY'
import re,sys
value=sys.argv[1]
if not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+",value):raise SystemExit("invalid version")
parts=[int(n) for n in value.split('.')]
if any(n>65535 for n in parts):raise SystemExit("invalid version")
for i in range(3,-1,-1):
 if parts[i]<65535:
  parts[i]+=1
  for j in range(i+1,4):parts[j]=0
  break
else:raise SystemExit("no newer test version available")
print('.'.join(map(str,parts)))
PY
)
python3 -m unittest discover -s tests -p test_packaging.py -v
dotnet restore --locked-mode
dotnet build --no-restore -c Release
for candidate in "$version" "$upgrade"; do
  # Rebuild versioned references and dependency metadata for each candidate.
  dotnet build src/Jellyfin.Plugin.Wgslirp --no-restore -c Release -t:Rebuild -p:Version="$candidate"
  dotnet publish src/Jellyfin.Plugin.Wgslirp --no-build --no-restore -c Release -p:Version="$candidate" -o "$work/publish-$candidate"
  output="$work/validation"
  if [ "$candidate" = "$version" ]; then output=artifacts; fi
  python3 tools/package.py build --publish-dir "$work/publish-$candidate" --cache-dir "$work/cache" --output "$output" --version "$candidate" --source-commit "${GITHUB_SHA:?}"
  python3 tools/package.py verify "$output/jellyfin-plugin-wgslirp-$candidate.zip"
done
dotnet run --no-build -c Release --project tests/Wgslirp.Package.Checks -- "artifacts/jellyfin-plugin-wgslirp-$version.zip" "$work/validation/jellyfin-plugin-wgslirp-$upgrade.zip"
