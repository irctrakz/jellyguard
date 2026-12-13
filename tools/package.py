"""Build and verify an offline Jellyfin ZIP from explicitly pinned helper archives."""
import argparse
import hashlib
import io
import json
import re
import stat
import tarfile
import tempfile
import urllib.request
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
MAX_ARCHIVE = 64 * 1024 * 1024
MAX_MEMBER = 128 * 1024 * 1024
# These frozen releases predate the bundled plugin license file.
LEGACY_PACKAGE_VERSIONS = {"1.0.0.0", "1.0.0.1", "1.0.0.2"}
LINUX_ONLY_VERSIONS = LEGACY_PACKAGE_VERSIONS | {"1.0.0.3"}


def digest(data):
    return hashlib.sha256(data).hexdigest()


def json_bytes(value):
    return (json.dumps(value, indent=2, sort_keys=True) + "\n").encode()


SUPPORTED_PLATFORMS = {"linux-amd64", "linux-arm64", "windows-amd64", "darwin-amd64", "darwin-arm64"}


def helper_name(item):
    if item["platform"] not in SUPPORTED_PLATFORMS:
        raise ValueError("unsupported helper platform")
    return "wgslirp-helper.exe" if item["platform"] == "windows-amd64" else "wgslirp-helper"


def pins():
    release = json.loads((ROOT / "packaging/helper-release.json").read_text())
    valid = (release["schemaVersion"] == 1 and release["protocolMin"] == release["protocolMax"] == 1
             and release["repository"] == "https://github.com/irctrakz/wgslirp"
             and release["releaseTag"] == "helper-" + release["binaryVersion"]
             and re.fullmatch(r"[0-9a-f]{40}", release["sourceCommit"])
             and {"linux-amd64", "linux-arm64"} <= {a["platform"] for a in release["artifacts"]} <= SUPPORTED_PLATFORMS
             and len({a["platform"] for a in release["artifacts"]}) == len(release["artifacts"]))
    for item in release["artifacts"]:
        if "releaseTag" in item:
            valid = (valid and item["platform"] == "windows-amd64"
                     and item["releaseTag"] == "helper-windows-" + release["binaryVersion"])
        valid = valid and item["archive"] == "wgslirp-helper-" + release["binaryVersion"] + "-" + item["platform"] + ".tar.gz"
        valid = valid and all(re.fullmatch(r"[0-9a-f]{64}", item[k]) for k in ["archiveSha256", "binarySha256"])
    if not valid:
        raise ValueError("invalid pinned helper release manifest")
    return release


def helper_files(data, item, release):
    if len(data) > MAX_ARCHIVE or digest(data) != item["archiveSha256"]:
        raise ValueError("helper archive checksum mismatch: " + item["platform"])
    with tarfile.open(fileobj=io.BytesIO(data), mode="r:gz") as archive:
        members = archive.getmembers()
        names = [entry.name for entry in members]
        if len(names) != 3 or set(names) != {helper_name(item), "LICENSE", "SOURCE.json"}:
            raise ValueError("unexpected or duplicate helper archive members")
        if any(not entry.isreg() or entry.size > MAX_MEMBER for entry in members):
            raise ValueError("helper archive contains links, special files or oversized data")
        files = {entry.name: archive.extractfile(entry).read() for entry in members}
    if digest(files[helper_name(item)]) != item["binarySha256"]:
        raise ValueError("helper binary checksum mismatch")
    if json_bytes(json.loads(files["SOURCE.json"])) != json_bytes(source_metadata(item, release)) or not files["LICENSE"].strip():
        raise ValueError("helper release metadata/license mismatch")
    return files


def source_metadata(item, release):
    return {"binary_sha256": item["binarySha256"], "binary_version": release["binaryVersion"],
            "platform": item["platform"].replace("-", "/"), "protocol_versions": [1],
            "source_commit": release["sourceCommit"], "capabilities": release["capabilities"]}


def archive_bytes(item, release, cache, offline):
    path = cache / item["archive"]
    if path.exists():
        if path.is_symlink() or path.stat().st_size > MAX_ARCHIVE:
            raise ValueError("invalid cached helper archive")
        data = path.read_bytes()
    else:
        if offline:
            raise ValueError("pinned helper archive missing from offline cache")
        tag = item.get("releaseTag", release["releaseTag"])
        url = release["repository"] + "/releases/download/" + tag + "/" + item["archive"]
        with urllib.request.urlopen(url, timeout=10) as response:
            data = response.read(MAX_ARCHIVE + 1)
        # Authenticate all bytes and metadata before writing to the reusable cache.
        helper_files(data, item, release)
        cache.mkdir(parents=True, exist_ok=True)
        with path.open("xb") as output:
            output.write(data)
    return data


def bundle_files(release, cache, offline=False):
    files = {}
    for item in release["artifacts"]:
        contents = helper_files(archive_bytes(item, release, cache, offline), item, release)
        files.update({"helpers/" + item["platform"] + "/" + name: data for name, data in contents.items()})
    return files


def fetch_helpers(cache, output, offline=False):
    files = bundle_files(pins(), cache, offline)
    if output.exists():
        raise ValueError("helper output already exists")
    for name, data in files.items():
        path = output / name.removeprefix("helpers/")
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(data)
        path.chmod(0o755 if name.endswith("/wgslirp-helper") else 0o644)
    return output


def expected_names(plugin, release):
    return set(plugin["artifacts"]) | {"meta.json", "helper-release.json", "THIRD_PARTY_NOTICES.md"} | {
        "helpers/" + a["platform"] + "/" + name
        for a in release["artifacts"] for name in [helper_name(a), "LICENSE", "SOURCE.json"]}


def verify(package, version=None, check_sidecars=False):
    release = pins()
    plugin = json.loads((ROOT / "packaging/plugin.json").read_text())
    with zipfile.ZipFile(package) as archive:
        entries = archive.infolist()
        names = [entry.filename for entry in entries]
        members = set(names)
        if len(members) != len(names) or "meta.json" not in members:
            raise ValueError("unexpected, missing or duplicate package members")
        for entry in entries:
            if entry.file_size > MAX_MEMBER or stat.S_ISLNK(entry.external_attr >> 16):
                raise ValueError("unsafe package member")
        meta = json.loads(archive.read("meta.json"))
        expected = expected_names(plugin, release)
        if meta["version"] in LINUX_ONLY_VERSIONS and members - {"LICENSE"} != expected:
            # Previously published ZIPs contain only the two pinned Linux helpers.
            release = {**release, "artifacts": [item for item in release["artifacts"]
                                                if item["platform"].startswith("linux-")]}
            expected = expected_names(plugin, release)
        if "LICENSE" in members:
            expected.add("LICENSE")
        if members != expected:
            raise ValueError("unexpected, missing or duplicate package members")
        if any(meta[k] != plugin[k] for k in ["guid", "name", "targetAbi"]) or (version and meta["version"] != version):
            raise ValueError("plugin identity/version/ABI mismatch")
        if "LICENSE" in members:
            if archive.read("LICENSE") != (ROOT / "LICENSE").read_bytes():
                raise ValueError("package plugin license differs from the project license")
        elif meta["version"] not in LEGACY_PACKAGE_VERSIONS:
            raise ValueError("package is missing the plugin license")
        if archive.read("helper-release.json") != json_bytes(release):
            raise ValueError("package dependency manifest differs from embedded build pins")
        for item in release["artifacts"]:
            prefix = "helpers/" + item["platform"] + "/"
            if digest(archive.read(prefix + helper_name(item))) != item["binarySha256"]:
                raise ValueError("packaged helper binary checksum mismatch")
            source = json.loads(archive.read(prefix + "SOURCE.json"))
            if json_bytes(source) != json_bytes(source_metadata(item, release)):
                raise ValueError("packaged helper source metadata mismatch")
            if item["platform"] != "windows-amd64" and (archive.getinfo(prefix + helper_name(item)).external_attr >> 16) & 0o111 == 0:
                raise ValueError("packaged helper lacks executable mode")
        if check_sidecars:
            package_hash = digest(package.read_bytes())
            checksum = package.with_name(package.name + ".sha256").read_text()
            metadata = json.loads(package.with_name(package.name + ".json").read_text())
            if checksum != package_hash + "  " + package.name + "\n" or metadata["sha256"] != package_hash or metadata["archive"] != package.name:
                raise ValueError("package checksum sidecar mismatch")
            hashes = {entry.filename: digest(archive.read(entry)) for entry in entries}
            commit = metadata["pluginSourceCommit"]
            if (metadata["filesSha256"] != hashes or metadata["version"] != meta["version"]
                    or metadata["targetAbi"] != plugin["targetAbi"]
                    or metadata["helperRelease"] != release["releaseTag"]
                    or metadata["platforms"] != [item["platform"] for item in release["artifacts"]]
                    or (commit is not None and (not isinstance(commit, str) or not re.fullmatch(r"[0-9a-f]{40}", commit)))):
                raise ValueError("package provenance sidecar mismatch")
        return meta


def build(publish, cache, output, version, offline=False, source_commit=None):
    if not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+", version) or any(int(n) > 65535 for n in version.split(".")):
        raise ValueError("plugin version must contain four unsigned 16-bit integers")
    if source_commit is not None and not re.fullmatch(r"[0-9a-f]{40}", source_commit):
        raise ValueError("source commit must be a full SHA")
    release = pins()
    plugin = json.loads((ROOT / "packaging/plugin.json").read_text())
    files = {}
    for name in plugin["artifacts"]:
        path = publish / name
        if Path(name).name != name or path.is_symlink() or not path.is_file():
            raise ValueError("missing/unsafe publish artifact: " + name)
        files[name] = path.read_bytes()
    files.update(bundle_files(release, cache, offline))
    meta = {k: v for k, v in plugin.items() if k != "artifacts"}
    meta.update(version=version, status="Active", autoUpdate=True)
    files["meta.json"] = json_bytes(meta)
    files["helper-release.json"] = json_bytes(release)
    files["LICENSE"] = (ROOT / "LICENSE").read_bytes()
    files["THIRD_PARTY_NOTICES.md"] = (ROOT / "THIRD_PARTY_NOTICES.md").read_bytes()
    output.mkdir(parents=True, exist_ok=True)
    name = "jellyfin-plugin-wgslirp-" + version + ".zip"
    destination = output / name
    # Assemble completely before exposing a package or its checksums.
    with tempfile.TemporaryDirectory(dir=output) as temporary:
        candidate = Path(temporary) / name
        with zipfile.ZipFile(candidate, "w", compression=zipfile.ZIP_DEFLATED) as archive:
            for path, data in sorted(files.items()):
                entry = zipfile.ZipInfo(path, date_time=(1980, 1, 1, 0, 0, 0))
                entry.create_system = 3
                entry.external_attr = (stat.S_IFREG | (0o755 if path.endswith("/wgslirp-helper") else 0o644)) << 16
                entry.compress_type = zipfile.ZIP_DEFLATED
                archive.writestr(entry, data)
        verify(candidate, version)
        try:
            # Same-filesystem hard link publishes the completed ZIP atomically without clobbering a racing build.
            destination.hardlink_to(candidate)
        except FileExistsError as error:
            raise ValueError("package output already exists") from error
    package_hash = digest(destination.read_bytes())
    (output / (name + ".sha256")).write_text(package_hash + "  " + name + "\n")
    metadata = {"archive": name, "sha256": package_hash, "version": version, "targetAbi": plugin["targetAbi"],
                "pluginSourceCommit": source_commit, "helperRelease": release["releaseTag"],
                "platforms": [item["platform"] for item in release["artifacts"]],
                "filesSha256": {name: digest(data) for name, data in sorted(files.items())}}
    (output / (name + ".json")).write_bytes(json_bytes(metadata))
    return destination


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest="command", required=True)
    command = sub.add_parser("build")
    command.add_argument("--publish-dir", type=Path, required=True)
    command.add_argument("--cache-dir", type=Path, required=True)
    command.add_argument("--output", type=Path, required=True)
    command.add_argument("--version", required=True)
    command.add_argument("--source-commit")
    command.add_argument("--offline", action="store_true")
    command = sub.add_parser("fetch-helpers")
    command.add_argument("--cache-dir", type=Path, required=True)
    command.add_argument("--output", type=Path, required=True)
    command.add_argument("--offline", action="store_true")
    command = sub.add_parser("verify")
    command.add_argument("package", type=Path)
    args = parser.parse_args()
    if args.command == "build":
        print(build(args.publish_dir, args.cache_dir, args.output, args.version, args.offline, args.source_commit))
    elif args.command == "fetch-helpers":
        print(fetch_helpers(args.cache_dir, args.output, args.offline))
    else:
        print(json.dumps(verify(args.package, check_sidecars=True), sort_keys=True))
