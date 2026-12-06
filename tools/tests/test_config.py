"""Тесты парсинга ctl.toml, путей и переменных окружения."""

from __future__ import annotations

import unittest
from pathlib import Path

import support  # noqa: F401 - добавляет tools/ в sys.path

from v2rayn_ctl.config import load_config
from v2rayn_ctl.errors import ConfigError


class ConfigTests(unittest.TestCase):
    def setUp(self) -> None:
        self.env = support.TempEnvironment()

    def tearDown(self) -> None:
        self.env.cleanup()

    def test_defaults_without_config_file(self) -> None:
        config = load_config(env=self.env.env())

        self.assertEqual(config.source, "defaults")
        self.assertFalse(config.path.exists())
        expected_state = self.env.root / "xdg-state" / "v2rayN-Liberty"
        self.assertEqual(config.state_dir, expected_state)
        self.assertEqual(config.descriptor, expected_state / "control.json")
        self.assertEqual(config.token_file, expected_state / "ctl.token")
        self.assertEqual(config.health_url, "https://api.ipify.org")
        self.assertEqual(config.health_timeout_s, 5.0)
        self.assertEqual(config.test_timeout_s, 300)
        self.assertEqual(config.snapshot_keep, 10)

    def test_file_overrides_are_resolved_relative_to_config(self) -> None:
        self.env.write_config_toml(
            """
[control]
state_dir = "runtime"
descriptor = "runtime/endpoint.json"
token_file = "runtime/token"

[health]
url = "https://example.org/ping"
timeout_s = 2.5

[transport]
request_timeout_s = 1.5
test_timeout_s = 60

[snapshot]
keep = 3
"""
        )
        config = load_config(self.env.config_path, env=self.env.env())

        self.assertEqual(config.source, "file")
        self.assertEqual(config.state_dir, (self.env.config_dir / "runtime").resolve())
        self.assertEqual(config.descriptor, (self.env.config_dir / "runtime" / "endpoint.json").resolve())
        self.assertEqual(config.token_file, (self.env.config_dir / "runtime" / "token").resolve())
        self.assertEqual(config.health_url, "https://example.org/ping")
        self.assertEqual(config.health_timeout_s, 2.5)
        self.assertEqual(config.request_timeout_s, 1.5)
        self.assertEqual(config.test_timeout_s, 60)
        self.assertEqual(config.snapshot_keep, 3)

    def test_env_state_dir_wins_over_file(self) -> None:
        self.env.write_config_toml("[control]\nstate_dir = \"from-file\"\n")
        env = self.env.env(V2RAYN_LIBERTY_STATE_DIR=str(self.env.state_dir))

        config = load_config(self.env.config_path, env=env)

        self.assertEqual(config.state_dir, self.env.state_dir.resolve())
        # Производные пути по умолчанию строятся от итогового state_dir.
        self.assertEqual(config.descriptor, self.env.state_dir.resolve() / "control.json")

    def test_env_health_url_wins_over_file(self) -> None:
        self.env.write_config_toml("[health]\nurl = \"https://from-file.example/\"\n")
        env = self.env.env(V2RAYN_CTL_HEALTH_URL="http://127.0.0.1:9/ping")

        config = load_config(self.env.config_path, env=env)

        self.assertEqual(config.health_url, "http://127.0.0.1:9/ping")

    def test_env_config_path_is_used_when_argument_missing(self) -> None:
        self.env.write_config_toml("[snapshot]\nkeep = 7\n")
        env = self.env.env(V2RAYN_CTL_CONFIG=str(self.env.config_path))

        config = load_config(env=env)

        self.assertEqual(config.snapshot_keep, 7)
        self.assertEqual(config.path, self.env.config_path.resolve())

    def test_broken_toml_is_config_error(self) -> None:
        self.env.write_config_toml("this is [not valid toml")

        with self.assertRaises(ConfigError) as caught:
            load_config(self.env.config_path, env=self.env.env())
        self.assertEqual(caught.exception.exit_code, 1)

    def test_wrong_type_is_config_error(self) -> None:
        self.env.write_config_toml("[transport]\ntest_timeout_s = \"soon\"\n")

        with self.assertRaises(ConfigError):
            load_config(self.env.config_path, env=self.env.env())

    def test_out_of_range_timeout_is_config_error(self) -> None:
        self.env.write_config_toml("[health]\ntimeout_s = 900\n")

        with self.assertRaises(ConfigError):
            load_config(self.env.config_path, env=self.env.env())

    def test_missing_explicit_config_is_config_error(self) -> None:
        missing = self.env.root / "nope.toml"

        with self.assertRaises(ConfigError):
            load_config(missing, env=self.env.env())

    def test_invalid_health_url_is_config_error(self) -> None:
        self.env.write_config_toml("[health]\nurl = \"ftp://example.org/\"\n")

        with self.assertRaises(ConfigError):
            load_config(self.env.config_path, env=self.env.env())

    def test_public_dict_has_no_token_value(self) -> None:
        config = load_config(env=self.env.env())

        public = config.public_dict()

        self.assertIn("token_file", public)
        self.assertEqual(public["token_file"], str(config.token_file))
        self.assertNotIn("token", public)


if __name__ == "__main__":
    unittest.main()
