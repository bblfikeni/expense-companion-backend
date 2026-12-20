import os
import runpy
import subprocess
import tempfile
import unittest
from contextlib import nullcontext
from pathlib import Path
from unittest.mock import Mock, patch


ROOT = Path(__file__).resolve().parents[1]
OPS = runpy.run_path(ROOT / "infra" / "companion-ops.py")
OpsError = OPS["OpsError"]
check_settings = OPS["check_settings"]
is_valid_public_origin = OPS["is_valid_public_origin"]


class ProductionSecretTests(unittest.TestCase):
    def test_deploy_reads_the_service_section_and_reports_only_missing_key_names(self):
        config = {"environment": {"RabbitMq__RequiredVirtualHost": "companion"}}
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "secret.json"
            path.write_text(
                '{"Extraction":{"ConnectionStrings":{"ExtractionDb":"fixture-db"},'
                '"RabbitMq":{"ConnectionString":"fixture-broker"}}}'
            )
            secrets = OPS["read_production_secrets"](path)
            check_settings("extraction", config, secrets)
            with self.assertRaisesRegex(OpsError, "Notification:RabbitMq:ConnectionString") as error:
                check_settings("notification", config, secrets)
            self.assertNotIn("fixture-broker", str(error.exception))

    def test_malformed_secret_file_reports_no_values(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "secret.json"
            for content in ('{"Api": "fixture-value"', '{"Api": "fixture-value", "api": {}}'):
                path.write_text(content)
                with self.assertRaisesRegex(OpsError, "COMPANION_SECRETS_FILE") as error:
                    OPS["read_production_secrets"](path)
                self.assertNotIn("fixture-value", str(error.exception))


class RabbitMqProvisioningTests(unittest.TestCase):
    def setUp(self):
        self.configs = {f"companion-{service}": {
            "environment": {"RabbitMq__RequiredVirtualHost": "companion-fixture"},
        } for service in OPS["RABBIT_PROBES"]}
        self.settings = {service: {"rabbitmq": {"connectionstring":
            "host=broker;virtualHost=companion-fixture;username=app;password=fixture=$!"}}
            for service in OPS["RABBIT_PROBES"]}

    def test_matching_service_accounts_are_deduplicated_across_supported_formats(self):
        self.settings["notification"]["rabbitmq"]["connectionstring"] = (
            "amqps://app:fixture%3D%24%21@broker/companion-fixture"
        )
        vhost, users = OPS["configured_rabbitmq_users"](self.configs, self.settings)
        self.assertEqual(vhost, "companion-fixture")
        self.assertEqual(users, {"app": "fixture=$!"})

    def test_rejects_mismatched_vhost_and_conflicting_passwords(self):
        for value in (
            "amqp://app:fixture%3D%24%21@broker/other-vhost",
            "amqp://app:different-value@broker/companion-fixture",
            "amqp://app:%20fixture-value@broker/companion-fixture",
        ):
            self.settings["notification"]["rabbitmq"]["connectionstring"] = value
            with self.assertRaises(OpsError) as error:
                OPS["configured_rabbitmq_users"](self.configs, self.settings)
            self.assertNotIn(value, str(error.exception))

    def test_new_account_password_is_supplied_only_on_stdin(self):
        provision = OPS["provision_rabbitmq"]
        run = Mock(side_effect=["[]", "[]", "", "", "", ""])
        with patch.dict(provision.__globals__, {
            "production_secret_path": Mock(),
            "read_production_secrets": Mock(return_value=self.settings),
            "capture": run,
        }), patch.dict(os.environ, {"DOCKER": "docker"}):
            provision(self.configs, "running-broker", 15)
        commands = [call.args[0] for call in run.call_args_list]
        self.assertEqual(commands[3][-2:], ["add_user", "app"])
        self.assertEqual(run.call_args_list[3].kwargs["stdin"], "fixture=$!\n")
        self.assertEqual(commands[-1][-7:], ["set_permissions", "-p", "companion-fixture", "app", ".*", ".*", ".*"])
        self.assertTrue(all("fixture=$!" not in command for command in commands))

    def test_user_with_permissions_elsewhere_is_rejected_before_any_mutation(self):
        provision = OPS["provision_rabbitmq"]
        run = Mock(side_effect=['[]', '[{"user":"app","tags":[]}]', '[{"vhost":"another-app"}]'])
        with patch.dict(provision.__globals__, {
            "production_secret_path": Mock(),
            "read_production_secrets": Mock(return_value=self.settings),
            "capture": run,
        }), patch.dict(os.environ, {"DOCKER": "docker"}):
            with self.assertRaisesRegex(OpsError, "access outside"):
                provision(self.configs, "running-broker", 15)
        self.assertEqual(run.call_count, 3)


class ReleaseTests(unittest.TestCase):
    def test_candidate_schema_failure_stops_before_rollout(self):
        deploy = OPS["deploy_or_preflight"]
        candidate = {"services": {"companion-api": {"image": "api:release"}}, "networks": {}}
        rollout = Mock()
        with patch.dict(deploy.__globals__, {
            "model": Mock(return_value=candidate),
            "check_deployment_settings": Mock(),
            "frozen_compose": lambda *_: nullcontext(["docker"]),
            "image_id": Mock(return_value="sha256:fixture"),
            "preflight": Mock(side_effect=OpsError("Pending migrations")),
            "rollout": rollout,
        }), patch("subprocess.call", return_value=0), patch.dict(os.environ):
            with self.assertRaisesRegex(OpsError, "Pending migrations"):
                deploy(["docker"], "companion-fixture", ["api"], None, 15, "deploy")
        rollout.assert_not_called()

    def test_failed_rollout_restores_recorded_release_and_keeps_its_new_container_id(self):
        rollout = OPS["rollout"]
        old = {"companion-api": {"container": "before", "model": {"services": {"companion-api": {"image": "old"}}}}}
        restored = {"companion-api": {**old["companion-api"], "container": "restored"}}
        state = {"current": dict(old), "previous": {}}
        restore_release = Mock(return_value=(restored, []))
        with tempfile.TemporaryDirectory() as directory, patch.dict(rollout.__globals__, {
            "snapshot_running": Mock(return_value=old),
            "run_release": Mock(side_effect=OpsError("Unhealthy release")),
            "restore_release": restore_release,
        }):
            path = Path(directory) / "state.json"
            with self.assertRaisesRegex(OpsError, "previous services were restored"):
                rollout([], "companion-fixture", {}, ["api"], path, state, 15, 30)
            saved = OPS["read_state"](path)
        self.assertEqual(restore_release.call_args.args[3], old)
        self.assertEqual(saved["current"], restored)
        self.assertNotIn("recovery", saved)

    def test_rotation_reuses_running_image_and_preserves_the_old_mount_for_recovery(self):
        rotate = OPS["restore_or_rotate"]
        name = "companion-api"
        model = {"services": {name: {"image": "sha256:original", "volumes": [
            {"target": OPS["SECRET_PATH"], "source": "/original/secret.json"},
        ]}}, "networks": {}}
        state = {"current": {name: {"container": "running", "model": model}}, "previous": {}}
        rollout = Mock()
        with patch.dict(rotate.__globals__, {
            "read_state": Mock(return_value=state),
            "model": Mock(return_value=model),
            "check_deployment_settings": Mock(return_value=Path("/next/secret.json")),
            "frozen_compose": lambda *_: nullcontext(["docker"]),
            "running_container": Mock(return_value="running"),
            "preflight": Mock(),
            "rollout": rollout,
        }), patch.dict(os.environ, {"DEPLOY_TIMEOUT": "30"}):
            rotate([], "companion-fixture", ["api"], None, 15, "rotate")
        updated = rollout.call_args.args[2]["services"][name]
        self.assertEqual(updated["image"], "sha256:original")
        self.assertEqual(updated["volumes"][0]["source"], "/next/secret.json")
        self.assertEqual(state["current"][name]["model"]["services"][name]["volumes"][0]["source"],
                         "/original/secret.json")
        self.assertTrue(rollout.call_args.kwargs["recreate"])

    def test_readiness_timeout_preserves_the_last_result_of_each_service(self):
        wait = OPS["wait_for_health"]
        calls = []

        def check(_, service, *_args):
            calls.append(service)
            if service == "api":
                raise OpsError("API fixture check failed")

        clock = Mock()
        clock.monotonic.side_effect = [0, 0, 0, 0, 0, 1]
        with patch.dict(wait.__globals__, {"time": clock, "check_health": check}):
            with self.assertRaisesRegex(OpsError, r"api: API fixture check failed\n  web: OK"):
                wait([], ["api", "web"], {"companion-api": {}, "companion-web": {}}, 1, 1)
        self.assertCountEqual(calls, ["api", "web"])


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
