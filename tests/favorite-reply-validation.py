"""Standalone FAV-B03 regression; imports the real SDK without transport calls."""
import importlib.util
from pathlib import Path
import sys
import unittest

sys.dont_write_bytecode = True
CLIENT_PATH = Path(__file__).resolve().parents[1] / 'tools' / 'dvr-mcp' / 'client.py'
SPEC = importlib.util.spec_from_file_location('favorite_reply_client', CLIENT_PATH)
if SPEC is None or SPEC.loader is None:
    raise RuntimeError('Cannot load real DVR client')
client = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(client)

# Independent contract oracle, including every inherited machine/channel code.
EXPECTED = {
    'source-not-found': frozenset({404}),
    'channel-not-found': frozenset({404}),
    'channel-source-changed': frozenset({409}),
    'channel-version-changed': frozenset({409}),
    'provider-version-changed': frozenset({409}),
    'machine-control-cursor-stale': frozenset({409}),
    'machine-channel-item-too-large': frozenset({422}),
    'machine-control-query-invalid': frozenset({422}),
    'machine-control-target-invalid': frozenset({422}),
    'machine-control-body-invalid': frozenset({422}),
    'machine-actor-required': frozenset({422}),
    'machine-actor-changed': frozenset({409}),
    'machine-actor-revoked': frozenset({403}),
    'machine-control-not-authorized': frozenset({403}),
    'machine-control-read-unavailable': frozenset({409}),
    'machine-command-outcome-unknown': frozenset({503}),
    'machine-operation-failed': frozenset({500}),
    'machine-method-not-allowed': frozenset({405}),
    'machine-route-not-found': frozenset({404}),
    'machine-disabled': frozenset({404}),
    'machine-authentication-required': frozenset({401}),
    'machine-key-unavailable': frozenset({503}),
    'favorite-auth-required': frozenset({401}),
    'favorite-value-invalid': frozenset({422}),
    'favorite-version-invalid': frozenset({422}),
    'favorite-version-conflict': frozenset({409}),
    'favorite-guide-unavailable': frozenset({409}),
    'favorite-guide-not-found': frozenset({404}),
    'machine-favorite-result-too-large': frozenset({422}),
}
TOOLS = ('list_favorites', 'get_favorite', 'set_favorite')
ARGS = {
    'expected_actor_user_id': 'actor',
    'guide_id': 'guide',
    'is_favorite': True,
    'expected_version': 0,
    'limit': 20,
    'cursor': None,
}


class FavoriteReplyValidation(unittest.TestCase):
    def expect_error(self, name, status, dto, expected):
        with self.assertRaises(client.SafeError) as caught:
            client.validate_favorite_reply(name, dict(ARGS), status, dto)
        self.assertEqual(caught.exception.code, expected)
        self.assertEqual(str(caught.exception), expected)

    def test_complete_known_code_status_matrix(self):
        self.assertEqual(client.FAVORITE_PROBLEM_STATUSES, EXPECTED)
        for name in TOOLS:
            for code, allowed in EXPECTED.items():
                for status in range(100, 600):
                    with self.subTest(tool=name, code=code, status=status):
                        self.expect_error(name, status, {'code': code},
                                          code if status in allowed else 'response-invalid')

    def test_unknown_authenticated_code_falls_back(self):
        code = 'future-favorite-backend-error'
        self.assertNotIn(code, EXPECTED)
        self.assertNotIn(code, client.SERVER_CODES)
        for name in TOOLS:
            for status in range(400, 600):
                with self.subTest(tool=name, status=status):
                    self.expect_error(name, status, {'code': code},
                                      'server-operation-failed')

    def test_malformed_error_dtos(self):
        malformed = (
            None, [], 'error', 1, True, {},
            {'Code': 'favorite-version-conflict'},
            {'code': None}, {'code': 1}, {'code': True},
            {'code': []}, {'code': {}},
            {'code': 'favorite-version-conflict', 'detail': 'extra'},
            {'code': 'future-favorite-backend-error', 'detail': 'extra'},
        )
        for name in TOOLS:
            for status in sorted({s for values in EXPECTED.values() for s in values}):
                for index, dto in enumerate(malformed):
                    with self.subTest(tool=name, status=status, malformed=index):
                        self.expect_error(name, status, dto, 'response-invalid')

    def test_status_must_be_exact_int(self):
        for name in TOOLS:
            for status in (None, True, False, '409', 409.0):
                for code in ('favorite-version-conflict', 'future-favorite-backend-error'):
                    with self.subTest(tool=name, status=status, code=code):
                        self.expect_error(name, status, {'code': code}, 'response-invalid')


if __name__ == '__main__':
    unittest.main()
