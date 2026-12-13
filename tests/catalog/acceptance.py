"""Private real-Jellyfin catalog acceptance; never publishes the repository."""
import argparse
import base64
import contextlib
import copy
import hashlib
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import importlib.util
import json
import os
from pathlib import Path
import platform
import secrets
import tempfile
import threading
import traceback
import urllib.parse
import uuid

ROOT = Path(__file__).resolve().parents[2]
module = importlib.util.spec_from_file_location("j7", ROOT / "tests/j7/acceptance.py")
j7 = importlib.util.module_from_spec(module)
module.loader.exec_module(j7)
module = importlib.util.spec_from_file_location("catalog", ROOT / "tools/catalog.py")
catalog = importlib.util.module_from_spec(module)
module.loader.exec_module(catalog)


class LocalRepository:
    def __init__(self, host, candidate, previous=None):
        self.archive = next(candidate.glob("*.zip"))
        self.data = self.archive.read_bytes()
        self.catalog = json.loads((candidate / "manifest.json").read_text(encoding="utf-8"))
        self.archives = {self.archive.name: self.data}
        self.latest_visible = previous is None
        if previous is not None:
            older = self.catalog[0]["versions"][1]
            prior = json.loads((ROOT / "packaging" / ("linux-release-" + older["version"] + ".json")).read_text())
            j7.check(previous.name == catalog.names(older["version"])[0], "published baseline ZIP name")
            data = previous.read_bytes()
            j7.check(hashlib.sha256(data).hexdigest() == prior["packageSha256"] and
                     hashlib.md5(data, usedforsecurity=False).hexdigest() == older["checksum"], "published baseline ZIP hashes")
            self.archives[previous.name] = data
        self.requests = {}
        self.lock = threading.Lock()
        owner = self
        class Handler(BaseHTTPRequestHandler):
            def log_message(self, *_):pass
            def do_GET(self):
                self.connection.settimeout(j7.REQUEST_TIMEOUT)
                path = urllib.parse.urlsplit(self.path).path
                with owner.lock:owner.requests[path] = owner.requests.get(path, 0) + 1
                if path in ["/manifest.json", "/bad.json"]:
                    content = copy.deepcopy(owner.catalog)
                    versions = content[0]["versions"]
                    if path == "/bad.json":
                        versions = versions[:1]
                        versions[0]["checksum"] = "0" * 32
                    elif not owner.latest_visible:
                        versions = versions[1:2]
                    content[0]["versions"] = versions
                    for version in versions:
                        version["sourceUrl"] = owner.origin + "/" + catalog.names(version["version"])[0]
                    data = json.dumps(content).encode();kind = "application/json"
                elif path[1:] in owner.archives:
                    data = owner.archives[path[1:]];kind = "application/zip"
                else:self.send_error(404);return
                self.send_response(200)
                self.send_header("Content-Type", kind)
                self.send_header("Content-Length", str(len(data)))
                self.send_header("Cache-Control", "no-store")
                self.end_headers();self.wfile.write(data)
        self.http = ThreadingHTTPServer((host, 0), Handler)
        self.http.daemon_threads = True
        self.origin = "http://" + host + ":" + str(self.http.server_port)
        self.thread = threading.Thread(target=self.http.serve_forever, daemon=True)
        self.thread.start()

    def close(self):
        self.http.shutdown();self.http.server_close();self.thread.join(timeout=5)
        j7.check(not self.thread.is_alive(), "private catalog server stopped")


def run(args, result):
    actual = {"x86_64": "amd64", "aarch64": "arm64"}.get(platform.machine())
    j7.check(platform.system() == "Linux" and actual == args.arch, "native Linux architecture required")
    release = catalog.verify(args.candidate)
    spec = catalog.specification()
    versions = catalog.previous_versions(spec)
    j7.check(bool(versions) == (args.previous_package is not None), "previous release ZIP required for catalog upgrade")
    result.update(architecture=actual, deployment=args.mode, preparationCommit=os.environ.get("GITHUB_SHA"),
                  packageSourceCommit=spec["sourceCommit"], packageSha256=spec["packageSha256"],
                  version=spec["version"], manifestSha256=release["assetsSha256"]["manifest.json"])
    pins = json.loads((ROOT / "tests/j7/jellyfin-release.json").read_text())
    image = pins["repository"] + "@" + pins["images"][actual]
    j7.command("docker", "pull", image)
    j7.check(j7.command("docker", "image", "inspect", "-f", "{{.Architecture}}", image) == actual, "native server image")
    result["serverImage"] = image
    with tempfile.TemporaryDirectory(prefix="jellyguard-catalog-") as temporary, contextlib.ExitStack() as cleanup:
        host = "127.0.0.1"
        if args.mode == "container":
            host = j7.command("docker", "network", "inspect", "bridge", "--format", "{{(index .IPAM.Config 0).Gateway}}")
        repository = LocalRepository(host, args.candidate, args.previous_package);cleanup.callback(repository.close)
        server = j7.Server(args.mode, image, Path(temporary), None);cleanup.callback(server.close)
        server.start()
        admin = j7.Api(server.origin, "catalog-admin")
        password = secrets.token_urlsafe(24)
        admin.json("/Startup/Configuration", {"UICulture": "en-US", "MetadataCountryCode": "US", "PreferredMetadataLanguage": "en"})
        admin.json("/Startup/User")
        admin.json("/Startup/User", {"Name": "catalog-admin", "Password": password})
        admin.json("/Startup/RemoteAccess", {"EnableRemoteAccess": True, "EnableAutomaticPortMapping": False})
        admin.json("/Startup/Complete", {})
        admin.login("catalog-admin", password)
        guid = repository.catalog[0]["guid"]
        j7.check(not any(uuid.UUID(p["Id"]) == uuid.UUID(guid) for p in admin.json("/Plugins")), "no manual plugin preinstallation")
        installed = server.config / "plugins" / ("JellyGuard_" + spec["version"])
        def set_repository(path):
            url = repository.origin + path
            admin.json("/Repositories", [{"Name": "Private JellyGuard catalog acceptance", "Url": url, "Enabled": True}], "POST")
            return url
        def install(url, version):
            path = "/Packages/Installed/JellyGuard?" + urllib.parse.urlencode(
                {"assemblyGuid": guid, "version": version, "repositoryUrl": url})
            return admin.json(path, {}, "POST")
        def restart():
            server.stop();server.start();admin.origin = server.origin
            admin.login("catalog-admin", password)
        def available():
            return admin.json("/Packages/JellyGuard?assemblyGuid=" + guid)
        bad = set_repository("/bad.json")
        bad_card = admin.json("/Packages/JellyGuard?assemblyGuid=" + guid)
        j7.check(bad_card["versions"][0]["checksum"] == "0" * 32, "bad-checksum catalog was loaded")
        bad_install = "/Packages/Installed/JellyGuard?" + urllib.parse.urlencode(
            {"assemblyGuid": guid, "version": spec["version"], "repositoryUrl": bad})
        with admin.open(bad_install, {}, "POST") as response:
            j7.check(response.status == 500, "invalid catalog checksum rejected")
        j7.check(repository.requests.get("/" + repository.archive.name, 0) >= 1 and not installed.exists(), "bad checksum downloaded but never extracted")
        result["badChecksumRejectedBeforeExtraction"] = True
        good = set_repository("/manifest.json")
        initial_version = versions[0]["version"] if versions else spec["version"]
        card = available()
        j7.check(card["name"] == "JellyGuard" and uuid.UUID(card["guid"]) == uuid.UUID(guid), "catalog identity")
        j7.check([v["version"] for v in card["versions"]] == [initial_version], "initial catalog version")
        j7.check(install(good, initial_version) == 204, "initial catalog installation succeeded")
        restart()
        j7.verify_branding(admin)
        result["jellyguardLoadedAfterRestart"] = True
        settings = {"publicHost": "127.0.0.1", "publicPort": server.public_udp, "listenPort": 51820,
                    "virtualAddress": "10.77.0.1", "virtualPort": 8096, "hostAddress": "127.0.0.1", "hostPort": 8096,
                    "clientSubnet": "10.77.0.0/24", "mtu": 1380, "keepaliveSeconds": 25, "useHttps": False}
        admin.json("/Wgslirp/Settings/Apply", {"endpoints": settings, "serverPrivateKey": base64.b64encode(os.urandom(32)).decode(), "confirmRestart": True})
        admin.json("/Wgslirp/Enabled", {"enabled": True, "confirmRestart": True})
        key = json.loads(j7.command(str(args.client), "--key"))
        admin.json("/Wgslirp/Peers/Import", {"operationId": str(uuid.uuid4()), "publicKey": key["publicKey"]})
        template = admin.json("/Wgslirp/Peers/Configuration?publicKey=" + urllib.parse.quote(key["publicKey"], safe=""))
        config = Path(temporary) / "client.conf"
        with open(config, "x", opener=lambda p, flags: os.open(p, flags, 0o600)) as stream:
            stream.write(template["template"].replace("{{CLIENT_PRIVATE_KEY}}", key["privateKey"]))
        peer = j7.Peer(args.client, config, "10.77.0.1:8096", cleanup)
        client = j7.Api(peer.origin, "catalog-encrypted-client")
        j7.wait_for(lambda: client.json("/System/Info/Public").get("Version") == "12.4.0", 20, "catalog-installed encrypted forwarding")
        client.login("catalog-admin", password)
        status = client.json("/Wgslirp/Status")
        j7.check(status["helperState"] == "running", "catalog-installed helper running through encrypted client")
        j7.drain_peer_connections([peer], server)
        if versions:
            result["phase"] = "catalog upgrade"
            retired = json.loads(j7.command(str(args.client), "--key"))["publicKey"]
            admin.json("/Wgslirp/Peers/Import", {"operationId": str(uuid.uuid4()), "publicKey": retired})
            admin.json("/Wgslirp/Peers/Revoke", {"operationId": str(uuid.uuid4()), "publicKey": retired})
            admin.json("/Wgslirp/Reconcile", {})
            before = admin.json("/Wgslirp/Status")
            def assignments(view):
                return {(p["publicKey"], p["address"], p["revoked"]) for p in view["peers"]}
            j7.check(len(assignments(before)) == 2 and any(p["revoked"] for p in before["peers"]), "baseline active and revoked peers")
            legacy = server.config / "data/wgslirp"
            migrated = server.config / "data/JellyGuard"
            def hashes(folder):
                return {p.name: hashlib.sha256(p.read_bytes()).hexdigest() for p in folder.glob("*.json")}
            original_files = hashes(legacy)
            j7.check("desired.json" in original_files and len(original_files) >= 2 and not migrated.exists(), "baseline uses legacy state")
            prior_helper = j7.helper_pid(server)
            repository.latest_visible = True
            card = available()
            version = card["versions"][0]
            j7.check([v["version"] for v in card["versions"]] == [spec["version"], *spec["previousVersions"]], "current and historical versions available")
            j7.check(version["targetAbi"] == "12.4.0.0" and
                     version["checksum"] == hashlib.md5(repository.data, usedforsecurity=False).hexdigest(), "catalog ABI and MD5 bind the candidate")
            j7.check(install(good, spec["version"]) == 204, "catalog upgrade downloaded")
            restart()
            j7.wait_for(lambda: admin.json("/Wgslirp/Status")["policyState"] == "applied", 20, "upgraded helper ready")
            status = admin.json("/Wgslirp/Status")
            j7.check(prior_helper and not Path(f"/proc/{prior_helper}").exists(), "old helper exited before migration")
            j7.check(not legacy.exists() and hashes(migrated) == original_files, "upgrade moved exact policy and key files")
            j7.check(status["serverPublicKey"] == before["serverPublicKey"] and
                     assignments(status) == assignments(before), "upgrade preserves identity, peers and revoked reservations")
            j7.wait_for(lambda: client.json("/System/Info/Public").get("Version") == "12.4.0", 20, "existing encrypted client reconnects after upgrade")
            client.login("catalog-admin", password)
            j7.drain_peer_connections([peer], server)
            result.update(catalogUpgrade=True, migratedLegacyState=True, existingEncryptedClientReconnected=True,
                          activeAndRevokedPeersPreserved=True, previousPackageSha256=hashlib.sha256(args.previous_package.read_bytes()).hexdigest())
        provenance = json.loads(repository.archive.with_suffix(".zip.json").read_text())
        j7.check(hashlib.sha256((installed / "Jellyfin.Plugin.Wgslirp.dll").read_bytes()).hexdigest() ==
                 provenance["filesSha256"]["Jellyfin.Plugin.Wgslirp.dll"], "installed plugin bytes match candidate")
        j7.verify_branding(admin)
        result.update(catalogDownloadAndInstallation=True, installedDirectoryName=installed.name,
                      encryptedAuthenticatedClient=True)
        helper = installed / "helpers" / ("linux-" + actual) / "wgslirp-helper"
        j7.check(helper.stat().st_mode & 0o100 != 0, "catalog helper executable permissions")
        j7.check(hashlib.sha256(helper.read_bytes()).hexdigest() == provenance["filesSha256"]["helpers/linux-" + actual + "/wgslirp-helper"], "catalog helper digest")
        result["verifiedNativeHelperExecutable"] = True
        if versions:
            result["phase"] = "clean uninstall after upgrade"
            j7.check(admin.json("/Wgslirp/CleanUninstall", {"confirmation": "JellyGuard"}) is True,
                     "clean uninstall after upgrade")
            restart()
            j7.check(not hashes(migrated) and not legacy.exists(), "clean uninstall does not leave migrated or legacy state")
            j7.check(not any(uuid.UUID(p["Id"]) == uuid.UUID(guid) for p in admin.json("/Plugins")),
                     "no previous or current JellyGuard versions remain")
            j7.check(config.is_file(), "client configuration remains on the client")
            result["cleanUninstallAfterUpgrade"] = True
        result["finalHostConnectionsDrained"] = True
        result["phase"] = "complete"
    result.update(privateFixtureRemoved=True, ownedProcessesStopped=True, passed=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--arch", choices=["amd64", "arm64"], required=True)
    parser.add_argument("--mode", choices=["native", "container"], required=True)
    parser.add_argument("--candidate", type=Path, required=True)
    parser.add_argument("--previous-package", type=Path)
    parser.add_argument("--client", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args();args.client = args.client.resolve()
    result = {"passed": False, "releasePublished": False, "j8Complete": False, "unchangedTimeouts": True}
    try:run(args, result)
    except Exception as error:
        result["passed"] = False
        result["failureType"] = type(error).__name__
        result["failure"] = str(error) if isinstance(error, RuntimeError) else "fixture operation failed"
        result["failureLocation"] = [Path(f.filename).name + ":" + str(f.lineno) for f in traceback.extract_tb(error.__traceback__)]
        raise SystemExit(1)
    finally:
        args.output.parent.mkdir(parents=True, exist_ok=True)
        args.output.write_text(json.dumps(result, indent=2, sort_keys=True) + "\n")
        print(json.dumps(result, sort_keys=True))


if __name__ == "__main__":main()