"""Offline installer checks. Docker is a stand-in; all host paths are in a temporary directory."""
import io
import contextlib
import json
import os
import re
from pathlib import Path
import subprocess
import tarfile
import tempfile
import textwrap
import unittest
from unittest.mock import patch
import urllib.error
import xml.etree.ElementTree as ET


ROOT = Path(__file__).resolve().parents[3]
SCRIPT = ROOT / 'docker/messages-server/install-unraid.sh'
WORKFLOW = ROOT / '.github/workflows/messages-server.yml'

DOCKER = r'''#!/usr/bin/env python3
import json, os, pathlib, sys
a = sys.argv[1:]
with open(os.environ['CALLS'], 'a') as log:
    log.write(json.dumps(a) + '\n')
failure = os.environ.get('FAIL_AT', '')
if a[0] == failure:
    sys.exit(1)
if a[0] == 'ps' and failure == 'port':
    print('another-container|0.0.0.0:8788->8787/tcp')
elif a[0] == 'inspect' and '-f' in a and '.Config.Env' in a[a.index('-f') + 1]:
    print(os.environ.get('INSTALLED_ENV', ''))
elif a[0] == 'inspect' and '-f' in a:
    print(os.environ.get('INSTALLED_IMAGE', 'ghcr.io/natvlabs/messages-server:latest-google'))
elif a[:2] == ['image', 'inspect']:
    print(os.environ.get('PULLED', 'docker.io/library/other@sha256:' + 'b' * 64 + '\nghcr.io/natvlabs/messages-server@sha256:' + 'a' * 64))
elif a[0] == 'create':
    print('synthetic-assets')
elif a[0] == 'cp':
    dest = pathlib.Path(a[-1])
    for name, content in [('assets/app-icon.png', 'icon'), ('docker/messages-server/chrome-seccomp.json', '{}')]:
        if failure == 'missing' and name.endswith('app-icon.png'):
            continue
        target = dest / name
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text(content)
elif a[0] == 'logs':
    print(os.environ.get('SERVER_LOG', 'server listening transport=network'))
elif a[0] == 'run':
    print('synthetic-server')
'''

# cosign's stand-in: logs its arguments and where it keeps Sigstore's trust, and says the image is signed unless COSIGN_FAILS.
COSIGN = r'''#!/usr/bin/env python3
import json, os, sys
with open(os.environ['CALLS'], 'a') as log:
    log.write(json.dumps(['cosign'] + sys.argv[1:] + ['TUF_ROOT=' + os.environ.get('TUF_ROOT', '')]) + '\n')
sys.exit(1 if os.environ.get('COSIGN_FAILS') else 0)
'''
# curl's stand-in: serves cosign's stand-in (or other bytes, with CURL_SERVES) for the one address the installer fetches.
CURL = r'''#!/usr/bin/env python3
import json, os, shutil, sys
a = sys.argv[1:]
with open(os.environ['CALLS'], 'a') as log:
    log.write(json.dumps(['curl'] + a) + '\n')
target = a[a.index('-o') + 1]
if os.environ.get('CURL_SERVES'):
    open(target, 'w').write(os.environ['CURL_SERVES'])
else:
    shutil.copyfile(os.environ['FAKE_COSIGN'], target)
'''
# rm's stand-in: removes only what is under the invented host, so a folder a check names can never be one of this machine's.
RM = r'''#!/usr/bin/env python3
import os, sys
root = os.environ['HOST_ROOT']
for name in sys.argv[1:]:
    if not name.startswith('-') and not os.path.abspath(name).startswith(root + os.sep):
        print('rm asked for ' + name, file=sys.stderr)
        sys.exit(97)
os.execv('/bin/rm', ['rm'] + sys.argv[1:])
'''
COSIGN_IDENTITY = 'https://github.com/natvlabs/message-link/.github/workflows/messages-server.yml@refs/heads/main'
COSIGN_SHA256 = '318a99ade4156a0c4113aa983b46c0a0830fa7896a096c63121ee47b610a94c6'


class InstallerChecks(unittest.TestCase):
    def run_install(self, *options, bundle=False, failure='', extra=None, saved_template=None, settings=None, writable=None, host_zone=None):
        with tempfile.TemporaryDirectory(prefix='messages-install-check-') as folder:
            root = Path(folder)
            self.root = root
            # Exercise XML escaping and quoted paths too.
            here = root / 'bundle & quoted'
            here.mkdir()
            here.chmod(0o755)
            script = SCRIPT.read_text()
            for host in ['/boot/config/plugins/dockerMan', '/var/lib/docker/unraid/images',
                         '/usr/local/emhttp/state/plugins/dynamix.docker.manager/images', '/usr/local/emhttp/state/var.ini']:
                script = script.replace(host, str(root / host.lstrip('/')))
            if host_zone is not None:
                state = root / 'usr/local/emhttp/state/var.ini'
                state.parent.mkdir(parents=True)
                state.write_text('NAME="tower"\ntimeZone="' + host_zone + '"\nUSE_NTP="yes"\n')
            # cosign's stand-in under the checksum the installer pins for the real one.
            fake_cosign = root / 'cosign-download'
            fake_cosign.write_text(COSIGN)
            import hashlib
            self.assertEqual(script.count('cosign_sha256=' + COSIGN_SHA256 + '\n'), 1)
            script = script.replace('cosign_sha256=' + COSIGN_SHA256 + '\n', 'cosign_sha256=' + hashlib.sha256(fake_cosign.read_bytes()).hexdigest() + '\n')
            (here / 'install-unraid.sh').write_text(script)
            (here / 'install-unraid.sh').chmod(0o644)
            if settings is not None:
                (here / 'install.env').write_text(settings.replace('ROOT', str(root)))
                (here / 'install.env').chmod(0o644)
            commands = root / 'commands'
            commands.mkdir()
            stubs = {
                'docker': DOCKER, 'curl': CURL,
                'chown': '#!/bin/sh\nexit 0\n',
                'ss': '#!/bin/sh\nexit 0\n',
                'cat': '#!/bin/sh\ncase "$1" in /proc/sys/user/max_user_namespaces) echo 1000;; /proc/sys/kernel/unprivileged_userns_clone) echo 1;; *) exec /bin/cat "$@";; esac\n',
            }
            for name, source in stubs.items():
                target = commands / name
                target.write_text(source)
                target.chmod(0o755)
            if bundle:
                with tarfile.open(here / 'messages-source.tar.gz', 'w:gz') as archive:
                    for name in ['assets/app-icon.png', 'docker/messages-server/chrome-seccomp.json']:
                        data = b'fixture'
                        info = tarfile.TarInfo(name)
                        info.size = len(data)
                        archive.addfile(info, io.BytesIO(data))
                (here / 'messages-source.tar.gz').chmod(0o644)
            if writable:
                target = {'folder': here, 'script': here / 'install-unraid.sh', 'settings': here / 'install.env',
                          'bundle': here / 'messages-source.tar.gz'}[writable]
                target.chmod(target.stat().st_mode | 0o020)
            # No ambient Docker settings, provider sessions or registry token are used.
            env = {
                'PATH': str(commands) + ':/usr/bin:/bin', 'CALLS': str(root / 'calls'), 'FAKE_COSIGN': str(fake_cosign),
                'FAIL_AT': failure, 'MESSAGES_APPDATA': str(root / 'data & \'quoted\' "double"'),
                'MESSAGES_BACKUPS_DIR': str(root / 'backups share'),
                'MESSAGES_BIND_IP': '192.0.2.10', 'MESSAGES_PORT': '8788',
                'MESSAGES_HOSTNAMES': 'server.example,192.0.2.10', 'TZ': 'Etc/UTC',
            }
            env.update(extra or {})
            if saved_template is not None:
                seeded = root / 'boot/config/plugins/dockerMan/templates-user/my-messages-server.xml'
                seeded.parent.mkdir(parents=True, exist_ok=True)
                seeded.write_text(saved_template)
            result = subprocess.run(['bash', str(here / 'install-unraid.sh'), *options],
                                    env=env, capture_output=True, text=True, timeout=15)
            calls = [json.loads(line) for line in (root / 'calls').read_text().splitlines()] if (root / 'calls').exists() else []
            template = root / 'boot/config/plugins/dockerMan/templates-user/my-messages-server.xml'
            saved = ET.parse(template).getroot() if template.exists() else None
            self.ran = (root / 'ran').exists()
            self.kept = '\n'.join(path.read_text(errors='replace') for path in root.rglob('*') if path.is_file())
            if saved is not None:
                profiles = list((root / 'boot/config/plugins/dockerMan/messages-server').glob('*.json'))
                if '--no-chrome-sandbox' not in options:
                    self.assertEqual(len(profiles), 1)
                    self.assertIn(str(profiles[0]), saved.findtext('ExtraParams'))
            return result, calls, saved

    def test_local_is_default_and_requires_archive(self):
        result, calls, template = self.run_install()
        self.assertNotEqual(result.returncode, 0)
        self.assertIn('No messages-source.tar.gz', result.stderr)
        self.assertFalse(calls)
        for options, image in [((), 'messages-server:local')]:
            with self.subTest(options=options):
                result, calls, template = self.run_install(*options, bundle=True)
                self.assertEqual(result.returncode, 0, result.stderr)
                self.assertTrue(any(call[0] == 'build' and image in call for call in calls))
                self.assertFalse(any(call[0] == 'pull' for call in calls))
                self.assertIsNone(template)

    def test_ghcr_variants_keep_runtime_settings_and_template(self):
        for options, tag in [((), 'latest'), (('--chrome-sandbox',), 'latest'), (('--no-chrome-sandbox',), 'latest')]:
            with self.subTest(options=options):
                result, calls, template = self.run_install('--ghcr', *options,
                    extra={'MESSAGES_MEMORY': '5g', 'MESSAGES_PIDS_LIMIT': '2345', 'MESSAGES_CPUS': '1.5',
                           'MESSAGES_ADMIN_PASSWORD': 'page & "secret" 123'})
                self.assertEqual(result.returncode, 0, result.stderr)
                image = 'ghcr.io/natvlabs/messages-server:' + tag
                self.assertIn(['pull', image], calls)
                self.assertFalse(any(call[0] == 'build' for call in calls))
                create = next(call for call in calls if call[0] == 'create')
                self.assertIn('/bin/true', create)
                self.assertIn('none', create)
                self.assertFalse(any('/data' in arg or '/keys' in arg for arg in create))
                self.assertLess(next(i for i, call in enumerate(calls) if call[0] == 'cp'),
                                next(i for i, call in enumerate(calls) if call[0] == 'stop'))
                run = next(call for call in calls if call[:2] == ['run', '-d'])
                self.assertEqual(run[-1], image)
                for word in ['no-new-privileges:true', 'ALL', '60', '5g', '2345', '1.5',
                             '192.0.2.10:8788:8787', 'messages-server-keys:/keys']:
                    self.assertIn(word, run)
                self.assertEqual(template.findtext('Repository'), image)
                self.assertEqual(template.findtext('Privileged'), 'false')
                configs = {item.get('Target'): item.text for item in template.findall('Config')}
                # The server page's password reaches the container by name only (its value is in no command line) and its template, masked there.
                self.assertIn('MESSAGES_ADMIN_PASSWORD', run)
                self.assertFalse(any('secret' in arg for call in calls for arg in call))
                self.assertEqual(configs['MESSAGES_ADMIN_PASSWORD'], 'page & "secret" 123')
                self.assertEqual(next(item for item in template.findall('Config') if item.get('Target') == 'MESSAGES_ADMIN_PASSWORD').get('Mask'), 'true')
                self.assertEqual(configs['MESSAGES_RESTORE'], '1')
                self.assertEqual(configs['TZ'], 'Etc/UTC')
                self.assertEqual(configs['MESSAGES_HOSTNAMES'], 'server.example,192.0.2.10')
                self.assertIn('data & \'quoted\' "double"', configs['/data'])
                # The server's own backups: a folder of their own, mapped to /backups in the container and in its template.
                self.assertTrue(configs['/backups'].endswith('backups share'))
                self.assertTrue(any(arg.endswith('backups share:/backups') for arg in run))
                self.assertNotIn('MESSAGES_TAILNET_AUTHKEY', run)
                self.assertNotIn('MESSAGES_TAILNET_AUTHKEY', configs)
                parameters = template.findtext('ExtraParams')
                for flag in ['--stop-timeout=60', '--cap-drop=ALL', '--memory=5g', '--memory-swap=5g',
                             '--pids-limit=2345', '--cpus=1.5', '-p 192.0.2.10:8788:8787', 'messages-server-keys:/keys']:
                    self.assertIn(flag, parameters)
                for key in ['MESSAGES_GOOGLE', 'MESSAGES_GOOGLE_CHROME', 'MESSAGES_NETWORK_ISOLATED']:
                    self.assertEqual(configs[key], '1')
                # Chrome's sandbox is the default; only --no-chrome-sandbox turns it off.
                self.assertEqual('MESSAGES_CHROMIUM_NO_SANDBOX' in configs, '--no-chrome-sandbox' in options)

    def test_tailnet_auth_key_goes_by_name_and_is_never_saved(self):
        key = 'tskey-auth-sample-not-a-real-key'
        result, calls, template = self.run_install('--ghcr', extra={'MESSAGES_TAILNET': '1', 'MESSAGES_TAILNET_AUTHKEY': key})
        self.assertEqual(result.returncode, 0, result.stderr)
        run = next(call for call in calls if call[:2] == ['run', '-d'])
        self.assertIn('MESSAGES_TAILNET_AUTHKEY', run)
        self.assertFalse(any(key in arg for call in calls for arg in call))
        self.assertNotIn(key, ET.tostring(template, encoding='unicode'))
        self.assertNotIn(key, result.stdout + result.stderr)

    def test_default_publish_is_ipv4_only(self):
        # Without a bind address the port is published on IPv4 alone, so Docker's IPv6 proxy never hides a device's address.
        result, calls, template = self.run_install('--ghcr', extra={'MESSAGES_BIND_IP': ''})
        self.assertEqual(result.returncode, 0, result.stderr)
        run = next(call for call in calls if call[:2] == ['run', '-d'])
        self.assertIn('0.0.0.0:8788:8787', run)
        self.assertIn('-p 0.0.0.0:8788:8787', template.findtext('ExtraParams'))

    def test_reinstall_keeps_the_running_server_page_password(self):
        # Set in Unraid's editor and not in this environment: the running container's is kept, by name only on the command line.
        result, calls, template = self.run_install('--ghcr', extra={'INSTALLED_ENV': 'MESSAGES_RESTORE=1\nMESSAGES_ADMIN_PASSWORD=kept & "from" the editor'})
        self.assertEqual(result.returncode, 0, result.stderr)
        configs = {item.get('Target'): item.text for item in template.findall('Config')}
        self.assertEqual(configs['MESSAGES_ADMIN_PASSWORD'], 'kept & "from" the editor')
        self.assertFalse(any('editor' in arg for call in calls for arg in call))
        self.assertNotIn('editor', result.stdout + result.stderr)
        # No container (an earlier run removed it and then failed): the saved template's is kept, unescaped.
        saved = '<Container><Config Name="Server page password" Target="MESSAGES_ADMIN_PASSWORD" Type="Variable" Mask="true">saved &amp; &quot;kept&quot; &lt;ok&gt;</Config></Container>'
        result, calls, template = self.run_install('--ghcr', saved_template=saved)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual({item.get('Target'): item.text for item in template.findall('Config')}['MESSAGES_ADMIN_PASSWORD'], 'saved & "kept" <ok>')
        self.assertFalse(any('kept' in arg for call in calls for arg in call))
        # A character the template holds as a numeric reference is not guessed at: none is set, and the owner is told to enter it again and what the page takes until then.
        odd = '<Container><Config Name="Server page password" Target="MESSAGES_ADMIN_PASSWORD" Type="Variable" Mask="true">caf&#233; password</Config></Container>'
        result, calls, template = self.run_install('--ghcr', saved_template=odd)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIsNone({item.get('Target'): item.text for item in template.findall('Config')}['MESSAGES_ADMIN_PASSWORD'])
        self.assertIn('enter it again', result.stderr)
        self.assertIn('Until then the page takes the password chosen on it, or asks for the setup code', result.stderr)
        self.assertNotIn('caf', result.stdout + result.stderr)
        # A password set empty, here or in the running container, stays empty: an older one is never brought back.
        result, calls, template = self.run_install('--ghcr', extra={'INSTALLED_ENV': 'MESSAGES_ADMIN_PASSWORD=the old password', 'MESSAGES_ADMIN_PASSWORD': ''})
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIsNone({item.get('Target'): item.text for item in template.findall('Config')}['MESSAGES_ADMIN_PASSWORD'])
        result, calls, template = self.run_install('--ghcr', extra={'INSTALLED_ENV': 'MESSAGES_RESTORE=1\nMESSAGES_ADMIN_PASSWORD='}, saved_template=saved)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIsNone({item.get('Target'): item.text for item in template.findall('Config')}['MESSAGES_ADMIN_PASSWORD'])
        # None anywhere: the field is there, empty, and says what an empty one does (the page is on either way).
        result, calls, template = self.run_install('--ghcr')
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual({item.get('Target'): item.text for item in template.findall('Config')}.get('MESSAGES_ADMIN_PASSWORD', 'missing'), None)
        said = next(item for item in template.findall('Config') if item.get('Target') == 'MESSAGES_ADMIN_PASSWORD').get('Description')
        self.assertNotIn('page off', said)
        self.assertIn('Empty: the page asks for the setup code', said)

    # The server prints a setup code while its page waits for a password. The install ends with it, for the page's first visit, and keeps it nowhere.
    def test_the_setup_code_is_shown_when_the_servers_log_holds_one(self):
        listening = '03:00:02.000 server listening transport=network'
        for options, bundle in [(('--ghcr',), False), ((), True)]:
            with self.subTest(options=options):
                result, calls, _ = self.run_install(*options, bundle=bundle, extra={'SERVER_LOG': '\n'.join([
                    '03:00:01.000 server setup code=ABCDE-FGHJK expires_s=86400', '03:00:01.500 server setup code=MNPQR-STUVW expires_s=86400', listening])})
                self.assertEqual(result.returncode, 0, result.stderr)
                said = [line for line in result.stdout.splitlines() if 'Setup code' in line]
                self.assertEqual(len(said), 1, result.stdout)
                self.assertIn('MNPQR-STUVW', said[0])
                self.assertIn('https://192.0.2.10:8788', said[0])
                self.assertNotIn('ABCDE-FGHJK', result.stdout + result.stderr)
                self.assertNotIn('MNPQR-STUVW', self.kept)
        # A page with a password already has none, and nothing is said of one.
        for log in [listening, '03:00:01.000 server page on password=stored\n' + listening, '03:00:01.000 server setup_code issued expires_s=86400\n' + listening]:
            with self.subTest(log=log):
                result, calls, _ = self.run_install('--ghcr', extra={'SERVER_LOG': log})
                self.assertEqual(result.returncode, 0, result.stderr)
                self.assertNotIn('setup code', result.stdout.lower())

    def test_a_new_install_takes_the_hosts_time_zone_and_a_reinstall_keeps_the_servers(self):
        saved = '<Container><Config Name="Time zone" Target="TZ" Type="Variable" Mask="false">Europe/Paris</Config></Container>'
        cases = [
            # What this environment says, whether there is a container (and what it has), a saved template: the server's zone.
            ('a new install', dict(failure='inspect'), 'America/New_York'),
            ('a new install, asked for a zone', dict(failure='inspect', extra={'TZ': 'Asia/Tokyo'}), 'Asia/Tokyo'),
            ('the container is gone and its template is saved', dict(failure='inspect', saved_template=saved), 'Europe/Paris'),
            ('a reinstall', dict(extra={'INSTALLED_ENV': 'MESSAGES_RESTORE=1\nTZ=Etc/UTC'}), 'Etc/UTC'),
            ('a reinstall of one with a zone of its own', dict(extra={'INSTALLED_ENV': 'TZ=Europe/Paris'}), 'Europe/Paris'),
        ]
        for name, given, zone in cases:
            with self.subTest(name):
                given = {**given, 'extra': {'TZ': '', **given.get('extra', {})}}
                result, calls, template = self.run_install('--ghcr', host_zone='America/New_York', **given)
                self.assertEqual(result.returncode, 0, result.stderr)
                self.assertIn('TZ=' + zone, next(call for call in calls if call[:2] == ['run', '-d']))
                self.assertEqual({item.get('Target'): item.text for item in template.findall('Config')}['TZ'], zone)
        # An image built on the host follows the same rule, without a template to save it in.
        for name, given, zone in cases[:2] + cases[3:]:
            with self.subTest(name, built_here=True):
                given = {**given, 'extra': {'TZ': '', **given.get('extra', {})}}
                result, calls, template = self.run_install(bundle=True, host_zone='America/New_York', **given)
                self.assertEqual(result.returncode, 0, result.stderr)
                self.assertIn('TZ=' + zone, next(call for call in calls if call[:2] == ['run', '-d']))
        # A host that doesn't say its zone as a zone's name leaves the server on UTC.
        for host_zone in [None, '', '"; echo no']:
            with self.subTest(host_zone=host_zone):
                result, calls, template = self.run_install('--ghcr', host_zone=host_zone, failure='inspect', extra={'TZ': ''})
                self.assertEqual(result.returncode, 0, result.stderr)
                self.assertIn('TZ=Etc/UTC', next(call for call in calls if call[:2] == ['run', '-d']))

    def test_a_server_without_a_time_zone_stays_on_utc_until_asked(self):
        # An earlier script gave a server built on the host no TZ, so its repeats are kept for times in UTC. A reinstall leaves it with none, so the next
        # one finds the same, and says how to move it, naming the zone it would take.
        def install(*options, built_here=True, zone='', host_zone='America/New_York'):
            result, calls, template = self.run_install(*options, bundle=built_here, host_zone=host_zone, extra={'TZ': zone, 'INSTALLED_ENV': 'MESSAGES_RESTORE=1'})
            self.assertEqual(result.returncode, 0, result.stderr)
            given = [arg for arg in next(call for call in calls if call[:2] == ['run', '-d']) if arg.startswith('TZ=')]
            said = [line for line in result.stdout.splitlines() if 'time zone' in line or 'UTC' in line]
            return given, said, template
        def stays(zone):
            return [f"This server stays on UTC, so Hermes repeats keep their times. To move it to {zone}, run this again with --change-time-zone."]
        self.assertEqual(install(zone='Asia/Tokyo')[:2], ([], stays('Asia/Tokyo')))
        self.assertEqual(install()[:2], ([], stays('America/New_York')))
        self.assertEqual(install('--change-time-zone', zone='Asia/Tokyo')[:2], (['TZ=Asia/Tokyo'], []))
        self.assertEqual(install('--change-time-zone')[:2], (['TZ=America/New_York'], []))
        # Nothing to move it to: nothing to say.
        for zone, host_zone in [('Etc/UTC', 'America/New_York'), ('', 'UTC'), ('', None)]:
            with self.subTest(zone=zone, host_zone=host_zone):
                self.assertEqual(install(zone=zone, host_zone=host_zone)[:2], ([], []))
        # Moved to the published image: Unraid would fill in its own zone for a template without one.
        given, said, template = install('--ghcr', built_here=False, zone='Asia/Tokyo')
        self.assertEqual((given, said), ([], stays('Asia/Tokyo')))
        self.assertEqual({item.get('Target'): item.text for item in template.findall('Config')}['TZ'], 'Etc/UTC')

    def test_failed_pull_or_assets_leave_running_server_alone(self):
        for failure in ['pull', 'cp', 'missing', 'port']:
            with self.subTest(failure=failure):
                result, calls, template = self.run_install('--ghcr', failure=failure)
                self.assertNotEqual(result.returncode, 0)
                self.assertFalse(any(call[0] in ['stop', 'run', 'build'] for call in calls))
                self.assertIsNone(template)
                if failure in ['cp', 'missing']:
                    self.assertIn(['rm', '-v', 'synthetic-assets'], calls)

    # The pulled build is checked against the image workflow's keyless signature before anything is made from it, and that build is what is used.
    def test_the_pulled_build_is_checked_against_the_image_workflows_signature(self):
        digest = 'ghcr.io/natvlabs/messages-server@sha256:' + 'a' * 64
        result, calls, template = self.run_install('--ghcr')
        self.assertEqual(result.returncode, 0, result.stderr)
        def at(test):
            return next(index for index, call in enumerate(calls) if test(call))
        verify = next(call for call in calls if call[0] == 'cosign')
        self.assertEqual(verify[1:3], ['verify', digest])
        self.assertEqual(verify[verify.index('--certificate-identity') + 1], COSIGN_IDENTITY)
        self.assertEqual(verify[verify.index('--certificate-oidc-issuer') + 1], 'https://token.actions.githubusercontent.com')
        self.assertTrue(verify[-1].startswith('TUF_ROOT=/tmp/messages-server-src.'), verify[-1])
        download = next(call for call in calls if call[0] == 'curl')
        self.assertIn("=https", download)
        self.assertEqual(download[-1], 'https://github.com/sigstore/cosign/releases/download/v3.1.6/cosign-linux-amd64')
        self.assertLess(at(lambda call: call[0] == 'pull'), at(lambda call: call[0] == 'cosign'))
        self.assertLess(at(lambda call: call[0] == 'cosign'), at(lambda call: call[0] == 'create'))
        self.assertEqual(next(call for call in calls if call[0] == 'create')[-1], digest)
        # A build without that signature, a cosign that isn't the pinned one, or a pull Docker names no build for: nothing is made, stopped or run.
        for label, extra, words in [('unsigned', {'COSIGN_FAILS': '1'}, 'is not signed by'),
                                    ('another cosign', {'CURL_SERVES': 'not cosign'}, 'Could not download cosign'),
                                    ('no build named', {'PULLED': 'docker.io/library/other@sha256:' + 'b' * 64}, 'did not say which build')]:
            with self.subTest(label):
                result, calls, template = self.run_install('--ghcr', extra=extra)
                self.assertNotEqual(result.returncode, 0)
                self.assertIn(words, result.stderr)
                self.assertIn('Nothing was changed.', result.stderr)
                self.assertFalse(any(call[0] in ['create', 'stop', 'run', 'rm'] for call in calls))
                self.assertIsNone(template)
        # The source bundle is built here, from source this host holds: no image to check.
        result, calls, template = self.run_install(bundle=True)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertFalse(any(call[0] in ['cosign', 'curl'] for call in calls))

    def test_cosign_is_pinned_as_the_workflows_pin_it(self):
        import re
        workflow = (ROOT / '.github/scripts/install-cosign.sh').read_text()
        installer = SCRIPT.read_text()
        self.assertEqual(re.search(r'^version=(v[0-9.]+)$', workflow, re.M).group(1), re.search(r'^    cosign_version=(v[0-9.]+)$', installer, re.M).group(1))
        self.assertEqual(re.search(r'^sha256=([0-9a-f]{64})$', workflow, re.M).group(1), COSIGN_SHA256)
        self.assertIn('--certificate-identity ' + COSIGN_IDENTITY + ' ', installer)

    def test_invalid_options_and_image_fail_before_docker(self):
        for options, extra in [(('--ghcr', '--unknown'), {}),
                               (('--ghcr',), {'MESSAGES_GHCR_TAG': 'bad tag'})]:
            with self.subTest(options=options, extra=extra):
                result, calls, _ = self.run_install(*options, extra=extra)
                self.assertNotEqual(result.returncode, 0)
                self.assertFalse(calls)

    # One image: a tag picks a build of the package this repository signs; no setting names another package.
    def test_a_tag_picks_a_build_of_the_one_image(self):
        result, calls, template = self.run_install('--ghcr',
            extra={'MESSAGES_GHCR_IMAGE': 'ghcr.io/example/messages-server', 'MESSAGES_GHCR_TAG': '0.1.403',
                   'MESSAGES_BIND_IP': '2001:db8::10'})
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn(['pull', 'ghcr.io/natvlabs/messages-server:0.1.403'], calls)
        self.assertFalse(any('ghcr.io/example' in word for call in calls for word in call))
        self.assertIn('-p [2001:db8::10]:8788:8787', template.findtext('ExtraParams'))

    # install.env is data (item 7): its values are taken as written and never run, and a line that is not one of its settings
    # stops the install before Docker is asked anything, naming the setting but never its value.
    def test_install_env_is_read_as_settings_never_run(self):
        result, calls, template = self.run_install('--ghcr', settings=textwrap.dedent('''\
            # Written by the publisher.
            MESSAGES_PORT=8790
            MESSAGES_BIND_IP='192.0.2.11'
            MESSAGES_HOSTNAMES="server.example,$(touch ROOT/ran)"\r
            '''))
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertFalse(self.ran)
        self.assertIn('-p 192.0.2.11:8790:8787', template.findtext('ExtraParams'))
        self.assertIn('MESSAGES_HOSTNAMES=server.example,$(touch ' + str(self.root) + '/ran)', [word for call in calls for word in call])
        for name, settings in {'a command': 'touch ROOT/ran\n', 'an export': 'export MESSAGES_PORT=8790\n',
                               'the page password': 'MESSAGES_ADMIN_PASSWORD=synthetic-secret\n',
                               'an image': 'MESSAGES_GHCR_IMAGE=ghcr.io/example/messages-server\n'}.items():
            with self.subTest(name):
                result, calls, template = self.run_install('--ghcr', settings=settings)
                self.assertNotEqual(result.returncode, 0)
                self.assertIn('install.env', result.stderr)
                self.assertNotIn('synthetic-secret', result.stdout + result.stderr)
                self.assertFalse(calls)
                self.assertFalse(self.ran)

    # It runs as root: a folder, script, settings file or source bundle another account could have changed is refused before Docker is asked anything.
    def test_refuses_what_another_account_can_change(self):
        for writable in ['folder', 'script', 'settings', 'bundle']:
            with self.subTest(writable):
                result, calls, template = self.run_install(bundle=True, settings='MESSAGES_PORT=8790\n', writable=writable)
                self.assertNotEqual(result.returncode, 0)
                self.assertIn('can be changed by another account', result.stderr)
                self.assertIn('cp -r', result.stderr)
                self.assertFalse(calls)

    @contextlib.contextmanager
    def uninstall_host(self):
        """An invented Unraid host with the uninstaller on it: yields its root and a way to run the uninstaller there."""
        with tempfile.TemporaryDirectory(prefix='messages-uninstall-check-') as folder:
            root = Path(folder).resolve()
            here = root / 'bundle & quoted'
            here.mkdir()
            here.chmod(0o755)
            script = (SCRIPT.parent / 'uninstall-unraid.sh').read_text()
            for host in ['/boot/config/plugins/dockerMan', '/var/lib/docker/unraid/images',
                         '/usr/local/emhttp/state/plugins/dynamix.docker.manager/images', '/mnt']:
                script = script.replace(host, str(root / host.lstrip('/')))
            target = here / 'uninstall-unraid.sh'
            target.write_text(script)
            target.chmod(0o644)
            commands = root / 'commands'
            commands.mkdir()
            for name, source in {'docker': DOCKER, 'rm': RM}.items():
                (commands / name).write_text(source)
                (commands / name).chmod(0o755)
            def run(*options, settings=None, answers='', **environment):
                if settings is not None:
                    (here / 'install.env').write_text(settings.replace('ROOT', str(root)))
                    (here / 'install.env').chmod(0o644)
                (root / 'calls').write_text('')
                result = subprocess.run(['bash', str(target), *options], input=answers, capture_output=True, text=True, timeout=15, cwd=root,
                                        env={'PATH': str(commands) + ':/usr/bin:/bin', 'CALLS': str(root / 'calls'), 'HOST_ROOT': str(root), **environment})
                return result, [json.loads(line) for line in (root / 'calls').read_text().splitlines()]
            yield root, run

    def write(self, root, *names):
        for name in names:
            path = root / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text('synthetic')

    def test_uninstall_removes_registry_artifacts_and_keeps_data_and_login(self):
        artifacts = ['boot/config/plugins/dockerMan/templates-user/my-messages-server.xml',
                     'boot/config/plugins/dockerMan/messages-server/chrome-seccomp.json']
        retained = ['data/keep', 'root/.docker/config.json']
        with self.uninstall_host() as (root, run):
            self.write(root, *artifacts, *retained)
            result, calls = run(MESSAGES_APPDATA=str(root / 'data'))
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertIn(['image', 'rm', 'ghcr.io/natvlabs/messages-server:latest-google'], calls)
            self.assertFalse(any(call[:2] == ['volume', 'rm'] or call[0] == 'login' for call in calls))
            self.assertTrue(all(not (root / name).exists() for name in artifacts))
            self.assertTrue(all((root / name).exists() for name in retained))

    # --data removes the folder the install was given, which install.env names, and only once the person has been shown that folder and typed the word.
    def test_uninstall_removes_the_data_folder_install_env_names_once_confirmed(self):
        settings = "# Written by the publisher.\nMESSAGES_PORT=8790\nMESSAGES_APPDATA='ROOT/mnt/user/messages data/server'\r\n"
        data, default, other = 'mnt/user/messages data/server/devices.json', 'mnt/user/appdata/messages-server/keep', 'mnt/user/other/server/keep'
        with self.uninstall_host() as (root, run):
            self.write(root, data, default, other)
            for answers in ['', 'yes\n', 'DELETE\n']:
                with self.subTest(answers=answers):
                    result, _ = run('--data', settings=settings, answers=answers)
                    self.assertEqual(result.returncode, 0, result.stderr)
                    self.assertIn('This removes the data folder ' + str((root / data).parent) + '.', result.stdout)
                    self.assertTrue((root / data).exists())
            # install.env wins over the environment, as in the install.
            result, _ = run('--data', settings=settings, answers='delete\n', MESSAGES_APPDATA=str((root / other).parent))
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertFalse((root / data).parent.exists())
            self.assertTrue((root / data).parent.parent.exists() and (root / default).exists() and (root / other).exists())
            # Gone already: the folder it looked for is named, and nothing is asked.
            result, _ = run('--data', settings=settings)
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertIn('No data folder at ' + str((root / data).parent), result.stdout)
            self.assertNotIn('Type "delete"', result.stdout)
        # Named nowhere, or left blank: the install script's own default.
        for settings in ['MESSAGES_PORT=8790\n', 'MESSAGES_APPDATA=\n', 'MESSAGES_APPDATA=""\n']:
            with self.subTest(settings), self.uninstall_host() as (root, run):
                self.write(root, default)
                result, _ = run('--data', settings=settings, answers='delete\n')
                self.assertEqual(result.returncode, 0, result.stderr)
                self.assertFalse((root / default).parent.exists())

    def test_the_install_and_the_uninstall_read_the_same_folder_from_install_env(self):
        for written in ['ROOT/mnt/share/one two/data', '"ROOT/mnt/share/quoted/data"', "'ROOT/mnt/share/single/data'", 'ROOT/mnt/share/first/data\nMESSAGES_APPDATA=ROOT/mnt/share/last/data', 'ROOT/mnt/share/carriage/data\r']:
            with self.subTest(written):
                settings = 'MESSAGES_APPDATA=' + written + '\n'
                result, calls, _ = self.run_install('--ghcr', settings=settings)
                self.assertEqual(result.returncode, 0, result.stderr)
                mapped = next(arg for call in calls if call[:2] == ['run', '-d'] for arg in call if arg.endswith(':/data'))[:-len(':/data')]
                folder = str(Path(mapped).relative_to(self.root))
                with self.uninstall_host() as (root, run):
                    self.write(root, folder + '/devices.json')
                    result, _ = run('--data', settings=settings, answers='delete\n')
                    self.assertEqual(result.returncode, 0, result.stderr)
                    self.assertFalse((root / folder).exists(), result.stdout)

    # A saved folder that can't be this server's own is refused before anything is touched, whatever is typed.
    def test_uninstall_refuses_a_data_folder_that_is_not_one_of_its_own(self):
        kept = ['mnt/user/appdata/messages-server/keep', 'mnt/user/appdata/other/keep', 'mnt/user/real/server/keep', 'boot/config/plugins/dockerMan/templates-user/my-messages-server.xml']
        cases = {'the root': ('/', 'is not in a share'), 'the root twice': ('//', 'is not in a share'), 'a folder of the system': ('/usr/lib/', 'is not in a share'),
                 "Docker's own folder": ('/var/lib/docker', 'is not in a share'), 'a home folder': ('/root/one/two', 'is not in a share'),
                 'a folder of the flash drive': ('/boot/config/one', 'is not in a share'), 'every share': ('ROOT/mnt/user', 'whole'), 'a share': ('ROOT/mnt/user/appdata', 'whole'),
                 'a share, written longer': ('ROOT/mnt/user//appdata/', 'whole'), 'a way back out': ('ROOT/mnt/user/appdata/messages-server/..', 'full path'),
                 'a dot': ('ROOT/mnt/user/appdata/.', 'full path'), 'not from the root': ('mnt/user/appdata/messages-server', 'full path'),
                 'a link': ('ROOT/mnt/user/appdata/link', 'link'), 'a link with a slash': ('ROOT/mnt/user/appdata/link/', 'link'), 'a share under a link': ('ROOT/mnt/user/up/real', 'whole')}
        for label, (written, words) in cases.items():
            for option in ['--data', '--all']:
                with self.subTest(label, option=option), self.uninstall_host() as (root, run):
                    self.write(root, *kept)
                    (root / 'mnt/user/appdata/link').symlink_to(root / 'mnt/user/real/server')
                    (root / 'mnt/user/up').symlink_to(root / 'mnt/user')
                    result, calls = run(option, settings='MESSAGES_APPDATA=' + written + '\n', answers='delete\n' * 5)
                    self.assertNotEqual(result.returncode, 0, result.stdout)
                    self.assertIn(words, result.stderr)
                    self.assertIn('Nothing was changed.', result.stderr)
                    self.assertEqual(calls, [])
                    self.assertTrue(all((root / name).exists() for name in kept) and (root / 'mnt/user/appdata/link').is_symlink() and (root / 'bundle & quoted/install.env').exists())

    def test_uninstall_takes_a_share_that_links_to_its_pool_and_says_where_kept_data_is(self):
        # Unraid can make a share a link to the folder on its one pool.
        with self.uninstall_host() as (root, run):
            self.write(root, 'mnt/cache/appdata/messages-server/devices.json')
            (root / 'mnt/user').mkdir()
            (root / 'mnt/user/appdata').symlink_to(root / 'mnt/cache/appdata')
            result, _ = run('--data', answers='delete\n')
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertFalse((root / 'mnt/cache/appdata/messages-server').exists())
            self.assertTrue((root / 'mnt/cache/appdata').exists())
        with self.uninstall_host() as (root, run):
            # Without --data the folder isn't touched, so a strange one stops nothing. It is named before install.env, which names it, goes.
            self.write(root, 'mnt/user/other/server/keep')
            result, _ = run(settings='MESSAGES_APPDATA=/\n')
            self.assertEqual(result.returncode, 0, result.stderr)
            result, _ = run('--bundle', settings='MESSAGES_APPDATA=ROOT/mnt/user/other/server\n')
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertIn('Kept the data folder ' + str(root / 'mnt/user/other/server'), result.stdout)
            self.assertTrue((root / 'mnt/user/other/server/keep').exists())

    def test_uninstall_refuses_settings_another_account_can_change(self):
        with self.uninstall_host() as (root, run):
            self.write(root, 'mnt/user/other/server/keep')
            run(settings='MESSAGES_APPDATA=ROOT/mnt/user/other/server\n')
            (root / 'bundle & quoted/install.env').chmod(0o666)
            result, calls = run('--data', answers='delete\n')
            self.assertNotEqual(result.returncode, 0)
            self.assertIn('can be changed by another account', result.stderr)
            self.assertEqual(calls, [])
            self.assertTrue((root / 'mnt/user/other/server/keep').exists())


class PublishChecks(unittest.TestCase):
    def python_steps(self):
        blocks = []
        lines = WORKFLOW.read_text().splitlines()
        for i, line in enumerate(lines):
            if line.strip() == "python3 - <<'PY'":
                end = next(j for j in range(i + 1, len(lines)) if lines[j].strip() == 'PY')
                blocks.append(textwrap.dedent('\n'.join(lines[i + 1:end])))
        return blocks

    # The image is public: servers pull with no login, so the build stops before stable unless the image it pushed pulls with none, whatever
    # the registry refuses with.
    def test_visibility_check_pulls_the_pushed_image_with_no_login(self):
        code = compile(self.python_steps()[1], str(WORKFLOW), 'exec')
        for stage, outcome in [(None, None), ('token', 401), ('manifest', 401), ('manifest', 403), ('manifest', 404), ('manifest', 500)]:
            with self.subTest(stage=stage, outcome=outcome):
                requests = []
                def respond(request, timeout):
                    requests.append((request.get_method(), request.full_url, request.get_header('Authorization')))
                    if (stage == 'token') == request.full_url.startswith('https://ghcr.io/token') and outcome:
                        raise urllib.error.HTTPError(request.full_url, outcome, 'synthetic', {}, io.BytesIO())
                    return io.StringIO(json.dumps({'token': 'anonymous'}))
                with patch.dict(os.environ, {'GITHUB_REPOSITORY_OWNER': 'Example', 'EXACT': 'sha-built'}, clear=True), \
                     patch('urllib.request.urlopen', respond), patch('sys.stdout', io.StringIO()):
                    if outcome is None:
                        exec(code, {})
                    else:
                        with self.assertRaises(SystemExit) as refused:
                            exec(code, {})
                        self.assertIn('Refusing to make this build stable', str(refused.exception.code))
                # No login of any kind: the token comes from the registry's anonymous grant.
                self.assertEqual(requests[0], ('GET', 'https://ghcr.io/token?scope=repository:example/messages-server:pull&service=ghcr.io', None))
                if stage != 'token':
                    self.assertEqual(requests[1], ('HEAD', 'https://ghcr.io/v2/example/messages-server/manifests/sha-built', 'Bearer anonymous'))

    # A build pushes its exact tag alone; latest is moved only by the promote workflow's checks, at a release, never here.
    def test_tag_metadata_and_chrome_refresh(self):
        code = compile(self.python_steps()[0], str(WORKFLOW), 'exec')
        version = ET.parse(ROOT / 'src/MessageLink.App/MessageLink.App.csproj').findtext('.//Version')
        with tempfile.TemporaryDirectory() as folder:
            env = {'GITHUB_REPOSITORY_OWNER': 'Example', 'GITHUB_SHA': 'a' * 40,
                   'GITHUB_RUN_ID': '123', 'GITHUB_RUN_ATTEMPT': '2', 'GITHUB_OUTPUT': folder + '/output'}
            with patch.dict(os.environ, env), contextlib.chdir(ROOT):
                exec(code, {})
            output = Path(env['GITHUB_OUTPUT']).read_text()
            tags = output.split('tags<<TAGS\n', 1)[1].split('TAGS\n', 1)[0].splitlines()
            self.assertEqual(tags, ['ghcr.io/example/messages-server:sha-' + 'a' * 40 + '-run-123-2'])
            self.assertIn('version=' + version + '\n', output)
            self.assertIn('exact=sha-' + 'a' * 40 + '-run-123-2\n', output)
            self.assertRegex(output, r'refresh=\d{8}T\d{6}Z\n')

    def run_cleanup(self, versions):
        code = compile(self.python_steps()[2], str(WORKFLOW), 'exec')
        deleted = []
        def respond(request, timeout):
            url = request.full_url
            if request.get_method() == 'DELETE':
                deleted.append(int(url.rsplit('/', 1)[1]))
                return io.BytesIO(b'')
            if url.endswith('/users/example'):
                return io.BytesIO(json.dumps({'type': 'User'}).encode())
            return io.BytesIO(json.dumps(versions if url.endswith('page=1') else []).encode())
        with patch.dict(os.environ, {'GITHUB_REPOSITORY_OWNER': 'example', 'GHCR_TOKEN': 'synthetic'}), \
             patch('urllib.request.urlopen', respond), patch('sys.stdout', io.StringIO()):
            try:
                exec(code, {})
            except SystemExit as stopped:
                self.assertEqual(stopped.code, 0)
        return set(deleted)

    # Never the image latest names, however old; every image of the last ten days; parts only beside an image kept. An old image left with a retired
    # tag (nightly, latest-google, a version) goes like any other.
    def test_cleanup_keeps_latest_and_recent_images(self):
        from datetime import datetime, timedelta, timezone
        now = datetime.now(timezone.utc)
        def version(id, days, *tags, hours=0):
            when = (now - timedelta(days=days, hours=hours)).strftime('%Y-%m-%dT%H:%M:%SZ')
            return {'id': id, 'created_at': when, 'metadata': {'container': {'tags': list(tags)}}}
        versions = [
            version(1, 0.1, 'sha-n'), version(2, 0.2, 'sha-b'), version(3, 3, 'sha-c'), version(4, 9, 'sha-d'),
            version(5, 12, 'sha-e'), version(6, 13, 'sha-f'),
            version(7, 30, 'latest', 'latest-google', '0.1.400', '0.1.400-google', 'sha-l'),
            version(8, 40, '0.1.390', 'sha-g'), version(12, 25, 'nightly', 'latest-google', '0.1.380', '0.1.380-google', 'sha-o'),
            # Parts: one beside the stable image, one beside a removed image, one beside a recent one.
            version(9, 30, hours=0.5), version(10, 13, hours=0.5), version(11, 3, hours=0.2)]
        self.assertEqual(self.run_cleanup(versions), {5, 6, 8, 10, 12})
        # Few images: the newest three stay even when older than ten days, and so does latest.
        few = [version(1, 20, 'sha-n'), version(2, 21, 'sha-b'), version(3, 22, 'sha-c'), version(4, 23, 'sha-d'),
               version(5, 60, 'latest', 'sha-l')]
        self.assertEqual(self.run_cleanup(few), {4})
        # latest on an image older than the rest (a rollback).
        same = [version(1, 1, 'sha-a'), version(2, 2, 'sha-b'), version(3, 3, 'sha-c'), version(4, 20, 'sha-x'),
                version(5, 15, 'latest', 'sha-n')]
        self.assertEqual(self.run_cleanup(same), {4})
        # A listing without latest removes nothing.
        listing = [version(i, 20 + i, 'sha-' + str(i)) for i in range(1, 8)] + [version(9, 0.1, 'nightly')]
        self.assertEqual(self.run_cleanup(listing), set())

    # A signature is tagged after its image's digest: it never takes an image's place among the newest three, and goes only with its image.
    def test_cleanup_keeps_each_signature_with_its_image(self):
        from datetime import datetime, timedelta, timezone
        now = datetime.now(timezone.utc)
        def version(id, days, *tags, name=None):
            when = (now - timedelta(days=days)).strftime('%Y-%m-%dT%H:%M:%SZ')
            return {'id': id, 'name': name or 'sha256:' + format(id, '064x'), 'created_at': when, 'metadata': {'container': {'tags': list(tags)}}}
        def signature(id, image, days, suffix=''):
            return version(id, days, 'sha256-' + format(image, '064x') + suffix)
        images = [version(1, 11, 'sha-a'), version(2, 12, 'sha-b'), version(3, 13, 'sha-c'), version(4, 14, 'sha-d'),
                  version(5, 60, 'latest', 'sha-l')]
        # Signed three newer than every image: counted as images, they would have pushed 2 and 3 out.
        signatures = [signature(21, 1, 0.01), signature(22, 2, 0.02), signature(23, 3, 0.03, '.sig'), signature(24, 4, 0.04),
                      signature(25, 5, 0.05), signature(26, 99, 0.06)]
        # A tag that only looks like a signature beside an image's own tag stays an image.
        mixed = version(30, 30, 'sha-m', 'sha256-' + 'e' * 64)
        self.assertEqual(self.run_cleanup(images + signatures + [mixed]), {4, 24, 26, 30})


PROMOTE = ROOT / '.github/scripts/promote-server-image.py'
COMMIT = 'a' * 40
MAIN = 'f' * 40
NIGHTLY = 'sha256:' + 'b' * 64
STABLE = 'sha256:' + 'c' * 64
INDEX = 'application/vnd.oci.image.index.v1+json'


class PromoteChecks(unittest.TestCase):
    """messages-server-promote.yml's script, against a stand-in for GitHub, the registry and git."""

    def module(self):
        import importlib.util
        spec = importlib.util.spec_from_file_location('promote_server_image', PROMOTE)
        module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(module)
        return module

    def world(self):
        old = 'sha-' + 'd' * 40 + '-run-99-1'
        return {
            'run': {'path': '.github/workflows/messages-server.yml', 'head_branch': 'main', 'head_sha': COMMIT, 'event': 'push',
                    'created_at': '2026-11-10T08:00:00Z'},
            'jobs': [{'name': 'enabled', 'conclusion': 'success'}, {'name': 'image', 'conclusion': 'success'}],
            'compare': 'ahead',
            'project': '<Project><PropertyGroup><Version>0.1.453</Version></PropertyGroup></Project>',
            'project_path': 'src/MessageLink.App/MessageLink.App.csproj',
            # What the public registry serves, by tag or digest; its tag listing is every key but the digests.
            'registry': {NIGHTLY: (NIGHTLY, INDEX), 'nightly': (NIGHTLY, INDEX), 'sha-' + COMMIT + '-run-123-1': (NIGHTLY, INDEX),
                         'latest': (STABLE, INDEX), 'latest-google': (STABLE, INDEX), '0.1.400': (STABLE, INDEX), old: (STABLE, INDEX),
                         old + '-google': (STABLE, INDEX), 'sha256-' + 'b' * 64: ('sha256:' + '9' * 64, 'application/vnd.oci.image.manifest.v1+json')},
        }

    def run_script(self, action, world, extra=None):
        module = self.module()
        module.RETRY_DELAY = 0
        self.grants = 0
        class Response(io.BytesIO):
            def __init__(self, body=b'', headers=None):
                super().__init__(body)
                self.headers = headers or {}
        def respond(request, timeout):
            url = request.full_url
            def missing(code=404):
                raise urllib.error.HTTPError(url, code, 'synthetic', {}, io.BytesIO())
            if url.startswith('https://ghcr.io/token'):
                self.grants += 1
                return Response(json.dumps({'token': 'pull'}).encode())
            # The listing comes in two pages, the first naming the second as the registry does (relative, or absolute when the world says so).
            listing = 'https://ghcr.io/v2/example/messages-server/tags/list'
            if url.startswith(listing):
                tags = [tag for tag in world['registry'] if not tag.startswith('sha256:')]
                half = len(tags) // 2
                if url == listing + '?n=1000':
                    if not half:
                        return Response(json.dumps({'tags': tags}).encode())
                    following = world.get('link_origin', '') + '/v2/example/messages-server/tags/list?last=' + tags[half - 1] + '&n=1000'
                    return Response(json.dumps({'tags': tags[:half]}).encode(), {'Link': '<' + following + '>; rel="next"'})
                return Response(json.dumps({'tags': tags[half:]}).encode())
            if url.startswith('https://ghcr.io/v2/example/messages-server/manifests/'):
                # A registry error for a reference: the next one queued for it, until none are left.
                errors = world.get('errors', {}).get(url.rsplit('/', 1)[1])
                if errors:
                    missing(errors.pop(0))
                found = world['registry'].get(url.rsplit('/', 1)[1])
                if found is None:
                    missing()
                return Response(headers={'Docker-Content-Digest': found[0], 'Content-Type': found[1]})
            path = url.removeprefix('https://api.github.com')
            if path == '/repos/Example/app/actions/runs/123':
                return Response(json.dumps(world['run']).encode()) if world['run'] else missing()
            if path.startswith('/repos/Example/app/actions/runs/123/attempts/1/jobs'):
                return Response(json.dumps({'jobs': world['jobs']}).encode())
            if path == '/repos/Example/app/compare/' + COMMIT + '...' + MAIN:
                return Response(json.dumps({'status': world['compare']}).encode())
            if path == '/repos/Example/app/contents/' + world['project_path'] + '?ref=' + COMMIT:
                return Response(world['project'].encode())
            missing()
        with tempfile.TemporaryDirectory() as folder:
            env = {'GITHUB_REPOSITORY_OWNER': 'Example', 'GITHUB_REPOSITORY': 'Example/app', 'GITHUB_SHA': MAIN,
                   'GH_TOKEN': 'synthetic',
                   'GITHUB_OUTPUT': folder + '/output', 'GITHUB_STEP_SUMMARY': folder + '/summary'}
            env.update(extra or {})
            with patch('urllib.request.urlopen', respond), patch('sys.stdout', io.StringIO()):
                getattr(module, action)(env)
            output = Path(env['GITHUB_OUTPUT'])
            return output.read_text() if output.exists() else ''

    def test_a_published_nightly_from_main_is_promoted_by_tag_or_digest(self):
        for given in ['sha-' + COMMIT + '-run-123-1', 'sha-' + COMMIT + '-run-123-1-google', NIGHTLY,
                      'ghcr.io/example/messages-server:sha-' + COMMIT + '-run-123-1', ' ghcr.io/example/messages-server@' + NIGHTLY + '\n']:
            with self.subTest(given=given):
                output = self.run_script('check', self.world(), {'INPUT_IMAGE': given})
                self.assertIn('image=ghcr.io/example/messages-server\n', output)
                self.assertIn('digest=' + NIGHTLY + '\n', output)
                self.assertIn('commit=' + COMMIT + '\n', output)
                self.assertIn('tags<<TAGS\nlatest\nTAGS\n', output)

    def test_anything_else_is_refused_before_a_tag_moves(self):
        def change(**changes):
            world = self.world()
            for key, value in changes.items():
                if key in ('run', 'jobs', 'registry') and callable(value):
                    value(world[key])
                else:
                    world[key] = value
            return world
        given = 'sha-' + COMMIT + '-run-123-1'
        cases = {
            'a stable tag': (self.world(), 'latest'),
            'nightly by name': (self.world(), 'nightly'),
            'a shell word': (self.world(), given + '; echo'),
            'an unknown digest': (self.world(), 'sha256:' + 'e' * 64),
            'a tag of no image': (self.world(), 'sha-' + 'e' * 40 + '-run-123-1'),
            'an image no build tagged': (change(registry=lambda registry: registry.pop('sha-' + COMMIT + '-run-123-1')), NIGHTLY),
            'two builds on one image': (change(registry=lambda registry: registry.update({'sha-' + 'e' * 40 + '-run-7-1': (NIGHTLY, INDEX)})), NIGHTLY),
            'two builds, given by tag': (change(registry=lambda registry: registry.update({'sha-' + 'e' * 40 + '-run-7-1': (NIGHTLY, INDEX)})), given),
            'a run that is not there': (change(run=None), given),
            'another workflow': (change(run=lambda run: run.update(path='.github/workflows/other.yml')), given),
            'another branch': (change(run=lambda run: run.update(head_branch='work')), given),
            'another commit': (change(run=lambda run: run.update(head_sha='e' * 40)), given),
            'a pull request': (change(run=lambda run: run.update(event='pull_request')), given),
            'an image job that failed': (change(jobs=[{'name': 'image', 'conclusion': 'failure'}]), given),
            'a commit no longer on main': (change(compare='diverged'), given),
            'a version that is not a tag': (change(project='<Project><Version>1.0</Version></Project>'), given),
            'a bare manifest': (change(registry=lambda registry: registry.update({NIGHTLY: (NIGHTLY, 'application/vnd.oci.image.manifest.v1+json')})), given),
            'not in the public registry': (change(registry={}), given),
        }
        for name, (world, image) in cases.items():
            with self.subTest(name):
                with self.assertRaises(SystemExit) as refused:
                    self.run_script('check', world, {'INPUT_IMAGE': image})
                self.assertIn('Refusing to promote', str(refused.exception.code))

    # Only a 404 means a tag is not there: a busy registry is asked again, and a registry still failing stops the run, so an
    # error on another build's tag can never pass a digest off as one build's alone. The run asks for one pull grant, and follows the registry's
    # own next page whether it names it relative or absolute.
    def test_registry_errors_fail_closed_and_pages_stay_on_the_registry(self):
        given = 'sha-' + COMMIT + '-run-123-1'
        other = 'sha-' + 'e' * 40 + '-run-7-1'
        world = self.world()
        world['registry'][other] = (NIGHTLY, INDEX)
        world['errors'] = {other: [503, 503, 503]}
        with self.assertRaises(urllib.error.HTTPError):
            self.run_script('check', world, {'INPUT_IMAGE': given})
        world = self.world()
        world['errors'] = {given: [429, 502], 'sha-' + 'd' * 40 + '-run-99-1': [500]}
        world['link_origin'] = 'https://ghcr.io'
        self.assertIn('digest=' + NIGHTLY + '\n', self.run_script('check', world, {'INPUT_IMAGE': given}))
        self.assertEqual(self.grants, 1)
        world = self.world()
        world['link_origin'] = 'https://elsewhere.example'
        with self.assertRaises(SystemExit) as refused:
            self.run_script('check', world, {'INPUT_IMAGE': given})
        self.assertIn('next page elsewhere', str(refused.exception.code))

    # The signature step itself, with cosign standing in: a failed verification stops the promotion, and a passing one asked for main's image
    # workflow at the build's commit.
    def test_a_failed_signature_check_stops_the_promotion(self):
        step = next(step for step in self.steps() if 'cosign verify "$IMAGE@$DIGEST"' in step)
        run = textwrap.dedent(step.split('\n        run: |\n', 1)[1])
        for code in [1, 0]:
            with self.subTest(code=code), tempfile.TemporaryDirectory() as folder:
                commands = Path(folder) / 'commands'
                commands.mkdir()
                (commands / 'cosign').write_text('#!/bin/sh\nprintf "%s\\n" "$@" > "$CALLS"\nexit ' + str(code) + '\n')
                (commands / 'cosign').chmod(0o755)
                env = {'PATH': str(commands) + ':/usr/bin:/bin', 'CALLS': folder + '/calls', 'GITHUB_STEP_SUMMARY': folder + '/summary',
                       'GITHUB_REPOSITORY': 'Example/app', 'IMAGE': 'ghcr.io/example/messages-server', 'DIGEST': NIGHTLY, 'COMMIT': COMMIT}
                # GitHub runs a step's script with bash -e.
                result = subprocess.run(['bash', '-e', '-c', run], env=env, capture_output=True, text=True)
                self.assertEqual(result.returncode != 0, code != 0, result.stderr)
                self.assertEqual(Path(folder, 'summary').exists(), code == 0)
                arguments = Path(folder, 'calls').read_text().splitlines()
                self.assertEqual(arguments[:2], ['verify', 'ghcr.io/example/messages-server@' + NIGHTLY])
                self.assertIn('https://github.com/Example/app/.github/workflows/messages-server.yml@refs/heads/main', arguments)
                self.assertEqual(arguments[arguments.index('--certificate-github-workflow-sha') + 1], COMMIT)

    def test_verify_needs_every_stable_tag_on_the_digest(self):
        tags = 'latest\n'
        promoted = {tag: (NIGHTLY, INDEX) for tag in tags.split()}
        world = self.world()
        world['registry'] = promoted
        self.run_script('verify', world, {'IMAGE': 'ghcr.io/example/messages-server', 'DIGEST': NIGHTLY, 'TAGS': tags})
        for tag in tags.split():
            with self.subTest(tag=tag):
                world['registry'] = dict(promoted)
                world['registry'][tag] = (STABLE, INDEX)
                with self.assertRaises(SystemExit):
                    self.run_script('verify', world, {'IMAGE': 'ghcr.io/example/messages-server', 'DIGEST': NIGHTLY, 'TAGS': tags})

    def steps(self):
        """The promote workflow's steps, each as its text, in order."""
        text = PROMOTE_WORKFLOW.read_text()
        body = text.split('\n    steps:\n', 1)[1]
        return ['      - ' + step for step in body.split('\n      - ')[1:]]

    # Since the Linux release: everything that can fail comes before a tag moves, and a dry run moves and publishes nothing.
    def test_workflow_checks_and_packages_before_a_tag_moves_and_publishes_after(self):
        steps = self.steps()
        def at(text):
            found = [i for i, step in enumerate(steps) if text in step]
            self.assertEqual(len(found), 1, text)
            return found[0]
        token = at('publish-linux.sh check')
        tagged = at('publish-linux.sh tag')
        package = at('package-linux.sh --image')
        retag = at('docker buildx imagetools create')
        verify = at('promote-server-image.py verify')
        publish = at('publish-linux.sh publish')
        self.assertLess(at('check_install.py PromoteChecks LinuxPackageChecks'), at('promote-server-image.py check'))
        # Signed by main's image workflow at the build's commit, checked in a dry run too, before anything else can fail or move.
        signed = at('cosign verify "$IMAGE@$DIGEST"')
        self.assertIn('--certificate-identity "https://github.com/$GITHUB_REPOSITORY/.github/workflows/messages-server.yml@refs/heads/main"', steps[signed])
        self.assertIn('--certificate-github-workflow-sha "$COMMIT"', steps[signed])
        self.assertLess(at('promote-server-image.py check'), signed)
        self.assertLess(signed, token)
        self.assertLess(token, tagged)
        self.assertLess(tagged, package)
        self.assertLess(package, retag)
        self.assertLess(retag, verify)
        self.assertLess(verify, publish)
        # Every step that needs the release token, logs in, moves a tag or publishes is skipped in a dry run; only a dry run keeps the package.
        for i, step in enumerate(steps):
            moves = any(word in step for word in ['imagetools', 'promote-server-image.py verify',
                                                  'docker/login-action', 'docker/setup-buildx-action', 'publish-linux.sh'])
            with self.subTest(step=i):
                self.assertEqual(moves, "if: ${{ !inputs.dry_run }}" in step, step)
                self.assertEqual('upload-artifact' in step, "if: ${{ inputs.dry_run }}" in step, step)
        # The token reaches gh through the environment alone, and no input or step output is put into a script's text.
        for step in steps:
            if '\n        run: ' in step:
                run = step.split('\n        run: ', 1)[1]
                self.assertNotIn('${{', run, step)
        self.assertNotIn('--clobber', PROMOTE_WORKFLOW.read_text())

    def test_only_a_real_promotion_joins_the_image_workflows_group(self):
        text = PROMOTE_WORKFLOW.read_text()
        group = text.split('\nconcurrency:\n  group: ', 1)[1].split('\n', 1)[0]
        self.assertEqual(group, "${{ inputs.dry_run && format('messages-server-promote-dry-run-{0}', github.run_id) || 'messages-server-ghcr' }}")
        self.assertNotIn('workflow_call', text)
        self.assertIn('\n      dry_run:\n', text)
        self.assertIn('\n        default: false\n        type: boolean\n', text)

    # A build never releases: latest moves and a release is published only when the promote workflow is run by hand.
    def test_a_build_never_releases(self):
        text = WORKFLOW.read_text()
        self.assertNotIn('uses: ./.github/workflows/', text)
        self.assertNotIn('messages-server-promote.yml\n', text)
        self.assertNotIn('contents: write', text)
        # The image workflow and a promotion share one group, so a promotion never meets a build or its cleanup.
        self.assertIn('\n    concurrency:\n      group: messages-server-ghcr\n', text.split('\n  image:\n', 1)[1])

    def test_only_a_dispatch_can_publish_the_requested_commit(self):
        text = WORKFLOW.read_text()
        self.assertNotRegex(text, r'(?m)^  (push|schedule|pull_request_target):')
        image = text.split('\n  image:\n', 1)[1]
        self.assertIn("if: github.event_name == 'workflow_dispatch' && github.ref == 'refs/heads/main'", image)
        self.assertIn('EXPECTED: ${{ inputs.commit }}', image)
        self.assertLess(image.index('test "$GITHUB_SHA" = "$EXPECTED"'), image.index('docker/login-action'))


PROMOTE_WORKFLOW = ROOT / '.github/workflows/messages-server-promote.yml'
PACKAGE_SCRIPT = ROOT / 'docker/messages-server/release/package-linux.sh'
PUBLISH_SCRIPT = ROOT / 'docker/messages-server/release/publish-linux.sh'
INSTALL_FILES = ['install.sh', 'uninstall.sh', 'update.sh', 'messages-server.service', 'messages-server-update.service',
                 'messages-server-update.timer', 'google.conf', 'README.md']
EXECUTABLE = {'messages-server', 'mlink', 'messenger-helper', 'instagram-helper', 'gmessages-helper', 'gvoice-helper',
              'messages-tailnet', 'messages-video-still', 'install.sh', 'uninstall.sh', 'update.sh', 'createdump'}
PACKAGE_IMAGE = 'ghcr.io/example/messages-server@' + NIGHTLY
COMMIT_TIME = 1762934400
LONG_MODULE = 'github.com/example-organization/a-rather-long-module-name-for-the-door/v2@v2.13.0-20261101000000-0123456789ab'

# The package script's Docker: pull, create, the revision label, cp of /app from a stand-in tree, rm.
PACKAGE_DOCKER = r'''#!/usr/bin/env python3
import json, os, re, shutil, sys
a = sys.argv[1:]
with open(os.environ['CALLS'], 'a') as log:
    log.write(json.dumps(a) + '\n')
if a[:2] == ['buildx', 'create']:
    assert '--driver' in a and a[a.index('--driver') + 1] == 'docker-container', a
    assert '--driver-opt' in a and re.fullmatch(r'image=moby/buildkit:v\d+\.\d+\.\d+@sha256:[0-9a-f]{64}', a[a.index('--driver-opt') + 1]), a
elif a[:3] == ['buildx', 'imagetools', 'inspect']:
    revision = os.environ.get('IMAGE_REVISION', '')
    labels = {'org.opencontainers.image.revision': revision} if revision else {}
    print(json.dumps({'linux/amd64': {'config': {'Labels': labels}}}))
elif a[:2] == ['buildx', 'build']:
    output = a[a.index('--output') + 1]
    assert output.startswith('type=local,dest='), a
    dockerfile = open(a[a.index('-f') + 1]).read()
    assert 'COPY --from=image /app/ /' in dockerfile, dockerfile
    shutil.copytree(os.environ['IMAGE_APP'], output[len('type=local,dest='):], symlinks=True, dirs_exist_ok=True)
elif a[:2] == ['buildx', 'rm']:
    pass
else:
    sys.exit('unexpected docker ' + ' '.join(a))
'''

# The publish script's gh, over a JSON file standing in for the repository's releases. They are immutable once published, as the
# repository's are: nothing is uploaded to a published release, and GitHub's lookup by tag finds only a published one.
PUBLISH_GH = r'''#!/usr/bin/env python3
import hashlib, json, os, re, sys
a = sys.argv[1:]
with open(os.environ['CALLS'], 'a') as log:
    log.write(json.dumps(a) + '\n')
path = os.environ['RELEASES']
state = json.load(open(path))
releases = state['releases']
def save():
    json.dump(state, open(path, 'w'))
def fail(text):
    sys.stderr.write('gh: ' + text + '\n')
    sys.exit(1)
def by_id(number):
    found = [release for release in releases if release['id'] == number]
    if not found:
        fail('Not Found (HTTP 404)')
    return found[0]
def starter_id(name):
    return str(2000000 + int(hashlib.sha256(name.encode()).hexdigest()[:8], 16) % 1000000)
def field(name):
    for flag in ('-f', '-F'):
        for index, word in enumerate(a[:-1]):
            if word == flag and a[index + 1].startswith(name + '='):
                return a[index + 1][len(name) + 1:]
    return None
repo = 'repos/example/app'
if a[0] == 'api':
    method = a[a.index('-X') + 1] if '-X' in a else 'GET'
    target = [word for word in a[1:] if word.startswith('repos/')][0]
    jq = a[a.index('--jq') + 1] if '--jq' in a else ''
    if state.get('auth') == 'expired':
        fail('Bad credentials (HTTP 401)')
    if target == repo and method == 'GET':
        print('example/app')
    elif target == repo + '/releases' and method == 'POST':
        if not state.get('write', True):
            fail('Resource not accessible by personal access token (HTTP 403)')
        assert field('draft') == 'true', a
        tag = field('tag_name')
        if tag.startswith('release-write-check-'):
            state['drafts'] = state.get('drafts', 0) + 1
            save()
            print(77)
        else:
            assert field('make_latest') == 'false', a
            assert tag in state['tags'], 'a release made before its tag: ' + tag
            number = 100 + len(releases)
            releases.append({'tag': tag, 'id': number, 'draft': True, 'assets': {}, 'title': field('name'), 'notes': field('body')})
            save()
            print(number)
    elif target == repo + '/releases/77' and method == 'DELETE':
        state['drafts'] -= 1
        save()
    elif target.startswith(repo + '/releases?') and method == 'GET':
        assert '--paginate' in a, a
        tag = re.search(r'tag_name == "([^"]+)"', jq).group(1)
        for release in releases:
            if release['tag'] == tag:
                print(str(release['id']) + ' ' + ('true' if release['draft'] else 'false'))
    elif target.startswith(repo + '/git/ref/tags/'):
        name = target.rsplit('/', 1)[1]
        if name not in state['tags']:
            # gh writes GitHub's error body to stdout even with --jq, as the first promote on the new repository showed.
            print('{"message":"Not Found","status":"404"}')
            fail('Not Found (HTTP 404)')
        print(state.get('tag_commits', {}).get(name, os.environ['COMMIT']))
    elif target == repo + '/git/refs' and method == 'POST':
        if state.get('tag_refused'):
            fail('refusing to allow a GitHub App to create or update workflow without workflows permission (HTTP 422)')
        name = field('ref').removeprefix('refs/tags/')
        state['tags'].append(name)
        state.setdefault('tag_commits', {})[name] = field('sha')
        save()
        print('refs/tags/' + name)
    elif target.startswith(repo + '/releases/tags/'):
        fail('unexpected lookup by tag, which finds no draft')
    elif target == repo + '/releases/latest':
        print(state.get('latest') or '')
    elif re.fullmatch(repo + r'/releases/\d+', target) and method == 'GET':
        release = by_id(int(target.rsplit('/', 1)[1]))
        for index, (name, digest) in enumerate(release['assets'].items()):
            print(name + ' uploaded ' + digest + ' ' + str(1000 + index))
        # An upload that failed part way, as GitHub leaves it: a starter with no digest, under an id of its own that removing another leaves as it is.
        for name in release.get('starters', []):
            print(name + ' starter - ' + starter_id(name))
    elif re.fullmatch(repo + r'/releases/assets/2\d{6}', target) and method == 'DELETE':
        asset = target.rsplit('/', 1)[1]
        holder = [release for release in releases if any(starter_id(name) == asset for name in release.get('starters', []))][0]
        assert holder['draft'], a
        holder['starters'] = [name for name in holder['starters'] if starter_id(name) != asset]
        save()
    elif re.fullmatch(repo + r'/releases/\d+', target) and method == 'PATCH':
        release = by_id(int(target.rsplit('/', 1)[1]))
        assert release['draft'] and field('draft') == 'false' and field('make_latest') == 'true', a
        release['draft'] = False
        state['latest'] = release['tag']
        save()
    else:
        fail('unexpected ' + method + ' ' + target)
elif a[0] == 'release':
    tag = a[2]
    assert a[a.index('--repo') + 1] == 'example/app', a
    found = [release for release in releases if release['tag'] == tag]
    if len(found) != 1:
        fail('release not found')
    release = found[0]
    if a[1] == 'upload':
        assert '--clobber' not in a, a
        for file in a[5:]:
            name = os.path.basename(file)
            if not release['draft']:
                fail('Cannot upload assets to an immutable release (HTTP 422)')
            if name in release['assets'] or name in release.get('starters', []):
                fail('asset under the same name already exists: ' + name)
            if state.get('upload_fails_at') == name:
                release.setdefault('starters', []).append(name)
                save()
                fail('upload failed (HTTP 502)')
            release['assets'][name] = 'sha256:' + hashlib.sha256(open(file, 'rb').read()).hexdigest()
            save()
    elif a[1] == 'edit':
        assert a[5:] == ['--latest'] and not release['draft'], a
        state['latest'] = tag
    else:
        fail('unexpected release ' + a[1])
    save()
else:
    fail('unexpected ' + a[0])
'''


class GuideChecks(unittest.TestCase):
    """README.md's own commands and links."""

    guide = (ROOT / 'docker/messages-server/README.md').read_text(encoding='utf-8')

    # A template saved by an earlier install names where that server's data is. Replaced, the container would start on empty data beside its old keys.
    def test_the_by_hand_template_never_replaces_a_saved_one(self):
        section = self.guide.split('## Run it by hand\n')[1].split('\n## ')[0]
        command = next(block for block in re.findall(r'```sh\n(.*?)```', section, re.DOTALL) if 'templates-user' in block)
        with tempfile.TemporaryDirectory(prefix='messages-by-hand-') as temp:
            command = command.replace('/boot/config/plugins/dockerMan/templates-user', temp)
            saved = Path(temp) / 'my-messages-server.xml'
            subprocess.run(['sh', '-c', command], cwd=ROOT, check=True)
            self.assertIn('<Repository>messages-server:local</Repository>', saved.read_text())
            saved.write_text('the template an earlier install saved')
            again = subprocess.run(['sh', '-c', command], cwd=ROOT, capture_output=True, text=True)
            self.assertEqual(saved.read_text(), 'the template an earlier install saved')
            self.assertIn('my-messages-server.xml', again.stderr)

    # GitHub numbers a repeated heading's later ones, so a link to its plain name lands on the first.
    def test_each_link_within_the_guide_names_one_heading(self):
        text = re.sub(r'```.*?```', '', self.guide, flags=re.DOTALL)
        slugs = [re.sub(r'[^\w\- ]', '', heading.lower()).replace(' ', '-') for heading in re.findall(r'^#+ (.+)$', text, re.MULTILINE)]
        for link in sorted(set(re.findall(r'\]\(#([^)]+)\)', text))):
            with self.subTest(link):
                self.assertEqual(slugs.count(link), 1)


class LinuxPackageChecks(unittest.TestCase):
    """docker/messages-server/release: the Linux package made from an image's /app, and its release. Docker and gh are stand-ins."""

    def fake_app(self, folder):
        app = folder / 'app'
        files = {
            'messages-server': 0o700, 'mlink': 0o755, 'messenger-helper': 0o755, 'instagram-helper': 0o755, 'gmessages-helper': 0o755,
            'gvoice-helper': 0o755, 'messages-tailnet': 0o755, 'messages-video-still': 0o755, 'createdump': 0o755, 'libSkiaSharp.so': 0o755, 'messages-server.dll': 0o600,
            'Zeta.dll': 0o664, 'alpha.dll': 0o644, 'messages-server.deps.json': 0o644,
            'licenses/THIRD_PARTY_NOTICES.md': 0o644, 'licenses/SMBLibrary/NOTICE.txt': 0o644, 'licenses/tailnet/go/LICENSE': 0o644,
            'licenses/tailnet/' + LONG_MODULE + '/LICENSE': 0o444,
            'install/assets/app-icon.png': 0o644, 'install/docker/messages-server/chrome-seccomp.json': 0o644,
        }
        for name, mode in files.items():
            target = app / name
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(('synthetic ' + name + '\n').encode())
            target.chmod(mode)
        (app / 'licenses').chmod(0o700)
        return app, [name for name in files if not name.startswith('install/')]

    def fake_source(self, folder):
        source = folder / 'source'
        for relative in ['docker/messages-server/systemd/' + name for name in INSTALL_FILES] + \
                        ['docker/messages-server/chrome-policy.json', 'docker/messages-server/proxmox/install-proxmox.sh']:
            target = source / relative
            target.parent.mkdir(parents=True, exist_ok=True)
            text = (ROOT / relative).read_bytes().replace(b'\r\n', b'\n')
            # A Windows checkout: CRLF endings and a byte order mark, which the package must not carry.
            target.write_bytes(b'\xef\xbb\xbf' + text.replace(b'\n', b'\r\n'))
        project = source / 'src/MessageLink.App/MessageLink.App.csproj'
        project.parent.mkdir(parents=True)
        project.write_text('<Project>\r\n  <PropertyGroup>\r\n    <Version>0.1.453</Version>\r\n  </PropertyGroup>\r\n</Project>\r\n')
        return source

    def package(self, folder, app, source, out, image=PACKAGE_IMAGE, revision=COMMIT, extra_env=None):
        bin_dir = folder / 'bin'
        bin_dir.mkdir(exist_ok=True)
        (bin_dir / 'docker').write_text(PACKAGE_DOCKER)
        (bin_dir / 'docker').chmod(0o755)
        key = folder / 'signing-key'
        if not key.exists():
            subprocess.run(['ssh-keygen', '-q', '-t', 'ed25519', '-N', '', '-C', 'synthetic', '-f', str(key)], check=True)
        env = {'PATH': str(bin_dir) + ':/usr/local/bin:/usr/bin:/bin', 'CALLS': str(folder / 'calls'), 'IMAGE_APP': str(app),
               'IMAGE_REVISION': revision, 'GITHUB_OUTPUT': str(folder / 'output'), 'TMPDIR': str(folder),
               'MESSAGES_PACKAGE_SIGNING_KEY': str(key)}
        env.update(extra_env or {})
        return subprocess.run(['bash', str(PACKAGE_SCRIPT), '--image', image, '--commit', COMMIT, '--time', str(COMMIT_TIME),
                               '--source', str(source), '--out', str(out)], env=env, capture_output=True, text=True)

    def test_the_package_is_the_images_app_with_the_install_files_laid_out_as_packages_are(self):
        with tempfile.TemporaryDirectory() as temp:
            folder = Path(temp)
            app, programs = self.fake_app(folder)
            source = self.fake_source(folder)
            out = folder / 'out'
            result = self.package(folder, app, source, out)
            self.assertEqual(result.returncode, 0, result.stderr)
            name = 'messages-server-0.1.453-linux-x64'
            self.assertEqual(sorted(path.name for path in out.iterdir()),
                             sorted([name + '.tar.gz', name + '.tar.gz.sha256', name + '.tar.gz.sig', 'messages-server-linux-x64.tar.gz',
                                     'messages-server-linux-x64.tar.gz.sha256', 'messages-server-linux-x64.tar.gz.sig', 'install-proxmox.sh', 'install-proxmox.sh.sig']))
            # Signed by the key it was given, as update.sh and install-proxmox.sh check it, under both names.
            public = (folder / 'signing-key.pub').read_text().split()
            (folder / 'allowed').write_text('message-link-release ' + public[0] + ' ' + public[1] + '\n')
            for signed in [name + '.tar.gz', 'messages-server-linux-x64.tar.gz']:
                with open(out / signed, 'rb') as body:
                    verify = subprocess.run(['ssh-keygen', '-Y', 'verify', '-f', str(folder / 'allowed'), '-I', 'message-link-release',
                                             '-n', 'message-link-package', '-s', str(out / (signed + '.sig'))], stdin=body, capture_output=True)
                self.assertEqual(verify.returncode, 0, verify.stderr)
            # The Proxmox installer's own signature, under its own namespace: it checks as the script, and never as a package.
            for namespace, passes in [('message-link-script', True), ('message-link-package', False)]:
                with open(out / 'install-proxmox.sh', 'rb') as body:
                    verify = subprocess.run(['ssh-keygen', '-Y', 'verify', '-f', str(folder / 'allowed'), '-I', 'message-link-release',
                                             '-n', namespace, '-s', str(out / 'install-proxmox.sh.sig')], stdin=body, capture_output=True)
                self.assertEqual(verify.returncode == 0, passes, namespace)
            archive = out / (name + '.tar.gz')
            data = archive.read_bytes()
            self.assertEqual(data[:3], b'\x1f\x8b\x08')
            self.assertEqual(data[4:8], b'\0\0\0\0', 'gzip carries a timestamp')
            self.assertFalse(data[3] & 0x08, 'gzip carries a file name')
            import hashlib
            digest = hashlib.sha256(data).hexdigest()
            self.assertEqual((out / (name + '.tar.gz.sha256')).read_text(), digest + '  ' + name + '.tar.gz\n')
            self.assertEqual((out / 'messages-server-linux-x64.tar.gz').read_bytes(), data)
            self.assertEqual((out / 'messages-server-linux-x64.tar.gz.sha256').read_text(), digest + '  messages-server-linux-x64.tar.gz\n')
            self.assertEqual((out / 'install-proxmox.sh').read_bytes(),
                             (ROOT / 'docker/messages-server/proxmox/install-proxmox.sh').read_bytes().replace(b'\r\n', b'\n'))
            self.assertIn('version=0.1.453\npackage=' + name + '\nsha256=' + digest + '\n', (folder / 'output').read_text())
            # Read through a BuildKit container of its own: linux/amd64 by digest, and the builder removed after.
            calls = [json.loads(line) for line in (folder / 'calls').read_text().splitlines()]
            self.assertTrue(all(call[0] == 'buildx' for call in calls), calls)
            self.assertEqual(calls[0][:2], ['buildx', 'create'])
            builder = calls[0][calls[0].index('--name') + 1]
            self.assertEqual(calls[1], ['buildx', 'imagetools', 'inspect', '--builder', builder, PACKAGE_IMAGE, '--format', '{{ json .Image }}'])
            build = calls[2]
            self.assertEqual(build[:2], ['buildx', 'build'])
            self.assertEqual(build[build.index('--platform') + 1], 'linux/amd64')
            self.assertEqual(calls[-1], ['buildx', 'rm', builder])

            with tarfile.open(archive, 'r:gz') as tar:
                members = tar.getmembers()
                contents = {member.name: tar.extractfile(member).read() for member in members if member.isfile()}
            names = [member.name for member in members]
            self.assertEqual(names[0], name)
            self.assertEqual(names, sorted(names, key=str.encode))
            folders = {name + '/' + '/'.join(parts[:i]) for parts in (program.split('/') for program in programs + INSTALL_FILES)
                       for i in range(1, len(parts))}
            expected = {name} | folders | {name + '/' + file for file in programs + INSTALL_FILES + ['chrome-policy.json']}
            self.assertEqual(set(names), expected)
            self.assertNotIn(name + '/install', names)
            self.assertTrue(any(len(entry) > 100 for entry in names))
            for member in members:
                with self.subTest(member=member.name):
                    relative = member.name[len(name) + 1:]
                    self.assertTrue(member.isdir() or member.isfile())
                    self.assertEqual((member.uid, member.gid, member.uname, member.gname), (0, 0, 'root', 'root'))
                    self.assertEqual(member.mtime, COMMIT_TIME)
                    self.assertEqual(member.mode, 0o755 if member.isdir() or relative in EXECUTABLE else 0o644)
                    self.assertNotIn('atime', member.pax_headers)
                    self.assertNotIn('ctime', member.pax_headers)
            for file in INSTALL_FILES + ['chrome-policy.json']:
                with self.subTest(file=file):
                    body = contents[name + '/' + file]
                    self.assertNotIn(b'\r', body)
                    self.assertFalse(body.startswith(b'\xef\xbb\xbf'))
            self.assertEqual(contents[name + '/messages-server'], b'synthetic messages-server\n')
            # install-proxmox.sh's own test of a package.
            self.assertRegex(name, r'^messages-server-[0-9A-Za-z.+-]+-linux-x64$')
            for member in ['install.sh', 'messages-server', 'messages-tailnet', 'gmessages-helper']:
                self.assertIn(name + '/' + member, contents)

            # The same image and commit give the same bytes, whatever the files' times and modes on the runner.
            os.utime(app / 'mlink', (1, 1))
            (app / 'alpha.dll').chmod(0o600)
            again = folder / 'again'
            result = self.package(folder, app, source, again)
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertEqual((again / (name + '.tar.gz')).read_bytes(), data)

    def test_anything_unexpected_stops_the_package(self):
        cases = {
            'an image named by tag': dict(image='ghcr.io/example/messages-server:latest'),
            'an image from another commit': dict(revision='e' * 40),
            'an image without its revision': dict(revision=''),
            'an app without the tailnet door': dict(remove='messages-tailnet'),
            'an app without mlink': dict(remove='mlink'),
            'a link in the app': dict(link='helper-link'),
            'an app that already holds install.sh': dict(add='install.sh'),
            'a checkout without the update': dict(source_remove='docker/messages-server/systemd/update.sh'),
            'a checkout without install-proxmox.sh': dict(source_remove='docker/messages-server/proxmox/install-proxmox.sh'),
            'a version that is not three numbers': dict(version='1.0'),
            'an output folder in use': dict(used=True),
        }
        for label, case in cases.items():
            with self.subTest(label), tempfile.TemporaryDirectory() as temp:
                folder = Path(temp)
                app, _ = self.fake_app(folder)
                source = self.fake_source(folder)
                if 'remove' in case:
                    (app / case['remove']).unlink()
                if 'link' in case:
                    (app / case['link']).symlink_to('messages-server')
                if 'add' in case:
                    (app / case['add']).write_text('from the image\n')
                if 'source_remove' in case:
                    (source / case['source_remove']).unlink()
                if 'version' in case:
                    (source / 'src/MessageLink.App/MessageLink.App.csproj').write_text('<Project><Version>' + case['version'] + '</Version></Project>')
                out = folder / 'out'
                if case.get('used'):
                    out.mkdir()
                    (out / 'old.tar.gz').write_text('old')
                result = self.package(folder, app, source, out, image=case.get('image', PACKAGE_IMAGE), revision=case.get('revision', COMMIT))
                self.assertNotEqual(result.returncode, 0, result.stdout)
                self.assertIn('package-linux: ', result.stderr)
                published = [path.name for path in out.iterdir()] if out.exists() else []
                self.assertFalse([name for name in published if name.endswith('.sha256')], published)

    def test_a_package_is_never_made_unsigned(self):
        with tempfile.TemporaryDirectory() as temp:
            folder = Path(temp)
            app, _ = self.fake_app(folder)
            source = self.fake_source(folder)
            out = folder / 'out'
            result = self.package(folder, app, source, out, extra_env={'MESSAGES_PACKAGE_SIGNING_KEY': ''})
            self.assertNotEqual(result.returncode, 0)
            self.assertIn('MESSAGES_PACKAGE_SIGNING_KEY', result.stderr)
            self.assertFalse(out.exists() and any(out.iterdir()))

    def test_the_updater_and_the_proxmox_installer_trust_one_release_key(self):
        import re
        keys = {path.name: re.findall(r"^signer='(ssh-ed25519 [A-Za-z0-9+/=]+)'$", path.read_text(), re.M)
                for path in [ROOT / 'docker/messages-server/systemd/update.sh', ROOT / 'docker/messages-server/proxmox/install-proxmox.sh']}
        self.assertTrue(all(len(found) == 1 for found in keys.values()), keys)
        self.assertEqual(len({found[0] for found in keys.values()}), 1, keys)
        update = (ROOT / 'docker/messages-server/systemd/update.sh').read_text()
        # Checked after the .sha256 and before anything is stopped or installed.
        self.assertLess(update.index('sha256sum -c'), update.index('ssh-keygen -Y verify'))
        self.assertLess(update.index('ssh-keygen -Y verify'), update.index('systemctl stop messages-server'))

    def built_assets(self, folder, version='0.1.453', body=b'package'):
        assets = folder / 'assets'
        assets.mkdir()
        import hashlib
        for name in ['messages-server-' + version + '-linux-x64.tar.gz', 'messages-server-linux-x64.tar.gz']:
            (assets / name).write_bytes(body)
            (assets / (name + '.sig')).write_text('signature of ' + name + '\n')
            (assets / (name + '.sha256')).write_text(hashlib.sha256(body).hexdigest() + '  ' + name + '\n')
        (assets / 'install-proxmox.sh').write_text('#!/usr/bin/env bash\n')
        (assets / 'install-proxmox.sh.sig').write_text('signature of install-proxmox.sh\n')
        return assets

    def gh(self, folder, state, arguments, token='synthetic'):
        bin_dir = folder / 'bin'
        bin_dir.mkdir(exist_ok=True)
        (bin_dir / 'gh').write_text(PUBLISH_GH)
        (bin_dir / 'gh').chmod(0o755)
        (folder / 'releases.json').write_text(json.dumps(state))
        calls = folder / 'calls'
        if calls.exists():
            calls.unlink()
        env = {'PATH': str(bin_dir) + ':/usr/local/bin:/usr/bin:/bin', 'CALLS': str(calls), 'RELEASES': str(folder / 'releases.json'),
               'GH_TOKEN': token, 'GITHUB_REPOSITORY': 'example/app', 'GITHUB_RUN_ID': '555', 'TMPDIR': str(folder), 'COMMIT': COMMIT}
        result = subprocess.run(['bash', str(PUBLISH_SCRIPT)] + arguments, env=env, capture_output=True, text=True)
        after = json.loads((folder / 'releases.json').read_text())
        logged = [json.loads(line) for line in calls.read_text().splitlines()] if calls.exists() else []
        return result, after, logged

    def publish_arguments(self, assets, tag='server-' + COMMIT[:12], commit=COMMIT):
        return ['publish', '--tag', tag, '--commit', commit, '--version', '0.1.453', '--image', PACKAGE_IMAGE, '--assets', str(assets)]

    def test_the_token_is_checked_by_a_draft_made_and_removed_before_anything_moves(self):
        with tempfile.TemporaryDirectory() as temp:
            folder = Path(temp)
            result, after, calls = self.gh(folder, {'releases': [], 'tags': []}, ['check'])
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertEqual(after.get('drafts'), 0)
            post = next(call for call in calls if 'POST' in call)
            self.assertIn('tag_name=release-write-check-555', post)
            self.assertNotIn('synthetic', json.dumps(calls) + result.stdout + result.stderr)
            for label, state, token in [('missing', {'releases': [], 'tags': []}, ''),
                                        ('expired', {'releases': [], 'tags': [], 'auth': 'expired'}, 'synthetic'),
                                        ('read only', {'releases': [], 'tags': [], 'write': False}, 'synthetic')]:
                with self.subTest(label):
                    result, after, calls = self.gh(folder, state, ['check'], token)
                    self.assertNotEqual(result.returncode, 0)
                    self.assertIn('contents: write', result.stderr)
                    self.assertIn('docs/release.md', result.stderr)
                    self.assertFalse(after.get('drafts'))
                    if not token:
                        self.assertEqual(calls, [])

    def release(self, tag, assets, draft=False, number=50):
        return {'tag': tag, 'id': number, 'draft': draft, 'assets': assets, 'title': 'Message Link Server 0.1.453', 'notes': ''}

    def test_a_first_promotion_fills_a_draft_then_publishes_it_as_latest(self):
        tag = 'server-' + COMMIT[:12]
        with tempfile.TemporaryDirectory() as temp:
            folder = Path(temp)
            assets = self.built_assets(folder)
            result, after, calls = self.gh(folder, {'releases': [self.release('server-older', {'x': 'sha256:1'})], 'tags': [tag], 'latest': 'server-older'},
                                          self.publish_arguments(assets))
            self.assertEqual(result.returncode, 0, result.stderr)
            release = next(release for release in after['releases'] if release['tag'] == tag)
            self.assertFalse(release['draft'])
            self.assertEqual(release['title'], 'Message Link Server 0.1.453')
            self.assertIn(PACKAGE_IMAGE, release['notes'])
            self.assertLessEqual(len(release['notes'].splitlines()), 2)
            self.assertEqual(set(release['assets']), {'messages-server-0.1.453-linux-x64.tar.gz', 'messages-server-0.1.453-linux-x64.tar.gz.sha256',
                                                      'messages-server-0.1.453-linux-x64.tar.gz.sig', 'messages-server-linux-x64.tar.gz',
                                                      'messages-server-linux-x64.tar.gz.sha256', 'messages-server-linux-x64.tar.gz.sig', 'install-proxmox.sh', 'install-proxmox.sh.sig'})
            self.assertEqual(after['latest'], tag)
            # Made as a draft, every file added to it, and only then published: a published release can't be added to.
            def at(test):
                return next(index for index, call in enumerate(calls) if test(call))
            made = at(lambda call: call[0] == 'api' and 'POST' in call)
            uploaded = at(lambda call: call[:2] == ['release', 'upload'])
            published = at(lambda call: call[0] == 'api' and 'PATCH' in call)
            self.assertLess(made, uploaded)
            self.assertLess(uploaded, published)
            self.assertFalse([call for call in calls if call[:2] == ['release', 'create']])

    def test_a_release_promoted_again_keeps_its_files_and_a_stopped_draft_is_finished(self):
        tag = 'server-' + COMMIT[:12]
        import hashlib
        with tempfile.TemporaryDirectory() as temp:
            folder = Path(temp)
            assets = self.built_assets(folder)
            names = sorted(path.name for path in assets.iterdir())
            def digest(name):
                return 'sha256:' + hashlib.sha256((assets / name).read_bytes()).hexdigest()
            # Promoted again or rolled back to: nothing is added or replaced, it only becomes latest.
            old = {name: 'sha256:' + '0' * 64 for name in names}
            result, after, calls = self.gh(folder, {'releases': [self.release(tag, old)], 'tags': [tag], 'latest': 'server-newer'}, self.publish_arguments(assets))
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertEqual(after['releases'][0]['assets'], old)
            self.assertEqual(after['latest'], tag)
            self.assertFalse([call for call in calls if call[:2] == ['release', 'upload'] or 'POST' in call or 'PATCH' in call])
            # A run stopped during its upload leaves a draft nobody sees; the run again finds it, adds what is missing, then publishes it.
            state = {'releases': [], 'tags': [tag], 'latest': 'server-older', 'upload_fails_at': 'messages-server-linux-x64.tar.gz'}
            result, after, _ = self.gh(folder, state, self.publish_arguments(assets))
            self.assertNotEqual(result.returncode, 0)
            self.assertEqual(after['latest'], 'server-older')
            self.assertTrue(after['releases'][0]['draft'])
            after.pop('upload_fails_at')
            result, after, calls = self.gh(folder, after, self.publish_arguments(assets))
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertEqual(len(after['releases']), 1)
            self.assertFalse(after['releases'][0]['draft'])
            self.assertEqual(after['releases'][0]['assets'], {name: digest(name) for name in names})
            self.assertEqual(after['latest'], tag)
            self.assertFalse([call for call in calls if 'POST' in call])
            # The failed upload GitHub left (a starter) was removed and that file uploaded again.
            self.assertEqual(after['releases'][0].get('starters'), [])
            self.assertTrue([call for call in calls if 'DELETE' in call and '/releases/assets/2' in call[-1]])
            # A draft holding every file, one of them other bytes, is not published either.
            whole = {name: digest(name) for name in names}
            whole['messages-server-linux-x64.tar.gz.sha256'] = 'sha256:' + '3' * 64
            result, after, calls = self.gh(folder, {'releases': [self.release(tag, whole, draft=True)], 'tags': [tag], 'latest': 'server-older'},
                                          self.publish_arguments(assets))
            self.assertNotEqual(result.returncode, 0)
            self.assertIn('different messages-server-linux-x64.tar.gz.sha256', result.stderr)
            self.assertTrue(after['releases'][0]['draft'])
            self.assertEqual(after['latest'], 'server-older')
            # A file an earlier attempt left in the draft with other bytes stops the run: no upload, not published, not latest.
            partial = {'messages-server-linux-x64.tar.gz': 'sha256:' + '1' * 64}
            result, after, calls = self.gh(folder, {'releases': [self.release(tag, partial, draft=True)], 'tags': [tag], 'latest': 'server-older'},
                                          self.publish_arguments(assets))
            self.assertNotEqual(result.returncode, 0)
            self.assertIn('different messages-server-linux-x64.tar.gz', result.stderr)
            self.assertEqual(after['releases'][0]['assets'], partial)
            self.assertTrue(after['releases'][0]['draft'])
            self.assertEqual(after['latest'], 'server-older')

    def test_a_published_release_that_lacks_a_file_or_two_at_one_tag_stop_the_run(self):
        tag = 'server-' + COMMIT[:12]
        with tempfile.TemporaryDirectory() as temp:
            folder = Path(temp)
            assets = self.built_assets(folder)
            for label, releases, words in [('published without a file', [self.release(tag, {'install-proxmox.sh': 'sha256:' + '2' * 64})], 'lacks'),
                                           ('two at one tag', [self.release(tag, {}, draft=True), self.release(tag, {}, draft=True, number=51)], 'more than one')]:
                with self.subTest(label):
                    result, after, calls = self.gh(folder, {'releases': releases, 'tags': [tag], 'latest': 'server-older'}, self.publish_arguments(assets))
                    self.assertNotEqual(result.returncode, 0)
                    self.assertIn(words, result.stderr)
                    self.assertEqual(after['releases'], releases)
                    self.assertEqual(after['latest'], 'server-older')
                    self.assertFalse([call for call in calls if call[:2] == ['release', 'upload'] or 'PATCH' in call])

    # A rollback to a release published before the installer was signed: it lacks install-proxmox.sh.sig alone, and still becomes the latest.
    def test_a_rollback_to_a_release_from_before_the_installers_signature_becomes_latest(self):
        import hashlib
        tag = 'server-' + COMMIT[:12]
        with tempfile.TemporaryDirectory() as temp:
            folder = Path(temp)
            assets = self.built_assets(folder)
            held = {path.name: 'sha256:' + hashlib.sha256(path.read_bytes()).hexdigest() for path in assets.iterdir() if path.name != 'install-proxmox.sh.sig'}
            result, after, calls = self.gh(folder, {'releases': [self.release(tag, held)], 'tags': [tag], 'latest': 'server-older'}, self.publish_arguments(assets))
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertEqual(after['latest'], tag)
            self.assertFalse([call for call in calls if call[:2] == ['release', 'upload']])

    # The tag is made before anything moves: GitHub's refusal of a tag (the job's token at a commit whose workflows
    # differ from main's) stops the run while latest is untouched, and publishing never makes a release without it.
    def test_the_tag_is_made_before_anything_moves(self):
        tag = 'server-' + COMMIT[:12]
        with tempfile.TemporaryDirectory() as temp:
            folder = Path(temp)
            result, after, calls = self.gh(folder, {'releases': [], 'tags': []}, ['tag', '--tag', tag, '--commit', COMMIT])
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertEqual(after['tags'], [tag])
            self.assertEqual(after['tag_commits'][tag], COMMIT)
            result, after, calls = self.gh(folder, after, ['tag', '--tag', tag, '--commit', COMMIT])
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertFalse([call for call in calls if 'POST' in call])
            for label, state, words in [('refused', {'releases': [], 'tags': [], 'tag_refused': True}, 'nothing was moved'),
                                        ('at another commit', {'releases': [], 'tags': [tag], 'tag_commits': {tag: 'e' * 40}}, 'not ' + COMMIT)]:
                with self.subTest(label):
                    result, after, calls = self.gh(folder, state, ['tag', '--tag', tag, '--commit', COMMIT])
                    self.assertNotEqual(result.returncode, 0)
                    self.assertIn(words, result.stderr)
            assets = self.built_assets(folder)
            result, after, calls = self.gh(folder, {'releases': [], 'tags': []}, self.publish_arguments(assets))
            self.assertNotEqual(result.returncode, 0)
            self.assertIn('no tag', result.stderr)
            self.assertEqual(after['releases'], [])

    def test_publish_refuses_what_is_not_a_package(self):
        with tempfile.TemporaryDirectory() as temp:
            folder = Path(temp)
            assets = self.built_assets(folder)
            # A tag that is not server-, one for another commit, or no whole commit to make it at: no release is made.
            for label, arguments in [('a tag that is not server-', self.publish_arguments(assets, tag='v0.1.453')),
                                     ('a tag for another commit', self.publish_arguments(assets, tag='server-' + 'e' * 12)),
                                     ('a short commit', self.publish_arguments(assets, commit=COMMIT[:12])),
                                     ('a missing file', self.publish_arguments(folder / 'nowhere'))]:
                with self.subTest(label):
                    result, after, calls = self.gh(folder, {'releases': [], 'tags': []}, arguments)
                    self.assertNotEqual(result.returncode, 0)
                    self.assertEqual(after['releases'], [])
                    self.assertEqual(calls, [])
            (assets / 'install-proxmox.sh').unlink()
            result, after, calls = self.gh(folder, {'releases': [], 'tags': []}, self.publish_arguments(assets))
            self.assertNotEqual(result.returncode, 0)
            self.assertEqual(calls, [])


UPDATE_SCRIPT = ROOT / 'docker/messages-server/systemd/update.sh'
UPDATE_CURL = r'''#!/usr/bin/env python3
import os, pathlib, shutil, sys
a = sys.argv[1:]
target = a[a.index('-o') + 1]
url = next(arg for arg in a if arg.startswith('https://'))
served = pathlib.Path(os.environ['SERVED']) / url.rsplit('/', 1)[1]
if not served.exists():
    sys.exit(22)
shutil.copyfile(served, target)
'''
# apt as update.sh meets it (read from apt 3.2.0): an update given a source file that is gone, turned off or unreachable says so at most in a warning
# and exits 0, unless Error-Mode is any; indextargets names the repositories a source file has turned on.
UPDATE_APT = r'''#!/usr/bin/env python3
import os, pathlib, re, sys
options = dict(o.split('=', 1) for flag, o in zip(sys.argv, sys.argv[1:]) if flag == '-o')
words = [a for flag, a in zip(sys.argv, sys.argv[1:]) if not a.startswith('-') and flag not in ('-o', '--format')]
apt = pathlib.Path(os.environ['APT_ROOT'])
fetched = apt / 'fetched'
def repositories():
    source = apt / options['Dir::Etc::sourcelist']
    if not source.exists():
        return []
    text = source.read_text()
    if source.suffix == '.list':
        return re.findall(r'^deb (?:\[[^]]*\] )?(\S+)', text, re.M)
    return [] if re.search(r'^Enabled: no$', text, re.M) else re.findall(r'^URIs: (\S+)', text, re.M)
if words[0] == 'indextargets':
    print(''.join(repository + '\n' for repository in repositories()), end='')
elif words[0] == 'update':
    if os.environ.get('APT_OFFLINE'):
        print('W: Failed to fetch', file=sys.stderr)
        sys.exit(100 if options.get('APT::Update::Error-Mode') == 'any' else 0)
    if any('dl.google.com/linux/chrome' in repository for repository in repositories()):
        fetched.touch()
elif '-s' in sys.argv:
    if os.environ.get('APT_BROKEN'):
        sys.exit(100)
    if fetched.exists():
        print('Inst google-chrome-stable [100-1] (101-1 Google LLC:stable [amd64])')
else:
    (apt / 'upgraded').touch()
'''
# STATUSES: name=status for each package dpkg knows, one a line, in dpkg's own words.
DPKG_QUERY = r'''#!/usr/bin/env python3
import os, sys
known = dict(line.split('=', 1) for line in os.environ['STATUSES'].splitlines())
assert sys.argv[1:4] == ['-W', '-f', '${Status}\\n'], sys.argv
for name in sys.argv[4:]:
    if name in known:
        print(known[name])
    else:
        print('dpkg-query: no packages found matching ' + name, file=sys.stderr)
sys.exit(0 if all(name in known for name in sys.argv[4:]) else 1)
'''
# IMPORT and EXPORT: what each exits with, after writing what it writes; EXPORTED: that, a key's bytes unless given.
GPG = r'''#!/bin/sh
case " $* " in
    *" --import "*) exit "${IMPORT:-0}" ;;
    *" --export "*) printf '%s' "${EXPORTED-key}"; exit "${EXPORT:-0}" ;;
esac
exit 64
'''
# What the kernel allows, so no result depends on the machine the checks run on. RESTRICTED=1 is Ubuntu's default since 24.04.
KERNEL_CAT = r'''#!/bin/sh
case "$1" in
    /proc/sys/user/max_user_namespaces) echo 1000 ;;
    /proc/sys/kernel/unprivileged_userns_clone) echo 1 ;;
    /proc/sys/kernel/apparmor_restrict_unprivileged_userns) echo "${RESTRICTED:-0}" ;;
    *) exec /bin/cat "$@" ;;
esac
'''
# systemctl's stand-in for the checks that ask what the server is left doing: the state is a file, each call is kept, and a unit starts and stops as asked.
SYSTEMCTL = r'''#!/usr/bin/env python3
import json, os, pathlib, sys
file = pathlib.Path(os.environ['SYSTEMD_STATE'])
units = json.loads(file.read_text())
words = [a for a in sys.argv[1:] if not a.startswith('-')]
units['calls'].append(' '.join(words))
name = words[-1]
server = name == 'messages-server'
answer = 0
if words[0] == 'is-active':
    answer = 0 if server and units['active'] == 'active' else 3
elif words[0] == 'is-enabled':
    print(units['enabled'])
    answer = 0 if units['enabled'] == 'enabled' else 1
elif words[0] == 'show':
    print({'ActiveState': units['active'], 'Result': units['result']}[words[1]])
elif words[0] in ['start', 'stop'] and server:
    units['active'] = 'active' if words[0] == 'start' else 'inactive'
    units['result'] = 'success'
elif words[0] in ['enable', 'disable'] and server:
    units['enabled'] = words[0] + 'd'
file.write_text(json.dumps(units))
sys.exit(answer)
'''
# What dpkg says of a package that is not whole: removed with its settings left, and an install that ended midway.
NOT_WHOLE = ['deinstall ok config-files', 'install ok half-installed', 'install reinstreq half-installed', 'install ok unpacked']
CHROME_LIST = 'deb [arch=amd64 signed-by=/usr/share/keyrings/google-chrome.gpg] https://dl.google.com/linux/chrome/deb/ stable main\n'
# What Chrome's own package leaves in place of that file.
CHROME_SOURCES = '''### THIS FILE IS AUTOMATICALLY CONFIGURED ###
X-Repolib-Name: Google Chrome
Types: deb
URIs: https://dl.google.com/linux/chrome-stable/deb/
Suites: stable
Components: main
Architectures: amd64
Signed-By: /usr/share/keyrings/google-chrome.gpg
'''


class UpdateChecks(unittest.TestCase):
    """systemd/update.sh on a stand-in host: its paths in a temporary folder, id, systemctl and curl stand-ins, the package's signature checked for real."""

    # served: what the release's address answers ('whole', 'nothing', or a signed package that is 'not an archive'). server: what systemd says of the
    # server before the run, as (its state, enabled or disabled, and how it ended when it failed); the package then holds the real install.sh, run by hand instead of by the update with by_hand.
    def run_update(self, version, installed='0.1.600', allow_older=False, built=2_000_000_000, installed_built=None, sources=None, release=True,
                   served_as='whole', server=None, by_hand=False, **apt_environment):
        import hashlib
        import re
        with tempfile.TemporaryDirectory(prefix='messages-update-check-') as temp:
            root = Path(temp)
            key = root / 'key'
            subprocess.run(['ssh-keygen', '-q', '-t', 'ed25519', '-N', '', '-C', 'synthetic', '-f', str(key)], check=True)
            public = ' '.join((root / 'key.pub').read_text().split()[:2])
            script = UPDATE_SCRIPT.read_text()
            script = re.sub(r"^signer='[^']*'$", lambda _: "signer='" + public + "'", script, flags=re.M)
            for host in ['/opt/messages-server', '/etc/messages-server/update', '/var/tmp', '/etc/systemd/system', '/etc/apt']:
                script = script.replace(host, str(root / host.lstrip('/')))
            (root / 'update.sh').write_text(script)
            (root / 'var/tmp').mkdir(parents=True)
            app = root / 'opt/messages-server'
            app.mkdir(parents=True)
            (app / 'messages-server').write_text('#!/bin/sh\n')
            (app / 'messages-server').chmod(0o755)
            if installed is not None:
                (app / '.package-version').write_text(installed + '\n')
            if installed_built is not None:
                (app / '.package-built').write_text(str(installed_built) + '\n')
            settings = root / 'etc/messages-server/update'
            settings.parent.mkdir(parents=True)
            settings.write_text('MESSAGES_RELEASE_URL=' + ('https://example.test/messages-server-linux-x64.tar.gz' if release else '') + '\n' + ('MESSAGES_ALLOW_OLDER=1\n' if allow_older else ''))
            # The package: one top folder whose install.sh says it ran, signed as package-linux.sh signs it.
            folder = root / 'build' / ('messages-server-' + version + '-linux-x64')
            folder.mkdir(parents=True)
            (folder / 'install.sh').write_text('#!/bin/sh\necho "$(basename "$(dirname "$0")")" > "' + str(root / 'installed') + '"\n')
            (folder / 'messages-server').write_text('#!/bin/sh\n')
            stubs = {}
            state = root / 'systemd'
            if server is not None:
                stubs = self.with_the_real_install(root, folder)
                active, enabled, result = (*server, 'exit-code' if server[0] == 'failed' else 'success')[:3]
                state.write_text(json.dumps({'active': active, 'enabled': enabled, 'result': result, 'calls': []}))
            for name in ['install.sh', 'messages-server']:
                (folder / name).chmod(0o755)
            os.utime(folder, (built, built))
            served = root / 'served'
            served.mkdir()
            package = served / 'messages-server-linux-x64.tar.gz'
            with tarfile.open(package, 'w:gz') as archive:
                archive.add(folder, arcname=folder.name)
            if served_as == 'not an archive':
                package.write_bytes(b'not an archive')
            (served / (package.name + '.sha256')).write_text(hashlib.sha256(package.read_bytes()).hexdigest() + '  ' + package.name + '\n')
            subprocess.run(['ssh-keygen', '-q', '-Y', 'sign', '-f', str(key), '-n', 'message-link-package', str(package)], check=True, capture_output=True)
            if served_as == 'nothing':
                (served / (package.name + '.sha256')).unlink()
            commands = root / 'commands'
            commands.mkdir()
            for name, source in {'curl': UPDATE_CURL, 'id': '#!/bin/sh\necho 0\n',
                                 'systemctl': '#!/bin/sh\n[ "$1" = is-active ] && exit 3\nexit 0\n',
                                 'apt-get': UPDATE_APT, 'dpkg-query': DPKG_QUERY, 'google-chrome-stable': '#!/bin/sh\necho Google Chrome 101\n', **stubs}.items():
                (commands / name).write_text(source)
                (commands / name).chmod(0o755)
            # With sources, Google is on here and these are apt's source files.
            apt = root / 'etc/apt'
            (apt / 'sources.list.d').mkdir(parents=True)
            if sources is not None:
                dropin = root / 'etc/systemd/system/messages-server.service.d/google.conf'
                dropin.parent.mkdir(parents=True)
                dropin.write_text('')
                for name, text in sources.items():
                    (apt / 'sources.list.d' / name).write_text(text)
            result = subprocess.run(['sh', str(folder / 'install.sh' if by_hand else root / 'update.sh')],
                                    env={'PATH': str(commands) + ':/usr/bin:/bin', 'SERVED': str(served), 'APT_ROOT': str(apt), 'SYSTEMD_STATE': str(state),
                                         'STATUSES': 'google-chrome-stable=install ok installed', **apt_environment},
                                    capture_output=True, text=True, timeout=30)
            self.chrome_upgraded = (apt / 'upgraded').exists()
            ran = (root / 'installed').read_text().strip() if (root / 'installed').exists() else None
            if server is not None:
                self.systemd = json.loads(state.read_text())
                ran = (app / '.package-version').read_text().strip()
            return result, ran

    # The package's own install.sh and what it installs, every path it writes or asks about moved under the invented host, and the commands it runs there.
    def with_the_real_install(self, root, folder):
        source = ROOT / 'docker/messages-server/systemd'
        for name in ['install.sh', 'uninstall.sh', 'update.sh', 'messages-server.service', 'messages-server-update.service', 'messages-server-update.timer', 'google.conf']:
            text = (source / name).read_text()
            if name == 'install.sh':
                for host in ['/opt/messages-server', '/etc/messages-server', '/etc/systemd/system', '/run/systemd/system', '/etc/opt/chrome', '/etc/apt', '/etc/ssl/certs',
                             '/etc/pki', '/usr/local/bin', '/usr/share/zoneinfo', '/usr/share/keyrings']:
                    text = text.replace(host, str(root / host.lstrip('/')))
            (folder / name).write_text(text)
        for helper in ['messenger-helper', 'instagram-helper', 'messages-tailnet', 'mlink']:
            (folder / helper).write_text('#!/bin/sh\n')
            (folder / helper).chmod(0o755)
        for host in ['etc/systemd/system', 'run/systemd/system', 'usr/share/zoneinfo', 'etc/ssl/certs', 'usr/local/bin']:
            (root / host).mkdir(parents=True)
        (root / 'etc/ssl/certs/ca-certificates.crt').write_text('synthetic')
        never = '#!/bin/sh\necho "$0 is not for a check" >&2\nexit 97\n'
        return {'systemctl': SYSTEMCTL, 'uname': '#!/bin/sh\necho x86_64\n', 'ldconfig': '#!/bin/sh\necho libicuuc.so.76 libssl.so.3\n', 'getent': '#!/bin/sh\nexit 0\n',
                'chown': '#!/bin/sh\nexit 0\n', 'sleep': '#!/bin/sh\nexit 0\n', 'journalctl': '#!/bin/sh\nexit 0\n', 'dnf': never, 'useradd': never, 'groupadd': never}

    def test_an_older_release_is_refused_unless_allowed(self):
        result, ran = self.run_update('0.1.599')
        self.assertNotEqual(result.returncode, 0)
        self.assertIsNone(ran)
        self.assertIn('0.1.599, older than the installed 0.1.600; the server was not updated', result.stderr)
        result, ran = self.run_update('0.1.599', allow_older=True)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(ran, 'messages-server-0.1.599-linux-x64')
        self.assertIn('MESSAGES_ALLOW_OLDER=1 allows it', result.stdout)

    def test_a_newer_same_or_unknown_release_is_installed(self):
        # Numbers compare as numbers: 0.1.1000 is newer than 0.1.999. The same version (a later build of it) and a host whose version is unknown take it.
        for version, installed in [('0.1.601', '0.1.600'), ('0.1.1000', '0.1.999'), ('0.2.0', '0.1.999'), ('0.1.600', '0.1.600'), ('0.1.1', None)]:
            with self.subTest(version=version, installed=installed):
                result, ran = self.run_update(version, installed=installed)
                self.assertEqual(result.returncode, 0, result.stderr)
                self.assertEqual(ran, 'messages-server-' + version + '-linux-x64')

    # Builds of main between releases share a version: the commit time the package's entries carry orders them, so an earlier build of the installed
    # version is refused too, and a later one taken.
    def test_an_earlier_build_of_the_same_version_is_refused(self):
        result, ran = self.run_update('0.1.600', built=1_900_000_000, installed_built=2_000_000_000)
        self.assertNotEqual(result.returncode, 0)
        self.assertIsNone(ran)
        self.assertIn('0.1.600 (an earlier build), older than the installed 0.1.600', result.stderr)
        for built, installed_built in [(2_100_000_000, 2_000_000_000), (2_000_000_000, 2_000_000_000), (1_900_000_000, None)]:
            with self.subTest(built=built, installed_built=installed_built):
                result, ran = self.run_update('0.1.600', built=built, installed_built=installed_built)
                self.assertEqual(result.returncode, 0, result.stderr)
                self.assertEqual(ran, 'messages-server-0.1.600-linux-x64')

    def test_a_version_that_is_not_three_numbers_is_refused(self):
        for version in ['0.1', '0.1.2.3', 'latest', '0.1.x']:
            with self.subTest(version=version):
                result, ran = self.run_update(version)
                self.assertNotEqual(result.returncode, 0)
                self.assertIsNone(ran)
                self.assertIn('not three numbers', result.stderr)

    def test_a_newer_chrome_is_found_through_the_source_file_in_use(self):
        # Chrome's package replaces install.sh's .list with a .sources file, and leaves a .list that names other repositories too with Chrome's turned off.
        for label, sources in [("install.sh's", {'google-chrome.list': CHROME_LIST}), ("the package's", {'google-chrome.sources': CHROME_SOURCES}),
                               ('both', {'google-chrome.sources': CHROME_SOURCES, 'google-chrome.list': '# ' + CHROME_LIST + 'deb https://example.test/ stable main\n'}),
                               ("the package's turned off", {'google-chrome.sources': CHROME_SOURCES + 'Enabled: no\n', 'google-chrome.list': CHROME_LIST})]:
            with self.subTest(label):
                result, _ = self.run_update('0.1.600', release=False, sources=sources)
                self.assertEqual(result.returncode, 0, result.stderr)
                self.assertTrue(self.chrome_upgraded, result.stdout)
                self.assertNotIn('newest stable', result.stdout)

    def test_chrome_is_never_called_the_newest_without_a_refresh(self):
        for label, sources, environment in [('no source', {}, {}), ('turned off', {'google-chrome.sources': CHROME_SOURCES + 'Enabled: no\n'}, {}),
                                            ('another repository', {'google-chrome.list': 'deb https://example.test/ stable main\n'}, {}),
                                            ('unreachable', {'google-chrome.sources': CHROME_SOURCES}, {'APT_OFFLINE': '1'}),
                                            ('apt cannot say', {'google-chrome.sources': CHROME_SOURCES}, {'APT_BROKEN': '1'})]:
            with self.subTest(label):
                result, _ = self.run_update('0.1.600', release=False, sources=sources, **environment)
                self.assertNotEqual(result.returncode, 0, result.stdout)
                self.assertFalse(self.chrome_upgraded)
                self.assertNotIn('newest stable', result.stdout)
                self.assertIn('Chrome', result.stderr)

    # The release is checked and ready, and Chrome's update can fail night after night: it must not hold the server's own updates back too.
    def test_a_failing_chrome_update_keeps_the_release_and_fails_the_run(self):
        for label, sources, environment, said in [('no source', {}, {}, 'install.sh --google'),
                                                  ('unreachable', {'google-chrome.sources': CHROME_SOURCES}, {'APT_OFFLINE': '1'}, 'could not refresh'),
                                                  ('apt cannot say', {'google-chrome.sources': CHROME_SOURCES}, {'APT_BROKEN': '1'}, 'could not say')]:
            with self.subTest(label):
                result, ran = self.run_update('0.1.601', sources=sources, **environment)
                self.assertEqual(ran, 'messages-server-0.1.601-linux-x64', result.stderr)
                self.assertIn('installed messages-server-0.1.601-linux-x64', result.stdout)
                self.assertNotEqual(result.returncode, 0)
                self.assertFalse(self.chrome_upgraded)
                self.assertIn(said, result.stderr)

    # The other way round: a release that can't be taken, which can last as long, holds back no Chrome, and the run still fails for it.
    def test_a_failing_release_keeps_chromes_update_and_fails_the_run(self):
        chrome = {'google-chrome.sources': CHROME_SOURCES}
        for label, given, said in [('an older release', dict(version='0.1.599'), 'older than the installed 0.1.600'),
                                   ('an address that answers nothing', dict(version='0.1.601', served_as='nothing'), 'could not fetch'),
                                   ('a package that does not open', dict(version='0.1.601', served_as='not an archive'), 'could not be opened')]:
            with self.subTest(label):
                result, ran = self.run_update(**given, sources=chrome)
                self.assertTrue(self.chrome_upgraded, result.stdout + result.stderr)
                self.assertIn('Google Chrome is now', result.stdout)
                self.assertIsNone(ran)
                self.assertNotEqual(result.returncode, 0)
                self.assertIn(said, result.stderr)
                self.assertNotIn('nothing to do', result.stdout)
                # Both failing is said of both; a host without Google fails for the release alone.
                result, ran = self.run_update(**given, sources=chrome, APT_OFFLINE='1')
                self.assertNotEqual(result.returncode, 0)
                self.assertFalse(self.chrome_upgraded)
                self.assertIn(said, result.stderr)
                self.assertIn('could not refresh', result.stderr)
                result, ran = self.run_update(**given)
                self.assertNotEqual(result.returncode, 0)
                self.assertIsNone(ran)
                self.assertNotIn('nothing to do', result.stdout)

    # The owner may have moved the server elsewhere: one they stopped takes the release and is neither started nor set to start with the host again.
    def test_an_update_leaves_a_server_its_owner_stopped_stopped(self):
        # A stop that ran out of time is one too, though systemd calls that server failed.
        for server in [('inactive', 'enabled'), ('inactive', 'disabled'), ('deactivating', 'enabled'), ('failed', 'disabled'), ('failed', 'enabled', 'timeout')]:
            with self.subTest(server=server):
                result, ran = self.run_update('0.1.601', server=server)
                self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
                self.assertEqual(ran, '0.1.601')
                self.assertEqual((self.systemd['active'], self.systemd['enabled']), server[:2])
                self.assertFalse([call for call in self.systemd['calls'] if call in ['start messages-server', 'enable messages-server']])
                self.assertIn('stays stopped', result.stdout)
        # Chrome's update alone starts it no more than the release does.
        result, _ = self.run_update('0.1.601', release=False, sources={'google-chrome.sources': CHROME_SOURCES}, server=('inactive', 'enabled'))
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertTrue(self.chrome_upgraded)
        self.assertEqual(self.systemd['active'], 'inactive')

    # A night made up at boot runs once the server's own start is over, so a server yet to start is not taken for a stopped one.
    def test_an_update_at_boot_waits_for_the_servers_start(self):
        unit = (ROOT / 'docker/messages-server/systemd/messages-server-update.service').read_text()
        self.assertIn('messages-server.service', re.search(r'^After=(.*)$', unit, re.M).group(1).split())

    def test_an_update_starts_a_server_that_was_running_or_kept_failing(self):
        # Failing is not the owner's doing, and a newer release can be what mends it.
        for server in [('active', 'enabled'), ('active', 'disabled'), ('activating', 'enabled'), ('failed', 'enabled')]:
            with self.subTest(server=server):
                result, ran = self.run_update('0.1.601', server=server)
                self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
                self.assertEqual(ran, '0.1.601')
                # Whether it starts with the host stays as its owner set it.
                self.assertEqual((self.systemd['active'], self.systemd['enabled']), ('active', server[1]))
        # An install by hand is asked for: it starts the server, stopped before or not.
        for server in [('inactive', 'disabled'), ('active', 'enabled')]:
            with self.subTest(server=server, by_hand=True):
                result, ran = self.run_update('0.1.601', server=server, by_hand=True)
                self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
                self.assertEqual(ran, '0.1.601')
                self.assertEqual((self.systemd['active'], self.systemd['enabled']), ('active', 'enabled'))

    def test_a_chrome_that_is_not_whole_is_not_updated(self):
        for status in NOT_WHOLE:
            with self.subTest(status):
                result, _ = self.run_update('0.1.600', release=False, sources={'google-chrome.sources': CHROME_SOURCES}, STATUSES='google-chrome-stable=' + status)
                self.assertEqual(result.returncode, 0, result.stderr)
                self.assertFalse(self.chrome_upgraded)
                self.assertIn('nothing to do', result.stdout)

    def test_both_scripts_ask_whether_a_package_is_installed_the_same_way(self):
        scripts = [(ROOT / 'docker/messages-server/systemd' / name).read_text() for name in ['install.sh', 'update.sh']]
        helpers = [re.search(r'^packages_installed\(\) \{\n.*?^\}\n', script, re.M | re.S) for script in scripts]
        self.assertTrue(all(helpers))
        self.assertEqual(helpers[0].group(0), helpers[1].group(0))
        for script in scripts:
            self.assertEqual(len(re.findall(r'^[^#\n]*\bdpkg(?:-query)? -', script, re.M)), 1, 'only the helper asks dpkg')

    def run_google_step(self, installed, sources, prepare=None, **environment):
        """install.sh's own Google step, as the update runs it, with apt, dpkg, curl, gpg and kernel stand-ins and its paths in a temporary folder."""
        install = (ROOT / 'docker/messages-server/systemd/install.sh').read_text()
        between = lambda start, end: install[install.index(start):install.index(end)]
        helper = re.search(r'^packages_installed\(\) \{\n.*?^\}\n', install, re.M | re.S)
        with tempfile.TemporaryDirectory(prefix='messages-google-step-') as temp:
            root = Path(temp)
            step = (helper.group(0) if helper else '') + between('apt_updated=no\n', 'if [ -n "$missing" ]') + between('# Google: official Google Chrome', 'if ! getent passwd messages-server')
            for host in ['/etc/apt', '/usr/share/keyrings']:
                step = step.replace(host, str(root / host.lstrip('/')))
                (root / host.lstrip('/')).mkdir(parents=True)
            listed = root / 'etc/apt/sources.list.d'
            listed.mkdir()
            for name in sources:
                (listed / name).write_text(CHROME_SOURCES)
            if prepare is not None:
                prepare(root)
            (root / 'chrome-policy.json').write_text('{}')
            (root / 'install.sh').write_text('set -eu\nfail() { echo "install.sh: $*" >&2; exit 1; }\ngoogle=on\nhere="' + str(root) + '"\npolicy="' + str(root / 'policy/p.json')
                                             + '"\nchrome_signer=synthetic\n' + step + 'echo the release goes in\n')
            commands = root / 'commands'
            commands.mkdir()
            down = '#!/bin/sh\n[ -z "${DOWN:-}" ] || exit 100\n'
            for name, source in {'apt-get': down, 'curl': down + 'while [ "$1" != -o ]; do shift; done; echo "$2" >> "$FETCHED"; echo key > "$2"\n',
                                 'mktemp': '#!/bin/sh\n[ -z "${NO_TEMP:-}" ] || exit 1\nexec /usr/bin/mktemp "$@"\n', 'gpg': GPG,
                                 'dpkg-query': DPKG_QUERY, 'cat': KERNEL_CAT,
                                 'google-chrome-stable': '#!/bin/sh\necho Google Chrome 101\n'}.items():
                (commands / name).write_text(source)
                (commands / name).chmod(0o755)
            statuses = {name: 'install ok installed' for name in installed.split()} if isinstance(installed, str) else installed
            result = subprocess.run(['sh', str(root / 'install.sh')], env={'PATH': str(commands) + ':/usr/bin:/bin', 'FETCHED': str(root / 'fetched'),
                                                                           'STATUSES': '\n'.join(name + '=' + status for name, status in statuses.items()), **environment},
                                    capture_output=True, text=True, timeout=30)
            self.keyring = (root / 'usr/share/keyrings/google-chrome.gpg').exists()
            self.fetched_to = (root / 'fetched').read_text().splitlines() if (root / 'fetched').exists() else []
            return result, sorted(path.name for path in listed.iterdir())

    # update.sh hands a release over to its install.sh, whose Google step meets the same repositories that just failed.
    def test_a_release_goes_in_with_apt_or_googles_repository_down(self):
        needs = 'xvfb libxcb-xtest0 util-linux curl gnupg fonts-liberation'
        for label, installed, sources, down, goes_in in [("up", needs + ' google-chrome-stable', ['google-chrome.sources'], '', True),
                                                         ('down', needs + ' google-chrome-stable', ['google-chrome.sources'], '1', True),
                                                         ("down, with no source", needs + ' google-chrome-stable', [], '1', True),
                                                         # The first install, or a release that needs something new: it can't run without it.
                                                         ('down, with no Chrome', needs, ['google-chrome.sources'], '1', False),
                                                         ('down, with something missing', needs.replace('xvfb ', '') + ' google-chrome-stable', ['google-chrome.sources'], '1', False)]:
            with self.subTest(label):
                result, _ = self.run_google_step(installed, sources, DOWN=down)
                self.assertEqual(result.returncode == 0 and 'the release goes in' in result.stdout, goes_in, result.stdout + result.stderr)
                if goes_in:
                    self.assertEqual('WARNING' in result.stderr, down == '1', result.stderr)
        self.assertEqual(self.run_google_step(needs + ' google-chrome-stable', [])[1], ['google-chrome.list'])

    def test_a_kernel_that_restricts_chromes_sandbox_is_said_and_the_release_goes_in(self):
        needs = 'xvfb libxcb-xtest0 util-linux curl gnupg fonts-liberation google-chrome-stable'
        for restricted in ['0', '1']:
            with self.subTest(restricted=restricted):
                result, _ = self.run_google_step(needs, ['google-chrome.sources'], RESTRICTED=restricted)
                self.assertEqual(result.returncode, 0, result.stderr)
                self.assertIn('the release goes in', result.stdout)
                self.assertEqual('user namespaces' in result.stderr, restricted == '1', result.stderr)

    def test_a_package_that_is_not_whole_is_not_taken_for_installed_while_apt_is_down(self):
        whole = {name: 'install ok installed' for name in 'xvfb libxcb-xtest0 util-linux curl gnupg fonts-liberation google-chrome-stable'.split()}
        for name in whole:
            for status in NOT_WHOLE:
                with self.subTest(name=name, status=status):
                    result, _ = self.run_google_step({**whole, name: status}, ['google-chrome.sources'], DOWN='1')
                    self.assertNotEqual(result.returncode, 0, result.stdout + result.stderr)
                    self.assertNotIn('the release goes in', result.stdout)
        # One an administrator holds at its version is as installed as any.
        result, _ = self.run_google_step({**whole, 'google-chrome-stable': 'hold ok installed'}, ['google-chrome.sources'], DOWN='1')
        self.assertEqual(result.returncode, 0, result.stderr)

    # A step that fails is said and leaves nothing behind, though its callers answer the failure (which turns set -e off).
    def test_a_repository_that_can_not_be_added_leaves_nothing(self):
        needs = 'xvfb libxcb-xtest0 util-linux curl gnupg fonts-liberation'
        full = lambda root: (root / 'etc/apt/sources.list.d/google-chrome.list').symlink_to('/dev/full')
        no_keyrings = lambda root: (root / 'usr/share/keyrings').rmdir()
        for label, prepare, environment in [('no temporary folder', None, {'NO_TEMP': '1'}), ('no keyring folder', no_keyrings, {}), ('the disk is full', full, {})]:
            with self.subTest(label):
                result, listed = self.run_google_step(needs, [], prepare, **environment)
                self.assertNotEqual(result.returncode, 0, result.stdout)
                self.assertIn('Chrome was not installed', result.stderr)
                self.assertEqual(listed, [])
                self.assertFalse([path for path in self.fetched_to if path.count('/') < 2], 'the key went outside the temporary folder')
                if environment:
                    # Beside an installed Chrome it is only said, and the release goes in.
                    result, listed = self.run_google_step(needs + ' google-chrome-stable', [], prepare, **environment)
                    self.assertEqual(result.returncode, 0, result.stderr)
                    self.assertIn('was not added back', result.stderr)
                    self.assertEqual(listed, [])

    def test_only_a_whole_export_of_the_pinned_key_becomes_the_keyring(self):
        needs = 'xvfb libxcb-xtest0 util-linux curl gnupg fonts-liberation'
        for label, environment, kept in [('whole', {}, True), ('an import that skipped another key', {'IMPORT': '2'}, True),
                                         ('part written, then failed', {'EXPORT': '2'}, False), ('the pinned key absent', {'EXPORTED': ''}, False)]:
            with self.subTest(label):
                result, listed = self.run_google_step(needs, [], **environment)
                self.assertEqual(self.keyring, kept)
                self.assertEqual(listed, ['google-chrome.list'] if kept else [])
                self.assertEqual(result.returncode == 0, kept, result.stderr)
                if not kept:
                    self.assertIn("Google's signing key file could not be read, or does not hold the pinned key", result.stderr)

    # The image makes the same keyring in its own build step, from a list of pinned keys, of which some may be absent.
    def test_the_image_takes_only_a_whole_export_too(self):
        image = (ROOT / 'docker/messages-server/Dockerfile').read_text()
        step = image[image.index('    : > /tmp/google-chrome.gpg;'):image.index('    install -m 0644 /tmp/google-chrome.gpg')].replace('\\\n', '')
        for label, environment, built in [('whole', {}, True), ('part written, then failed', {'EXPORT': '2'}, False), ('none of them there', {'EXPORTED': ''}, False)]:
            with self.subTest(label), tempfile.TemporaryDirectory(prefix='messages-image-key-') as temp:
                root = Path(temp)
                (root / 'gpg').write_text(GPG)
                (root / 'gpg').chmod(0o755)
                result = subprocess.run(['sh', '-c', 'set -eu\n' + step.replace('/tmp/', temp + '/') + '\necho made'], capture_output=True, text=True, timeout=30,
                                        env={'PATH': temp + ':/usr/bin:/bin', 'CHROME_SIGNER_FPRS': 'FIRST SECOND', **environment})
                self.assertEqual(result.returncode == 0 and 'made' in result.stdout, built, result.stderr)
                if not built:
                    self.assertIn("Google's signing key", result.stderr)

    # A host installed before the move to this repository follows the new address once install.sh runs again.
    def test_install_moves_the_earlier_repositorys_address_and_keeps_others(self):
        install = (ROOT / 'docker/messages-server/systemd/install.sh').read_text()
        command = re.search(r"^    (sed -i 's#.*' \"\$settings/update\")$", install, re.MULTILINE).group(1).replace('"$settings/update"', '"$1"')
        earlier = 'https://github.com/wrenchware/message-link-source/releases/latest/download/messages-server-linux-x64.tar.gz'
        stable = 'https://github.com/natvlabs/message-link/releases/latest/download/messages-server-linux-x64.tar.gz'
        with tempfile.TemporaryDirectory() as temp:
            for given, expected in [(earlier, stable), ('https://example.invalid/x.tar.gz', 'https://example.invalid/x.tar.gz'), ('', '')]:
                with self.subTest(given=given):
                    settings = Path(temp) / 'update'
                    settings.write_text('# The nightly update.\nMESSAGES_RELEASE_URL=' + given + '\n')
                    subprocess.run(['bash', '-c', command, 'bash', str(settings)], check=True)
                    self.assertEqual(settings.read_text(), '# The nightly update.\nMESSAGES_RELEASE_URL=' + expected + '\n')

    def test_install_keeps_the_version_its_folder_names(self):
        install = (ROOT / 'docker/messages-server/systemd/install.sh').read_text()
        self.assertIn('version=${here##*/messages-server-}; printf \x27%s\\n\x27 "${version%-linux-x64}" > "$app.new/.package-version"', install)
        self.assertIn('stat -c %Y "$here" > "$app.new/.package-built"', install)
        self.assertLess(install.index('.package-version'), install.index('mv "$app.new" "$app"'))


if __name__ == '__main__':
    unittest.main(verbosity=2)
