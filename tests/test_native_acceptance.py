import importlib.util
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

spec = importlib.util.spec_from_file_location("native_acceptance", Path(__file__).parents[1] / "tools/native-acceptance.py")
native = importlib.util.module_from_spec(spec)
spec.loader.exec_module(native)


class NativePipeEvidenceChecks(unittest.TestCase):
    def source(self, root):
        source = Path(root) / "source"
        (source / "internal/helperwire").mkdir(parents=True)
        (source / "internal/helperwire/output.go").write_text("original pinned implementation")
        (source / ".git").mkdir()
        (source / ".git/private-metadata").write_text("must not be copied")
        return source

    def events(self, omit=None, skip=None):
        rows = [{"Action": "pass", "Test": "TestJ8DarwinStdoutPipes"}]
        for mode in native.DARWIN_STDOUT_CASES:
            if mode == omit:continue
            rows.append({"Action": "skip" if mode == skip else "pass", "Test": "TestJ8DarwinStdoutPipes/" + mode})
        return "\n".join(json.dumps(row) for row in rows) + "\n"

    def test_native_gate_requires_every_real_pipe_case_not_just_go_exit_success(self):
        for omitted in ["zero-bytes", "after-lf", "partial-frame", "timeout"]:
            for failure in ["omit", "skip"]:
                with self.subTest(case=omitted, failure=failure), tempfile.TemporaryDirectory() as root:
                    path = Path(root)
                    source = self.source(root)
                    output = self.events(omit=omitted) if failure == "omit" else self.events(skip=omitted)
                    with patch.object(native.subprocess, "check_output", return_value=output), patch("builtins.print"):
                        with self.assertRaisesRegex(RuntimeError, "missing, skipped"):
                            native.check_darwin_stdout(source, path)
        with tempfile.TemporaryDirectory() as root, patch.object(native.subprocess, "check_output", return_value=""), patch("builtins.print"):
            with self.assertRaises(RuntimeError):native.check_darwin_stdout(self.source(root), Path(root))

    def test_isolated_copy_preserves_sources_vet_and_records_real_test_identity(self):
        with tempfile.TemporaryDirectory() as root:
            path = Path(root)
            source = self.source(root)
            def command(args, **kwargs):
                if args[0] == "git":return ""
                sandbox = Path(kwargs["cwd"])
                target = sandbox / "internal/helperwire/j8_stdout_darwin_test.go"
                self.assertTrue(target.is_file())
                self.assertFalse((source / "internal/helperwire/j8_stdout_darwin_test.go").exists())
                self.assertEqual((sandbox / "internal/helperwire/output.go").read_text(), "original pinned implementation")
                self.assertFalse((sandbox / ".git").exists())
                self.assertNotIn("-vet=off", args)
                self.assertEqual(args[args.index("-timeout")+1], "90s")
                return self.events()
            with patch.object(native.subprocess, "check_output", side_effect=command), patch("builtins.print"):
                result = native.check_darwin_stdout(source, path)
            self.assertTrue(result["passed"])
            self.assertFalse(list(path.glob("darwin-stdout-*")))
            self.assertEqual(set(result["cases"]), set(native.DARWIN_STDOUT_CASES))
            self.assertEqual(len(result["testSha256"]), 64)
            with patch.object(native.subprocess, "check_output", side_effect=[self.events(), " M production.go"]), patch("builtins.print"):
                with self.assertRaisesRegex(RuntimeError, "modified"):
                    native.check_darwin_stdout(source, path)


if __name__ == "__main__":unittest.main()
