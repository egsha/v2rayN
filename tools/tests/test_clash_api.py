"""G-13: адрес и секрет Clash API из дескриптора (а не из кода) + внятные ошибки.

Проверяется то, что раньше было дырой: порт Clash API динамический (`AppManager.StatePort2`),
а `secret` отсутствовал вовсе. Теперь адрес/секрет публикуются в `clash-api.json` (0600), клиент
перечитывает файл (ядро перезапустилось → порт сменился), а «нет файла / pid мёртв / секрет неверный»
дают типизированные коды, а не тихий 401.
"""

from __future__ import annotations

import json
import os
import time
import unittest
import urllib.error
import urllib.request

import support

from v2rayn_ctl.clash_api import ClashApiLocator
from v2rayn_ctl.errors import (
    ClashApiUnavailable,
    ClashDescriptorInsecure,
    ClashDescriptorInvalid,
    ClashDescriptorMissing,
    ClashDescriptorStale,
    ClashSecretMissing,
    ClashUnauthorized,
)
from v2rayn_ctl.transport import ClashApiClient, ClashApiUnauthorized

SECRET = "S" * 43
OTHER_SECRET = "T" * 43


class ClashLocatorTests(unittest.TestCase):
    """Дескриптор — основной источник; status — только запасной адрес."""

    def setUp(self) -> None:
        self.env = support.TempEnvironment()
        self.config = self.env.make_config()

    def tearDown(self) -> None:
        self.env.cleanup()

    def test_descriptor_is_primary_source_and_hides_secret(self) -> None:
        self.env.write_clash_descriptor(port=10813, secret=SECRET)

        endpoint = ClashApiLocator(self.config).resolve()

        self.assertEqual(endpoint.source, "descriptor")
        self.assertEqual(endpoint.port, 10813)
        self.assertEqual(endpoint.secret, SECRET)
        self.assertEqual(endpoint.base_url, "http://127.0.0.1:10813")
        self.assertEqual(endpoint.pid, os.getpid())
        self.assertIn("started_at", endpoint.public_dict())
        # Секрет не должен попадать в публичное представление (его печатает --json).
        self.assertNotIn(SECRET, json.dumps(endpoint.public_dict()))
        self.assertTrue(endpoint.public_dict()["secret_present"])

    def test_missing_descriptor_has_clear_code(self) -> None:
        with self.assertRaises(ClashDescriptorMissing) as ctx:
            ClashApiLocator(self.config).resolve()

        self.assertEqual(ctx.exception.code, "clash_descriptor_missing")
        self.assertEqual(ctx.exception.exit_code, 9)
        self.assertIn("clash-api.json", ctx.exception.message)

    def test_stale_pid_is_reported_as_stale(self) -> None:
        self.env.write_clash_descriptor(port=10813, secret=SECRET, pid=999_999)

        with self.assertRaises(ClashDescriptorStale) as ctx:
            ClashApiLocator(self.config).resolve()

        self.assertEqual(ctx.exception.code, "clash_descriptor_stale")
        self.assertIn("999999", ctx.exception.message)

    def test_world_readable_descriptor_is_refused(self) -> None:
        self.env.write_clash_descriptor(port=10813, secret=SECRET, mode=0o644)

        with self.assertRaises(ClashDescriptorInsecure) as ctx:
            ClashApiLocator(self.config).resolve()

        self.assertEqual(ctx.exception.code, "clash_descriptor_insecure")
        self.assertIn("chmod 600", ctx.exception.message)

    def test_missing_or_short_secret_is_its_own_error(self) -> None:
        self.env.write_clash_descriptor(port=10813, secret=None)
        with self.assertRaises(ClashSecretMissing) as ctx:
            ClashApiLocator(self.config).resolve()
        self.assertEqual(ctx.exception.code, "clash_secret_missing")

        self.env.write_clash_descriptor(port=10813, secret="short")
        with self.assertRaises(ClashSecretMissing):
            ClashApiLocator(self.config).resolve()

    def test_non_loopback_host_is_refused(self) -> None:
        self.env.write_clash_descriptor(port=10813, secret=SECRET, host="0.0.0.0")

        with self.assertRaises(ClashDescriptorInsecure) as ctx:
            ClashApiLocator(self.config).resolve()

        self.assertEqual(ctx.exception.code, "clash_descriptor_unsafe")

    def test_corrupt_descriptor_is_invalid_not_missing(self) -> None:
        self.env.write_clash_descriptor(raw="{not json")

        with self.assertRaises(ClashDescriptorInvalid):
            ClashApiLocator(self.config).resolve()

    def test_invalid_port_is_reported(self) -> None:
        self.env.write_clash_descriptor(port=0, secret=SECRET)

        with self.assertRaises(ClashDescriptorInvalid):
            ClashApiLocator(self.config).resolve()

    def test_locator_rereads_descriptor_after_core_restart(self) -> None:
        self.env.write_clash_descriptor(port=10813, secret=SECRET)
        locator = ClashApiLocator(self.config)
        self.assertEqual(locator.resolve().port, 10813)

        # Ядро перезапустилось: приложение переписало дескриптор (другой порт и секрет).
        time.sleep(0.01)
        self.env.write_clash_descriptor(port=10814, secret=OTHER_SECRET)

        endpoint = locator.resolve()
        self.assertEqual(endpoint.port, 10814)
        self.assertEqual(endpoint.secret, OTHER_SECRET)

    def test_status_is_used_only_as_address_fallback(self) -> None:
        status = {"clash_api": {"host": "127.0.0.1", "port": 10815, "secret_present": False}}

        endpoint = ClashApiLocator(self.config, status_reader=lambda: status).resolve()

        self.assertEqual(endpoint.source, "status")
        self.assertEqual(endpoint.port, 10815)
        self.assertIsNone(endpoint.secret)

    def test_status_fallback_refuses_when_secret_lives_in_descriptor(self) -> None:
        status = {"clash_api": {"host": "127.0.0.1", "port": 10815, "secret_present": True}}

        with self.assertRaises(ClashDescriptorMissing) as ctx:
            ClashApiLocator(self.config, status_reader=lambda: status).resolve()

        # Ошибка объясняет, где искать секрет, вместо тихого 401 от Clash API.
        self.assertIn("секрет", ctx.exception.message)
        self.assertIn("clash-api.json", ctx.exception.message)

    def test_missing_descriptor_and_unreachable_status_names_both(self) -> None:
        def broken_status() -> dict:
            raise ConnectionError("нет control.json: приложение не запущено")

        with self.assertRaises(ClashDescriptorMissing) as ctx:
            ClashApiLocator(self.config, status_reader=broken_status).resolve()

        self.assertIn("control-эндпоинт недоступен", ctx.exception.message)
        self.assertIn("приложение не запущено", ctx.exception.message)


class ClashClientSecretTests(unittest.TestCase):
    """Клиент обязан присылать секрет и перечитывать дескриптор при смене порта."""

    def setUp(self) -> None:
        self.env = support.TempEnvironment()
        self.config = self.env.make_config()

    def tearDown(self) -> None:
        self.env.cleanup()

    def test_client_sends_bearer_secret_from_descriptor(self) -> None:
        server = support.FakeClashApiServer(secret=SECRET)
        try:
            self.env.write_clash_descriptor(port=server.port, secret=SECRET)
            client = ClashApiClient(locator=ClashApiLocator(self.config))

            proxies = client.proxies()
        finally:
            server.close()

        self.assertIn("proxy", proxies)
        self.assertEqual(server.requests[0]["authorization"], f"Bearer {SECRET}")
        # Секрет идёт заголовком, а не в query-string (иначе попал бы в логи прокси/историю).
        self.assertNotIn(SECRET, server.requests[0]["path"])

    def test_wrong_secret_is_unauthorized_not_generic_error(self) -> None:
        server = support.FakeClashApiServer(secret=SECRET)
        try:
            self.env.write_clash_descriptor(port=server.port, secret=OTHER_SECRET)
            client = ClashApiClient(locator=ClashApiLocator(self.config))

            with self.assertRaises(ClashApiUnauthorized) as ctx:
                client.proxies()
        finally:
            server.close()

        self.assertIn("отверг секрет", str(ctx.exception))
        self.assertIn("перезапустите ядро", str(ctx.exception))

    def test_client_rereads_descriptor_when_port_changes(self) -> None:
        first = support.FakeClashApiServer(secret=SECRET)
        second = support.FakeClashApiServer(secret=SECRET)
        try:
            self.env.write_clash_descriptor(port=first.port, secret=SECRET)
            client = ClashApiClient(locator=ClashApiLocator(self.config))
            client.proxies()

            # Ядро перезапустилось на другой порт — файл обновился, клиент обязан это увидеть.
            time.sleep(0.01)
            self.env.write_clash_descriptor(port=second.port, secret=SECRET)
            client.proxies()
        finally:
            first.close()
            second.close()

        self.assertEqual(len(first.requests), 1)
        self.assertEqual(len(second.requests), 1)

    def test_client_retries_once_after_transport_failure(self) -> None:
        """Порт сменился между запросами: первый провалился, дескриптор перечитан, второй прошёл."""
        server = support.FakeClashApiServer(secret=SECRET)
        env = self.env

        class FlakyOpener:
            def __init__(self) -> None:
                self.calls = 0

            def __call__(self, request, timeout=None):  # noqa: ANN001 - подпись urlopen
                self.calls += 1
                if self.calls == 1:
                    # Имитация рестарта ядра: дескриптор ещё указывал на мёртвый порт.
                    env.write_clash_descriptor(port=server.port, secret=SECRET)
                    raise urllib.error.URLError("connection refused (simulated restart)")
                return urllib.request.urlopen(request, timeout=timeout)

        try:
            self.env.write_clash_descriptor(port=9, secret=SECRET)
            opener = FlakyOpener()
            client = ClashApiClient(locator=ClashApiLocator(self.config), opener=opener)

            proxies = client.proxies()
        finally:
            server.close()

        self.assertIn("proxy", proxies)
        self.assertEqual(opener.calls, 2)

    def test_closed_port_is_unreachable_with_hint(self) -> None:
        server = support.FakeClashApiServer(secret=SECRET)
        port = server.port
        server.close()
        self.env.write_clash_descriptor(port=port, secret=SECRET)

        client = ClashApiClient(locator=ClashApiLocator(self.config))
        with self.assertRaises(Exception) as ctx:  # ClashApiUnreachable
            client.proxies()

        self.assertIn("недоступен", str(ctx.exception))
        self.assertIn("clash-api.json", str(ctx.exception))

    def test_secret_is_never_written_to_public_endpoint_dict(self) -> None:
        self.env.write_clash_descriptor(port=10813, secret=SECRET)
        endpoint = ClashApiLocator(self.config).resolve()

        self.assertNotIn(SECRET, json.dumps(endpoint.public_dict(), ensure_ascii=False))
        self.assertIn(SECRET, json.dumps(endpoint.client_info()))  # только для фабрики клиента


class ClashErrorContractTests(unittest.TestCase):
    """Коды возврата — часть контракта: 9 и различимые error.code."""

    def test_exit_code_and_codes_are_stable(self) -> None:
        self.assertEqual(ClashApiUnavailable.exit_code, 9)
        self.assertEqual(ClashDescriptorMissing.code, "clash_descriptor_missing")
        self.assertEqual(ClashDescriptorStale.code, "clash_descriptor_stale")
        self.assertEqual(ClashDescriptorInsecure.code, "clash_descriptor_insecure")
        self.assertEqual(ClashDescriptorInvalid.code, "clash_descriptor_invalid")
        self.assertEqual(ClashSecretMissing.code, "clash_secret_missing")
        self.assertEqual(ClashUnauthorized.code, "clash_unauthorized")
        for error in (ClashDescriptorMissing, ClashDescriptorStale, ClashSecretMissing, ClashUnauthorized):
            self.assertTrue(issubclass(error, ClashApiUnavailable))


if __name__ == "__main__":
    unittest.main()
