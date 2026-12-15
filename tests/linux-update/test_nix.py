"""Cover NixOS ownership, selector scope and whole-profile generation changes."""
import importlib.util
import io
import json
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[1]
SOURCE = ROOT / 'installer.py'
if not SOURCE.exists():
    SOURCE = ROOT.parent / 'src/Everywhere.Linux/Update/linux-update.py'
spec = importlib.util.spec_from_file_location('installer_nix', SOURCE)
u = importlib.util.module_from_spec(spec)
spec.loader.exec_module(u)


@unittest.skipUnless(os.name == 'posix', 'Nix profile links require POSIX')
class NixTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.home = Path(temporary.name)
        self.profile = self.home / 'state/nix/profiles/profile'
        self.profile.parent.mkdir(parents=True)
        self.output = io.StringIO()
        for mock in (
            patch.dict(os.environ, HOME=str(self.home), XDG_STATE_HOME=str(self.home / 'state')),
            patch.object(u, 'NIX_PROFILES', self.home / 'nix/var/nix/profiles'),
            patch.object(u, 'NIXOS_CURRENT_SYSTEM', self.home / 'run/current-system'),
            patch.object(u.platform, 'system', return_value='Linux'),
            patch.object(u.platform, 'machine', return_value='x86_64'),
            patch.object(u, 'distro_info', return_value={'ID': 'nixos'}),
            patch.object(u.shutil, 'which', return_value='/bin/nix'),
            patch.object(u, 'UI', u.TerminalUI(self.output)),
        ):
            mock.start()
            self.addCleanup(mock.stop)
        transaction = patch.object(u, 'execute')
        self.execute = transaction.start()
        self.addCleanup(transaction.stop)

    def generation(self, number, version):
        directory = self.home / ('%s-generation-%s' % (self.profile.name, number))
        directory.mkdir()
        elements = {'other': {'storePaths': ['/nix/store/other']}}
        if version:
            output = '/nix/store/' + 'a' * 32 + '-everywhere-bin-' + version
            elements['mirror'] = {'storePaths': [output], 'originalUrl': u.NIX_FLAKE}
        (directory / 'manifest.json').write_text(json.dumps({'elements': elements}))
        link = self.profile.with_name('%s-%d-link' % (self.profile.name, number))
        link.symlink_to(directory)
        self.profile.unlink(missing_ok=True)
        self.profile.symlink_to(link.name)

    def test_profile_install_runs_the_selected_flake_without_sudo(self):
        u.main(['install', '--no-installer-update', '--nix-mode', 'profile', '--channel', 'canary'])
        self.execute.assert_called_once_with(
            u.NIX + ['profile', 'add', 'github:pasical/Everywhere-mirror#everywhere-canary'], False)

    def test_declarative_install_only_explains_the_selected_configuration(self):
        for mode, setting in [('nixos', 'environment.systemPackages'), ('home-manager', 'home.packages')]:
            u.main(['install', '--no-installer-update', '--nix-mode', mode, '--channel', 'stable'])
            self.assertIn(setting, self.output.getvalue())
        self.execute.assert_not_called()

    def test_list_is_offline_and_deduplicates_aliases(self):
        self.generation(1, '0.9.0')
        self.generation(2, '1.0.0-canary.20261211.38')
        (self.home / '.nix-profile').symlink_to(self.profile)
        with patch.object(u, 'refresh_installer') as refresh:
            u.main(['update', '--nix-action', 'list', '--nix-mode', 'profile'])
        refresh.assert_not_called()
        self.execute.assert_not_called()
        inventory = self.output.getvalue()
        self.assertEqual(inventory.count('Generation 1'), 1)
        self.assertRegex(inventory, r'0\.9\.0 +Generation 1\n')
        self.assertIn('1.0.0-canary.20261211.38  Generation 2  [active]', inventory)

    def test_inventory_skips_unnamed_entries_in_older_generations(self):
        self.generation(1, '0.9.0')
        manifest = self.profile / 'manifest.json'
        elements = json.loads(manifest.read_text())['elements']
        manifest.write_text(json.dumps({'elements': list(elements.values())}))
        self.generation(2, '1.0.0')

        u.main(['update', '--nix-action', 'list', '--nix-mode', 'profile'])
        self.assertNotIn('Generation 1', self.output.getvalue())
        self.assertIn('Generation 2', self.output.getvalue())
        self.execute.assert_not_called()

    def test_upgrade_targets_the_actual_manifest_name(self):
        self.generation(1, '0.9.0')
        u.main(['update', '--no-installer-update', '--nix-action', 'upgrade', '--nix-profile', str(self.profile)])
        self.execute.assert_called_once_with(
            u.NIX + ['profile', 'upgrade', '--refresh', '--profile', str(self.profile), '--', 'mirror'], False)
        self.assertIn('Already up to date.', self.output.getvalue())
        self.assertNotIn('Restart Everywhere.', self.output.getvalue())

    def test_multiple_profiles_require_a_path_for_preview(self):
        self.generation(1, '0.9.0')
        self.profile = self.profile.with_name('preview')
        self.generation(1, '1.0.0-canary.42')
        args = ['update', '--no-installer-update', '--nix-mode', 'profile', '--dry-run']
        with self.assertRaisesRegex(u.UpdateError, '--nix-profile PATH'):
            u.main(args)
        u.main(args + ['--nix-profile', str(self.profile)])
        self.assertIn('--profile %s -- mirror' % self.profile, self.output.getvalue())
        self.execute.assert_not_called()

    def test_restore_after_removal_defaults_to_cancel_and_verifies_the_restored_version(self):
        self.generation(1, '0.9.0')
        self.generation(2, None)
        args = ['update', '--nix-action', 'rollback', '--nix-profile', str(self.profile)]
        with patch.object(u, 'choose_option', side_effect=lambda title, options: options[0].value):
            u.main(['update', '--no-installer-update', '--nix-profile', str(self.profile)])
        self.assertIn('Everywhere was removed', self.output.getvalue())
        self.assertNotIn('[active]', self.output.getvalue())
        self.execute.assert_not_called()

        def restore(command, privileged):
            self.assertEqual(command, ['nix-env', '--profile', str(self.profile), '--switch-generation', '1'])
            self.profile.unlink()
            self.profile.symlink_to('profile-1-link')

        self.execute.side_effect = restore
        with patch.object(u, 'choose_option', side_effect=lambda title, options: options[1].value):
            u.main(args)
        self.assertIn('Active Everywhere version in this profile: 0.9.0', self.output.getvalue())

    def test_removed_package_cannot_be_upgraded_or_restored_from_a_newer_generation(self):
        self.generation(2, '0.9.0')
        self.generation(1, None)
        args = ['update', '--no-installer-update', '--nix-profile', str(self.profile)]
        with self.assertRaisesRegex(u.UpdateError, 'No active'):
            u.main(args + ['--nix-action', 'rollback'])
        self.generation(3, None)
        for action in ('upgrade', 'prune'):
            with self.assertRaisesRegex(u.UpdateError, 'No active'):
                u.main(args + ['--nix-action', action])
        self.execute.assert_not_called()

    def test_rollback_distinguishes_profile_changes_from_version_changes(self):
        self.generation(1, '0.8.0')
        self.generation(2, '0.9.0')
        self.generation(3, '0.9.0')
        with patch.object(u, 'choose_option', side_effect=lambda title, options: options[0].value) as choose:
            u.main(['update', '--nix-action', 'rollback', '--nix-profile', str(self.profile)])
        targets = choose.call_args_list[0].args[1]
        self.assertIn('Same version', targets[0].label)
        self.assertIn('0.8.0', targets[1].label)
        self.assertIn('keeps Everywhere at 0.9.0', self.output.getvalue())
        self.execute.assert_not_called()

    def test_declarative_copy_uses_running_generation_and_never_mutates(self):
        store = self.home / ('b' * 32 + '-everywhere-bin-0.9.0') / 'bin'
        store.mkdir(parents=True)
        (store / 'Everywhere').touch()
        for kind, directory, setting in [('nixos', 'sw', 'environment.systemPackages'),
                                         ('home-manager', 'home-path', 'home.packages')]:
            profile = self.home / kind
            active = self.home / (kind + '-active')
            (active / directory).mkdir(parents=True)
            (active / directory / 'bin').symlink_to(store)
            profile.with_name(kind + '-1-link').symlink_to(active)
            profile.symlink_to(self.home / 'next-boot')
            with patch.object(u, 'nix_profile_locations', return_value=[(kind, profile, active)]):
                u.main(['update', '--nix-action', 'rollback'])
            self.assertIn('0.9.0  Generation 1  [active]', self.output.getvalue())
            self.assertIn(setting, self.output.getvalue())
        self.execute.assert_not_called()

    def test_prune_previews_both_policies_after_a_rollback(self):
        for number, version in [(1, '0.7.0'), (3, '0.8.0'), (4, '0.9.0'), (6, '1.0.0'), (5, '0.9.0')]:
            self.generation(number, version)
        (self.profile.parent / 'profile-2-link').symlink_to(self.home)
        u.main(['update', '--nix-action', 'prune', '--dry-run', '--nix-profile', str(self.profile)])
        self.assertIn('--delete-generations 4 3 1\n', self.output.getvalue())
        self.assertIn('--delete-generations 3 1\n', self.output.getvalue())
        self.execute.assert_not_called()

    def test_prune_defaults_to_cancel_and_keeps_the_only_older_generation(self):
        self.generation(1, '0.8.0')
        self.generation(2, '0.9.0')
        args = ['update', '--nix-action', 'prune', '--nix-profile', str(self.profile)]

        def accept_default(title, options, *, initial):
            self.assertEqual([option.label for option in options], ['Remove all', 'Keep latest', 'Cancel'])
            return options[initial].value

        with patch.object(u, 'choose_option', side_effect=accept_default):
            u.main(args)
        self.assertIn('Canceled.', self.output.getvalue())
        with patch.object(u, 'choose_option', side_effect=lambda title, options, **kw: options[1].value):
            u.main(args)
        self.assertIn('No older generations to remove.', self.output.getvalue())
        self.execute.assert_not_called()

    def test_rollback_defaults_to_cancel(self):
        self.generation(1, '0.8.0')
        self.generation(2, '0.9.0')
        with patch.object(u, 'choose_option', side_effect=lambda title, options: options[0].value):
            u.main(['update', '--nix-action', 'rollback', '--nix-profile', str(self.profile)])
        self.assertIn('Canceled.', self.output.getvalue())
        self.execute.assert_not_called()

    def test_rollback_rechecks_generation_after_confirmation(self):
        self.generation(1, '0.8.0')
        self.generation(2, '0.9.0')

        def confirm_change(title, options):
            self.generation(3, '1.0.0')
            return options[1].value

        with patch.object(u, 'choose_option', side_effect=confirm_change):
            with self.assertRaisesRegex(u.UpdateError, 'profile changed'):
                u.main(['update', '--nix-action', 'rollback', '--nix-generation', '1',
                        '--nix-profile', str(self.profile)])
        self.execute.assert_not_called()


if __name__ == '__main__':
    unittest.main()
