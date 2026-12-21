import argparse
import contextlib
import io
import json
import plistlib
import subprocess
import unittest
from pathlib import Path
from unittest.mock import patch

from qr_qualification import configure_fixture, failure_summary, fixture_origin


class PasskeyFixtureTests(unittest.TestCase):
    def test_loopback_only(self):
        self.assertEqual(fixture_origin("https://localhost:8443"), "https://localhost:8443")
        for value in [
            "http://localhost:8443",
            "https://localhost",
            "https://localhost:0",
            "https://localhost:65536",
            "https://localhost:443/",
            "https://localhost:8443?key=secret",
            "https://localhost:443@other.test",
            "https://127.0.0.1:8443",
            "https://other.test:443",
        ]:
            with self.assertRaises(argparse.ArgumentTypeError) as error:
                fixture_origin(value)
            self.assertNotIn(value, str(error.exception))

    def test_bridge_only_sets_test_runner_environment(self):
        origin = "https://localhost:8443"
        for run in [
            {"TestConfigurations": [{"TestTargets": [{"EnvironmentVariables": {"existing": "yes"}}]}]},
            {"Tests": {"TestBundlePath": "Tests", "EnvironmentVariables": {"existing": "yes"}}},
        ]:
            with (
                patch.object(Path, "read_bytes", return_value=plistlib.dumps(run)),
                patch.object(Path, "write_bytes") as write,
            ):
                configure_fixture(Path("run.xctestrun"), origin)
                updated = plistlib.loads(write.call_args.args[0])
                target = updated.get("Tests") or updated["TestConfigurations"][0]["TestTargets"][0]
                self.assertEqual(target["EnvironmentVariables"], {"existing": "yes", "NEPHOS_PASSKEY_FIXTURE": origin})
                self.assertNotIn("UITargetAppEnvironmentVariables", target)


class SafeFailureSummaryTests(unittest.TestCase):
    def test_only_safe_stage_error_and_source_line_are_emitted(self):
        fixture = {
            "testNodes": [
                {
                    "children": [
                        {
                            "nodeType": "Failure Message",
                            "name": (
                                "QREnrollmentUITests.swift:72: QR_STAGE=prepare "
                                "QR_ERROR=url:-1202 secret=must-not-appear token=must-not-appear"
                            ),
                        }
                    ]
                }
            ]
        }
        output = io.StringIO()
        completed = subprocess.CompletedProcess([], 0, stdout=json.dumps(fixture))
        with patch("qr_qualification.subprocess.run", return_value=completed), contextlib.redirect_stdout(output):
            failure_summary(Path("private-result.xcresult"))
        self.assertIn("QREnrollmentUITests.swift:72", output.getvalue())
        self.assertIn("QR_STAGE=prepare QR_ERROR=url:-1202", output.getvalue())
        self.assertNotIn("must-not-appear", output.getvalue())
        self.assertNotIn("private-result", output.getvalue())

    def test_unavailable_or_invalid_diagnostics_do_not_dump_output(self):
        for status, stdout in [(1, "secret"), (0, "secret")]:
            output = io.StringIO()
            result = subprocess.CompletedProcess([], status, stdout=stdout)
            with patch("qr_qualification.subprocess.run", return_value=result), contextlib.redirect_stdout(output):
                failure_summary(Path("private-result.xcresult"))
            self.assertNotIn("secret", output.getvalue())


if __name__ == "__main__":
    unittest.main()
