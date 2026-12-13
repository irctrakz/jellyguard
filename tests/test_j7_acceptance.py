import contextlib
import subprocess
import http.client
import json
import sys
import tempfile
import importlib.util
from pathlib import Path
import unittest
from unittest.mock import MagicMock, Mock, patch

spec = importlib.util.spec_from_file_location("j7", Path(__file__).parent / "j7/acceptance.py")
j7 = importlib.util.module_from_spec(spec)
spec.loader.exec_module(j7)


class Response:
    def __init__(self, parts): self.parts = iter(parts)
    def read(self, _):
        value = next(self.parts)
        if isinstance(value, Exception): raise value
        return value


class AcceptanceAssertions(unittest.TestCase):
    def test_reconnect_denial_cannot_pass_on_success_or_unrelated_auth_failure(self):
        j7.unavailable(502)
        for status in [200, 206, 401, 403, 404, 500]:
            with self.subTest(status=status), self.assertRaises(RuntimeError):
                j7.unavailable(status)

    def test_recovery_isolation_requires_live_clients_active_playback_and_denied_reconnect(self):
        clients, peers = [Mock(), Mock()], [Mock(), Mock()]
        clients[0].open.return_value = MagicMock()
        response = clients[0].open.return_value.__enter__.return_value
        for status in [200, 206, 401, 403, 404, 500, 502]:
            response.status = status
            with self.subTest(status=status), patch.object(j7, "range_bytes", return_value=65536) as active:
                if status == 502:j7.verify_peer_isolation(clients, peers, "/media", b"bytes")
                else:
                    with self.assertRaises(RuntimeError):j7.verify_peer_isolation(clients, peers, "/media", b"bytes")
                active.assert_called_once_with(clients[1], "/media", b"bytes", 0, 65536)
        clients[0].open.side_effect = TimeoutError()
        with patch.object(j7, "range_bytes", return_value=65536):
            j7.verify_peer_isolation(clients, peers, "/media", b"bytes")
        for failure in ["active", "control"]:
            with self.subTest(failure=failure), patch.object(j7, "range_bytes") as active:
                if failure == "active":active.side_effect = RuntimeError("active peer failed")
                else:peers[0].close_idle.side_effect = RuntimeError("client control failed")
                with self.assertRaises(RuntimeError):j7.verify_peer_isolation(clients, peers, "/media", b"bytes")

    def test_readiness_failure_reaps_child_and_cleanup_continues_after_peer_failure(self):
        process = Mock()
        process.wait.side_effect = [subprocess.TimeoutExpired("client", 5), None]
        server, other_peer = Mock(), Mock()
        # Register the server first, exactly as the real fixture does.
        with patch.object(j7.subprocess, "Popen", return_value=process), patch.object(j7.Peer, "reply", side_effect=TimeoutError()):
            with self.assertRaises(TimeoutError):
                with contextlib.ExitStack() as cleanup:
                    cleanup.callback(server.close)
                    cleanup.callback(other_peer.close)
                    j7.Peer("client", "private.conf", "10.77.0.1:8096", cleanup)
        process.stdin.close.assert_called_once()
        process.kill.assert_called_once()
        self.assertEqual(process.wait.call_count, 2)
        process.stdout.close.assert_called_once()
        other_peer.close.assert_called_once()
        server.close.assert_called_once()
        process.reset_mock()
        process.stdin.close.side_effect = OSError("broken control pipe")
        process.wait.side_effect = None
        with self.assertRaises(OSError):
            with contextlib.ExitStack() as cleanup:
                cleanup.callback(server.close)
                cleanup.callback(other_peer.close)
                with patch.object(j7.subprocess, "Popen", return_value=process), patch.object(j7.Peer, "reply", return_value={"proxy": "http://127.0.0.1:1"}):
                    j7.Peer("client", "private.conf", "10.77.0.1:8096", cleanup)
        process.wait.assert_called_once_with(timeout=5)
        process.stdout.close.assert_called_once()
        self.assertEqual(server.close.call_count, 2)
        self.assertEqual(other_peer.close.call_count, 2)

    def test_final_http_drain_keeps_transports_alive_until_host_socket_closes(self):
        calls = []
        peers = [Mock(), Mock()]
        for index, peer in enumerate(peers):
            peer.close_idle.side_effect = lambda index=index: calls.append("idle-" + str(index))
        def bounded_wait(probe, seconds, description):
            self.assertEqual(calls, ["idle-0", "idle-1"])
            self.assertEqual(seconds, 5)
            self.assertFalse(probe())
            self.assertTrue(probe())
        with patch.object(j7, "helper_pid", return_value=42), patch.object(j7, "host_tcp_inodes", side_effect=[{"123"}, set()]), patch.object(j7, "wait_for", side_effect=bounded_wait):
            j7.drain_peer_connections(peers, Mock())
        for peer in peers:peer.close.assert_not_called()
        with patch.object(j7, "helper_pid", return_value=42), patch.object(j7, "wait_for", side_effect=RuntimeError("host still connected")):
            with self.assertRaises(RuntimeError):j7.drain_peer_connections(peers, Mock())

    def test_revocation_requires_truncation_and_counts_incomplete_read_bytes(self):
        j7.interrupted_stream(Response([b"a", b""]), 8192)
        with self.assertRaises(RuntimeError):
            j7.interrupted_stream(Response([b"a" * 4096, b""]), 8192)
        with self.assertRaises(RuntimeError):
            j7.interrupted_stream(Response([http.client.IncompleteRead(b"a" * 4096, 0)]), 8192)
        with self.assertRaises(TimeoutError):
            j7.interrupted_stream(Response([TimeoutError()]), 8192)
        result = j7.interrupted_stream(Response([TimeoutError()]), 8192, host_closed=True)
        self.assertEqual(result["transport_end"], "wireguard_blackhole_after_verified_host_close")
        with self.assertRaises(RuntimeError):
            j7.interrupted_stream(Response([b"a" * 4096, TimeoutError()]), 8192, host_closed=True)

    def test_redirects_resolve_relative_locations_without_changing_virtual_origin(self):
        for location in ["jellyfin/web/index.html", "/jellyfin/web/index.html", "http://10.77.0.1:8096/jellyfin/web/index.html"]:
            self.assertEqual(j7.virtual_redirect(302, location), "/jellyfin/web/index.html")
        for location in ["/web/index.html", "http://127.0.0.1:8096/jellyfin/web/index.html", "//unrelated.invalid/jellyfin/web/index.html"]:
            with self.subTest(location=location), self.assertRaises(RuntimeError):
                j7.virtual_redirect(302, location)
        with self.assertRaises(RuntimeError):
            j7.virtual_redirect(200, "/jellyfin/web/index.html")

    def test_websocket_accept_hash_is_case_sensitive(self):
        key = "dGhlIHNhbXBsZSBub25jZQ=="
        headers = "HTTP/1.1 101 Switching Protocols\r\nSec-WebSocket-Accept: s3pPLMBiTxaQ9kYGzzhZRbK+xOo=\r\n\r\n"
        j7.validate_websocket_headers(headers, key)
        with self.assertRaises(RuntimeError):
            j7.validate_websocket_headers(headers.replace("s3pPLMBi", "s3pplmbi"), key)

    def test_cleanup_failure_cannot_leave_passed_acceptance_evidence(self):
        with tempfile.TemporaryDirectory() as root:
            output = Path(root) / "result.json"
            argv = ["acceptance", "--mode", "native", "--arch", "amd64", "--package", "unused.zip", "--client", "unused", "--commit", "a"*40, "--output", str(output)]
            def fail_after_checks(_, result):
                result["passed"] = True
                raise RuntimeError("owned cleanup failed")
            with patch.object(sys, "argv", argv), patch.object(j7, "run", side_effect=fail_after_checks), patch("builtins.print"):
                with self.assertRaises(SystemExit) as error:
                    j7.main()
            self.assertEqual(error.exception.code, 1)
            self.assertIs(json.loads(output.read_text())["passed"], False)

    def test_stopped_server_pid_cannot_expand_to_unrelated_host_processes(self):
        with patch.object(j7.Path, "glob", side_effect=AssertionError("must not scan")):
            self.assertEqual(j7.children(0), set())


if __name__ == "__main__":
    unittest.main()
