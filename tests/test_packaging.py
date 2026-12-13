import copy
from contextlib import contextmanager
import hashlib
import importlib.util
import io
import json
import tarfile
import stat
import struct
import warnings
import tempfile
import unittest
import zipfile
from pathlib import Path
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[1]
spec = importlib.util.spec_from_file_location("package", ROOT / "tools/package.py")
package = importlib.util.module_from_spec(spec)
spec.loader.exec_module(package)


class PackagingChecks(unittest.TestCase):
    def archive(self, transform=lambda files: files):
        release = copy.deepcopy(package.pins())
        item = release["artifacts"][0]
        binary = b"fixture binary"
        item["binarySha256"] = package.digest(binary)
        source = {"binary_sha256": item["binarySha256"], "binary_version": release["binaryVersion"],
                  "source_commit": release["sourceCommit"], "platform": "linux/amd64",
                  "protocol_versions": [1], "capabilities": release["capabilities"]}
        files = transform({"wgslirp-helper": binary, "LICENSE": b"license", "SOURCE.json": package.json_bytes(source)})
        data = io.BytesIO()
        with tarfile.open(fileobj=data, mode="w:gz") as archive:
            for name, contents in files.items():
                member = tarfile.TarInfo(name)
                if contents is None:
                    member.type = tarfile.SYMTYPE; member.linkname = "outside"
                    archive.addfile(member)
                else:
                    member.size = len(contents); archive.addfile(member, io.BytesIO(contents))
        item["archiveSha256"] = package.digest(data.getvalue())
        return data.getvalue(), item, release

    def test_archive_and_binary_checksums_are_independent(self):
        data, item, release = self.archive()
        self.assertIn("wgslirp-helper", package.helper_files(data, item, release))
        with self.assertRaisesRegex(ValueError, "archive checksum"):
            package.helper_files(data + b"tamper", item, release)
        bad = dict(item, binarySha256="0" * 64)
        with self.assertRaisesRegex(ValueError, "binary checksum"):
            package.helper_files(data, bad, release)

    def test_release_source_platform_protocol_and_capabilities_are_checked(self):
        for field, value in [("source_commit", "0" * 40), ("platform", "linux/arm64"),
                             ("protocol_versions", [2]), ("protocol_versions", [True]), ("protocol_versions", [1.0]), ("capabilities", []), ("binary_version", "v9")]:
            def changed(files):
                source = json.loads(files["SOURCE.json"]); source[field] = value
                return dict(files, **{"SOURCE.json": package.json_bytes(source)})
            data, item, release = self.archive(changed)
            with self.subTest(field=field), self.assertRaisesRegex(ValueError, "metadata"):
                package.helper_files(data, item, release)

    def test_links_traversal_and_extra_archive_members_are_rejected(self):
        for name, payload in [("../outside", b"evil"), ("wgslirp-helper", None), ("unexpected", b"evil")]:
            data, item, release = self.archive(lambda files: dict(files, **{name: payload}))
            with self.subTest(name=name), self.assertRaises(ValueError):
                package.helper_files(data, item, release)

    def test_missing_offline_archive_and_bad_cache_are_rejected(self):
        with tempfile.TemporaryDirectory() as root:
            path = Path(root); release = package.pins(); item = release["artifacts"][0]
            with self.assertRaisesRegex(ValueError, "offline cache"):
                package.archive_bytes(item, release, path, True)
            (path / item["archive"]).write_bytes(b"wrong archive")
            with self.assertRaisesRegex(ValueError, "archive checksum"):
                package.helper_files(package.archive_bytes(item, release, path, True), item, release)

    @contextmanager
    def complete_package(self, extra_platforms=(), version="1.0.0.0"):
        with tempfile.TemporaryDirectory() as root:
            root = Path(root); publish = root / "publish"; publish.mkdir()
            plugin = json.loads((ROOT / "packaging/plugin.json").read_text())
            for name in plugin["artifacts"]: (publish / name).write_bytes(b"fixture artifact")
            (publish / "private.key").write_bytes(b"must never be bundled")
            release = package.pins()
            release["artifacts"] = [item for item in release["artifacts"] if item["platform"].startswith("linux-")]
            for platform in extra_platforms:
                item = copy.deepcopy(release["artifacts"][0]);item["platform"] = platform
                item["archive"] = "wgslirp-helper-" + release["binaryVersion"] + "-" + platform + ".tar.gz"
                release["artifacts"].append(item)
            cache = root / "cache"; cache.mkdir()
            for item in release["artifacts"]:
                binary = ("fixture-" + item["platform"]).encode()
                item["binarySha256"] = package.digest(binary)
                source = {"binary_sha256": item["binarySha256"], "binary_version": release["binaryVersion"],
                          "platform": item["platform"].replace("-", "/"), "protocol_versions": [1],
                          "source_commit": release["sourceCommit"], "capabilities": release["capabilities"]}
                data = io.BytesIO()
                with tarfile.open(fileobj=data, mode="w:gz") as archive:
                    for name, payload in {package.helper_name(item): binary, "LICENSE": b"license", "SOURCE.json": package.json_bytes(source)}.items():
                        member = tarfile.TarInfo(name); member.size = len(payload)
                        archive.addfile(member, io.BytesIO(payload))
                item["archiveSha256"] = package.digest(data.getvalue())
                (cache / item["archive"]).write_bytes(data.getvalue())
            # Synthetic pinned archives exercise real hashing, metadata checks, ZIP assembly and verification offline.
            with patch.object(package, "pins", return_value=release):
                output = package.build(publish, cache, root / "out", version, True)
                yield output, release

    def test_linux_only_rollback_is_verifiable_with_current_windows_pins(self):
        for version in ("1.0.0.3", "1.0.0.4"):
            with self.subTest(version=version), self.complete_package(version=version) as (output, linux):
                combined = copy.deepcopy(linux)
                combined["artifacts"].append({"platform": "windows-amd64"})
                with patch.object(package, "pins", return_value=combined):
                    if version == "1.0.0.3":
                        self.assertEqual(package.verify(output, check_sidecars=True)["version"], version)
                    else:
                        with self.assertRaisesRegex(ValueError, "missing"):
                            package.verify(output, check_sidecars=True)

    def test_cross_platform_package_uses_exact_native_names_and_rejects_substitution(self):
        with self.complete_package(("windows-amd64", "darwin-amd64", "darwin-arm64")) as (output, release):
            with zipfile.ZipFile(output) as archive:
                names = set(archive.namelist())
                self.assertIn("helpers/windows-amd64/wgslirp-helper.exe", names)
                self.assertNotIn("helpers/windows-amd64/wgslirp-helper", names)
                for platform in ["darwin-amd64", "darwin-arm64"]:
                    self.assertIn("helpers/" + platform + "/wgslirp-helper", names)
            self.assertEqual(len(release["artifacts"]), 5)
        data, item, release = self.archive()
        item["platform"] = "windows-amd64"
        with self.assertRaisesRegex(ValueError, "archive members"):
            package.helper_files(data, item, release)  # An extensionless binary cannot be a Windows archive.
        with self.assertRaises(ValueError):package.helper_name({"platform": "windows-arm64"})
        with self.assertRaises(ValueError):package.helper_name({"platform": "../windows-amd64"})

    def test_package_contains_managed_binary_terms_and_helper_dependency_notices(self):
        with self.complete_package() as (output, _), zipfile.ZipFile(output) as archive:
            self.assertEqual(archive.read("LICENSE"), (ROOT / "LICENSE").read_bytes())
            notices = archive.read("THIRD_PARTY_NOTICES.md")
            self.assertEqual(notices, (ROOT / "THIRD_PARTY_NOTICES.md").read_bytes())
            text = notices.decode("utf-8")
            for dependency in ("Humanizer.Core", "JsonSchema.Net", "JsonPointer.Net", "Json.More.Net",
                               "github.com/sirupsen/logrus", "golang.org/x/crypto", "golang.org/x/net",
                               "golang.org/x/sys", "golang.zx2c4.com/wireguard", "gopkg.in/natefinch/lumberjack.v2"):
                with self.subTest(dependency=dependency):
                    self.assertIn(dependency, text)
            self.assertIn("End User License Agreement", text)
            self.assertIn("US$10,000", text)
            self.assertIn("Go 1.23.12", text)
            self.assertIn("helpers/linux-amd64/LICENSE", archive.namelist())
            self.assertIn("helpers/linux-arm64/LICENSE", archive.namelist())

    def test_new_package_requires_the_project_license(self):
        with self.complete_package(version="1.0.0.3") as (output, _):
            with zipfile.ZipFile(output) as archive:
                entries = [(entry, archive.read(entry)) for entry in archive.infolist()]
            for license_text in (None, b"Different license"):
                with self.subTest(license_text=license_text):
                    with zipfile.ZipFile(output, "w") as archive:
                        for entry, data in entries:
                            if entry.filename != "LICENSE":
                                archive.writestr(entry, data)
                            elif license_text is not None:
                                archive.writestr(entry, license_text)
                    with self.assertRaisesRegex(ValueError, "plugin license"):
                        package.verify(output)

    def test_complete_package_and_sidecars_cover_all_files_and_exclude_unlisted_inputs(self):
        with self.complete_package() as (output, release):
            root = output.parent.parent; publish = root / "publish"; cache = root / "cache"
            package.verify(output, check_sidecars=True)
            sidecar = output.with_name(output.name + ".json")
            good_metadata = sidecar.read_bytes()
            for field, value in [("helperRelease", "helper-v999.0.0"), ("platforms", ["windows-amd64"]),
                                 ("platforms", list(reversed([a["platform"] for a in release["artifacts"]]))),
                                 ("pluginSourceCommit", "not-a-commit"), ("pluginSourceCommit", ""),
                                 ("pluginSourceCommit", 123)]:
                with self.subTest(field=field, value=value):
                    metadata = json.loads(good_metadata); metadata[field] = value
                    sidecar.write_bytes(package.json_bytes(metadata))
                    with self.assertRaisesRegex(ValueError, "provenance"):
                        package.verify(output, check_sidecars=True)
            metadata = json.loads(good_metadata); metadata["pluginSourceCommit"] = "a" * 40
            sidecar.write_bytes(package.json_bytes(metadata))
            package.verify(output, check_sidecars=True)
            sidecar.write_bytes(good_metadata)
            original = output.read_bytes()
            with self.assertRaisesRegex(ValueError, "already exists"):
                package.build(publish, cache, root / "out", "1.0.0.0", True)
            self.assertEqual(output.read_bytes(), original, "existing package cannot be overwritten")
            with zipfile.ZipFile(output) as archive:
                self.assertNotIn("private.key", archive.namelist())
                entries = {e.filename: (e, archive.read(e)) for e in archive.infolist()}
            for field, value in [("platform", "windows/amd64"), ("binary_version", "v999"),
                                 ("protocol_versions", [2]), ("protocol_versions", [True]), ("protocol_versions", [1.0]), ("capabilities", []), ("source_commit", "0" * 40)]:
                with self.subTest(source_field=field):
                    with zipfile.ZipFile(output, "w") as archive:
                        for name, (entry, data) in entries.items():
                            if name == "helpers/linux-amd64/SOURCE.json":
                                source = json.loads(data); source[field] = value
                                data = package.json_bytes(source)
                            archive.writestr(entry, data)
                    with self.assertRaisesRegex(ValueError, "source metadata"):
                        package.verify(output)
            with zipfile.ZipFile(output, "w") as archive:
                for name, (entry, data) in entries.items():
                    archive.writestr(entry, b"modified" if name == "Wgslirp.Runtime.dll" else data)
            with self.assertRaisesRegex(ValueError, "checksum sidecar"):
                package.verify(output, check_sidecars=True)


    def test_zip_structure_and_member_limits_fail_before_reading_payloads(self):
        with self.complete_package() as (output, _):
            original = output.read_bytes()
            with zipfile.ZipFile(output) as archive:
                entries = [(entry, archive.read(entry)) for entry in archive.infolist()]
            for case in ["missing", "extra", "traversal", "duplicate", "symlink", "oversized"]:
                with self.subTest(case=case):
                    changed = copy.deepcopy(entries)
                    if case == "missing": changed.pop()
                    if case in ["extra", "traversal"]:
                        changed.append((zipfile.ZipInfo("../outside" if case == "traversal" else "unlisted.key"), b"excluded"))
                    if case == "duplicate": changed.append(changed[0])
                    if case == "symlink": changed[0][0].external_attr = (stat.S_IFLNK | 0o777) << 16
                    with warnings.catch_warnings():
                        warnings.simplefilter("ignore", UserWarning)
                        with zipfile.ZipFile(output, "w") as archive:
                            for entry, data in changed: archive.writestr(entry, data)
                    if case == "oversized":
                        data = bytearray(output.read_bytes())
                        offset = data.index(b"PK\x01\x02")
                        struct.pack_into("<I", data, offset + 24, package.MAX_MEMBER + 1)
                        output.write_bytes(data)
                    with self.assertRaisesRegex(ValueError, "package member"):
                        package.verify(output)
            output.write_bytes(original)
            package.verify(output, check_sidecars=True)

    def test_versions_and_missing_publish_dependencies_fail_closed(self):
        with tempfile.TemporaryDirectory() as root:
            path = Path(root)
            for version in ["../escape", "1.2.3", "1.2.3.65536", "1.2.3.-1"]:
                with self.subTest(version=version), self.assertRaises(ValueError):
                    package.build(path, path, path, version, True)
            with self.assertRaisesRegex(ValueError, "publish artifact"):
                package.build(path, path, path, "1.0.0.0", True)


if __name__ == "__main__":
    unittest.main()
