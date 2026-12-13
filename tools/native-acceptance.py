"""Native J8 candidate checks. Does not produce release pins or claim Jellyfin playback."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import platform
import subprocess
import shutil
import tempfile

ROOT = Path(__file__).resolve().parents[1]
DARWIN_STDOUT_CASES = ("zero-bytes", "after-lf", "partial-frame", "timeout")


def check_darwin_stdout(source, work):
    """Test an isolated source copy; retain vet and immutable production pins."""
    fixture = ROOT / "tests/native-helper-pipes/stdout_darwin_test.go"
    with tempfile.TemporaryDirectory(prefix="darwin-stdout-", dir=work) as temporary:
        sandbox = Path(temporary) / "helper"
        shutil.copytree(source, sandbox, ignore=shutil.ignore_patterns(".git"))
        target = sandbox / "internal/helperwire/j8_stdout_darwin_test.go"
        shutil.copyfile(fixture, target)
        try:
            output = subprocess.check_output(["go", "test", "-json", "-count=1", "-timeout", "90s",
                "-run", "^TestJ8DarwinStdoutPipes$", "./internal/helperwire"], cwd=sandbox, text=True)
        except subprocess.CalledProcessError as error:
            print(error.output, end="")
            raise
        print(output, end="")
        events = [json.loads(line) for line in output.splitlines() if line.strip()]
        passed = {e.get("Test") for e in events if e.get("Action") == "pass"}
        expected = {"TestJ8DarwinStdoutPipes/" + mode for mode in DARWIN_STDOUT_CASES}
        if not expected <= passed or "TestJ8DarwinStdoutPipes" not in passed:
            raise RuntimeError("macOS real stdout cases missing, skipped or not passed")
    if subprocess.check_output(["git", "status", "--porcelain"], cwd=source, text=True).strip():
        raise RuntimeError("stdout tests modified the pinned helper checkout")
    return {"passed": True, "cases": list(DARWIN_STDOUT_CASES),
            "testSha256": hashlib.sha256(fixture.read_bytes()).hexdigest()}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--platform", required=True)
    parser.add_argument("--helper-source", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    pins = json.loads(Path("packaging/helper-release.json").read_text())
    result = {"passed": False, "platform": args.platform, "releaseAcceptance": False,
              "jellyfinPlaybackAcceptance": False, "unchangedTimeouts": True,
              "pluginCommit": os.environ.get("GITHUB_SHA"), "helperCommit": pins["sourceCommit"]}
    def run(*command, cwd=None):
        subprocess.run(command, cwd=cwd, check=True)
    try:
        target = {"Linux": "linux", "Windows": "windows", "Darwin": "darwin"}[platform.system()]
        arch = {"x86_64": "amd64", "AMD64": "amd64", "aarch64": "arm64", "arm64": "arm64"}[platform.machine()]
        if target + "-" + arch != args.platform:raise RuntimeError("native runner target mismatch")
        actual = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=args.helper_source, text=True).strip()
        if actual != result["helperCommit"]:raise RuntimeError("helper source commit mismatch")
        if subprocess.check_output(["git", "status", "--porcelain"], cwd=args.helper_source, text=True).strip():
            raise RuntimeError("helper source must be clean")
        os.environ["CGO_ENABLED"] = "0"
        if subprocess.check_output(["go", "env", "GOOS"], text=True).strip() != target or subprocess.check_output(["go", "env", "GOARCH"], text=True).strip() != arch:
            raise RuntimeError("Go cross compilation is not native acceptance")
        work = Path(os.environ["RUNNER_TEMP"]) / "j8-native"
        work.mkdir(exist_ok=True)
        suffix = ".exe" if target == "windows" else ""
        helper = work / ("wgslirp-helper" + suffix)
        client = work / ("wireguard-client" + suffix)
        run("go", "test", "-count=1", "-timeout", "90s", "./cmd/wgslirp-helper", "./internal/helperwire", cwd=args.helper_source)
        if target == "darwin":
            result["darwinStdoutCancellation"] = {"passed": False}
            result["darwinStdoutCancellation"] = check_darwin_stdout(args.helper_source, work)
        result["nativeGoHelperAndPipeTests"] = True
        run("go", "build", "-buildvcs=true", "-trimpath", "-ldflags", "-s -w -X main.version=" + pins["binaryVersion"], "-o", str(helper), "./cmd/wgslirp-helper", cwd=args.helper_source)
        result["helperSha256"] = hashlib.sha256(helper.read_bytes()).hexdigest()
        run("go", "test", "-mod=readonly", "-count=1", "-timeout", "90s", "./...", cwd="tests/WireGuard.Client.Check")
        run("go", "build", "-mod=readonly", "-o", str(client), ".", cwd="tests/WireGuard.Client.Check")
        run("dotnet", "run", "--no-build", "-c", "Release", "--project", "tests/Wgslirp.Protocol.Checks", "--", "--candidate-helper", str(helper), "--wireguard-client", str(client))
        result["nativeLifecyclePolicyAndEncryptedForwarding"] = True
        run("dotnet", "run", "--no-build", "-c", "Release", "--project", "tests/Wgslirp.Admin.Checks", "--", "--helper", str(helper))
        result["nativeAdministratorApi"] = True
        result["passed"] = True
    finally:
        args.output.parent.mkdir(parents=True, exist_ok=True)
        args.output.write_text(json.dumps(result, indent=2, sort_keys=True) + "\n")
        print(json.dumps(result, sort_keys=True))


if __name__ == "__main__":main()
