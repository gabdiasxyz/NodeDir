import json
import os
from pathlib import Path
import struct
import signal
import shutil
import time
import subprocess
from tempfile import TemporaryDirectory
import unittest
import zlib

ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / 'src/NodeDir.Cli/bin/Debug/net10.0/NodeDir.Cli.dll'
USAGE = 'nodedir run <project.ndir|alias>'


def node(kind, value, **parameters):
    return {'kind': kind, 'x': 0, 'y': 0, 'parameters': {'value': value, **parameters}}


def link(source, target, output='files', input_port='files'):
    return {'from': source, 'to': target, 'source': output, 'target': input_port}


class ProjectRunTests(unittest.TestCase):
    def setUp(self):
        temp = TemporaryDirectory(prefix='nodedir-run-')
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.folder = self.root / 'project folder'
        self.folder.mkdir()
        self.source = self.folder / 'input'
        self.source.mkdir()
        self.original = self.source / 'original.txt'
        self.original.write_bytes(b'original contents')
        self.output = self.folder / 'output'
        self.project = self.folder / 'file workflow.ndir'

    def save(self, nodes, links, version=3):
        self.project.write_text(json.dumps({'version': version, 'options': {},
                                            'graph': {'nodes': nodes, 'links': links}}), encoding='utf-8')
        return self.project.read_bytes()

    def test_saved_zip_and_unzip_with_wired_archive_path(self):
        self.save([node('goto', './input'), node('variable', './packed.zip'),
                   node('zip', './unused.zip'), node('unzip', './output')],
                  [link(0, 2), link(1, 2, 'value', 'value'), link(2, 3)], version=4)
        result = self.run_cli('run', self.project)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertTrue((self.folder / 'packed.zip').is_file())
        self.assertFalse((self.folder / 'unused.zip').exists())
        self.assertEqual(b'original contents', (self.output / self.original.name).read_bytes())
        self.assertEqual(b'original contents', self.original.read_bytes())

        if os.name != 'nt':
            return  # Destructive ZIP options are covered by the Core platform-gating test.
        self.save([node('goto', './input'), node('zip', './transient.zip', **{'remove-source-files': 'true'}),
                   node('unzip', './final', **{'remove-archive': 'true'})], [link(0, 1), link(1, 2)], version=4)
        result = self.run_cli('run', self.project)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertFalse(self.original.exists())
        self.assertFalse((self.folder / 'transient.zip').exists())
        self.assertEqual(b'original contents', (self.folder / 'final' / self.original.name).read_bytes())

    def test_open_with_requires_cli_opt_in_before_run_or_watch(self):
        application = self.folder / 'missing editor.exe'
        open_with = {'kind': 'open-with', 'parameters': {'application': str(application)}}
        for source in ('goto', 'watch-folder'):
            with self.subTest(source=source):
                before = self.save([node(source, './input'), open_with, node('copy', './output')],
                                   [link(0, 1), link(0, 2)], version=4)
                result = self.run_cli('run', self.project)
                self.assertEqual(1, result.returncode, result.stderr)
                self.assertIn('requires --allow-open-with', result.stderr)
                self.assertNotIn('Watching.', result.stdout)
                self.assertFalse(self.output.exists())
                self.assertEqual(before, self.project.read_bytes())

        self.save([node('goto', './input'), open_with], [link(0, 1)], version=4)
        result = self.run_cli('run', self.project, '--allow-open-with')
        self.assertEqual(1, result.returncode, result.stderr)
        self.assertIn('Application file does not exist', result.stderr)

    @unittest.skipUnless(os.name == 'nt', 'Uses the Windows findstr executable')
    def test_run_tool_cli_requires_its_own_opt_in_and_reports_row_failures(self):
        finder = Path(os.environ['SystemRoot']) / 'System32' / 'findstr.exe'
        self.original.unlink()
        (self.source / '01 & first.txt').write_text('node-dir-fixture first\n')
        (self.source / '02 missing.txt').write_text('no match\n')
        (self.source / '03 last.txt').write_text('node-dir-fixture last\n')
        tool = {'kind': 'run-tool', 'parameters': {'expression': 'findstr /L /C:{InputA} {FilesIn}',
                                                   'input-a': 'node-dir-fixture', 'input-a-type': 'String'}}
        self.save([node('goto', './input'), node('copy', './output'), tool], [link(0, 1), link(0, 2)], version=4)
        blocked = self.run_cli('run', self.project, '--allow-open-with')
        self.assertEqual(1, blocked.returncode, blocked.stderr)
        self.assertIn('requires --allow-run-tool', blocked.stderr)
        self.assertFalse(self.output.exists())

        for expression, error in ((f'"{finder}" {{FilesIn}} | ignored', 'does not support pipes'),
                                  (f'"{finder}" "{{FilesIn}}', 'unclosed double quote'),
                                  ('"{InputA}" {FilesIn}', 'executable path must be literal'),
                                  ('nodedir-missing-run-tool.exe {FilesIn}', 'not found on PATH'),
                                  (f'"{self.root / "missing.exe"}" {{FilesIn}}', 'Executable file does not exist')):
            with self.subTest(expression=expression):
                malformed = {'kind': 'run-tool', 'parameters': {**tool['parameters'], 'expression': expression}}
                self.save([node('goto', './input'), node('copy', './output'), malformed],
                          [link(0, 1), link(0, 2)], version=4)
                invalid = self.run_cli('run', self.project, '--allow-run-tool')
                self.assertEqual(1, invalid.returncode, invalid.stderr)
                self.assertIn(error, invalid.stderr)
                self.assertFalse(self.output.exists())

        self.save([node('goto', './input'), node('copy', './output'), tool], [link(0, 1), link(0, 2)], version=4)
        result = self.run_cli('run', self.project, '--allow-run-tool')
        self.assertEqual(1, result.returncode, result.stderr)
        self.assertIn('2 succeeded', result.stdout)
        self.assertIn('node-dir-fixture first', result.stdout)
        self.assertIn('node-dir-fixture last', result.stdout)
        self.assertLess(result.stdout.index('node-dir-fixture first'), result.stdout.index('node-dir-fixture last'))
        self.assertIn('02 missing.txt', result.stderr)
        self.assertIn('exit code 1', result.stderr)

    @unittest.skipUnless(os.name == 'nt', 'Uses Windows tar')
    def test_run_tool_publishes_staged_output_folder_from_saved_project(self):
        from zipfile import ZipFile
        tar = Path(os.environ['SystemRoot']) / 'System32' / 'tar.exe'
        if not tar.is_file():
            self.skipTest('Windows tar is not installed')
        self.original.unlink()
        archive = self.source / 'input with spaces.zip'
        expected = {'generated file.txt': b'first', 'nested/second.txt': b'second'}
        with ZipFile(archive, 'w') as bundle:
            for name, data in expected.items():
                bundle.writestr(name, data)
        original = archive.read_bytes()
        tool = {'kind': 'run-tool', 'parameters': {
            'expression': f'"{tar}" -xf {{FilesIn}} -C {{StagedOutputFolder}}',
            'output-kind': 'folder', 'output-path': str(self.output),
        }}
        self.save([node('goto', './input'), tool], [link(0, 1)], version=4)
        self.assertFalse(self.output.exists())
        run = self.run_cli('run', self.project, '--allow-run-tool')
        self.assertEqual(0, run.returncode, run.stderr)
        self.assertIn('2 succeeded', run.stdout)
        self.assertEqual(expected, {p.relative_to(self.output).as_posix(): p.read_bytes()
                                    for p in self.output.rglob('*') if p.is_file()})
        self.assertEqual(original, archive.read_bytes())
        self.assertEqual([], list(self.folder.glob('.nodedir-*.tmp')))

    @unittest.skipUnless(os.name == 'nt', 'Uses Windows findstr')
    def test_watch_run_tool_requires_approval_and_runs_on_arrival(self):
        from queue import Queue
        from threading import Thread
        self.original.write_text('watch-fixture initial\n')
        tool = {'kind': 'run-tool', 'parameters': {'expression': 'findstr /L /C:watch-fixture {FilesIn}'}}
        new_only = node('variable', 'true')
        new_only['variableType'] = 'Boolean'
        self.save([node('watch-folder', './input', **{'new-files-only': 'false'}), tool, new_only],
                  [link(0, 1), link(2, 0, 'value', 'new-files-only')], version=4)
        denied = self.run_cli('run', self.project)
        self.assertEqual(1, denied.returncode)
        self.assertIn('requires --allow-run-tool', denied.stderr)
        with subprocess.Popen(['dotnet', str(CLI), 'run', str(self.project), '--allow-run-tool'],
                              cwd=self.root, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True,
                              creationflags=subprocess.CREATE_NEW_PROCESS_GROUP) as process:
            try:
                lines = Queue()
                def read_status():
                    assert process.stdout is not None
                    for line in process.stdout:
                        lines.put(line.rstrip())
                    lines.put('<process exited>')
                Thread(target=read_status, daemon=True).start()
                self.assertEqual('Watching.', lines.get(timeout=10))
                (self.source / 'new.txt').write_text('watch-fixture arrival\n')
                batch = self.read_watch_batch(lines)
                self.assertIn('watch-fixture arrival', batch)
                self.assertNotIn('watch-fixture initial', batch)
                process.send_signal(signal.CTRL_BREAK_EVENT)
                self.assertEqual(0, process.wait(timeout=10))
            finally:
                if process.poll() is None:
                    process.kill()

    @unittest.skipUnless(os.name == 'nt', 'Uses the Windows file comparison executable')
    def test_saved_join_by_attribute_pairs_files_for_run_tool(self):
        comparer = Path(os.environ['SystemRoot']) / 'System32' / 'fc.exe'
        right = self.folder / 'right files'
        right.mkdir()
        pairs = {'a clip': b'first pair', 'b clip': b'second pair'}
        for key, content in pairs.items():
            (self.source / f'{key}.mp4').write_bytes(content)
            (right / f'{key}.srt').write_bytes(content)
        (self.source / 'ambiguous.mp4').write_bytes(b'no unique match')
        (right / 'ambiguous.srt').write_bytes(b'first alternative')
        (right / 'ambiguous.vtt').write_bytes(b'second alternative')
        join = {'kind': 'join-by-attribute', 'parameters': {'left-attribute': 'Name', 'right-attribute': 'Name',
                                                           'matched-path-attribute': 'MatchedPath'}}
        read_path = {'kind': 'read-attribute', 'parameters': {'attribute': 'MatchedPath', 'type': 'String'}}
        tool = {'kind': 'run-tool', 'parameters': {'expression': f'"{comparer}" /b {{FilesIn}} {{InputA}}',
                                                   'input-a': '', 'input-a-type': 'String'}}
        self.save([node('goto', './input'), node('read-property', 'Stem', attribute='Name', type='String'),
                   node('goto', './right files'), node('read-property', 'Stem', attribute='Name', type='String'),
                   node('sort', 'System.FileName', descending='true'), join, read_path, tool],
                  [link(0, 1), link(2, 3), link(3, 4), link(1, 5, 'files', 'files-left'), link(4, 5, 'files', 'files-right'),
                   link(5, 6, 'matched'), link(5, 7, 'matched'), link(6, 7, 'attribute', 'input-a')], version=4)
        result = self.run_cli('run', self.project, '--allow-run-tool')
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertIn('2 succeeded', result.stdout)
        for key, content in pairs.items():
            self.assertIn(f'{key}.mp4', result.stdout.lower())
            self.assertIn(f'{key}.srt', result.stdout.lower())
            self.assertEqual(content, (self.source / f'{key}.mp4').read_bytes())
            self.assertEqual(content, (right / f'{key}.srt').read_bytes())
        self.assertNotIn('ambiguous.mp4', result.stdout.lower())
        self.assertNotIn(self.original.name, result.stdout.lower())

    @unittest.skipUnless(os.name == 'nt', 'Uses a Windows directory junction')
    def test_run_tool_direct_path_skips_junction_and_uses_later_ordinary_candidate(self):
        finder = Path(os.environ['SystemRoot']) / 'System32' / 'findstr.exe'
        linked, ordinary, junction = (self.root / name for name in ('linked', 'ordinary', 'junction'))
        for folder in (linked, ordinary):
            folder.mkdir()
            shutil.copyfile(finder, folder / 'nodedir-fixture.exe')
        created = subprocess.run([str(finder.with_name('cmd.exe')), '/d', '/c', 'mklink', '/J',
                                  str(junction), str(linked)], capture_output=True, text=True)
        self.assertEqual(0, created.returncode, created.stderr)
        self.addCleanup(junction.rmdir)
        env = {**os.environ, 'PATH': os.pathsep.join((str(junction), str(ordinary), os.environ['PATH']))}
        tool = {'kind': 'run-tool', 'parameters': {'expression': 'nodedir-fixture /L original {FilesIn}'}}
        self.save([node('goto', './input'), tool], [link(0, 1)], version=4)
        result = self.run_cli('run', self.project, '--allow-run-tool', env=env)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertIn('1 succeeded', result.stdout)
        self.assertIn('original contents', result.stdout)

    @unittest.skipUnless(os.name == 'nt', 'Uses Windows PowerShell')
    def test_run_tool_shell_cli_requires_separate_consent_and_runs_native_commands(self):
        shim_folder = self.root / 'shim with spaces'
        shim_folder.mkdir()
        (shim_folder / 'code.cmd').write_text('@echo off\nif not "%~2"=="" exit /b 7\necho code-shim %~1\n', encoding='ascii')
        self.original.rename(self.source / 'first document.txt')
        (self.source / 'second document.txt').write_bytes(b'second')
        # The interpreter is never resolved from PATH or the project directory.
        (shim_folder / 'powershell.cmd').write_text('@echo wrong-shell\n', encoding='ascii')
        flags = ('--allow-run-tool', '--allow-run-tool-shell')
        env = {**os.environ, 'PATH': str(shim_folder) + os.pathsep + os.environ['PATH']}
        for command, expected in (
            ('code {FilesIn}', ('code-shim ', str(self.source / 'first document.txt'), str(self.source / 'second document.txt'))),
            ('code.cmd {InputA}', ('code-shim ', 'two words')),
            ("& { Write-Output 'ps-probe & literal' } | ForEach-Object { $_ }", ('ps-probe & literal',)),
            ('Write-Output {InputA}', ('two words',)),
            ("'redirection-probe' > shell-marker.txt; Get-Content -LiteralPath shell-marker.txt", ('redirection-probe',)),
        ):
            with self.subTest(command=command):
                tool = {'kind': 'run-tool', 'parameters': {'expression': command, 'use-shell': 'true',
                                                           'input-a': 'two words', 'input-a-type': 'String'}}
                before = self.save([node('goto', './input'), node('copy', './output'), tool], [link(0, 1), link(0, 2)], version=4)
                for allowed, missing in ((flags[:1], flags[1]), (flags[1:], flags[0])):
                    blocked = self.run_cli('run', self.project, *allowed, env=env)
                    self.assertEqual(1, blocked.returncode, blocked.stderr)
                    self.assertIn(f'requires {missing} ', blocked.stderr)
                    self.assertFalse(self.output.exists())
                    self.assertFalse((self.folder / 'shell-marker.txt').exists())
                    self.assertEqual(before, self.project.read_bytes())
                result = self.run_cli('run', self.project, *flags, env=env)
                self.assertEqual(0, result.returncode, result.stderr)
                self.assertIn('2 succeeded', result.stdout)
                self.assertEqual(2, result.stdout.count(expected[0]), result.stdout)
                for text in expected:
                    self.assertIn(text, result.stdout)
                self.assertNotIn('wrong-shell', result.stdout)
                if 'redirection-probe' in command:
                    marker = self.folder / 'shell-marker.txt'
                    self.assertEqual('redirection-probe\n', marker.read_text(encoding='utf-16'))
                    marker.unlink()
                for copied in self.output.iterdir():
                    copied.unlink()
                self.output.rmdir()

    @unittest.skipUnless(os.name == 'nt', 'Uses Windows PowerShell')
    def test_run_tool_shell_rejects_unsafe_row_text_and_template_contexts(self):
        self.original.rename(self.source / '02 & echo unsafe-file.txt')
        (self.source / '01 good file.txt').write_text('good')
        flags = ('--allow-run-tool', '--allow-run-tool-shell')
        simple = 'Write-Output {FilesIn}'
        unsafe_contexts = ('& { Write-Output {FilesIn} }', 'Write-Output "{FilesIn}"',
                           'Write-Output {FilesIn} | Write-Output', 'iex {InputA}', 'cmd /c {InputA}')
        for expression, input_a in ((simple, 'unused'), (simple.replace('FilesIn', 'InputA'), 'unsafe% ! & " caret^'),
                                     *((context, 'unused') for context in unsafe_contexts)):
            with self.subTest(expression=expression):
                tool = {'kind': 'run-tool', 'parameters': {'expression': expression, 'use-shell': 'true',
                                                           'input-a': input_a, 'input-a-type': 'String'}}
                self.save([node('goto', './input'), tool], [link(0, 1)], version=4)
                result = self.run_cli('run', self.project, *flags)
                self.assertEqual(1, result.returncode, result.stdout)
                if expression in unsafe_contexts:
                    self.assertIn('standalone arguments in a simple command', result.stderr)
                    self.assertNotIn('succeeded', result.stdout)
                else:
                    self.assertIn('unsupported characters', result.stderr)
                    self.assertIn('1 succeeded' if expression == simple else '0 succeeded', result.stdout)
                    self.assertNotIn('unsafe', result.stdout)
                    if expression == simple:
                        self.assertIn('01 good file.txt', result.stdout)

    @unittest.skipUnless(os.name == 'nt', 'Uses Windows PowerShell')
    def test_run_tool_shell_rejects_statement_placeholders_before_other_effects(self):
        for statement in ('exit', 'ReTuRn', 'if'):
            with self.subTest(statement=statement):
                destination = self.folder / statement
                tool = {'kind': 'run-tool', 'parameters': {'expression': f'{statement} {{A}}', 'use-shell': 'true',
                                                           'input-a': '7', 'input-a-type': 'String'}}
                self.save([node('goto', './input'), node('copy', f'./{statement}'), tool],
                          [link(0, 1), link(0, 2)], version=4)
                result = self.run_cli('run', self.project, '--allow-run-tool', '--allow-run-tool-shell')
                self.assertFalse(destination.exists(), result.stdout + result.stderr)
                self.assertEqual(1, result.returncode, result.stdout)
                self.assertIn('standalone arguments in a simple command', result.stderr)

    @unittest.skipUnless(os.name == 'nt', 'Uses Windows PowerShell')
    def test_run_tool_shell_preserves_unicode_on_redirected_streams(self):
        for expression, text, exit_code in (
            ("Write-Output 'shell Unicode: Ω漢😀'", 'shell Unicode: Ω漢😀', 0),
            ("@('shell Unicode: Ω漢😀')", 'shell Unicode: Ω漢😀', 0),
            ("<# comment #>\nWrite-Output 'shell Unicode: Ω漢😀'", 'shell Unicode: Ω漢😀', 0),
            ("Write-Error 'shell Unicode: Ω漢'", 'shell Unicode: Ω漢', 1),
        ):
            with self.subTest(expression=expression):
                tool = {'kind': 'run-tool', 'parameters': {'expression': expression, 'use-shell': 'true'}}
                self.save([node('goto', './input'), tool], [link(0, 1)], version=4)
                result = self.run_cli('run', self.project, '--allow-run-tool', '--allow-run-tool-shell',
                                      creationflags=subprocess.CREATE_NO_WINDOW)
                self.assertEqual(exit_code, result.returncode, result.stdout + result.stderr)
                self.assertIn(text, result.stderr if exit_code else result.stdout)
                if exit_code:
                    self.assertIn('Tool exited with exit code 1.', result.stderr)

    @unittest.skipUnless(os.name == 'nt', 'Uses Windows PowerShell')
    def test_run_tool_shell_preserves_top_level_native_failure(self):
        tool = {'kind': 'run-tool', 'parameters': {'expression': 'cmd.exe /d /c exit 7', 'use-shell': 'true'}}
        self.save([node('goto', './input'), tool], [link(0, 1)], version=4)
        result = self.run_cli('run', self.project, '--allow-run-tool', '--allow-run-tool-shell',
                              creationflags=subprocess.CREATE_NO_WINDOW)
        self.assertEqual(1, result.returncode, result.stdout)
        self.assertIn('Tool exited with exit code 1.', result.stderr)  # -EncodedCommand maps native nonzero to 1.

    @unittest.skipUnless(os.name == 'nt', 'Uses Windows PowerShell')
    def test_run_tool_shell_preserves_script_headers(self):
        for expression, text in (
            ("param([string]$p = 'header param') Write-Output $p", 'header param'),
            ('# comment\nusing namespace System.Text\n[UTF8Encoding]::new().WebName', 'utf-8'),
            ("[CmdletBinding()] param() Write-Output 'advanced header'", 'advanced header'),
            ("begin { 'header begin' } process { 'unexpected process block' } end { 'header end' }", 'header begin'),
        ):
            with self.subTest(expression=expression):
                tool = {'kind': 'run-tool', 'parameters': {'expression': expression, 'use-shell': 'true'}}
                self.save([node('goto', './input'), tool], [link(0, 1)], version=4)
                result = self.run_cli('run', self.project, '--allow-run-tool', '--allow-run-tool-shell',
                                      creationflags=subprocess.CREATE_NO_WINDOW)
                self.assertEqual(0, result.returncode, result.stderr)
                self.assertIn(text, result.stdout.splitlines())
                self.assertNotIn('unexpected process block', result.stdout)

    @unittest.skipUnless(os.name == 'nt', 'Uses Windows PowerShell')
    def test_run_tool_shell_runs_authored_exit_statement(self):
        tool = {'kind': 'run-tool', 'parameters': {'expression': 'exit 7', 'use-shell': 'true'}}
        self.save([node('goto', './input'), tool], [link(0, 1)], version=4)
        result = self.run_cli('run', self.project, '--allow-run-tool', '--allow-run-tool-shell')
        self.assertEqual(1, result.returncode, result.stdout)
        self.assertIn('Tool exited with exit code 7.', result.stderr)

    @unittest.skipUnless(os.name == 'nt', 'Uses Windows PowerShell')
    def test_run_tool_shell_binds_wired_values_to_their_files_without_reparsing(self):
        self.original.unlink()
        (self.source / '01.txt').write_text('first wired value')
        (self.source / '02.txt').write_text('unsafe%value')
        (self.source / '03.txt').write_text('last wired value')
        tool = {'kind': 'run-tool', 'parameters': {'expression': 'Write-Output {A}', 'use-shell': 'true',
                                                   'input-a': 'dormant literal', 'input-a-type': 'String'}}
        self.save([node('goto', './input'), {'kind': 'read-text', 'parameters': {}}, tool],
                  [link(0, 1), link(1, 2), link(1, 2, 'text', 'input-a')], version=4)
        result = self.run_cli('run', self.project, '--allow-run-tool', '--allow-run-tool-shell')
        self.assertEqual(1, result.returncode, result.stdout)
        self.assertIn('2 succeeded', result.stdout)
        self.assertIn('first wired value', result.stdout)
        self.assertIn('last wired value', result.stdout)
        self.assertNotIn('dormant literal', result.stdout)
        self.assertNotIn('unsafe%value', result.stdout)
        self.assertIn('02.txt', result.stderr)
        self.assertIn('unsupported characters', result.stderr)

    def shell_argument_shim(self):
        shim_folder = self.root / 'shim with spaces'
        shim_folder.mkdir()
        (shim_folder / 'nodedir-argv-probe.cmd').write_text(
            '@echo off\necho [%~1][%~2][%~3][%~4]>>shell-argv.txt\n', encoding='ascii')
        return self.folder / 'shell-argv.txt', {**os.environ, 'PATH': str(shim_folder) + os.pathsep + os.environ['PATH']}

    @unittest.skipUnless(os.name == 'nt', 'Uses Windows PowerShell')
    def test_run_tool_shell_rejects_an_empty_wired_argument_without_shifting_slots(self):
        recorded, env = self.shell_argument_shim()
        self.original.unlink()
        (self.source / '01.txt').write_text('first value')
        (self.source / '02 empty.txt').write_bytes(b'')
        (self.source / '03.txt').write_text('last value')
        tool = {'kind': 'run-tool', 'parameters': {'expression': 'nodedir-argv-probe before {A} after',
                                                   'use-shell': 'true', 'input-a': 'dormant literal',
                                                   'input-a-type': 'String'}}
        self.save([node('goto', './input'), {'kind': 'read-text', 'parameters': {}}, tool],
                  [link(0, 1), link(1, 2), link(1, 2, 'text', 'input-a')], version=4)
        result = self.run_cli('run', self.project, '--allow-run-tool', '--allow-run-tool-shell', env=env)
        self.assertEqual(['[before][first value][after][]', '[before][last value][after][]'],
                         recorded.read_text(encoding='ascii').splitlines())
        self.assertEqual(1, result.returncode, result.stdout)
        self.assertIn('2 succeeded', result.stdout)
        self.assertIn('02 empty.txt', result.stderr)
        self.assertIn('value for {A} is empty', result.stderr)

    @unittest.skipUnless(os.name == 'nt', 'Uses Windows PowerShell')
    def test_run_tool_shell_rejects_authored_empty_simple_arguments_before_launch(self):
        recorded, env = self.shell_argument_shim()
        for empty in ("''", '""'):
            for following in ('{FilesIn}', 'after'):
                with self.subTest(empty=empty, following=following):
                    expression = f'nodedir-argv-probe before {empty} {following}'
                    tool = {'kind': 'run-tool', 'parameters': {'expression': expression, 'use-shell': 'true'}}
                    self.save([node('goto', './input'), tool], [link(0, 1)], version=4)
                    result = self.run_cli('run', self.project, '--allow-run-tool', '--allow-run-tool-shell', env=env)
                    argv = recorded.read_text(encoding='ascii') if recorded.exists() else None
                    recorded.unlink(missing_ok=True)
                    self.assertIsNone(argv, 'The shim must not start for an empty argument')
                    self.assertEqual(1, result.returncode, result.stdout)
                    self.assertIn('empty quoted arguments', result.stderr)

    @unittest.skipUnless(os.name == 'nt', 'Uses Windows PowerShell')
    def test_run_tool_shell_keeps_empty_strings_in_authored_scripts(self):
        for expression, expected in (
            ("Write-Output '' | ForEach-Object { if ($_ -eq '') { 'empty-string-probe' } }", 'empty-string-probe'),
            ("return ''", '1 succeeded'),
        ):
            with self.subTest(expression=expression):
                tool = {'kind': 'run-tool', 'parameters': {'expression': expression, 'use-shell': 'true'}}
                self.save([node('goto', './input'), tool], [link(0, 1)], version=4)
                result = self.run_cli('run', self.project, '--allow-run-tool', '--allow-run-tool-shell')
                self.assertEqual(0, result.returncode, result.stderr)
                self.assertIn(expected, result.stdout)

    @unittest.skipUnless(os.name == 'nt', 'Uses Windows PowerShell')
    def test_run_tool_shell_refuses_a_command_with_hidden_direction_controls(self):
        tool = {'kind': 'run-tool', 'parameters': {'expression': "Write-Output 'a\u202eb'", 'use-shell': 'true'}}
        before = self.save([node('goto', './input'), node('copy', './output'), tool], [link(0, 1), link(0, 2)], version=4)
        result = self.run_cli('run', self.project, '--allow-run-tool', '--allow-run-tool-shell')
        self.assertEqual(1, result.returncode, result.stdout)
        self.assertIn('hidden control or formatting characters', result.stderr)
        self.assert_no_effects(before)

    def test_legacy_administrator_option_is_ignored_by_cli(self):
        self.save([node('goto', './input'), node('copy', './output')], [link(0, 1)])
        project = json.loads(self.project.read_bytes())
        project['options']['runAsAdministrator'] = True
        self.project.write_text(json.dumps(project), encoding='utf-8')
        result = self.run_cli('run', self.project)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual(b'original contents', (self.output / self.original.name).read_bytes())

    def test_open_with_cli_opt_in_applies_to_the_wired_application(self):
        application = self.folder / 'missing wired editor.exe'
        open_with = {'kind': 'open-with', 'parameters': {'application': 'invalid dormant literal'}}
        links = [link(0, 2), link(1, 2, 'value', 'application')]
        for source in ('watch-folder', 'goto'):
            with self.subTest(source=source):
                self.save([node(source, './input'), node('variable', str(application)), open_with], links, version=4)
                blocked = self.run_cli('run', self.project)
                self.assertEqual(1, blocked.returncode, blocked.stderr)
                self.assertIn('requires --allow-open-with', blocked.stderr)
                self.assertNotIn('Watching.', blocked.stdout)
        approved = self.run_cli('run', self.project, '--allow-open-with')
        self.assertEqual(1, approved.returncode, approved.stderr)
        self.assertIn('Application file does not exist', approved.stderr)
        self.assertIn(str(application), approved.stderr)
        self.assertNotIn('invalid dormant literal', approved.stderr)

    def test_legacy_split_condition_wire_still_runs_from_a_saved_project(self):
        before = self.save([node('goto', './input'), node('set-attribute', 'keep', attribute='Tag', type='String'),
                            node('variable', 'Tag == keep'), node('split', 'Tag == other'), node('copy', './output')],
                           [link(0, 1), link(1, 3), link(2, 3, 'value', 'value'), link(3, 4, 'matched')])
        result = self.run_cli('run', self.project)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual({p.name: p.read_bytes() for p in self.output.iterdir()}, {'original.txt': b'original contents'})
        self.assertEqual(before, self.project.read_bytes())

    def test_boolean_wire_does_not_run_a_dormant_legacy_expression_supplier(self):
        condition = node('variable', 'true')
        condition['variableType'] = 'Boolean'
        before = self.save([node('goto', './input'), node('split', 'invalid expression'),
                            node('create-folder', './unused'), condition, node('copy', './output')],
                           [link(0, 1), link(2, 1, 'value', 'value'), link(3, 1, 'value', 'condition'),
                            link(1, 4, 'matched')])
        result = self.run_cli('run', self.project)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertFalse((self.folder / 'unused').exists())
        self.assertEqual(b'original contents', (self.output / self.original.name).read_bytes())
        self.assertEqual(before, self.project.read_bytes())

    def test_saved_boolean_split_and_editable_is_blank_subnet_route_each_file(self):
        other = self.source / 'other.bin'
        other.write_bytes(b'other file')
        template = ROOT / 'src/NodeDir.Core/Templates/is-blank.ndir'
        blank = json.loads(template.read_text(encoding='utf-8'))['graph']['nodes'][0]
        nodes = [node('goto', './input'), node('read-property', 'Extension', attribute='Extension', type='String'),
                 node('regex', '.txt', pattern='^(?:\\.txt|\\.bin)$', group='0'),
                 node('contains', '', search='.txt'), node('split', 'not valid if unwired'),
                 {'kind': 'rename-attribute', 'parameters': {'attribute': 'Selected'}},
                 node('copy', './output'), node('copy', './other'), blank,
                 node('variable', '  '), node('branch', 'unused')]
        nodes[10]['parameters'] = {'condition': 'false'}
        before = self.save(nodes, [link(0, 1), link(1, 2, 'attribute', 'value'), link(2, 3, 'value', 'value'),
                                  link(0, 4), link(3, 5, 'value', 'input'), link(5, 4, 'attribute', 'condition'),
                                  link(4, 7, 'unmatched'), link(4, 10, 'matched'), link(9, 8, 'value', 'text'),
                                  link(8, 10, 'result', 'condition'), link(10, 6, 'true')], version=4)
        result = self.run_cli('run', self.project)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual({p.name: p.read_bytes() for p in self.output.iterdir()}, {'original.txt': b'original contents'})
        self.assertEqual({p.name: p.read_bytes() for p in (self.folder / 'other').iterdir()}, {'other.bin': b'other file'})
        self.assertEqual(before, self.project.read_bytes())

    def test_watch_folder_runs_the_full_saved_selection_at_start_and_on_arrival(self):
        static_output = self.folder / 'static output'
        self.save([node('watch-folder', './input'), node('filter-by-extension', '.txt'),
                   node('set-placeholder-attribute', 'sample', attribute='Tag', type='String'),
                   node('placeholder-visibility', 'false'), node('copy', './output'),
                   node('goto', './input'), node('copy', './static output')],
                  [link(0, 1), link(1, 2), link(2, 3), link(3, 4), link(5, 6)], version=4)
        flags = subprocess.CREATE_NEW_PROCESS_GROUP if os.name == 'nt' else 0
        with subprocess.Popen(['dotnet', str(CLI), 'run', str(self.project)], cwd=self.root,
                              stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True,
                              creationflags=flags) as process:
            try:
                import queue
                from threading import Thread
                lines = queue.Queue()
                def read_status():
                    for line in process.stdout:
                        lines.put(line.rstrip())
                    lines.put('<process exited>')
                Thread(target=read_status, daemon=True).start()
                self.assertEqual('Watching.', lines.get(timeout=10))
                initial = self.read_watch_batch(lines)
                self.assertIn('Copy (node 5): 1 copied.', initial)
                self.assertEqual({'original.txt': b'original contents'},
                                 {f.name: f.read_bytes() for f in self.output.iterdir()})
                self.assertFalse(static_output.exists())
                # Remove only the copy so a later batch must select and copy the original again.
                (self.output / 'original.txt').unlink()
                (self.source / 'new.txt').write_bytes(b'new contents')
                self.assertIn('Copy (node 5): 2 copied.', self.read_watch_batch(lines))
                moved = self.folder / 'moved.txt'
                moved.write_bytes(b'moved contents')
                moved.rename(self.source / moved.name)
                later = self.read_watch_batch(lines)
                self.assertIn('Copy (node 5): 1 copied.', later)
                self.assertEqual({'original.txt': b'original contents', 'new.txt': b'new contents',
                                  'moved.txt': b'moved contents'},
                                 {f.name: f.read_bytes() for f in self.output.iterdir()})
                self.assertFalse(static_output.exists())
                self.assertIsNone(process.poll())
                process.send_signal(signal.CTRL_BREAK_EVENT if os.name == 'nt' else signal.SIGINT)
                self.assertEqual(0, process.wait(timeout=10))
            finally:
                if process.poll() is None:
                    process.kill()

    def test_watch_keeps_a_failed_exit_status_after_a_successful_batch(self):
        from queue import Queue
        from threading import Thread

        self.output.write_bytes(b'file occupying the destination folder')
        self.save([node('watch-folder', './input'), node('copy', './output')], [link(0, 1)], version=4)
        flags = subprocess.CREATE_NEW_PROCESS_GROUP if os.name == 'nt' else 0
        with subprocess.Popen(['dotnet', str(CLI), 'run', str(self.project)], cwd=self.root,
                              stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True,
                              creationflags=flags) as process:
            try:
                lines = Queue()

                def read_status():
                    for line in process.stdout:
                        lines.put(line.rstrip())
                    lines.put('<process exited>')

                Thread(target=read_status, daemon=True).start()
                self.assertEqual('Watching.', lines.get(timeout=10))
                first = self.read_watch_batch(lines, expected='Run finished with errors.')
                self.assertEqual('Copy (node 2): 0 copied.', first[0])
                self.assertTrue(first[1].startswith('Copy (node 2): Failed:'), first)

                self.output.unlink()
                (self.source / 'arrived.txt').write_bytes(b'arrival')
                self.assertIn('Copy (node 2): 2 copied.', self.read_watch_batch(lines))
                self.assertEqual(b'arrival', (self.output / 'arrived.txt').read_bytes())
                process.send_signal(signal.CTRL_BREAK_EVENT if os.name == 'nt' else signal.SIGINT)
                self.assertEqual(1, process.wait(timeout=10))
            finally:
                if process.poll() is None:
                    process.kill()

    def test_saved_watch_folder_monitors_the_wired_path_not_the_literal(self):
        from queue import Queue
        from threading import Thread

        literal = self.folder / 'literal'
        literal.mkdir()
        before = self.save([node('watch-folder', './literal'), node('copy', './output'), node('variable', './input')],
                           [link(2, 0, 'value', 'value'), link(0, 1)], version=4)
        flags = subprocess.CREATE_NEW_PROCESS_GROUP if os.name == 'nt' else 0
        with subprocess.Popen(['dotnet', str(CLI), 'run', str(self.project)], cwd=self.root,
                              stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True,
                              creationflags=flags) as process:
            try:
                lines = Queue()
                def read_status():
                    for line in process.stdout:
                        lines.put(line.rstrip())
                    lines.put('<process exited>')
                Thread(target=read_status, daemon=True).start()
                self.assertEqual('Watching.', lines.get(timeout=10))
                self.read_watch_batch(lines)
                self.assertEqual({'original.txt'}, {item.name for item in self.output.iterdir()})
                (literal / 'ignored.txt').write_bytes(b'not watched')
                moved = self.folder / 'arrived.txt'
                moved.write_bytes(b'arrival')
                moved.rename(self.source / moved.name)
                self.read_watch_batch(lines)
                self.assertEqual(b'arrival', (self.output / moved.name).read_bytes())
                self.assertEqual({'original.txt', 'arrived.txt'}, {item.name for item in self.output.iterdir()})
                self.assertEqual(before, self.project.read_bytes())
                process.send_signal(signal.CTRL_BREAK_EVENT if os.name == 'nt' else signal.SIGINT)
                self.assertEqual(0, process.wait(timeout=10))
            finally:
                if process.poll() is None:
                    process.kill()

    def test_saved_watch_folder_rejects_blank_literals_and_wires(self):
        for wired in (False, True):
            with self.subTest(wired=wired):
                before = self.save([node('watch-folder', './input'), node('variable', ' ')] if wired
                                   else [node('watch-folder', '')],
                                   [link(1, 0, 'value', 'value')] if wired else [], version=4)
                result = self.run_cli('run', self.project)
                self.assertEqual(1, result.returncode, result.stderr)
                self.assertIn('Enter a folder path for Watch Folder.', result.stderr)
                self.assertNotIn('Watching.', result.stdout)
                self.assertEqual(before, self.project.read_bytes())

    def test_watch_folder_reports_replacement_while_idle(self):
        self.save([node('watch-folder', './input'), node('copy', './output')], [link(0, 1)], version=4)
        with subprocess.Popen(['dotnet', str(CLI), 'run', str(self.project)], cwd=self.root,
                              stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True) as process:
            try:
                from queue import Queue
                from threading import Thread
                started = Queue()
                def read_startup():
                    for line in process.stdout:
                        status = line.rstrip()
                        started.put(status)
                        if status in ('Run finished.', 'Run finished with errors.'):
                            break
                Thread(target=read_startup, daemon=True).start()
                self.assertEqual('Watching.', started.get(timeout=10))
                self.read_watch_batch(started)
                self.assertEqual(b'original contents', (self.output / 'original.txt').read_bytes())
                self.source.rename(self.folder / 'old input')
                self.source.mkdir()
                _, error = process.communicate(timeout=4)
                self.assertEqual(1, process.returncode)
                self.assertIn('Watch Folder location changed:', error)
                self.assertIn(str(self.source), error)
                self.assertIn('Restart the watcher.', error)
                self.assertEqual({'original.txt'}, {item.name for item in self.output.iterdir()})
            finally:
                if process.poll() is None:
                    process.kill()

    def copy_graph(self):
        return [node('goto', './input'), node('copy', './output')], [link(0, 1)]

    def test_saved_folder_comparison_and_path_builder_copy_nested_or_legacy_flat(self):
        relative = Path('nested') / 'deep' / 'new.txt'
        incoming = self.source / relative
        incoming.parent.mkdir(parents=True)
        incoming.write_bytes(b'add this file')
        baseline = self.folder / 'baseline'
        baseline.mkdir()
        (baseline / self.original.name).write_bytes(b'different contents, same path')

        for preserve, folder_name in [(None, 'legacy'), ('false', 'flat'), ('true', 'nested')]:
            with self.subTest(preserve=preserve):
                nodes = [{'kind': 'compare-folders', 'parameters': {'folder-a': './input', 'folder-b': './baseline'}},
                         {'kind': 'build-path', 'parameters': {'base': './output', 'relative': 'packages/' + folder_name}},
                         node('copy', '')]
                if preserve is not None:
                    nodes[2]['parameters']['preserve-relative-paths'] = preserve
                before = self.save(nodes, [link(0, 2, 'only-a'), link(1, 2, 'value', 'value')], version=4)
                result = self.run_cli('run', self.project)
                self.assertEqual(0, result.returncode, result.stderr)
                package = self.output / 'packages' / folder_name
                copied = package / (relative if preserve == 'true' else relative.name)
                self.assertEqual([copied], [path for path in package.rglob('*') if path.is_file()])
                self.assertEqual(b'add this file', copied.read_bytes())
                self.assertEqual(before, self.project.read_bytes())
        self.assertEqual(b'add this file', incoming.read_bytes())
        self.assertEqual(b'original contents', self.original.read_bytes())

    def test_saved_attribute_presence_recipe_routes_duplicate_rows_and_defaults_missing_values(self):
        template_path = ROOT / 'src/NodeDir.Core/Templates/split-by-attribute-presence.ndir'
        template = json.loads(template_path.read_text(encoding='utf-8'))['graph']['nodes'][0]
        template['parameters']['attribute'] = 'Tag'
        append = {'kind': 'file-set-operations', 'parameters': {}}
        before = self.save([node('goto', './input'), node('set-attribute', '', attribute='Tag', type='String'),
                            append, template, node('default-attribute', 'fallback', attribute='Tag', type='String'),
                            node('split', 'Tag == fallback'), node('copy', './present'), node('copy', './output')],
                           [link(0, 1), link(1, 2), link(0, 2, 'files', 'files-b'), link(2, 3),
                            link(3, 4, 'missing'), link(4, 5), link(3, 6, 'present'), link(5, 7, 'matched')], version=4)
        result = self.run_cli('run', self.project)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual('', result.stderr)
        for folder in (self.folder / 'present', self.output):
            self.assertEqual({'original.txt': b'original contents'}, {p.name: p.read_bytes() for p in folder.iterdir()})
        self.assertEqual(b'original contents', self.original.read_bytes())
        self.assertEqual(before, self.project.read_bytes())

    def test_go_recursive_saved_recipe_copies_only_files_within_depth(self):
        first = self.source / 'nested' / 'new.txt'
        deep = first.parent / 'deep' / 'excluded.txt'
        deep.parent.mkdir(parents=True)
        first.write_bytes(b'in scope')
        deep.write_bytes(b'out of scope')
        template_path = ROOT / 'src/NodeDir.Core/Templates/go-recursive.ndir'
        template = json.loads(template_path.read_text(encoding='utf-8'))['graph']['nodes'][0]
        self.assertEqual('0', template['parameters']['max-depth'])
        template['parameters']['folder'] = './input'
        template['parameters']['max-depth'] = '1'

        before = self.save([template, node('copy', './output', **{'preserve-relative-paths': 'true'})],
                           [link(0, 1)], version=4)
        result = self.run_cli('run', self.project)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual('', result.stderr)
        self.assertEqual({'nested/new.txt', 'original.txt'},
                         {path.relative_to(self.output).as_posix() for path in self.output.rglob('*') if path.is_file()})
        self.assertEqual(b'in scope', (self.output / 'nested' / 'new.txt').read_bytes())
        self.assertEqual(b'out of scope', deep.read_bytes())
        self.assertEqual(before, self.project.read_bytes())

    def test_go_recursive_root_only_selects_same_first_file_as_go_to(self):
        self.original.rename(self.source / 'a.txt')
        (self.source / 'Z.txt').write_bytes(b'ordinal first')
        template_path = ROOT / 'src/NodeDir.Core/Templates/go-recursive.ndir'
        template = json.loads(template_path.read_text(encoding='utf-8'))['graph']['nodes'][0]
        template['parameters'].update(folder='./input', **{'max-depth': '0'})
        for source, destination in [(node('goto', './input'), 'goto'), (template, 'recursive')]:
            with self.subTest(source=destination):
                before = self.save([source, node('select-range', '0', end='0'), node('copy', destination)],
                                   [link(0, 1), link(1, 2)], version=4)
                result = self.run_cli('run', self.project)
                self.assertEqual(0, result.returncode, result.stderr)
                self.assertEqual('', result.stderr)
                self.assertEqual(['Z.txt'], [path.name for path in (self.folder / destination).iterdir()])
                self.assertEqual(before, self.project.read_bytes())

    def test_find_duplicates_saved_recipe_returns_ordered_copies_and_subtracts_them(self):
        self.original.rename(self.source / 'unique.txt')
        payloads = {'1.txt': b'abc', '2.txt': b'other', '3.txt': b'other', '4.txt': b'abc', '5.txt': b'abc',
                    'unique.txt': b'original contents'}
        for name, data in payloads.items():
            (self.source / name).write_bytes(data)
        template_path = ROOT / 'src/NodeDir.Core/Templates/find-duplicates.ndir'
        template = json.loads(template_path.read_text(encoding='utf-8'))['graph']['nodes'][0]
        self.assertEqual('false', template['parameters']['include-original'])

        def boundary(kind, label):
            return {'kind': kind, 'parameters': {}, 'port': {'id': label.lower(), 'label': label, 'type': 'Files'}}

        difference = {'kind': 'subnet', 'name': 'Keep Originals', 'parameters': {}, 'network': {
            'nodes': [boundary('input', 'A'), boundary('input', 'B'),
                      {'kind': 'file-set-operations', 'parameters': {'operation': '3'}}, boundary('output', 'Remaining')],
            'links': [link(0, 2, 'port'), link(1, 2, 'port', 'files-b'), link(2, 3, 'files', 'port')]}}
        nodes = [node('goto', './input'), {'kind': 'file-set-operations', 'parameters': {}}, template, difference]
        links = [link(0, 1), link(0, 1, 'files', 'files-b'), link(1, 2), link(1, 3, 'files', 'a'), link(2, 3, 'duplicates', 'b')]
        for include, duplicates, remaining in [('false', ['3.txt', '4.txt', '5.txt'], ['1.txt', '2.txt', 'unique.txt']),
                                                ('true', ['1.txt', '2.txt', '3.txt', '4.txt', '5.txt'], ['unique.txt'])]:
            with self.subTest(include_original=include):
                template['parameters']['include-original'] = include
                before = self.save(nodes, links, version=4)
                result = self.run_cli('run', self.project)
                self.assertEqual(0, result.returncode, result.stderr)
                self.assertEqual('', result.stderr)
                lines = result.stdout.splitlines()
                for label, expected in [('Find Duplicates (node 3) / Duplicates', duplicates),
                                        ('Keep Originals (node 4) / Remaining', remaining)]:
                    unit = 'file' if len(expected) == 1 else 'files'
                    start = lines.index(f'{label}: {len(expected)} {unit} output.') + 1
                    self.assertEqual([f'  {self.source / name}' for name in expected], lines[start:start + len(expected)])
                self.assertEqual(payloads, {file.name: file.read_bytes() for file in self.source.iterdir()})
                self.assertEqual(before, self.project.read_bytes())

    def test_for_each_reports_partial_failure_and_keeps_successful_files(self):
        self.output.mkdir()
        (self.output / 'original.txt').write_bytes(b'occupied')
        (self.source / 'success.txt').write_bytes(b'success')
        loop_id = '2135f368-f392-4fb9-8dc8-171d86d42782'
        nodes = [node('goto', 'input'), {'kind': 'for-each-in', 'parameters': {}, 'loopId': loop_id},
                 {'kind': 'for-each-metadata', 'parameters': {}, 'loopId': loop_id}, node('copy', 'output'),
                 {'kind': 'for-each-out', 'parameters': {}, 'loopId': loop_id}]
        before = self.save(nodes, [link(0, 1, 'files', 'items'), link(1, 3, 'item'), link(3, 4, 'files', 'result')])
        result = self.run_cli('run', self.project)
        self.assertEqual(1, result.returncode, result.stdout)
        self.assertIn('1 succeeded, 1 failed, 0 skipped.', result.stdout)
        self.assertIn('Result: 1 file output.', result.stdout)
        self.assertIn('original.txt): Failed:', result.stderr)
        self.assertEqual((self.output / 'original.txt').read_bytes(), b'occupied')
        self.assertEqual((self.output / 'success.txt').read_bytes(), b'success')
        self.assertEqual(before, self.project.read_bytes())

    @unittest.skipUnless(os.name == 'nt', 'Read Property requires Windows')
    def test_watch_folder_moves_extension_groups_into_unmonitored_children(self):
        from queue import Empty, Queue
        from threading import Thread

        existing_child = self.source / 'folder_bin'
        existing_child.mkdir()
        preexisting = existing_child / 'do-not-sort.txt'
        preexisting.write_bytes(b'preexisting child')
        (self.source / 'initial.bin').write_bytes(b'initial binary')
        watch = node('watch-folder', './unused')
        nodes, links = self.extension_sorter_graph(watch, '', r'^\.(.+)$', 'folder_$1')
        nodes.extend([node('variable', './input'), node('create-folder', ''),
                      {'kind': 'flatten-groups', 'parameters': {}}])
        links.remove(link(8, 9, 'value', 'destination'))
        links.extend([link(12, 0, 'value', 'value'), link(12, 8, 'value', 'base'),
                      link(8, 13, 'value', 'value'), link(13, 9, 'value', 'destination'),
                      link(11, 14, 'result', 'groups')])
        before = self.save(nodes, links, version=4)

        with subprocess.Popen(['dotnet', str(CLI), 'run', str(self.project)], cwd=self.root,
                              stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True,
                              creationflags=subprocess.CREATE_NEW_PROCESS_GROUP) as process:
            try:
                lines = Queue()

                def read_status():
                    for line in process.stdout:
                        lines.put(line.rstrip())
                    lines.put('<process exited>')

                Thread(target=read_status, daemon=True).start()
                self.assertEqual('Watching.', lines.get(timeout=10))
                initial = self.read_watch_batch(lines)
                sorted_original = self.source / 'folder_txt' / self.original.name
                self.assertIn(f'  {sorted_original}', initial)
                self.assertIn(f'  {existing_child / "initial.bin"}', initial)
                self.assertEqual(b'original contents', sorted_original.read_bytes())
                self.assertEqual(b'initial binary', (existing_child / 'initial.bin').read_bytes())
                self.assertEqual([], [p.name for p in self.source.iterdir() if p.is_file()])
                self.assertEqual(b'preexisting child', preexisting.read_bytes())
                (self.source / 'quiet').mkdir()
                (existing_child / 'after-start.txt').write_bytes(b'child arrival')
                with self.assertRaises(Empty):
                    lines.get(timeout=0.8)

                arrival = self.folder / 'new.bin'
                arrival.write_bytes(b'new binary')
                arrival.rename(self.source / arrival.name)
                log = self.read_watch_batch(lines)
                self.assertNotIn(f'  {sorted_original}', log)
                self.assertIn(f'  {existing_child / arrival.name}', log)
                self.assertEqual(b'original contents', sorted_original.read_bytes())
                self.assertEqual(b'new binary', (existing_child / arrival.name).read_bytes())
                self.assertEqual(b'preexisting child', preexisting.read_bytes())
                self.assertEqual(b'child arrival', (existing_child / 'after-start.txt').read_bytes())
                self.assertEqual([], [p.name for p in self.source.iterdir() if p.is_file()])
                with self.assertRaises(Empty):
                    lines.get(timeout=0.8)
                self.assertEqual(before, self.project.read_bytes())
                process.send_signal(signal.CTRL_BREAK_EVENT)
                self.assertEqual(0, process.wait(timeout=10))
            finally:
                if process.poll() is None:
                    process.kill()

    def read_watch_batch(self, lines, expected='Run finished.'):
        from queue import Empty
        log = []
        deadline = time.monotonic() + 5
        try:
            while not log or log[-1] not in ('Run finished.', 'Run finished with errors.', '<process exited>'):
                log.append(lines.get(timeout=max(0, deadline - time.monotonic())))
        except Empty:
            self.fail(f'Watch batch did not finish; output: {log!r}')
        self.assertEqual(expected, log[-1], '\n'.join(log))
        return log

    @unittest.skipUnless(os.name == 'nt', 'Read Property requires Windows')
    def test_attribute_to_value_moves_each_extension_group_to_its_own_folder(self):
        (self.source / 'second.txt').write_bytes(b'second text')
        (self.source / 'other.bin').write_bytes(b'other binary')
        nodes, links = self.extension_sorter_graph(node('goto', './input'), './output', r'^\.', '')
        before = self.save(nodes, links, version=4)
        result = self.run_cli('run', self.project)
        self.assertEqual(0, result.returncode, result.stdout + result.stderr)
        self.assertIn('2 succeeded, 0 failed, 0 skipped.', result.stdout)
        self.assertEqual([], list(self.source.iterdir()))
        self.assertEqual({'txt/original.txt': b'original contents', 'txt/second.txt': b'second text',
                          'bin/other.bin': b'other binary'},
                         {p.relative_to(self.output).as_posix(): p.read_bytes() for p in self.output.rglob('*') if p.is_file()})
        self.assertEqual(before, self.project.read_bytes())

    @staticmethod
    def extension_sorter_graph(source, base, pattern, replacement):
        template = ROOT / 'src/NodeDir.Core/Templates/move.ndir'
        move = json.loads(template.read_text(encoding='utf-8'))['graph']['nodes'][0]
        loop_id = '2135f368-f392-4fb9-8dc8-171d86d42782'

        def loop(kind, **parameters):
            return {'kind': kind, 'loopId': loop_id, 'parameters': parameters}

        nodes = [source, node('read-property', 'System.FileExtension', attribute='Ext', type='String'),
                 {'kind': 'group-by-attribute', 'parameters': {'attribute': 'Ext'}},
                 loop('for-each-in', type='File Groups'), loop('for-each-metadata'),
                 {'kind': 'read-attribute', 'parameters': {'attribute': 'Ext', 'type': 'String'}},
                 {'kind': 'attribute-to-value', 'parameters': {'index': '0'}},
                 node('regex-replace', '', pattern=pattern, replacement=replacement),
                 {'kind': 'build-path', 'parameters': {'base': base, 'relative': ''}}, move,
                 node('group', 'Moved'), loop('for-each-out', type='File Groups')]
        return nodes, [link(0, 1), link(1, 2), link(2, 3, 'groups', 'items'), link(3, 5),
                                   link(5, 6, 'attribute', 'input'), link(6, 7, 'value', 'value'),
                                   link(7, 8, 'value', 'relative'), link(3, 9, 'files', 'source'),
                                   link(8, 9, 'value', 'destination'), link(9, 10, 'moved'),
                                   link(4, 10, 'name', 'value'), link(10, 11, 'groups', 'result')]

    def test_on_failure_recovers_only_failed_originals_and_skips_inactive_effects(self):
        self.output.mkdir()
        second = self.source / 'other.txt'
        second.write_bytes(b'other')
        collision = self.output / self.original.name
        loop_id = '2135f368-f392-4fb9-8dc8-171d86d42782'
        nodes = [node('goto', 'input'), {'kind': 'for-each-in', 'parameters': {}, 'loopId': loop_id},
                 {'kind': 'for-each-metadata', 'parameters': {}, 'loopId': loop_id}, node('copy', 'output'),
                 {'kind': 'for-each-out', 'parameters': {}, 'loopId': loop_id},
                 {'kind': 'on-failure', 'parameters': {}}, node('create-folder', 'recovered'), node('copy', ''),
                 node('copy', 'successful'), node('select-group', 'Missing'), node('create-folder', 'unused'), node('copy', ''),
                 node('convert', '0', **{'input-type': 'Number', 'output-type': 'String'}),
                 node('concat', 'failure-count/', right=''), node('create-folder', ''), {'kind': 'null', 'parameters': {}}]
        links = [link(0, 1, 'files', 'items'), link(1, 3, 'item'), link(3, 4, 'files', 'result'),
                 link(4, 15, 'failures', 'input'), link(15, 5, 'result', 'failures'), link(5, 7), link(6, 7, 'value', 'value'), link(4, 8, 'result'),
                 link(5, 9, 'groups', 'groups'), link(9, 11), link(10, 11, 'value', 'value'),
                 link(5, 12, 'count', 'value'), link(12, 13, 'value', 'right'), link(13, 14, 'value', 'value')]
        before = self.save(nodes, links)
        for mixed in (False, True):
            with self.subTest(mixed=mixed):
                if mixed:
                    collision.write_bytes(b'occupied')
                result = self.run_cli('run', self.project)
                self.assertEqual(int(mixed), result.returncode, result.stderr)
                self.assertEqual(b'other', (self.folder / 'successful/other.txt').read_bytes())
                self.assertFalse((self.folder / 'unused').exists())
                self.assertEqual(mixed, (self.folder / 'recovered').exists())
                self.assertEqual(mixed, (self.folder / 'failure-count').exists())
                if mixed:
                    self.assertTrue((self.folder / 'failure-count/1').is_dir())
                    self.assertIn('original.txt): Failed:', result.stderr)
                    self.assertIn('On Failure (node 6) / Files: 1 file output.', result.stdout)
                    self.assertRegex(result.stdout, r'On Failure \(node 6\) / Details / iteration \d+ \(original.txt\):')
                    self.assertEqual(b'occupied', collision.read_bytes())
                    self.assertEqual(b'original contents', (self.folder / 'recovered/original.txt').read_bytes())
                    self.assertFalse((self.folder / 'recovered/other.txt').exists())
                else:
                    self.assertEqual('', result.stderr)
                    self.assertEqual(b'original contents', (self.folder / 'successful/original.txt').read_bytes())
                    for folder in (self.output, self.folder / 'successful'):
                        for file in folder.iterdir():
                            file.unlink()
                self.assertEqual(before, self.project.read_bytes())

    def test_for_loop_can_create_folders_from_metadata_without_input_or_result(self):
        loop_id = '2135f368-f392-4fb9-8dc8-171d86d42782'
        nodes = [{'kind': 'for-loop-in', 'parameters': {'iterations': '2'}, 'loopId': loop_id},
                 {'kind': 'for-loop-metadata', 'parameters': {}, 'loopId': loop_id},
                 {'kind': 'for-loop-out', 'parameters': {}, 'loopId': loop_id},
                 node('convert', '0', **{'input-type': 'Number', 'output-type': 'String'}),
                 node('concat', 'output/', right=''), node('create-folder', '')]
        self.save(nodes, [link(1, 3, 'index', 'value'), link(3, 4, 'value', 'right'), link(4, 5, 'value', 'value')])
        result = self.run_cli('run', self.project)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual('', result.stderr)
        self.assertIn('2 succeeded, 0 failed, 0 skipped.', result.stdout)
        self.assertEqual(2, result.stdout.count('1 created.'))
        self.assertEqual({'0', '1'}, {folder.name for folder in self.output.iterdir() if folder.is_dir()})

    def test_for_loop_reports_literal_string_and_wired_file_results(self):
        loop_id = '2135f368-f392-4fb9-8dc8-171d86d42782'
        nodes = [node('goto', 'input'),
                 {'kind': 'for-loop-in', 'parameters': {'value': 'true', 'iterations': '2'}, 'loopId': loop_id},
                 {'kind': 'for-loop-metadata', 'parameters': {}, 'loopId': loop_id},
                 {'kind': 'for-loop-out', 'parameters': {}, 'loopId': loop_id}]
        result_link = link(1, 3, 'item', 'result')
        for wired, output in ((False, 'Result: true'), (True, 'Result: 1 file output.')):
            with self.subTest(wired=wired):
                links = [result_link] + ([link(0, 1, 'files', 'value')] if wired else [])
                before = self.save(nodes, links)
                result = self.run_cli('run', self.project)
                self.assertEqual(0, result.returncode, result.stderr)
                self.assertIn('2 succeeded, 0 failed, 0 skipped.', result.stdout)
                self.assertIn(f'For Loop Out (node 4) / {output}', result.stdout)
                if wired:
                    self.assertIn(str(self.original), result.stdout)
                self.assertEqual(before, self.project.read_bytes())

    def test_for_loop_rejects_drafts_with_the_removed_type_or_items_port(self):
        loop_id = '2135f368-f392-4fb9-8dc8-171d86d42782'
        for parameters, links in (({'type': 'Files'}, []), ({}, [link(0, 1, 'files', 'items')])):
            with self.subTest(parameters=parameters):
                self.save([node('goto', 'input'),
                           {'kind': 'for-loop-in', 'parameters': parameters, 'loopId': loop_id},
                           {'kind': 'for-loop-metadata', 'parameters': {}, 'loopId': loop_id},
                           {'kind': 'for-loop-out', 'parameters': {}, 'loopId': loop_id}], links)
                result = self.run_cli('run', self.project)
                self.assertEqual(1, result.returncode, result.stdout)
                self.assertIn('Could not load project:', result.stderr)

    def test_build_string_drives_a_copy_in_a_saved_project(self):
        count = {**node('variable', '2'), 'variableType': 'Number'}
        built = node('build-string', 'output/$({InputA} + 3)-$({InputB} .. true)',
                     **{'input-a-type': 'Number', 'input-a': '0', 'input-b-type': 'String', 'input-b': 'tag-',
                        'input-c-type': 'String', 'input-c': 'unused'})
        built['buildStringInputOrder'] = [0, 2, 1]
        before = self.save([node('goto', 'input'), count, built, node('copy', 'dormant')],
                           [link(0, 3), link(1, 2, 'value', 'input-a'), link(2, 3, 'value', 'value')], version=4)
        result = self.run_cli('run', self.project)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual(self.original.read_bytes(), (self.output / '5-tag-true' / self.original.name).read_bytes())
        self.assertFalse((self.folder / 'dormant').exists())
        self.assertEqual(before, self.project.read_bytes())

    def test_legacy_saved_paths_keep_expression_shaped_names(self):
        chosen = self.folder / 'chosen-$(2+3)'
        chosen.mkdir()
        (chosen / 'actual.txt').write_bytes(b'literal')
        decoy = self.folder / 'chosen-5'
        decoy.mkdir()
        (decoy / 'decoy.txt').write_bytes(b'not selected')
        before = self.save([node('goto', './chosen-$(2+3)'), node('copy', './out-$$(2+3)')], [link(0, 1)])
        result = self.run_cli('run', self.project)
        self.assertEqual(0, result.returncode, result.stderr)
        output = self.folder / 'out-$$(2+3)'
        self.assertEqual(['actual.txt'], [item.name for item in output.iterdir()])
        self.assertEqual(b'literal', (output / 'actual.txt').read_bytes())
        self.assertFalse((self.folder / 'out-$(2+3)').exists())
        self.assertEqual(before, self.project.read_bytes())

    def test_build_string_rejects_order_that_is_not_a_permutation(self):
        for order in ([0, 0], [0], [0, 2], [0, 1, 2]):
            with self.subTest(order=order):
                built = node('build-string', '{InputA}',
                             **{'input-a-type': 'String', 'input-a': 'a', 'input-b-type': 'String', 'input-b': 'b'})
                built['buildStringInputOrder'] = order
                self.save([built], [], version=4)
                result = self.run_cli('run', self.project)
                self.assertEqual(1, result.returncode, result.stdout)
                self.assertIn('Could not load project:', result.stderr)

    def test_format_string_then_type_check_routes_files_in_a_saved_project(self):
        nodes = [node('goto', 'input'), node('format-string', 'shot12_take003', operation='2'),
                 node('regex', '', pattern=r'^12 (003)$', group='1'),
                 node('convert', '', **{'input-type': 'String', 'output-type': 'Number'}), node('is-number', ''),
                 {'kind': 'branch', 'parameters': {'condition': 'false'}}, node('copy', 'output')]
        before = self.save(nodes, [link(1, 2, 'value', 'value'), link(2, 3, 'value', 'value'),
                                   link(3, 4, 'value', 'value'), link(4, 5, 'value', 'condition'),
                                   link(0, 5), link(5, 6, 'true')])
        result = self.run_cli('run', self.project)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn('Copy (node 7): 1 copied.', result.stdout)
        self.assertEqual((self.output / self.original.name).read_bytes(), self.original.read_bytes())
        self.assertEqual(self.project.read_bytes(), before)

    def test_saved_distinct_numeric_attribute_workflow_creates_folder_for_copy(self):
        nodes = [node('goto', 'input'), {'kind': 'file-set-operations', 'parameters': {}},
                 {'kind': 'distinct-files', 'parameters': {}},
                 node('set-attribute', '3', attribute='Score', type='Number'),
                 {'kind': 'read-attribute', 'parameters': {'attribute': 'Score', 'type': 'Number'}},
                 node('aggregate', '0', operation='0'),
                 node('compare', '0', right='3', type='Number', condition='InputA == InputB'),
                 {'kind': 'branch', 'parameters': {'condition': 'false'}},
                 node('create-folder', 'output/nested'), node('copy', '')]
        before = self.save(nodes, [link(0, 1), link(0, 1, 'files', 'files-b'), link(1, 2), link(2, 3), link(3, 4),
                                   link(4, 5, 'attribute', 'value'), link(5, 6, 'value', 'value'), link(3, 7),
                                   link(6, 7, 'value', 'condition'), link(7, 9, 'true'), link(8, 9, 'value', 'value')])
        result = self.run_cli('run', self.project)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(result.stderr, '')
        self.assertIn('Create Folder (node 9): 1 created.', result.stdout)
        self.assertIn('Copy (node 10): 1 copied.', result.stdout)
        self.assertEqual((self.output / 'nested' / self.original.name).read_bytes(), self.original.read_bytes())
        self.assertEqual(self.project.read_bytes(), before)

    def test_branch_only_runs_effects_selected_by_compare_in_a_saved_project(self):
        for condition in ('true', 'false'):
            with self.subTest(condition=condition):
                self.original.write_bytes(b'original contents')
                nodes = [node('goto', './input'),
                         {'kind': 'branch', 'parameters': {'condition': condition}},
                         node('copy', './output'), {'kind': 'remove', 'parameters': {}},
                         node('compare', condition, right='false', type='Boolean', condition='InputA == true')]
                before = self.save(nodes, [link(0, 1), link(1, 2, 'true'), link(1, 3, 'false'),
                                           link(4, 1, 'value', 'condition')])
                result = self.run_cli('run', self.project)
                self.assertEqual(result.returncode, 0, result.stderr)
                self.assertEqual(result.stderr, '')
                self.assertEqual(self.project.read_bytes(), before)
                if condition == 'true':
                    self.assertNotIn('Remove:', result.stdout)
                    self.assertEqual(self.original.read_bytes(), b'original contents')
                    copy = self.output / self.original.name
                    self.assertEqual(copy.read_bytes(), b'original contents')
                    copy.unlink()
                    self.output.rmdir()
                else:
                    self.assertIn('1 removed.', result.stdout)
                    self.assertFalse(self.original.exists())
                    self.assertFalse(self.output.exists())

    def test_throw_message_reports_active_branch_and_passes_files_even_on_error(self):
        for severity, exit_code, standard_out, standard_error in (
            ('0', 0, 'Review required', ''),
            ('1', 0, None, 'WARNING: Review required'),
            ('2', 1, None, 'ERROR: Review required'),
        ):
            with self.subTest(severity=severity):
                dest = self.folder / f'out-{severity}'
                independent = self.folder / f'independent-{severity}'
                nodes = [node('goto', './input'), {'kind': 'branch', 'parameters': {'condition': 'false'}},
                         {'kind': 'throw-message', 'parameters': {'severity': severity, 'message': 'unused'}},
                         node('copy', dest.name), {'kind': 'throw-message', 'parameters': {'severity': '2', 'message': 'inactive'}},
                         node('copy', independent.name), node('variable', 'Review required'),
                                                  {**node('variable', severity), 'variableType': 'Number'}]
                before = self.save(nodes, [link(0, 1), link(1, 2, 'false', 'input'), link(2, 3, 'result'),
                                           link(1, 4, 'true', 'input'), link(0, 5), link(6, 2, 'value', 'message'),
                                           link(7, 2, 'value', 'severity')])
                run = self.run_cli('run', self.project)
                self.assertEqual(run.returncode, exit_code, run.stderr)
                self.assertEqual(run.stderr.strip(), standard_error)
                self.assertEqual('Review required' in run.stdout.splitlines(), standard_out is not None)
                self.assertNotIn('inactive', run.stdout)
                self.assertEqual((dest / self.original.name).read_bytes(), self.original.read_bytes())
                self.assertEqual((independent / self.original.name).read_bytes(), self.original.read_bytes())
                self.assertEqual(self.project.read_bytes(), before)

    def test_saved_null_chains_preserve_files_groups_and_number_series(self):
        binary = self.source / 'unreadable.json'
        binary.write_bytes(b'\xff\x00invalid')
        nodes = [node('goto', 'input'), node('set-attribute', '42', attribute='Size', type='Number'),
                 {'kind': 'read-attribute', 'parameters': {'attribute': 'Size', 'type': 'Number'}},
                 {'kind': 'null', 'parameters': {}}, {'kind': 'null', 'parameters': {}},
                 node('set-attribute', '0', attribute='SizeWire', type='Number'),
                 node('split', 'SizeWire == 42'),
                 node('group', 'Batch'), {'kind': 'null', 'parameters': {}}, node('select-group', 'Batch'),
                 node('set-attribute', 'edited', attribute='Text', type='String'), {'kind': 'replace-text', 'parameters': {}},
                 {'kind': 'null', 'parameters': {}}, node('copy', 'output')]
        before = self.save(nodes, [link(3, 4, 'result', 'input'), link(2, 3, 'attribute', 'input'), link(0, 1), link(1, 2),
                                   link(0, 5), link(4, 5, 'result', 'value'), link(5, 6), link(6, 7, 'matched'),
                                   link(7, 8, 'groups', 'input'), link(8, 9, 'result', 'groups'), link(9, 10), link(10, 11),
                                   link(11, 12, 'files', 'input'), link(12, 13, 'result')])
        result = self.run_cli('run', self.project)
        self.assertEqual(1, result.returncode, result.stderr)
        self.assertEqual(1, result.stderr.count('Replace Text (node 12): Failed:'))
        self.assertNotIn('Null (node', result.stderr)
        self.assertEqual(b'edited', self.original.read_bytes())
        self.assertEqual(b'edited', (self.output / self.original.name).read_bytes())
        self.assertEqual(binary.read_bytes(), (self.output / binary.name).read_bytes())
        self.assertEqual(before, self.project.read_bytes())

    def test_saved_file_groups_pipeline_copies_only_the_selected_group(self):
        (self.source / 'other.csv').write_bytes(b'other')
        nodes = [node('goto', './input'), node('filter-by-extension', '.txt'),
                 node('set-attribute', 'approved', attribute='Status', type='String'),
                 {'kind': 'group-by-attribute', 'parameters': {'attribute': 'Status'}},
                 node('rename-group', 'Status_0', **{'new-name': 'Ready'}),
                 node('filter-by-extension', '.csv'), node('group', 'Other'), {'kind': 'group-set-operations', 'parameters': {}},
                 node('select-group', 'ready'), node('copy', './output')]
        before = self.save(nodes, [link(0, 1), link(1, 2), link(2, 3), link(3, 4, 'groups', 'groups'),
                                   link(0, 5), link(5, 6), link(4, 7, 'groups', 'groups'),
                                   link(6, 7, 'groups', 'groups-b'), link(7, 8, 'groups', 'groups'), link(8, 9)])
        result = self.run_cli('run', self.project)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual({file.name: file.read_bytes() for file in self.output.iterdir()},
                         {'original.txt': b'original contents'})
        self.assertEqual(self.original.read_bytes(), b'original contents')
        self.assertEqual((self.source / 'other.csv').read_bytes(), b'other')
        self.assertEqual(self.project.read_bytes(), before)

    def test_append_duplicate_marker_can_drive_split_and_copy(self):
        (self.source / 'unique.csv').write_bytes(b'unique')
        nodes = [node('goto', './input'), node('filter-by-extension', '.txt'),
                 {'kind': 'file-set-operations', 'parameters': {}},
                 node('split', 'Duplicate == true'), node('copy', './output')]
        self.save(nodes, [link(0, 1), link(0, 2), link(1, 2, 'files', 'files-b'),
                          link(2, 3), link(3, 4, 'matched')])
        result = self.run_cli('run', self.project)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual({file.name: file.read_bytes() for file in self.output.iterdir()},
                         {'original.txt': b'original contents'})

    def test_connected_number_drives_group_set_difference(self):
        (self.source / 'other.csv').write_bytes(b'other')
        nodes = [node('goto', './input'), node('filter-by-extension', '.txt'), node('group', 'Left'),
                 node('filter-by-extension', '.csv'), node('group', 'Right'),
                 {'kind': 'group-set-operations', 'parameters': {'operation': '0'}},
                 {**node('variable', '4'), 'variableType': 'Number'},
                 node('select-group', 'Right'), node('copy', './output')]
        self.save(nodes, [link(0, 1), link(1, 2), link(0, 3), link(3, 4),
                          link(2, 5, 'groups', 'groups'), link(4, 5, 'groups', 'groups-b'),
                          link(6, 5, 'value', 'operation'), link(5, 7, 'groups', 'groups'), link(7, 8)])
        result = self.run_cli('run', self.project)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual({file.name: file.read_bytes() for file in self.output.iterdir()}, {'other.csv': b'other'})

    @unittest.skipUnless(os.name == 'nt', 'Windows properties require Windows.')
    def test_number_and_regex_series_drive_a_file_workflow(self):
        (self.source / 'date-2026-12-24.png').write_bytes(b'match')
        (self.source / 'date-2026-01-01.png').write_bytes(b'other')
        nodes = [node('goto', './input'),
                 node('read-property', 'System.FileName', attribute='Name'),
                 node('regex', '', pattern=r'^date-[0-9]{4}-([0-9]{2})-', group='1'),
                 node('convert', '', **{'input-type': 'String', 'output-type': 'Number'}),
                 node('add', '0', right='0.5'), node('set-attribute', '0', attribute='Month', type='Number'),
                 node('split', 'Month == 12.5'), node('copy', './output')]
        before = self.save(nodes, [link(0, 1), link(1, 2, 'attribute', 'value'), link(2, 3, 'value', 'value'),
                                   link(3, 4, 'value', 'value'), link(1, 5), link(4, 5, 'value', 'value'),
                                   link(5, 6), link(6, 7, 'matched')])
        result = self.run_cli('run', self.project)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual({path.name: path.read_bytes() for path in self.output.iterdir()}, {'date-2026-12-24.png': b'match'})
        self.assertEqual(self.project.read_bytes(), before)

    def test_legacy_integer_type_is_rejected_before_effects(self):
        variable = node('variable', '0')
        variable['variableType'] = 'Integer'
        nodes, links = self.copy_graph()
        before = self.save([*nodes, variable], links)
        result = self.run_cli('run', self.project)
        self.assertNotEqual(result.returncode, 0)
        self.assertIn('Could not load project', result.stderr)
        self.assert_no_effects(before)

    @unittest.skipUnless(os.name == 'nt', 'Windows properties require Windows.')
    def test_append_after_split_uses_port_order(self):
        (self.source / 'b.PNG').write_bytes(b'png b')
        (self.source / 'a.png').write_bytes(b'png a')
        (self.source / 'c.pdf').write_bytes(b'pdf c')
        self.save([node('goto', './input'), node('sort', 'System.FileName', descending='false'),
                   node('split', 'Name matches "^a[.]png$"'), {'kind': 'file-set-operations', 'parameters': {}},
                   node('copy', './output'), node('rename', '^.+$', replacement='item_{#}'),
                   node('read-property', 'System.FileName', attribute='Name')],
                  [link(0, 1), link(1, 6), link(6, 2), link(2, 3, 'matched', 'files-b'),
                   link(2, 3, 'unmatched'), link(3, 4), link(4, 5)])
        result = self.run_cli('run', self.project)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual({file.name: file.read_bytes() for file in self.output.iterdir()},
                         {'item_0.PNG': b'png b', 'item_1.pdf': b'pdf c',
                          'item_2.txt': b'original contents', 'item_3.png': b'png a'})

    def test_invalid_split_pattern_blocks_effects_on_both_outputs(self):
        before = self.save([node('goto', './input'), node('split', 'Name matches ['),
                            node('copy', './output'), node('copy', './other'),
                            node('set-attribute', 'original.txt', attribute='Name', type='String')],
                           [link(0, 4), link(4, 1), link(1, 2, 'matched'), link(1, 3, 'unmatched')])
        result = self.run_cli('run', self.project)
        self.assertNotEqual(result.returncode, 0)
        self.assertIn('Invalid regular expression', result.stderr)
        self.assert_no_effects(before)
        self.assertFalse((self.folder / 'other').exists())

    def test_read_text_routes_saved_files_using_complete_decoded_values(self):
        json_bytes = ('{"padding":"' + 'x' * 100 + '","flag":"trailer"}\n').encode('utf-8-sig')
        code_bytes = ('// ' + 'x' * 100 + ' trailer' + chr(13) + chr(10)).encode('utf-16')
        (self.source / 'sample.json').write_bytes(json_bytes)
        (self.source / 'sample.cs').write_bytes(code_bytes)
        (self.source / 'binary.bin').write_bytes(b'\xfftrailer\x00')
        (self.source / 'empty').touch()
        before = self.save([node('goto', './input'), {'kind': 'read-text', 'parameters': {}},
                            node('contains', '', search='trailer'), node('split', ''),
                            node('copy', './output'), node('split', 'Text == ""'), node('copy', './empty')],
                           [link(0, 1), link(1, 2, 'text', 'value'), link(1, 3), link(2, 3, 'value', 'condition'),
                            link(3, 4, 'matched'), link(1, 5), link(5, 6, 'matched')])
        result = self.run_cli('run', self.project)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual({p.name: p.read_bytes() for p in self.output.iterdir()},
                         {'sample.json': json_bytes, 'sample.cs': code_bytes, 'binary.bin': b'\xfftrailer\x00'})
        self.assertEqual(['empty'], [p.name for p in (self.folder / 'empty').iterdir()])
        self.assertEqual(json_bytes, (self.source / 'sample.json').read_bytes())
        self.assertEqual(before, self.project.read_bytes())

    def test_saved_json_templates_only_write_on_run_and_route_syntax_errors(self):
        templates = ROOT / 'src/NodeDir.Core/Templates'
        edit = json.loads((templates / 'edit-json-file.ndir').read_text(encoding='utf-8'))['graph']['nodes'][0]
        syntax = json.loads((templates / 'check-json-syntax.ndir').read_text(encoding='utf-8'))['graph']['nodes'][0]
        self.original.unlink()
        good = self.source / 'good.json'
        good.write_bytes('{"nested":[{"flag":true}]}'.encode('utf-16'))
        bad = self.source / 'bad.json'
        bad.write_bytes(b'{')
        edit['parameters'].update(field='/nested/0/flag', value='false')
        before = self.save([node('goto', './input'), syntax,
                            {'kind': 'extract-json-field', 'parameters': {'field': '/nested/0/flag', 'attribute': 'Flag', 'type': 'Boolean'}},
                            node('split', 'Flag == true'), edit, node('copy', './invalid')],
                           [link(0, 1), link(1, 2, 'valid'), link(2, 3), link(3, 4, 'matched'), link(1, 5, 'invalid')], version=4)
        result = self.run_cli('run', self.project)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertIn('Valid: 1 file output.', result.stdout)
        self.assertIn('Invalid: 1 file output.', result.stdout)
        self.assertEqual({'nested': [{'flag': False}]}, json.loads(good.read_bytes()))
        self.assertIn(good.read_bytes()[:2], (b'\xff\xfe', b'\xfe\xff'))
        self.assertEqual(b'{', bad.read_bytes())
        self.assertEqual(b'{', (self.folder / 'invalid' / bad.name).read_bytes())
        self.assertEqual(before, self.project.read_bytes())

    def test_saved_validate_json_routes_schema_violation_reasons_as_attributes(self):
        self.original.unlink()
        for name, text in {'good.json': '{"score":2}', 'bad.json': '{"score":0}', 'malformed.json': '{'}.items():
            (self.source / name).write_text(text, encoding='utf-8')
        schema = '{"properties":{"score":{"minimum":1}}}'
        before = self.save([node('goto', './input'), node('variable', schema),
                            {'kind': 'validate-json', 'parameters': {'schema': 'ignored'}}, node('copy', './output'),
                            node('contains', '', search='$/score'),
                            {'kind': 'read-attribute', 'parameters': {'attribute': 'Validation Error', 'type': 'String'}},
                            node('split', ''), node('copy', './constraint'), node('copy', './syntax')],
                           [link(0, 2), link(1, 2, 'value', 'schema'), link(2, 3, 'valid'), link(2, 5, 'invalid'),
                            link(5, 4, 'attribute', 'value'), link(5, 6), link(4, 6, 'value', 'condition'),
                            link(6, 7, 'matched'), link(6, 8, 'unmatched')], version=4)
        result = self.run_cli('run', self.project)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual(['good.json'], [item.name for item in self.output.iterdir()])
        self.assertEqual(['bad.json'], [item.name for item in (self.folder / 'constraint').iterdir()])
        self.assertEqual(['malformed.json'], [item.name for item in (self.folder / 'syntax').iterdir()])
        self.assertEqual(before, self.project.read_bytes())

    def test_saved_replace_text_uses_named_attribute_across_extensions(self):
        contents = {'original.txt': b'Hi original', 'other.json': b'{"message":"other"}',
                    'script.cs': b'// script', 'extensionless': b'binary-free'}
        for name, data in contents.items():
            (self.source / name).write_bytes(data)
        template = ROOT / 'src/NodeDir.Core/Templates/prepend-text.ndir'
        prepend = json.loads(template.read_text(encoding='utf-8'))['graph']['nodes'][0]
        prepend['parameters']['extra'] = 'Headline\n'
        before = self.save([node('goto', './input'), {'kind': 'read-text', 'parameters': {}},
                            prepend, node('set-attribute', '', attribute='Edited', type='String'),
                            {'kind': 'replace-text', 'parameters': {'attribute': 'Edited'}}],
                           [link(0, 1), link(1, 2, 'text', 'text'), link(1, 3), link(2, 3, 'result', 'value'), link(3, 4)],
                           version=4)
        result = self.run_cli('run', self.project)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertNotIn('non-.txt', result.stdout + result.stderr)
        self.assertEqual({name: b'Headline\n' + data for name, data in contents.items()},
                         {p.name: p.read_bytes() for p in self.source.iterdir()})
        self.assertEqual(before, self.project.read_bytes())

    @unittest.skipUnless(os.name == 'nt', 'Windows properties require Windows.')
    def test_read_property_adds_a_named_numeric_attribute_for_split(self):
        (self.source / 'small.txt').write_bytes(b'hi')
        self.save([node('goto', './input'), node('read-property', 'System.Size', attribute='Bytes'),
                   node('sort', 'System.FileName', descending='true'), node('split', 'Bytes >= 10'),
                   node('copy', './output'), node('copy', './small')],
                  [link(0, 1), link(1, 2), link(2, 3), link(3, 4, 'matched'), link(3, 5, 'unmatched')])
        result = self.run_cli('run', self.project)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual([file.name for file in self.output.iterdir()], ['original.txt'])
        self.assertEqual([file.name for file in (self.folder / 'small').iterdir()], ['small.txt'])

    @unittest.skipUnless(os.name == 'nt', 'Windows properties require Windows.')
    def test_named_attributes_follow_copies_and_renames_through_file_set_operations(self):
        (self.source / 'small.txt').write_bytes(b'hi')
        self.save([node('goto', './input'), node('read-property', 'System.Size', attribute='Bytes'),
                   node('split', 'Bytes >= 10'), node('copy', './staging'),
                   node('rename', '^.+$', replacement='renamed'), {'kind': 'file-set-operations', 'parameters': {}},
                   node('split', 'Bytes >= 10'), node('copy', './output')],
                  [link(0, 1), link(1, 2), link(2, 3, 'matched'), link(3, 4),
                   link(2, 5, 'unmatched', 'files-b'), link(4, 5), link(5, 6), link(6, 7, 'matched')])
        result = self.run_cli('run', self.project)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual([file.name for file in self.output.iterdir()], ['renamed.txt'])

    @unittest.skipUnless(os.name == 'nt', 'Windows properties require Windows.')
    def test_sort_accepts_a_named_attribute(self):
        (self.source / 'z-small.txt').write_bytes(b'hi')
        self.save([node('goto', './input'), node('read-property', 'System.Size', attribute='Bytes'),
                   node('copy', './staging'), node('sort', 'Bytes', descending='false'),
                   node('select-range', '0', end='0'), node('copy', './output')],
                  [link(index, index + 1) for index in range(5)])
        result = self.run_cli('run', self.project)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual([file.name for file in self.output.iterdir()], ['z-small.txt'])

    def test_move_can_rename_collisions_without_overwriting(self):
        template = ROOT / 'src/NodeDir.Core/Templates/move.ndir'
        move = json.loads(template.read_text(encoding='utf-8'))['graph']['nodes'][0]
        self.assertEqual('false', move['parameters']['rename-on-collision'])
        move['parameters'].update(destination='./output', **{'rename-on-collision': 'true'})
        self.output.mkdir()
        (self.output / 'original.txt').write_bytes(b'keep original')
        (self.output / 'original - Copy.txt').write_bytes(b'keep copy')
        self.save([node('goto', './input'), move], [link(0, 1, input_port='source')], version=4)
        result = self.run_cli('run', self.project)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertFalse(self.original.exists())
        self.assertEqual(b'original contents', (self.output / 'original - Copy (1).txt').read_bytes())
        self.assertEqual(b'keep original', (self.output / 'original.txt').read_bytes())
        self.assertEqual(b'keep copy', (self.output / 'original - Copy.txt').read_bytes())

    def test_move_uses_embedded_graph_and_reports_only_completed_destinations(self):
        template = ROOT / 'src/NodeDir.Core/Templates/move.ndir'
        move = json.loads(template.read_text(encoding='utf-8'))['graph']['nodes'][0]
        move['parameters']['destination'] = './output'
        collision = self.source / 'collision.txt'
        collision.write_text('keep source', encoding='utf-8')
        self.output.mkdir()
        existing = self.output / collision.name
        existing.write_text('keep destination', encoding='utf-8')
        before = self.save([node('goto', './input'), move], [link(0, 1, input_port='source')], version=4)
        result = self.run_cli('run', self.project)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn('Move (node 2) / Moved files: 1 file output.', result.stdout)
        self.assertIn('Skipped', result.stderr)
        self.assertFalse(self.original.exists())
        self.assertEqual((self.output / self.original.name).read_bytes(), b'original contents')
        self.assertEqual(collision.read_text(encoding='utf-8'), 'keep source')
        self.assertEqual(existing.read_text(encoding='utf-8'), 'keep destination')
        self.assertEqual(self.project.read_bytes(), before)

    def run_cli(self, *args, env=None, creationflags=0):
        self.assertTrue(CLI.is_file(), 'Run dotnet build first.')
        return subprocess.run(['dotnet', str(CLI), *map(str, args)], cwd=self.root, capture_output=True, env=env,
                              text=True, encoding='utf-8', errors='replace', timeout=20, creationflags=creationflags)

    def assert_no_effects(self, project_contents):
        self.assertFalse(self.output.exists())
        self.assertEqual({p.name: p.read_bytes() for p in self.source.iterdir()},
                         {'original.txt': b'original contents'})
        self.assertEqual(self.project.read_bytes(), project_contents)

    def test_run_copies_then_renames_from_another_working_directory(self):
        # Both dependencies come after the effect in the saved node order.
        nodes = [node('rename', '^original$', replacement='renamed'), node('copy', './unused'),
                 node('goto', './input'), node('variable', './output')]
        nodes[3]['encodedFolderPath'] = True
        before = self.save(nodes, [link(1, 0), link(2, 1), link(3, 1, 'value', 'value')])
        result = self.run_cli('run', self.project.relative_to(self.root))
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(result.stderr, '')
        self.assertEqual({p.name: p.read_bytes() for p in self.output.iterdir()},
                         {'renamed.txt': b'original contents'})
        self.assertEqual(self.original.read_bytes(), b'original contents')
        self.assertEqual(self.project.read_bytes(), before)
        self.assertFalse((self.folder / 'unused').exists())
        self.assertFalse((self.root / 'output').exists())

    def test_deep_dependencies_observe_earlier_effects_and_finish(self):
        # The rename reads the independent copy's output through a deep, reverse-ordered chain.
        self.output.mkdir()
        depth = 50_000
        nodes = [node('copy', 'output'), node('rename', '^original$', replacement='renamed'),
                 *[node('filter-by-extension', '.txt') for _ in range(depth)], node('goto', 'output'), node('goto', 'input')]
        before = self.save(nodes, [link(depth + 3, 0), *[link(i + 1, i) for i in range(1, depth + 2)]])

        result = self.run_cli('run', self.project)
        self.assertEqual(result.returncode, 0, result.stderr[:2000])
        self.assertEqual(result.stderr, '')
        self.assertEqual(result.stdout.splitlines(), ['Copy (node 1): 1 copied.', 'Rename (node 2): 1 renamed.',
                                                      'Run finished.'])
        self.assertEqual({p.name: p.read_bytes() for p in self.output.iterdir()},
                         {'renamed.txt': b'original contents'})
        self.assertEqual(self.original.read_bytes(), b'original contents')
        self.assertEqual(self.project.read_bytes(), before)

    def test_queue_at_branch_end_prioritizes_upstream_copy_and_rename(self):
        earlier = self.folder / 'earlier'
        earlier.mkdir()
        (earlier / self.original.name).write_bytes(b'lower priority')
        before = self.save([
            node('copy', 'output'), node('goto', 'earlier'), node('run-queue', '20'),
            node('copy', 'output'), node('goto', 'input'),
            node('rename', '^original$', replacement='winner'), node('run-queue', '-2'),
        ], [link(1, 0), link(0, 2), link(4, 3), link(3, 5), link(5, 6)])

        result = self.run_cli('run', self.project)

        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(result.stderr, '')
        self.assertEqual(result.stdout.splitlines(), ['Copy (node 4): 1 copied.', 'Rename (node 6): 1 renamed.',
                                                      'Copy (node 1): 1 copied.', 'Run finished.'])
        self.assertEqual({p.name: p.read_bytes() for p in self.output.iterdir()},
                         {'winner.txt': b'original contents', 'original.txt': b'lower priority'})
        self.assertEqual(self.project.read_bytes(), before)

    def test_invalid_queue_cannot_run_an_independent_copy(self):
        for value, error in [('1.5', 'Queue Order must be a signed 32-bit integer'),
                             ('1\0', 'Queue Order must be a signed 32-bit integer'),
                             ('-2147483649', 'Queue Order must be a signed 32-bit integer'),
                             ('-1', 'Conflicting Queue Order values')]:
            with self.subTest(value=value):
                before = self.save([node('goto', 'input'), node('copy', 'output'), node('run-queue', '0'),
                                    node('run-queue', value)], [link(0, 1), link(0, 2), link(2, 3)])
                result = self.run_cli('run', self.project)
                self.assertEqual(result.returncode, 1, result.stderr)
                self.assertEqual(result.stdout, '')
                self.assertIn(error, result.stderr)
                self.assert_no_effects(before)

    def test_queue_order_rejects_number_variable_links(self):
        variable = node('variable', '1')
        variable['variableType'] = 'Number'
        before = self.save([node('goto', 'input'), node('copy', 'output'), node('run-queue', '0'), variable],
                           [link(0, 1), link(0, 2), link(3, 2, 'value', 'value')])
        result = self.run_cli('run', self.project)
        self.assertEqual(result.returncode, 1, result.stderr)
        self.assertIn('Could not load project: The project contains an invalid connection.', result.stderr)
        self.assert_no_effects(before)

    def test_alias_is_stored_in_project_and_can_run_from_another_directory(self):
        env = {**os.environ, 'NODEDIR_CLI_HOME': str(self.root / 'cli-state')}
        before = json.loads(self.save(*self.copy_graph()))
        added = self.run_cli('alias', self.project, 'My_Copy', env=env)
        self.assertEqual(0, added.returncode, added.stderr)
        self.assertEqual({**before, 'alias': 'My_Copy'}, json.loads(self.project.read_bytes()))
        result = self.run_cli('run', 'my_copy', env=env)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual(b'original contents', (self.output / self.original.name).read_bytes())
        removed = self.run_cli('remove-alias', 'MY_COPY', env=env)
        self.assertEqual(0, removed.returncode, removed.stderr)
        self.assertEqual(before, json.loads(self.project.read_bytes()))
        self.assertEqual(1, self.run_cli('run', 'My_Copy', env=env).returncode)

    def test_deleted_project_alias_does_not_run_a_replacement_and_can_be_reused(self):
        env = {**os.environ, 'NODEDIR_CLI_HOME': str(self.root / 'cli-state')}
        before = self.save(*self.copy_graph())
        other = self.folder / 'other.ndir'
        other.write_bytes(before)
        self.assertEqual(0, self.run_cli('alias', self.project, 'copy-test', env=env).returncode)
        conflict = self.run_cli('alias', other, 'COPY-TEST', env=env)
        self.assertEqual(1, conflict.returncode, conflict.stderr)
        self.assertEqual(before, other.read_bytes())
        self.project.unlink()
        self.assertEqual(1, self.run_cli('run', 'copy-test', env=env).returncode)
        self.project.write_bytes(before)
        self.assertEqual(0, self.run_cli('alias', self.project, 'copy-test', env=env).returncode)
        self.project.unlink()
        self.project.write_bytes(before)
        self.assertEqual(1, self.run_cli('run', 'copy-test', env=env).returncode)
        self.assertFalse(self.output.exists())
        self.assertEqual(0, self.run_cli('alias', other, 'copy-test', env=env).returncode)
        self.assertEqual(0, self.run_cli('remove-alias', other, env=env).returncode)
        self.assertEqual(json.loads(before), json.loads(other.read_bytes()))

    def test_help_lists_run_and_debug(self):
        result = self.run_cli('--help')
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn('nodedir run <project.ndir|alias>', result.stdout)
        self.assertIn('nodedir debug <project.ndir|alias>', result.stdout)
        self.assertIn('nodedir alias <project.ndir> <alias>', result.stdout)
        self.assertIn('nodedir remove-alias <project.ndir|alias>', result.stdout)
        self.assertIn('Ctrl+C', result.stdout)
        self.assertIn('--allow-open-with', result.stdout)
        self.assertEqual(result.stderr, '')

    @unittest.skipUnless(os.name == 'nt', 'Debug uses Windows filesystem checkpoints')
    def test_debug_restores_one_shot_and_watch_changes_on_interrupt(self):
        from queue import Queue
        from threading import Thread

        for watching in (False, True):
            with self.subTest(watching=watching):
                before = self.save([node('watch-folder' if watching else 'goto', './input'),
                                    node('copy', './output'), {'kind': 'remove', 'parameters': {}}],
                                   [link(0, 1), link(1, 2, 'copied-sources' if not watching else 'files')], version=4)
                env = {**os.environ, 'NODEDIR_CLI_HOME': str(self.root / 'cli-state')}
                reference = str(self.project)
                if not watching:
                    added = self.run_cli('alias', reference, 'debug-test', env=env)
                    self.assertEqual(0, added.returncode, added.stderr)
                    reference = 'debug-test'
                    before = self.project.read_bytes()
                with subprocess.Popen(['dotnet', str(CLI), 'debug', reference], cwd=self.root, env=env,
                                      stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True,
                                      creationflags=subprocess.CREATE_NEW_PROCESS_GROUP) as process:
                    try:
                        lines = Queue()

                        def read_status():
                            assert process.stdout is not None
                            for line in process.stdout:
                                lines.put(line.rstrip())
                            lines.put('<process exited>')

                        Thread(target=read_status, daemon=True).start()
                        if watching:
                            self.assertIn('Ctrl+C', lines.get(timeout=10))
                            self.assertEqual('Watching.', lines.get(timeout=10))
                            self.assertIn('Copy (node 2): 1 copied.', self.read_watch_batch(lines))
                            self.assertTrue(self.original.is_file())
                            (self.source / 'arrival.txt').write_bytes(b'new arrival')
                            self.assertIn('Copy (node 2): 2 copied.', self.read_watch_batch(lines))
                            self.assertTrue((self.source / 'arrival.txt').is_file())
                            self.assertTrue(self.output.is_dir())
                        else:
                            self.read_watch_batch(lines)
                            self.assertIn('Ctrl+C', lines.get(timeout=10))
                            self.assertFalse(self.original.exists())
                            self.assertEqual(b'original contents', (self.output / self.original.name).read_bytes())
                        self.assertIsNone(process.poll())
                        process.send_signal(signal.CTRL_BREAK_EVENT)
                        self.assertEqual(0, process.wait(timeout=10))
                        tail = []
                        while (line := lines.get(timeout=10)) != '<process exited>':
                            tail.append(line)
                        self.assertIn('Debug changes reverted.', tail)
                    finally:
                        if process.poll() is None:
                            process.kill()
                expected = {'original.txt': b'original contents'}
                if watching:
                    expected['arrival.txt'] = b'new arrival'  # External arrival, not a NodeDir effect.
                self.assertEqual(expected, {f.name: f.read_bytes() for f in self.source.iterdir()})
                self.assertFalse(self.output.exists())
                self.assertEqual(before, self.project.read_bytes())
                self.assertEqual([], list(self.folder.rglob('.nodedir-debug-*')))

    @unittest.skipUnless(os.name == 'nt', 'Debug uses Windows filesystem checkpoints')
    def test_debug_refuses_irreversible_effects_before_running_or_arming_watch(self):
        for reader in ('goto', 'watch-folder'):
            for blocked in (node('zip', './packed.zip'),
                            {'kind': 'run-tool', 'parameters': {'expression': 'findstr {FilesIn}'}},
                            {'kind': 'open-with', 'parameters': {'application': 'missing-editor.exe'}}):
                with self.subTest(reader=reader, writer=blocked['kind']):
                    before = self.save([node(reader, './input'), node('copy', './output'), blocked],
                                       [link(0, 1), link(0, 2)], version=4)
                    result = self.run_cli('debug', self.project)
                    self.assertEqual(1, result.returncode, result.stdout + result.stderr)
                    self.assertIn('its effects are not reversible', result.stderr)
                    # A final clean filesystem alone could hide an earlier Copy and rollback.
                    self.assertEqual('', result.stdout)
                    self.assertFalse((self.folder / 'packed.zip').exists())
                    self.assert_no_effects(before)

    def test_documented_dotnet_run_command_resolves_connected_relative_paths(self):
        nodes = [node('goto', 'input'), node('copy', ''), node('variable', './output'),
                 node('rename', '^original$', replacement='renamed')]
        before = self.save(nodes, [link(0, 1), link(2, 1, 'value', 'value'), link(1, 3)])
        result = subprocess.run(['dotnet', 'run', '--project', 'src/NodeDir.Cli', '--', 'run', str(self.project)],
                                cwd=ROOT, capture_output=True, text=True, encoding='utf-8', errors='replace', timeout=60)
        self.assertEqual(result.returncode, 0, result.stderr + result.stdout)
        self.assertIn('Copy (node 2): 1 copied.', result.stdout)
        self.assertIn('Rename (node 4): 1 renamed.', result.stdout)
        self.assertEqual({p.name: p.read_bytes() for p in self.output.iterdir()},
                         {'renamed.txt': b'original contents'})
        self.assertEqual(self.original.read_bytes(), b'original contents')
        self.assertEqual(self.project.read_bytes(), before)

    def test_invalid_syntax_never_executes_a_valid_project(self):
        before = self.save(*self.copy_graph())
        for args in [(), ('run',), ('run', 'other.json'), ('run', self.project, '--preview'),
                     ('preview', self.project), ('goto', self.source), ('filter-by-extension', '.txt'),
                     ('sort', 'System.Size', 'asc'), ('select-range', '0', '1'),
                     ('debug',), ('debug', self.project, '--allow-run-tool')]:
            with self.subTest(args=args):
                result = self.run_cli(*args)
                self.assertEqual(result.returncode, 2, result.stderr)
                if not args:
                    message = "No command specified. See 'nodedir --help'."
                elif args[0] == 'run':
                    message = f'Invalid Syntax: {USAGE}'
                elif args[0] == 'debug':
                    message = 'Invalid Syntax: nodedir debug <project.ndir|alias>'
                else:
                    message = f"Unknown command: {args[0]}. See 'nodedir --help'."
                self.assertEqual(result.stderr.splitlines(), [message])
                self.assertEqual(result.stdout, '')
                self.assert_no_effects(before)

    def test_missing_project_reports_a_load_error(self):
        result = self.run_cli('run', self.project)
        self.assertEqual(result.returncode, 1, result.stderr)
        self.assertIn('Could not load project:', result.stderr)
        self.assertEqual(result.stdout, '')
        self.assertFalse(self.output.exists())

    def test_invalid_projects_are_rejected_before_any_effects(self):
        nodes, links = self.copy_graph()
        self.save(nodes, links)
        original = json.loads(self.project.read_bytes())
        cases = [
            ('malformed JSON', '{'),
            ('unknown version', json.dumps({**original, 'version': 99})),
            ('unknown node', json.dumps({**original, 'graph': {'nodes': [*nodes, node('other', '')], 'links': links}})),
            ('bad link index', json.dumps({**original, 'graph': {'nodes': nodes, 'links': [*links, link(9, 1)]}})),
            ('duplicate input', json.dumps({**original, 'graph': {'nodes': nodes, 'links': [*links, link(0, 1)]}})),
            ('type mismatch', json.dumps({**original, 'graph': {'nodes': nodes, 'links': [link(0, 1, 'files', 'value')]}})),
            ('independent cycle', json.dumps({**original, 'graph': {
                'nodes': [*nodes, node('filter-by-extension', '.txt'), node('filter-by-extension', '.txt')],
                'links': [*links, link(2, 3), link(3, 2)]}})),
            ('absolute folder', json.dumps({**original, 'graph': {
                'nodes': [nodes[0], node('copy', str(self.output))], 'links': links}})),
        ]
        for label, contents in cases:
            with self.subTest(label=label):
                self.project.write_text(contents, encoding='utf-8')
                result = self.run_cli('run', self.project)
                self.assertEqual(result.returncode, 1, result.stderr)
                self.assertIn('Could not load project:', result.stderr)
                self.assertEqual(result.stdout, '')
                self.assert_no_effects(contents.encode('utf-8'))

    def test_unused_attribute_output_error_fails_run_at_its_producer(self):
        self.save([node('goto', './input'), node('set-attribute', '12', attribute='Size', type='Number'),
                   {'kind': 'read-attribute', 'parameters': {'attribute': 'Size', 'type': 'String'}}],
                  [link(0, 1), link(1, 2)])
        result = self.run_cli('run', self.project)
        self.assertEqual(result.returncode, 1, result.stderr)
        self.assertIn('Read Attribute (node 3) / Attribute:', result.stderr)
        self.assertIn('Run finished with errors.', result.stdout)

    def test_node_errors_prevent_dependent_effects(self):
        before = self.save([node('goto', './missing'), node('copy', 'output')], [link(0, 1)])
        result = self.run_cli('run', self.project)
        self.assertEqual(result.returncode, 1, result.stderr)
        self.assertIn('Go To (node 1):', result.stderr)
        self.assertIn('Copy (node 2): Fix the upstream node: Go To.', result.stderr)
        self.assert_no_effects(before)

    def test_copy_item_failure_is_reported_as_a_failed_run(self):
        self.output.write_bytes(b'file occupying the destination folder')
        before = self.save(*self.copy_graph())
        result = self.run_cli('run', self.project)
        self.assertEqual(result.returncode, 1, result.stderr)
        self.assertIn('Copy (node 2): Failed:', result.stderr)
        self.assertEqual(self.output.read_bytes(), b'file occupying the destination folder')
        self.assertEqual(self.project.read_bytes(), before)

    def test_copy_collision_does_not_overwrite_or_rename_existing_files(self):
        self.output.mkdir()
        (self.output / 'original.txt').write_bytes(b'keep me')
        nodes, links = self.copy_graph()
        before = self.save([*nodes, node('rename', '^original$', replacement='renamed')], [*links, link(1, 2)])
        result = self.run_cli('run', self.project)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn('Copy (node 2): Skipped:', result.stderr)
        self.assertEqual({p.name: p.read_bytes() for p in self.output.iterdir()}, {'original.txt': b'keep me'})
        self.assertEqual(self.original.read_bytes(), b'original contents')
        self.assertEqual(self.project.read_bytes(), before)

    def test_rejects_versions_one_and_two_without_running(self):
        for version in [1, 2]:
            with self.subTest(version=version):
                self.project.write_text(json.dumps({'version': version, 'options': {}, 'graph': {
                    'nodes': [{'kind': 'GoTo', 'value': 'input', 'end': '2'},
                              {'kind': 'Copy', 'value': f'out-{version}', 'end': '2'}],
                    'links': [{'from': 0, 'to': 1}],
                }}), encoding='utf-8')
                before = self.project.read_bytes()
                result = self.run_cli('run', self.project.relative_to(self.root))
                self.assertNotEqual(result.returncode, 0)
                self.assertIn('Unsupported or invalid NodeDir project.', result.stderr)
                self.assertFalse((self.folder / f'out-{version}').exists())
                self.assertEqual(self.project.read_bytes(), before)

    @unittest.skipUnless(os.name == 'nt', 'Windows file property handlers required')
    def test_filter_by_extension_sort_and_range_feed_copy_in_order(self):
        (self.source / 'a-small.JPG').write_bytes(b'1')
        (self.source / 'b-big.jpg').write_bytes(b'22222')
        (self.source / 'c-medium.jpg').write_bytes(b'333')
        nodes = [node('goto', 'input'), node('filter-by-extension', '.jpg'), node('sort', 'System.Size', descending='true'),
                 node('select-range', '0', end='1'), node('copy', 'output'),
                 node('select-range', '0', end='2', interval='2'), node('copy', 'stepped')]
        self.save(nodes, [link(i, i + 1) for i in range(4)] + [link(2, 5), link(5, 6)])
        result = self.run_cli('run', self.project)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(result.stderr, '')
        self.assertEqual({p.name for p in self.output.iterdir()}, {'b-big.jpg', 'c-medium.jpg'})
        self.assertEqual({p.name for p in (self.folder / 'stepped').iterdir()}, {'b-big.jpg', 'a-small.JPG'})

    @unittest.skipUnless(os.name == 'nt', 'Windows file property handlers required')
    def test_sort_reports_missing_and_empty_metadata_without_failing(self):
        (self.source / 'empty.png').touch()
        (self.source / 'wide.png').write_bytes(make_png(12))
        nodes = [node('goto', 'input'), node('sort', 'System.Image.HorizontalSize', descending='false'),
                 node('select-range', '0', end='0'), node('copy', 'output')]
        self.save(nodes, [link(i, i + 1) for i in range(len(nodes) - 1)])
        result = self.run_cli('run', self.project)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn('Sort (node 2): Some files do not provide this property: .txt', result.stderr)
        self.assertIn('Some files are empty: .png', result.stderr)
        self.assertEqual({p.name for p in self.output.iterdir()}, {'wide.png'})


def make_png(width):
    def chunk(kind, data):
        return struct.pack('>I', len(data)) + kind + data + struct.pack('>I', zlib.crc32(kind + data))
    return (b'\x89PNG\r\n\x1a\n'
            + chunk(b'IHDR', struct.pack('>IIBBBBB', width, 1, 8, 0, 0, 0, 0))
            + chunk(b'IDAT', zlib.compress(bytes(width + 1)))
            + chunk(b'IEND', b''))


if __name__ == '__main__':
    unittest.main()
