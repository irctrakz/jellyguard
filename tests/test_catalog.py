import copy
from contextlib import contextmanager
import hashlib
from fnmatch import fnmatchcase
import importlib.util
import json
import re
from pathlib import Path
import unittest
from unittest.mock import patch
import test_packaging as packaging_fixture
package = packaging_fixture.package

spec = importlib.util.spec_from_file_location("catalog", Path(__file__).parents[1] / "tools/catalog.py")
catalog = importlib.util.module_from_spec(spec)
spec.loader.exec_module(catalog)


class CatalogChecks(unittest.TestCase):
    def assert_workflow_inputs_covered(self, event, workflow):
        block = re.search(r"(?ms)^  " + event + r":\n(.*?)(?=^  [a-z_]+:)", workflow)
        self.assertIsNotNone(block, event)
        patterns = re.findall(r"^      - '([^']+)'$", block.group(1), re.MULTILINE)
        dependencies = [
            "catalog/manifest.json", "catalog/release-plan.json", "catalog/history/1.0.0.0.json",
            "packaging/linux-release.json", "packaging/linux-release-1.0.0.0.json", "packaging/helper-release.json", "packaging/plugin.json",
            "tools/catalog.py", "tools/package.py", "docs/releases/1.0.0.0.md",
            "tests/catalog/acceptance.py", "tests/j7/acceptance.py", "tests/j7/jellyfin-release.json",
            "tests/test_catalog.py", "tests/test_packaging.py", "tests/test_j7_acceptance.py",
            "tests/WireGuard.Client.Check/main.go", "tests/WireGuard.Client.Check/go.mod",
            "tests/WireGuard.Client.Check/go.sum", ".github/workflows/catalog.yml",
        ]
        for path in dependencies:
            with self.subTest(event=event, path=path):
                self.assertTrue(any(fnmatchcase(path, pattern) for pattern in patterns),
                                event + " must rerun catalog acceptance when " + path + " changes")

    def test_push_filter_covers_catalog_verifier_and_acceptance_dependencies(self):
        self.assert_workflow_inputs_covered("push", (catalog.ROOT / ".github/workflows/catalog.yml").read_text())

    def test_pull_request_filter_covers_catalog_verifier_and_acceptance_dependencies(self):
        self.assert_workflow_inputs_covered("pull_request", (catalog.ROOT / ".github/workflows/catalog.yml").read_text())

    @contextmanager
    def candidate(self, extras=()):
        with packaging_fixture.PackagingChecks().complete_package(extras) as (archive, _), patch.object(catalog, "package_tool", package):
            release = json.loads((catalog.ROOT / "packaging/linux-release-1.0.0.0.json").read_text())
            metadata_path = archive.with_name(archive.name + ".json")
            metadata = json.loads(metadata_path.read_text())
            metadata["pluginSourceCommit"] = release["sourceCommit"]
            metadata_path.write_bytes(package.json_bytes(metadata))
            release["packageSha256"] = hashlib.sha256(archive.read_bytes()).hexdigest()
            yield archive, archive.parent / "catalog", release

    def test_catalog_binds_exact_archive_identity_abi_version_and_both_hash_algorithms(self):
        with self.candidate() as (archive, output, release):
            catalog.prepare(archive, output, release)
            catalog.verify(output, release)
            entry = json.loads((output / "manifest.json").read_text())[0]
            version = entry["versions"][0]
            self.assertEqual(entry["guid"], "fec1d8f0-1ce8-4226-9759-1af239a3c586")
            self.assertEqual(entry["name"], "JellyGuard")
            self.assertIn("Linux x64/ARM64 only", entry["overview"])
            self.assertEqual(version["version"], "1.0.0.0")
            self.assertEqual(version["targetAbi"], "12.4.0.0")
            self.assertEqual(version["checksum"], hashlib.md5(archive.read_bytes(), usedforsecurity=False).hexdigest())
            self.assertNotEqual(version["checksum"], release["packageSha256"])
            self.assertEqual(version["sourceUrl"], release["repository"] + "/releases/download/v1.0.0.0/" + archive.name)

    def test_current_manifest_retains_the_previous_published_version(self):
        release = catalog.specification()
        saved = json.loads((catalog.ROOT / "catalog/manifest.json").read_text(encoding="utf-8"))[0]["versions"]
        self.assertEqual([entry["version"] for entry in saved], [release["version"], *release["previousVersions"]])
        self.assertEqual(saved[1:], catalog.previous_versions(release))
        self.assertEqual(saved[1]["checksum"], "a6a51b3ebd41891ebb951d9b3bd3a53e")
        with self.assertRaisesRegex(ValueError, "must descend"):
            catalog.previous_versions({**release, "previousVersions": [release["version"]]})

    def test_catalog_rejects_two_distinct_older_releases(self):
        release = {**catalog.specification(), "version": "1.0.0.2",
                   "previousVersions": ["1.0.0.1", "1.0.0.0"]}
        with self.assertRaisesRegex(ValueError, "only one previous release"):
            catalog.previous_versions(release)

    def test_catalog_downloads_use_public_jellyguard_release_repository(self):
        self.assertEqual(catalog.specification()["repository"], "https://github.com/irctrakz/jellyguard-releases")
        with self.candidate() as (archive, output, release):
            release["repository"] = "https://github.com/irctrakz/jellyfin-plugin-wgslirp"
            release["repositoryManifestUrl"] = release["repository"] + "/releases/latest/download/manifest.json"
            with self.assertRaisesRegex(ValueError, "repository URL mismatch"):
                catalog.prepare(archive, output, release)
            self.assertFalse(output.exists())

    def test_modified_archive_or_unapproved_source_cannot_be_prepared(self):
        for fault in ["archive", "source", "pin"]:
            with self.subTest(fault=fault), self.candidate() as (archive, output, release):
                if fault == "archive":archive.write_bytes(archive.read_bytes() + b"changed")
                elif fault == "pin":release["packageSha256"] = "0" * 64
                else:
                    path = archive.with_name(archive.name + ".json")
                    metadata = json.loads(path.read_text());metadata["pluginSourceCommit"] = "0" * 40
                    path.write_bytes(package.json_bytes(metadata))
                with self.assertRaises(ValueError):catalog.prepare(archive, output, release)
                self.assertFalse(output.exists())

    def test_linux_release_does_not_accidentally_advertise_other_platforms(self):
        with self.candidate(("windows-amd64",)) as (archive, output, release):
            with self.assertRaisesRegex(ValueError, "platform provenance"):
                catalog.prepare(archive, output, release)
            self.assertFalse(output.exists())

    def test_combined_catalog_requires_windows_and_retains_linux_rollback(self):
        with self.candidate(("windows-amd64",)) as (archive, output, release):
            release["platforms"] = catalog.LINUX_AND_WINDOWS
            catalog.prepare(archive, output, release)
            self.assertEqual(catalog.verify(output, release)["platforms"], catalog.LINUX_AND_WINDOWS)
            entry = json.loads((output / "manifest.json").read_text())[0]
            self.assertIn("Windows x64", entry["overview"])
        with self.candidate() as (archive, output, release):
            release["platforms"] = catalog.LINUX_AND_WINDOWS
            with self.assertRaisesRegex(ValueError, "platform provenance"):
                catalog.prepare(archive, output, release)

    def test_manifest_identity_download_checksum_and_abi_mutations_fail(self):
        faults = [("guid", "00000000-0000-0000-0000-000000000000"), ("name", "Other"),
                  ("overview", "Cross-platform"), ("version", "2.0.0.0"),
                  ("targetAbi", "12.0.0.0"), ("sourceUrl", "https://unrelated.invalid/other.zip"),
                  ("checksum", "0" * 64)]
        with self.candidate() as (archive, output, release):
            catalog.prepare(archive, output, release)
            path = output / "manifest.json";good = path.read_bytes()
            for field, value in faults:
                with self.subTest(field=field):
                    manifest = json.loads(good)
                    item = manifest[0] if field in ["guid", "name", "overview"] else manifest[0]["versions"][0]
                    item[field] = value;path.write_bytes(package.json_bytes(manifest))
                    with self.assertRaisesRegex(ValueError, "catalog manifest"):
                        catalog.verify(output, release)
            path.write_bytes(good)
            catalog.verify(output, release)

    def test_candidate_is_immutable_and_rejects_unlisted_or_modified_assets(self):
        with self.candidate() as (archive, output, release):
            catalog.prepare(archive, output, release)
            with self.assertRaises(FileExistsError):catalog.prepare(archive, output, release)
            secret = output / "private.key";secret.write_bytes(b"not allowed")
            with self.assertRaisesRegex(ValueError, "candidate files"):catalog.verify(output, release)
            secret.unlink()
            notes = output / "release-notes.md";notes.write_bytes(b"modified")
            with self.assertRaisesRegex(ValueError, "release notes"):catalog.verify(output, release)

    def test_release_plan_cannot_authorize_publication_or_mark_j8_complete(self):
        with self.candidate() as (archive, output, release):
            catalog.prepare(archive, output, release)
            path = output / "release-plan.json";good = json.loads(path.read_text())
            self.assertFalse(good["j8Complete"])
            self.assertEqual(good["status"], "prepared-not-published")
            for field, value in [("j8Complete", True), ("status", "published")]:
                updated = copy.deepcopy(good);updated[field] = value
                path.write_bytes(package.json_bytes(updated))
                with self.assertRaisesRegex(ValueError, "release plan"):catalog.verify(output, release)


if __name__ == "__main__":unittest.main()