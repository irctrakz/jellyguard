"""Prepare/verify an immutable catalog candidate; never tags or publishes."""
import argparse
from datetime import datetime
import hashlib
import importlib.util
import json
from pathlib import Path
import re
import shutil

ROOT = Path(__file__).resolve().parents[1]
_module = importlib.util.spec_from_file_location("catalog_package", ROOT / "tools/package.py")
package_tool = importlib.util.module_from_spec(_module)
_module.loader.exec_module(package_tool)
LINUX = ["linux-amd64", "linux-arm64"]
LINUX_AND_WINDOWS = [*LINUX, "windows-amd64"]
REPOSITORY = "https://github.com/irctrakz/jellyguard-releases"


def specification():
    return json.loads((ROOT / "packaging/linux-release.json").read_text())


def checked_package(path, spec):
    version = spec["version"]
    if not isinstance(version, str) or not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+", version):
        raise ValueError("invalid release version")
    if spec["tag"] != "v" + version or spec["repository"] != REPOSITORY or spec["repositoryManifestUrl"] != REPOSITORY + "/releases/latest/download/manifest.json":
        raise ValueError("release tag/repository URL mismatch")
    if not spec["timestamp"].endswith("Z"):
        raise ValueError("release timestamp must be UTC")
    datetime.fromisoformat(spec["timestamp"].replace("Z", "+00:00"))
    if spec["platforms"] not in (LINUX, LINUX_AND_WINDOWS) or not re.fullmatch(r"[0-9a-f]{40}", spec["sourceCommit"]):
        raise ValueError("release must pin a source commit and supported platforms")
    if path.name != "jellyfin-plugin-wgslirp-" + version + ".zip":
        raise ValueError("release archive name mismatch")
    for suffix in ["", ".sha256", ".json"]:
        item = path.with_name(path.name + suffix)
        if item.is_symlink() or not item.is_file():raise ValueError("missing/unsafe release input")
    meta = package_tool.verify(path, version=version, check_sidecars=True)
    provenance = json.loads(path.with_name(path.name + ".json").read_text())
    data = path.read_bytes()
    if hashlib.sha256(data).hexdigest() != spec["packageSha256"]:
        raise ValueError("archive differs from approved release pin")
    if provenance["pluginSourceCommit"] != spec["sourceCommit"] or provenance["platforms"] != spec["platforms"]:
        raise ValueError("release source/platform provenance mismatch")
    return meta, data


def previous_versions(spec):
    current = tuple(map(int, spec["version"].split(".")))
    historical = spec.get("previousVersions", [])
    if len(historical) > 1:
        raise ValueError("catalog may retain only one previous release")
    entries = []
    for version in historical:
        if not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+", version):
            raise ValueError("invalid historical version")
        parts = tuple(map(int, version.split(".")))
        if parts >= current:
            raise ValueError("historical versions must descend from the candidate")
        current = parts
        entry = json.loads((ROOT / "catalog/history" / (version + ".json")).read_text(encoding="utf-8"))
        prior = json.loads((ROOT / "packaging" / ("linux-release-" + version + ".json")).read_text(encoding="utf-8"))
        if (entry["version"] != version or prior["version"] != version or prior["tag"] != "v" + version
                or entry["sourceUrl"] != REPOSITORY + "/releases/download/v" + version + "/" + names(version)[0]
                or not re.fullmatch(r"[0-9a-f]{32}", entry["checksum"])):
            raise ValueError("invalid historical catalog entry")
        entries.append(entry)
    return entries


def manifest(meta, data, spec, notes):
    # Jellyfin 12.4 consumes MD5 here. SHA-256/provenance authentication above
    # remains mandatory; MD5 is only the catalog wire-format compatibility field.
    if spec["platforms"] == LINUX:
        platforms = "Linux x64/ARM64 only"
        description = platforms + "; requires Jellyfin 12.4.0. Windows/macOS distribution is not included. "
    else:
        platforms = "Linux x64/ARM64 and Windows x64"
        description = platforms + "; requires Jellyfin 12.4.0. Check each version's changelog for its platforms. "
    return [{"guid": meta["guid"], "name": meta["name"], "owner": meta["owner"],
        "category": meta["category"], "overview": platforms + " - private Jellyfin access through WireGuard",
        "description": description +
                       "Managed WireGuard access using a bundled, pinned Go helper. Configure UDP access and restart after installation. "
                       "Helper connections are classified as local Jellyfin access; remote-only restrictions do not apply.",
        "versions": [{"version": spec["version"], "targetAbi": meta["targetAbi"],
            "sourceUrl": spec["repository"] + "/releases/download/" + spec["tag"] + "/jellyfin-plugin-wgslirp-" + spec["version"] + ".zip",
            "checksum": hashlib.md5(data, usedforsecurity=False).hexdigest(),
            "timestamp": spec["timestamp"], "changelog": notes.decode()}] + previous_versions(spec)}]


def names(version):
    archive = "jellyfin-plugin-wgslirp-" + version + ".zip"
    return [archive, archive + ".sha256", archive + ".json", "manifest.json", "release-notes.md"]


def plan(directory, spec):
    platforms = "Linux x64/ARM64" if spec["platforms"] == LINUX else "Linux x64/ARM64 and Windows x64"
    return {"status": "prepared-not-published", "version": spec["version"], "tag": spec["tag"],
        "sourceCommit": spec["sourceCommit"], "title": "JellyGuard " + spec["version"] + " - " + platforms,
        "repositoryManifestUrl": spec["repositoryManifestUrl"], "platforms": spec["platforms"], "j8Complete": False,
        "assetsSha256": {name: hashlib.sha256((directory / name).read_bytes()).hexdigest() for name in names(spec["version"])}}


def release_notes(spec):
    return (ROOT / "docs/releases" / (spec["version"] + ".md")).read_text(encoding="utf-8").encode("utf-8")


def prepare(archive, output, release_spec=None):
    spec = specification() if release_spec is None else release_spec
    meta, data = checked_package(archive, spec)
    notes = release_notes(spec)
    # Create a fresh local staging directory. Existing candidates are immutable.
    output.mkdir(parents=True, exist_ok=False)
    for suffix in ["", ".sha256", ".json"]:
        shutil.copyfile(archive.with_name(archive.name + suffix), output / (archive.name + suffix))
    (output / "manifest.json").write_bytes(package_tool.json_bytes(manifest(meta, data, spec, notes)))
    (output / "release-notes.md").write_bytes(notes)
    (output / "release-plan.json").write_bytes(package_tool.json_bytes(plan(output, spec)))
    verify(output, spec)
    return output


def verify(directory, release_spec=None):
    spec = specification() if release_spec is None else release_spec
    expected = set(names(spec["version"])) | {"release-plan.json"}
    if {p.name for p in directory.iterdir()} != expected or any(p.is_symlink() or not p.is_file() for p in directory.iterdir()):
        raise ValueError("unexpected/unsafe release candidate files")
    archive = directory / names(spec["version"])[0]
    meta, data = checked_package(archive, spec)
    notes = release_notes(spec)
    if (directory / "release-notes.md").read_bytes() != notes:
        raise ValueError("release notes differ from reviewed source")
    if (directory / "manifest.json").read_bytes() != package_tool.json_bytes(manifest(meta, data, spec, notes)):
        raise ValueError("catalog manifest identity/URL/checksum/version mismatch")
    if (directory / "release-plan.json").read_bytes() != package_tool.json_bytes(plan(directory, spec)):
        raise ValueError("release plan or asset hashes mismatch")
    return json.loads((directory / "release-plan.json").read_text())


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    build = commands.add_parser("prepare")
    build.add_argument("--package", required=True, type=Path)
    build.add_argument("--output", required=True, type=Path)
    check = commands.add_parser("verify")
    check.add_argument("directory", type=Path)
    for command in (build, check):
        command.add_argument("--spec", type=Path, help="Review a separate frozen spec without changing the active catalog pins")
    args = parser.parse_args()
    try:
        spec = json.loads(args.spec.read_text(encoding="utf-8")) if args.spec else None
        if args.command == "prepare":
            print(prepare(args.package, args.output, spec))
        else:
            print(json.dumps(verify(args.directory, spec), sort_keys=True))
    except (OSError, ValueError, KeyError) as error:
        parser.exit(1, str(error) + "\n")


if __name__ == "__main__":main()