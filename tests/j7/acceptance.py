"""Disposable real-Jellyfin acceptance. Evidence contains metrics, never tokens/keys."""
import argparse
import base64
from concurrent.futures import ThreadPoolExecutor
import contextlib
import hashlib
import http.client
import json
import os
from pathlib import Path
import platform
import secrets
import re
import traceback
import select
import signal
import socket
import struct
import subprocess
import tempfile
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid
import zipfile

ROOT = Path(__file__).resolve().parents[2]
REQUEST_TIMEOUT = 10  # Existing HTTP/stream probe bound; product deadlines are untouched.


def check(condition, message):
    if not condition:
        raise RuntimeError(message)


def command(*args, **kwargs):
    return subprocess.check_output(args, stderr=subprocess.DEVNULL, **kwargs).decode().strip()


def wait_for(probe, seconds, description):
    end = time.monotonic() + seconds
    while time.monotonic() < end:
        try:
            value = probe()
            if value:
                return value
        except (OSError, ValueError, RuntimeError, urllib.error.URLError, http.client.HTTPException):
            pass
        time.sleep(0.25)
    raise RuntimeError(description + " did not become ready")


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *args):
        return None


class Api:
    def __init__(self, origin, device, prefix="", token=None):
        self.origin, self.device, self.prefix, self.token = origin, device, prefix, token

    def authorization(self):
        value = 'MediaBrowser Client="J7Acceptance", Device="Disposable", DeviceId="' + self.device + '", Version="1"'
        return value + ', Token="' + self.token + '"' if self.token else value

    def open(self, path, body=None, method=None, headers=None, timeout=REQUEST_TIMEOUT):
        values = {"Authorization": self.authorization(), "Content-Type": "application/json", **(headers or {})}
        data = json.dumps(body).encode() if body is not None else None
        request = urllib.request.Request(self.origin + self.prefix + path, data=data, headers=values, method=method)
        try:
            return urllib.request.build_opener(NoRedirect).open(request, timeout=timeout)
        except urllib.error.HTTPError as error:
            return error

    def json(self, path, body=None, method=None):
        with self.open(path, body, method) as response:
            if not 200 <= response.status < 300:
                code = ""
                try:
                    body = json.loads(response.read(16384))
                    value = body.get("code", body.get("Code", "")) if isinstance(body, dict) else ""
                    if isinstance(value, str) and re.fullmatch("[a-z_]{1,64}", value):code = " " + value
                    if isinstance(body, dict) and isinstance(body.get("errors"), dict):
                        code += " validation:" + ",".join(k for k in body["errors"] if re.fullmatch(r"[A-Za-z.]{1,80}", k))
                except (ValueError, OSError):pass
                raise RuntimeError(path.split('?')[0] + " HTTP " + str(response.status) + code)
            data = response.read()
            return json.loads(data) if data else response.status

    def login(self, name, password):
        result = self.json("/Users/AuthenticateByName", {"Username": name, "Pw": password})
        self.token = result["AccessToken"]
        return result["User"]["Id"]


class Peer:
    def __init__(self, client, file, target, cleanup):
        self.process = subprocess.Popen([str(client), str(file), target, "--proxy"], stdin=subprocess.PIPE,
                                        stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True, bufsize=1)
        cleanup.callback(self.close)  # Own the child before its readiness reply can fail.
        self.origin = self.reply()["proxy"]

    def reply(self):
        check(select.select([self.process.stdout], [], [], REQUEST_TIMEOUT)[0], "encrypted client control reply timed out")
        return json.loads(self.process.stdout.readline())

    def close_idle(self):
        self.process.stdin.write("close-idle\n");self.process.stdin.flush()
        check(self.reply().get("idle_closed") is True, "idle tunnel connections closed")

    def loss(self, enabled):
        self.process.stdin.write("drop\n" if enabled else "resume\n")
        self.process.stdin.flush()
        check(self.reply()["dropping"] == enabled, "packet loss control acknowledgement")

    def close(self):
        try:
            try:
                self.process.stdin.close()
            finally:
                try:
                    self.process.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    self.process.kill()
                    self.process.wait(timeout=5)
        finally:
            self.process.stdout.close()


def children(root):
    if root <= 0:
        return set()
    parents = {}
    for path in Path("/proc").glob("[0-9]*/stat"):
        try:
            fields = path.read_text().rsplit(")", 1)[1].split()
            parents[int(path.parent.name)] = int(fields[1])
        except (OSError, ValueError):
            pass
    found = {root}
    while True:
        more = {pid for pid, parent in parents.items() if parent in found}
        if more <= found:
            return found
        found |= more


def helper_pid(server):
    pids = []
    for pid in children(server.pid()):
        try:
            if Path(f"/proc/{pid}/comm").read_text().strip() == "wgslirp-helper":
                pids.append(pid)
        except OSError:
            pass
    check(len(pids) <= 1, "multiple owned helpers")
    return pids[0] if pids else None


def host_tcp_inodes(pid):
    owned = set()
    try:
        for descriptor in Path(f"/proc/{pid}/fd").iterdir():
            try:
                match = re.fullmatch(r"socket:\[([0-9]+)\]", os.readlink(descriptor))
                if match:owned.add(match.group(1))
            except FileNotFoundError:
                pass
        lines = Path(f"/proc/{pid}/net/tcp").read_text().splitlines()[1:]
    except FileNotFoundError:
        return set()
    # Intersect namespace entries with descriptors actually owned by this helper.
    # Include every TCP state: a half-closed but still-owned socket is not cleanup.
    return {fields[9] for line in lines if (fields := line.split())[2] == "0100007F:1FA0" and fields[9] in owned}


def resources(server):
    result = {"helper_cpu_seconds": 0, "helper_rss_mib": 0, "server_cpu_seconds": 0, "ffmpeg_cpu_seconds": 0}
    for pid in children(server.pid()):
        try:
            fields = Path(f"/proc/{pid}/stat").read_text().rsplit(")", 1)[1].split()
            cpu = (int(fields[11]) + int(fields[12])) / os.sysconf("SC_CLK_TCK")
            name = Path(f"/proc/{pid}/comm").read_text().strip()
            key = "helper" if name == "wgslirp-helper" else "ffmpeg" if "ffmpeg" in name else "server"
            result[key + "_cpu_seconds"] += cpu
            if key == "helper":
                result["helper_rss_mib"] += int(fields[21]) * os.sysconf("SC_PAGE_SIZE") / (1024 ** 2)
        except (OSError, ValueError):
            pass
    return result


class Server:
    def __init__(self, mode, image, work, package):
        self.mode, self.image, self.work = mode, image, work
        self.config, self.cache, self.media = (work / p for p in ["config", "cache", "media"])
        for path in [self.config, self.cache, self.media, self.config / "config"]:
            path.mkdir(parents=True, exist_ok=True)
        self.name = "wgslirp-j7-" + uuid.uuid4().hex
        self.process, self.log = None, None
        self.created = False
        self.boots = 0
        # A package was verified by package.py before this harness is invoked.
        if package is not None:
            self.install_test_package(package)
        if mode == "native":
            seed = command("docker", "create", image)
            try:
                subprocess.check_call(["docker", "cp", seed + ":/jellyfin", str(work / "server")], stdout=subprocess.DEVNULL)
            finally:
                command("docker", "rm", seed)
            self.origin = "http://127.0.0.1:8096"
            self.public_udp = 51820
        else:
            with socket.socket() as tcp, socket.socket(type=socket.SOCK_DGRAM) as udp:
                tcp.bind(("127.0.0.1", 0)); udp.bind(("127.0.0.1", 0))
                http_port, udp_port = tcp.getsockname()[1], udp.getsockname()[1]
            command("docker", "create", "--name", self.name, "--user", f"{os.getuid()}:{os.getgid()}",
                    "-p", f"127.0.0.1:{http_port}:8096/tcp", "-p", f"127.0.0.1:{udp_port}:51820/udp",
                    "-v", str(self.config) + ":/config", "-v", str(self.cache) + ":/cache",
                    "-v", str(self.media) + ":/media:ro", image)
            self.created = True

    def install_test_package(self, package):
        with zipfile.ZipFile(package) as archive:
            directory = self.config / "plugins" / ("wgslirp_" + json.loads(archive.read("meta.json"))["version"])
            archive.extractall(directory)

    def start(self):
        self.boots += 1
        if self.mode == "native":
            self.log = (self.work / "private-server.log").open("ab")
            self.process = subprocess.Popen([str(self.work / "server/jellyfin"), "--datadir", str(self.config),
                "--configdir", str(self.config / "config"), "--cachedir", str(self.cache), "--logdir", str(self.work / "logs"),
                "--webdir", str(self.work / "server/jellyfin-web"), "--ffmpeg", "/usr/bin/ffmpeg"],
                stdout=self.log, stderr=self.log, start_new_session=True,
                env={**os.environ, "DOTNET_SYSTEM_GLOBALIZATION_INVARIANT": "0"})
        else:
            command("docker", "start", self.name)
            inspected = json.loads(command("docker", "inspect", self.name))[0]
            check(inspected["State"]["Running"], "container exited during startup, exit code " + str(inspected["State"]["ExitCode"]))
            ports = inspected["NetworkSettings"]["Ports"]
            self.origin = "http://127.0.0.1:" + ports["8096/tcp"][0]["HostPort"]
            self.public_udp = int(ports["51820/udp"][0]["HostPort"])
        api = Api(self.origin, "j7-bootstrap", getattr(self, "prefix", ""))
        try:
            wait_for(lambda: api.json("/System/Info/Public").get("Version") == "12.4.0", 120, "real Jellyfin")
        except RuntimeError:
            if self.mode == "native" and self.boots == 1:
                # No fixture credentials/keys have been created at first boot.
                lines = (self.work / "private-server.log").read_text(errors="replace").splitlines()
                summary = [line for line in lines if any(word in line for word in ["[ERR]", "[FTL]", "Exception", "insufficient", "Required:"])]
                raise RuntimeError("first native boot: " + " | ".join((summary or lines[-10:])[-10:])[:2048])
            raise

    def pid(self):
        return (self.process.pid if self.process else 0) if self.mode == "native" else int(command("docker", "inspect", "-f", "{{.State.Pid}}", self.name))

    def stop(self):
        prior = helper_pid(self)
        if self.mode == "native" and self.process and self.process.poll() is None:
            self.process.terminate()
            try:
                self.process.wait(timeout=25)
            except subprocess.TimeoutExpired:
                os.killpg(self.process.pid, signal.SIGKILL)
                self.process.wait(timeout=5)
                raise RuntimeError("native Jellyfin shutdown was not bounded gracefully")
            self.log.close()
        elif self.created:
            command("docker", "stop", "-t", "25", self.name)
        if prior:
            wait_for(lambda: not Path(f"/proc/{prior}").exists(), 5, "old helper exit")

    def close(self):
        try:
            self.stop()
        finally:
            if self.created:
                command("docker", "rm", "-f", self.name)
                self.created = False


def validate_websocket_headers(headers, key):
    lines = headers.split("\r\n")
    status = lines[0].split()[1]
    check(status == "101", "encrypted WebSocket upgrade HTTP " + (status if status.isdigit() else "invalid"))
    values = {name.lower(): value.strip() for line in lines[1:] if ":" in line for name, value in [line.split(":", 1)]}
    expected = base64.b64encode(hashlib.sha1((key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11").encode()).digest()).decode()
    check(values.get("sec-websocket-accept") == expected, "WebSocket server handshake")


def websocket(api):
    origin = urllib.parse.urlsplit(api.origin)
    key = base64.b64encode(os.urandom(16)).decode()
    path = api.prefix + "/socket?" + urllib.parse.urlencode({"deviceId": api.device})
    with socket.create_connection((origin.hostname, origin.port), timeout=REQUEST_TIMEOUT) as connection:
        connection.settimeout(REQUEST_TIMEOUT)
        connection.sendall(("GET " + path + " HTTP/1.1\r\nHost: " + origin.netloc + "\r\nAuthorization: " + api.authorization() + "\r\nConnection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Version: 13\r\nSec-WebSocket-Key: " + key + "\r\n\r\n").encode())
        headers = bytearray()
        while not headers.endswith(b"\r\n\r\n"):
            byte = connection.recv(1)
            check(byte and len(headers) < 16384, "bounded WebSocket response headers")
            headers.extend(byte)
        validate_websocket_headers(headers.decode(), key)
        mask = os.urandom(4);payload = b"J7"
        connection.sendall(b"\x89\x82" + mask + bytes(c ^ mask[i % 4] for i, c in enumerate(payload)))
        def exact(size):
            data = bytearray()
            while len(data) < size:
                chunk = connection.recv(size-len(data));check(chunk, "WebSocket closed before pong");data.extend(chunk)
            return bytes(data)
        for _ in range(8):
            head = exact(2);length = head[1] & 127
            if length == 126:length = struct.unpack("!H", exact(2))[0]
            elif length == 127:length = struct.unpack("!Q", exact(8))[0]
            check(length <= 1024*1024 and not head[1] & 128, "bounded unmasked server frame")
            reply = exact(length)
            if head[0] & 15 == 10:
                check(reply == payload, "encrypted WebSocket ping/pong payload");return
        raise RuntimeError("WebSocket pong missing")


def range_bytes(api, path, media, start, count):
    with api.open(path, headers={"Range": f"bytes={start}-{start+count-1}"}) as response:
        check(response.status == 206, "encrypted seek returns partial content")
        data = response.read()
        check(data == media[start:start+count], "encrypted seek payload matches source")
        return len(data)


def interrupted_stream(response, expected_length, host_closed=False):
    received = 4096
    end = "eof"
    try:
        while chunk := response.read(65536):
            received += len(chunk)
    except http.client.IncompleteRead as error:
        received += len(error.partial)
    except ConnectionError:
        end = "reset"
    except TimeoutError:
        if not host_closed:raise
        end = "wireguard_blackhole_after_verified_host_close"
    check(received < expected_length, "interruption must truncate the established media stream")
    return {"received_bytes": received, "transport_end": end}


def unavailable(status):
    check(status == 502, "unavailable encrypted peer must not return a Jellyfin response")


def verify_peer_isolation(clients, peers, path, media):
    # Force fresh upstream connections, and require live client control channels.
    for peer in peers:peer.close_idle()
    range_bytes(clients[1], path, media, 0, 65536)
    try:
        with clients[0].open(path, headers={"Range": "bytes=0-4095"}, timeout=1) as response:
            unavailable(response.status)
    except (OSError, urllib.error.URLError, http.client.HTTPException):
        pass


def drain_peer_connections(peers, server):
    # Keep WireGuard transports alive until final HTTP closes reach the helper.
    # Killing the client first can discard its queued FIN/RST and leave Kestrel
    # draining a host connection until its own longer shutdown deadline.
    for peer in peers:peer.close_idle()
    owner = helper_pid(server)
    if owner:
        wait_for(lambda: not host_tcp_inodes(owner), 5, "final encrypted HTTP host socket closure")


def verify_branding(admin):
    identity = uuid.UUID("fec1d8f0-1ce8-4226-9759-1af239a3c586")
    plugins = [p for p in admin.json("/Plugins") if uuid.UUID(p["Id"]) == identity]
    check(len(plugins) == 1 and plugins[0]["Name"] == "JellyGuard", "installed JellyGuard identity and name")
    check(plugins[0]["ConfigurationFileName"] == "Jellyfin.Plugin.Wgslirp.xml", "stable configuration filename")
    pages = [p for p in admin.json("/web/ConfigurationPages") if p["Name"] == "wgslirp"]
    check(len(pages) == 1 and pages[0]["DisplayName"] == "JellyGuard", "stable page identifier and JellyGuard menu label")
    with admin.open("/web/ConfigurationPage?name=wgslirp") as response:
        check(response.status == 200, "stable dashboard route")
        html = response.read().decode()
        check('<title>JellyGuard</title>' in html and '<h1>JellyGuard</h1>' in html
              and 'download="jellyguard-client.conf"' in html, "installed JellyGuard dashboard and download branding")


def virtual_redirect(status, location):
    check(status in [301, 302, 307, 308], "base URL root redirect status")
    resolved = urllib.parse.urlsplit(urllib.parse.urljoin("http://10.77.0.1:8096/", location))
    check(resolved.scheme == "http" and resolved.netloc == "10.77.0.1:8096", "redirect does not leak internal service origin")
    check(resolved.path.startswith("/jellyfin/"), "base URL redirect path")
    return resolved.path + (("?" + resolved.query) if resolved.query else "")


def verify_uninstall(server, admin, package, data):
    guid = "fec1d8f0-1ce8-4226-9759-1af239a3c586"
    status = admin.json("/Wgslirp/Status")
    def saved():
        return {p.name: hashlib.sha256(p.read_bytes()).hexdigest()
                for p in data.glob("*.json")}
    before = saved()
    check("desired.json" in before and any(name.startswith("key-") for name in before), "saved private identity exists")
    check(admin.json("/Plugins/" + guid, method="DELETE") == 204, "Jellyfin normal uninstall")
    server.stop();server.start();admin.origin = server.origin
    check(not any(uuid.UUID(p["Id"]) == uuid.UUID(guid) for p in admin.json("/Plugins")), "normal uninstall removed plugin")
    check(saved() == before, "normal uninstall preserves policy and keys")

    server.stop();server.install_test_package(package);server.start();admin.origin = server.origin
    wait_for(lambda: admin.json("/Wgslirp/Status")["policyState"] == "applied", 20, "reinstalled helper restores policy")
    restored = admin.json("/Wgslirp/Status")
    def assignments(view):
        return {(p["publicKey"], p["address"], p["revoked"]) for p in view["peers"]}
    check(status["serverPublicKey"] == restored["serverPublicKey"] and assignments(status) == assignments(restored),
          "reinstall restores server identity, peers and revocations")

    with admin.open("/Wgslirp/CleanUninstall", {"confirmation": "yes"}) as response:
        check(response.status == 409 and saved() == before, "invalid clean uninstall confirmation preserves state")
    prior_helper = helper_pid(server)
    check(prior_helper and admin.json("/Wgslirp/CleanUninstall", {"confirmation": "JellyGuard"}) is True,
          "confirmed clean uninstall")
    check(not Path(f"/proc/{prior_helper}").exists() and not saved(), "clean uninstall stops helper and erases state")
    server.stop();server.start();admin.origin = server.origin
    check(not any(uuid.UUID(p["Id"]) == uuid.UUID(guid) for p in admin.json("/Plugins")), "clean uninstall removed plugin")
    check(not saved(), "erased state remains absent after restart")


def run(args, result):
    actual = {"x86_64": "amd64", "aarch64": "arm64"}.get(platform.machine())
    check(actual == args.arch, "native architecture required; emulation is not acceptance")
    pins = json.loads((Path(__file__).with_name("jellyfin-release.json")).read_text())
    image = pins["repository"] + "@" + pins["images"][args.arch]
    result.update(architecture=actual, deployment=args.mode, server_image=image, commit=args.commit,
                  package_sha256=hashlib.sha256(args.package.read_bytes()).hexdigest())
    command("docker", "pull", image)
    check(command("docker", "image", "inspect", "-f", "{{.Architecture}}", image) == actual, "native image architecture")
    peers = []
    with tempfile.TemporaryDirectory(prefix="wgslirp-j7-") as temporary, contextlib.ExitStack() as cleanup:
        work = Path(temporary)
        server = Server(args.mode, image, work, args.package)
        cleanup.callback(server.close)
        result["phase"] = "synthetic media and setup"
        sample = server.media / "J7 Transport Sample.mp4"
        subprocess.check_call(["ffmpeg", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=24",
            "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000", "-t", "150", "-c:v", "libx264", "-preset", "ultrafast",
            "-b:v", "4M", "-maxrate", "4M", "-bufsize", "8M", "-g", "48", "-pix_fmt", "yuv420p", "-c:a", "aac",
            "-b:a", "128k", "-movflags", "+faststart", str(sample)], stdout=subprocess.DEVNULL)
        media = sample.read_bytes()
        server.start()
        result["phase"] = "startup wizard"
        admin = Api(server.origin, "j7-admin")
        password = secrets.token_urlsafe(24)
        admin.json("/Startup/Configuration", {"UICulture": "en-US", "MetadataCountryCode": "US", "PreferredMetadataLanguage": "en"})
        admin.json("/Startup/User")
        admin.json("/Startup/User", {"Name": "j7-admin", "Password": password})
        admin.json("/Startup/RemoteAccess", {"EnableRemoteAccess": True, "EnableAutomaticPortMapping": False})
        admin.json("/Startup/Complete", {})
        admin.login("j7-admin", password)
        verify_branding(admin)
        result["jellyguard_branding"] = True
        result["phase"] = "configure helper"
        settings = {"publicHost": "127.0.0.1", "publicPort": server.public_udp, "listenPort": 51820,
            "virtualAddress": "10.77.0.1", "virtualPort": 8096, "hostAddress": "127.0.0.1", "hostPort": 8096,
            "clientSubnet": "10.77.0.0/24", "mtu": 1380, "keepaliveSeconds": 25, "useHttps": False}
        admin.json("/Wgslirp/Settings/Apply", {"endpoints": settings, "serverPrivateKey": base64.b64encode(os.urandom(32)).decode(), "confirmRestart": True})
        admin.json("/Wgslirp/Enabled", {"enabled": True, "confirmRestart": True})
        result["phase"] = "provision peers"
        keys = []
        for index in range(2):
            key = json.loads(command(str(args.client), "--key"));keys.append(key)
            admin.json("/Wgslirp/Peers/Import", {"operationId": str(uuid.uuid4()), "publicKey": key["publicKey"]})
            exported = admin.json("/Wgslirp/Peers/Configuration?publicKey=" + urllib.parse.quote(key["publicKey"], safe=""))
            config = work / f"client-{index}.conf"
            with open(config, "x", opener=lambda p, flags: os.open(p, flags, 0o600)) as stream:
                stream.write(exported["template"].replace("{{CLIENT_PRIVATE_KEY}}", key["privateKey"]))
            peers.append(Peer(args.client, config, "10.77.0.1:8096", cleanup))
        result["phase"] = "viewer policy"
        user = admin.json("/Users/New", {"Name": "j7-viewer", "Password": password})
        policy = user["Policy"];policy["EnableRemoteAccess"] = False;policy["RemoteClientBitrateLimit"] = 100000
        admin.json("/Users/" + user["Id"] + "/Policy", policy)
        effective = admin.json("/Users/" + user["Id"])["Policy"]
        check(effective["EnableRemoteAccess"] is False and effective["RemoteClientBitrateLimit"] == 100000, "remote restrictions persisted before classification probe")
        clients = [Api(peer.origin, f"j7-peer-{i}") for i, peer in enumerate(peers)]
        for client in clients:
            client.login("j7-viewer", password)
        result["remote_access_disabled_user_can_authenticate_via_loopback_helper"] = True
        result["phase"] = "library and direct play"
        library_path = str(server.media) if args.mode == "native" else "/media"
        admin.json("/Library/VirtualFolders?" + urllib.parse.urlencode({"name": "J7", "collectionType": "movies", "refreshLibrary": "true"}),
            {"LibraryOptions": {"PathInfos": [{"Path": library_path}], "EnableRealtimeMonitor": False}})
        item = wait_for(lambda: next((i for i in admin.json("/Items?Recursive=true&IncludeItemTypes=Movie&Fields=MediaSources")["Items"] if i.get("MediaSources") and i["MediaSources"][0].get("RunTimeTicks")), None), 90, "synthetic library item")
        item_id = item["Id"]
        playback = clients[0].json("/Items/" + item_id + "/PlaybackInfo", {"UserId": user["Id"], "MaxStreamingBitrate": 100000000,
            "DeviceProfile": {"Name": "J7", "MaxStreamingBitrate": 100000000, "DirectPlayProfiles": [{"Container": "mp4", "Type": "Video", "VideoCodec": "h264", "AudioCodec": "aac"}]}})
        source = playback["MediaSources"][0]
        result["loopback_remote_bitrate_limit_bypassed"] = bool(source["SupportsDirectPlay"] and source.get("Bitrate", 0) > 100000)
        check(result["loopback_remote_bitrate_limit_bypassed"], "measure expected loopback/local bitrate classification")
        sessions = admin.json("/Sessions")
        endpoints = [s["RemoteEndPoint"] for s in sessions if s.get("DeviceId", "").startswith("j7-peer-")]
        check(endpoints and all(p.startswith("127.0.0.1") for p in endpoints), "Jellyfin sees loopback rather than peer addresses")
        result["observed_peer_session_addresses"] = sorted(set(endpoints))
        path = "/Videos/" + item_id + "/stream.mp4?Static=true"
        for start in [0, 65536, len(media)-131072]:
            range_bytes(clients[0], path, media, start, 65536)
        with ThreadPoolExecutor(max_workers=2) as pool:
            check(list(pool.map(lambda c: range_bytes(c, path, media, 0, 1024*1024), clients)) == [1024*1024]*2, "concurrent encrypted media peers")
        direct_file = work / "direct.mp4"
        with clients[0].open(path, headers={"Range": "bytes=0-1048575"}) as response:
            check(response.status == 206, "direct playback sample range")
            direct_file.write_bytes(response.read())
        subprocess.check_call(["ffmpeg", "-v", "error", "-i", str(direct_file), "-t", "0.25", "-f", "null", "-"], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        result["direct_play_and_seeks_and_concurrent_peers"] = True
        websocket(clients[0]);result["websocket_ping_pong"] = True
        result["phase"] = "transcoding and sustained stream"
        transcode = "/Videos/" + item_id + "/stream.ts?" + urllib.parse.urlencode({"Static": "false", "MediaSourceId": source["Id"], "VideoCodec": "h264",
            "AudioCodec": "aac", "VideoBitRate": 300000, "AudioBitRate": 64000, "MaxWidth": 320, "AllowVideoStreamCopy": "false", "AllowAudioStreamCopy": "false"})
        before = resources(server)
        with clients[0].open(transcode) as response:
            check(response.status == 200, "software transcoding response")
            payload = response.read(512*1024)
            concurrent_started = time.monotonic()
            range_bytes(clients[1], path, media, 0, 1024*1024)
            result["direct_range_during_transcode_seconds"] = round(time.monotonic()-concurrent_started, 4)
            result["resources_during_transcode"] = resources(server)
        transcode_file = work / "transcoded.ts";transcode_file.write_bytes(payload)
        streams = json.loads(command("ffprobe", "-v", "error", "-show_streams", "-of", "json", str(transcode_file)))["streams"]
        check(any(s.get("codec_type") == "video" and s.get("width", 9999) <= 320 for s in streams), "transcoded video dimensions")
        subprocess.check_call(["ffmpeg", "-v", "error", "-i", str(transcode_file), "-t", "1", "-f", "null", "-"], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        result["transcoded_video_decoded"] = True
        result["phase"] = "UDP interruption and recovery"
        peers[0].loss(True)
        with contextlib.suppress(OSError, urllib.error.URLError, http.client.HTTPException):
            with clients[0].open(path, headers={"Range": "bytes=0-4095"}, timeout=1) as response:
                unavailable(response.status)
        peers[0].loss(False)
        wait_for(lambda: range_bytes(clients[0], path, media, 0, 4096), 20, "encrypted traffic after UDP restoration")
        result["udp_loss_and_recovery"] = True
        result["phase"] = "revocation during playback"
        for peer in peers:peer.close_idle()
        owner = helper_pid(server);check(owner, "helper owns playback sockets")
        before_sockets = host_tcp_inodes(owner)
        with clients[0].open(path) as response:
            check(response.status == 200 and response.read(4096) == media[:4096], "revoked peer initially streams")
            active = wait_for(lambda: host_tcp_inodes(owner)-before_sockets, 5, "new playback host socket")
            revoked = admin.json("/Wgslirp/Peers/Revoke", {"operationId": str(uuid.uuid4()), "publicKey": keys[0]["publicKey"]})
            check(revoked["outcome"] == "applied", "revocation acknowledgement is applied")
            status = admin.json("/Wgslirp/Status")
            check(status["helperState"] == "running", "revocation keeps the helper running")
            check(next(p for p in status["peers"] if p["publicKey"] == keys[0]["publicKey"])["revoked"], "revoked assignment durable")
            wait_for(lambda: not (active & host_tcp_inodes(owner)), 5, "revoked playback host socket closure")
            # Completion advances durable generation; full-policy readiness is
            # published by the existing background reconciliation, not the intent ACK.
            def reconciled():
                current = admin.json("/Wgslirp/Status")
                return current if current["policyState"] == "applied" and current["appliedGeneration"] == current["savedGeneration"] else None
            status = wait_for(reconciled, 15, "post-revocation policy reconciliation")
            check(status["helperState"] == "running" and helper_pid(server) == owner, "revocation reconciles without replacing the helper")
            result["revocation_host_socket_cleanup"] = {"closed_sockets": len(active), "verified": True, "same_helper_after_reconciliation": True}
            result["revoked_stream"] = interrupted_stream(response, len(media), host_closed=True)
        verify_peer_isolation(clients, peers, path, media)
        result["playback_revocation_and_peer_isolation"] = True
        result["phase"] = "helper crash recovery"
        old = helper_pid(server);check(old, "owned helper before crash")
        with clients[1].open(path) as response:
            check(response.status == 200 and response.read(4096) == media[:4096], "active playback before helper crash")
            os.kill(old, signal.SIGKILL)
            wait_for(lambda: not Path(f"/proc/{old}").exists(), 5, "killed helper reaped")
            result["crashed_helper_stream"] = interrupted_stream(response, len(media), host_closed=True)
        wait_for(lambda: helper_pid(server) not in [None, old], 20, "supervisor restart")
        admin.json("/Wgslirp/Reconcile", {})
        wait_for(lambda: range_bytes(clients[1], path, media, 0, 65536), 20, "existing peer after helper restart")
        check(next(p for p in admin.json("/Wgslirp/Status")["peers"] if p["publicKey"] == keys[0]["publicKey"])["revoked"], "revocation survives helper recovery")
        verify_peer_isolation(clients, peers, path, media)
        result["revoked_peer_rejected_after_helper_restart"] = True
        result["helper_recovery_preserves_revocation"] = True
        result["phase"] = "base URL restart"
        network = admin.json("/System/Configuration/network");network["BaseUrl"] = "/jellyfin"
        admin.json("/System/Configuration/network", network)
        server.stop();server.prefix = "/jellyfin";server.start()
        admin.origin = server.origin;admin.prefix = "/jellyfin"
        # Docker may allocate another public port on restart: reapply the fixed internal mapping.
        if settings["publicPort"] != server.public_udp:
            settings["publicPort"] = server.public_udp
            admin.json("/Wgslirp/Settings/Apply", {"endpoints": settings, "confirmRestart": True})
            raise RuntimeError("Docker public UDP port changed across restart; client regeneration required")
        for client in clients:client.prefix = "/jellyfin"
        wait_for(lambda: clients[1].json("/System/Info/Public").get("Version") == "12.4.0", 20, "base URL tunnel")
        verify_peer_isolation(clients, peers, path, media)
        result["revoked_peer_rejected_after_server_restart"] = True
        verify_branding(admin)
        result["jellyguard_branding_after_restart"] = True
        range_bytes(clients[1], path, media, 0, 65536);websocket(clients[1])
        root_client = Api(clients[1].origin, "j7-redirect", token=clients[1].token)
        with root_client.open("/") as response:
            location = response.getheader("Location", "")
            redirect_path = virtual_redirect(response.status, location)
            result["root_redirect"] = {"status": response.status, "location": location, "resolved_virtual_path": redirect_path}
        with root_client.open(redirect_path) as response:
            check(response.status == 200 and response.getheader("Content-Type", "").startswith("text/html"), "redirect reaches actual Jellyfin web client")
            check(b"html" in response.read(1024).lower(), "Jellyfin web client response")
        result["base_url_media_websocket_and_redirect"] = True
        result["advertised_local_address"] = clients[1].json("/System/Info/Public").get("LocalAddress")
        result["phase"] = "sustained stream after recovery and base URL restart"
        before = resources(server)
        start = time.monotonic();read = 0;peak = resources(server)
        with clients[1].open(path) as response:
            check(response.status == 200, "sustained direct stream response")
            while time.monotonic()-start < args.stream_seconds:
                chunk = response.read(32768)
                check(chunk and chunk == media[read:read+len(chunk)], "sustained media payload")
                read += len(chunk)
                current = resources(server)
                for key in peak:peak[key] = max(peak[key], current[key])
                time.sleep(0.1)
        result["sustained_stream"] = {"seconds": round(time.monotonic()-start, 3), "bytes": read, "peak_helper_rss_mib": round(peak["helper_rss_mib"], 3),
            "helper_cpu_seconds": round(peak["helper_cpu_seconds"]-before["helper_cpu_seconds"], 3), "server_cpu_seconds": round(peak["server_cpu_seconds"]-before["server_cpu_seconds"], 3)}
        candidates = [server.config / "data" / name / "desired.json" for name in ("JellyGuard", "wgslirp")]
        state = next((path for path in candidates if path.is_file()), None)
        check(state is not None and all(k["privateKey"] not in state.read_text() for k in keys),
              "client keys absent from durable policy")
        drain_peer_connections(peers, server)
        result["final_host_connections_drained"] = True
        if args.verify_uninstall:
            result["phase"] = "normal and clean uninstall"
            check(state == candidates[0] and not candidates[1].exists(), "only the JellyGuard state path is used")
            verify_uninstall(server, admin, args.package, state.parent)
            result["normal_uninstall_preserves_state"] = True
            result["clean_uninstall_removes_state_and_package"] = True
        result["phase"] = "complete"
    result["owned_server_and_helper_stopped"] = True
    result["private_fixture_removed"] = True
    result["passed"] = True


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--mode", choices=["native", "container"], required=True)
    parser.add_argument("--arch", choices=["amd64", "arm64"], required=True)
    parser.add_argument("--package", type=Path, required=True)
    parser.add_argument("--client", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--commit", required=True)
    parser.add_argument("--verify-uninstall", action="store_true")
    parser.add_argument("--stream-seconds", type=int, default=120)
    args = parser.parse_args();args.client = args.client.resolve()
    result = {"passed": False, "phase": "initialization", "unchanged_product_timeouts": True}
    try:
        run(args, result)
    except Exception as error:
        # Do not print server logs, API response bodies, private configuration, tokens or URLs.
        result["passed"] = False
        result["failure_type"] = type(error).__name__
        context = error.__context__
        chain = []
        for _ in range(6):
            if context is None:break
            chain.append({"type": type(context).__name__, "message": str(context) if isinstance(context, RuntimeError) else "fixture operation failed"})
            context = context.__context__
        if chain:result["preceding_failures"] = chain
        result["failure_location"] = [Path(frame.filename).name + ":" + str(frame.lineno) + ":" + frame.name for frame in traceback.extract_tb(error.__traceback__)]
        result["failure"] = str(error) if isinstance(error, RuntimeError) else "fixture operation failed"
        raise SystemExit(1)
    finally:
        args.output.parent.mkdir(parents=True, exist_ok=True)
        args.output.write_text(json.dumps(result, indent=2, sort_keys=True) + "\n")
        print(json.dumps(result, sort_keys=True))


if __name__ == "__main__":
    main()
