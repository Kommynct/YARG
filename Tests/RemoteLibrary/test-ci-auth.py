#!/usr/bin/env python3
"""Exercise secret scope and file permissions using synthetic cookie values."""
import importlib.util
import pathlib
import stat
import tempfile
import unittest

spec = importlib.util.spec_from_file_location('ci_auth', pathlib.Path(__file__).with_name('prepare-ci-auth.py'))
auth = importlib.util.module_from_spec(spec)
spec.loader.exec_module(auth)


class AuthenticationTests(unittest.TestCase):
    def test_scope_and_private_permissions(self):
        with tempfile.TemporaryDirectory() as folder:
            target = pathlib.Path(folder) / 'cookies.txt'
            value = '# Netscape HTTP Cookie File\r\n#HttpOnly_.youtube.com\tTRUE\t/\tTRUE\t0\tTEST\tsynthetic\r\n'
            self.assertTrue(auth.write_cookies(value, target))
            self.assertEqual(stat.S_IMODE(target.stat().st_mode), 0o600)
            self.assertNotIn('\r', target.read_text())
            with self.assertRaises(FileExistsError):
                auth.write_cookies(value, target)

    def test_absent_or_invalid_secret_is_never_written(self):
        with tempfile.TemporaryDirectory() as folder:
            target = pathlib.Path(folder) / 'cookies.txt'
            self.assertFalse(auth.write_cookies('', target))
            for value in ('not Netscape', '# Netscape HTTP Cookie File\n',
                          '# Netscape HTTP Cookie File\n.google.com\tTRUE\t/\tTRUE\t0\tTEST\tsynthetic',
                          '# Netscape HTTP Cookie File\n.youtube.com\tTRUE\t/\tTRUE\t0\tTEST',
                          '# Netscape HTTP Cookie File\n.youtube.com.attacker.test\tTRUE\t/\tTRUE\t0\tTEST\tsynthetic'):
                with self.subTest(value=value), self.assertRaises(ValueError):
                    auth.write_cookies(value, target)
                self.assertFalse(target.exists())


if __name__ == '__main__':
    unittest.main()
