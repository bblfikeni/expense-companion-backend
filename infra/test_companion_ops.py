import os
import runpy
import subprocess
import unittest
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
OPS = runpy.run_path(ROOT / "infra" / "companion-ops.py")
OpsError = OPS["OpsError"]
check_settings = OPS["check_settings"]
is_valid_public_origin = OPS["is_valid_public_origin"]


class PublicOriginTests(unittest.TestCase):
    def test_deployment_accepts_valid_https_origin(self):
        check_settings(
            "web",
            {
                "build": {
                    "args": {
                        "VITE_COMPANION_API_URL": "https://api.example.test",
                        "VITE_PUBLIC_ORIGIN": "https://example.test",
                    }
                }
            },
        )

    def test_deployment_rejects_missing_or_malformed_origin(self):
        for origin in (
            "",
            "http://example.test",
            "https://user@example.test",
            "https://example.test/path",
            "https://example.test/path/..",
            "https://example.test\\path",
            "https://example.test?x=1",
            "https://example.test?",
            "https://example.test#fragment",
            "https://example.test#",
            "https://@example.test",
        ):
            with self.subTest(origin=origin):
                with self.assertRaises(OpsError):
                    check_settings(
                        "web",
                        {
                            "build": {
                                "args": {
                                    "VITE_COMPANION_API_URL": "https://api.example.test",
                                    "VITE_PUBLIC_ORIGIN": origin,
                                }
                            }
                        },
                    )

    def test_build_boundary_validator_accepts_and_rejects_origin_values(self):
        script = ROOT / "web" / "scripts" / "validate-public-origin.mjs"
        for origin, expected in (
            ("https://example.test", 0),
            ("https://example.test/", 0),
            ("", 1),
            ("http://example.test", 1),
            ("https://user@example.test", 1),
            ("https://example.test/path", 1),
            ("https://example.test/path/..", 1),
            ("https://example.test\\path", 1),
            ("https://example.test?x=1", 1),
            ("https://example.test?", 1),
            ("https://example.test#fragment", 1),
            ("https://example.test#", 1),
            ("https://@example.test", 1),
        ):
            with self.subTest(origin=origin):
                environment = {**os.environ, "VITE_PUBLIC_ORIGIN": origin}
                result = subprocess.run(
                    ["node", str(script)], capture_output=True, text=True, env=environment, check=False
                )
                self.assertEqual(result.returncode, expected, result.stderr)

    def test_deployment_origin_parser_rejects_malformed_authorities(self):
        for origin in ("https://example.test:bad", "https://bad host", "https://999.999.999.999"):
            with self.subTest(origin=origin):
                self.assertFalse(is_valid_public_origin(origin))


if __name__ == "__main__":
    unittest.main()