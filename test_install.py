import contextlib
import io
import subprocess
import unittest
from unittest import mock

import install


class RestartTests(unittest.TestCase):
    def test_successful_install_restarts_service_through_stable_shim(self):
        with mock.patch.object(install.sys, 'argv', ['install.py']), \
             mock.patch.object(install, 'load_state', return_value={}), \
             mock.patch.object(install, 'restore_winget_link'), \
             mock.patch.object(install, 'install_stable', return_value=True), \
             mock.patch.object(install, 'install_desktop'), \
             mock.patch.object(install.subprocess, 'run') as run, \
             contextlib.redirect_stdout(io.StringIO()):
            run.return_value.returncode = 0
            self.assertEqual(install.main(), 0)
        run.assert_called_once_with([str(install.stable_exe()), 'service', 'restart'], check=False, timeout=30)

    def test_failed_install_does_not_restart_service(self):
        with mock.patch.object(install.sys, 'argv', ['install.py']), \
             mock.patch.object(install, 'load_state', return_value={}), \
             mock.patch.object(install, 'restore_winget_link'), \
             mock.patch.object(install, 'install_stable', return_value=False), \
             mock.patch.object(install.subprocess, 'run') as run:
            self.assertEqual(install.main(), 1)
        run.assert_not_called()

    def test_restart_failure_warns_and_requires_manual_action(self):
        stderr = io.StringIO()
        with mock.patch.object(install.subprocess, 'run', side_effect=subprocess.TimeoutExpired('opencode', 30)), \
             contextlib.redirect_stderr(stderr):
            install.restart_service()
        self.assertIn('opencode service restart', stderr.getvalue())

    def test_nonzero_restart_reports_manual_recovery(self):
        stderr = io.StringIO()
        with mock.patch.object(install.subprocess, 'run') as run, contextlib.redirect_stderr(stderr):
            run.return_value.returncode = 1
            install.restart_service()
        self.assertIn('opencode service restart', stderr.getvalue())

    def test_uninstall_does_not_restart_service(self):
        with mock.patch.object(install.sys, 'argv', ['install.py', '--uninstall']), \
             mock.patch.object(install, 'load_state', return_value={}), \
             mock.patch.object(install, 'uninstall_stable_path'), \
             mock.patch.object(install, 'restore_winget_link'), \
             mock.patch.object(install, 'uninstall_desktop'), \
             mock.patch.object(install, 'remove_stable_files'), \
             mock.patch.object(install.subprocess, 'run') as run, \
             contextlib.redirect_stdout(io.StringIO()):
            self.assertEqual(install.main(), 0)
        run.assert_not_called()


if __name__ == '__main__':
    unittest.main()
