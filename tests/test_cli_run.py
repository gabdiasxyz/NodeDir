import json
import os
from pathlib import Path
import signal
import shutil
import time
import subprocess
from tempfile import TemporaryDirectory
import unittest

ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / 'src/NodeDir.Cli/bin/Debug/net10.0/NodeDir.Cli.dll'
USAGE = ('nodedir run <project.ndir|alias> [--param name=value]... '
         '[--allow-open-with] [--allow-run-tool] [--allow-run-tool-shell]')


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

    def save(self, nodes, links, version=4, **metadata):
        self.project.write_text(json.dumps({'version': version, 'options': {}, 'subnetExport': False, **metadata,
                                            'graph': {'nodes': nodes, 'links': links}}), encoding='utf-8')
        return self.project.read_bytes()

    def test_promoted_cli_interface_is_read_only_and_binds_relative_files(self):
        source = {'kind': 'input', 'parameters': {},
                  'port': {'id': 'src', 'label': 'Source Folder (local)', 'type': 'Files'}}
        export = {'kind': 'output', 'parameters': {},
                  'port': {'id': 'dst', 'label': 'Copied Files', 'type': 'Files'}}
        self.save([source, node('copy', './output'), export],
                  [link(0, 1, 'port'), link(1, 2, 'files', 'port')], version=4)
        env = self.startup_environment()
        self.startup_cli(env, 'alias', self.project, 'promoted')
        self.startup_cli(env, 'is-valid', 'promoted')
        details = self.startup_cli(env, 'show-components', 'promoted', '--detailed')
        summary = self.startup_cli(env, 'show-components', 'promoted')
        for output in (summary, details):
            self.assertIn('Project parameters:\n', output)
            self.assertIn('\nNodes (graph order):\n', output)
        self.assertNotIn('./output', summary)
        self.assertIn('source-folder (Input "Source Folder (local)" from Copy)', details)
        self.assertIn('./output', details)
        for block in ((), ('--param', 'unknown=input'), ('--param', 'source-folder=input', '--param', 'source-folder=input'),
                      ('--param', 'source-folder'), ('--param',), ('{source-folder: input}',)):
            blocked = self.run_cli('run', self.project, *block, env=env)
            self.assertNotEqual(0, blocked.returncode, blocked.stdout)
            self.assertFalse(self.output.exists())
        output = self.startup_cli(env, 'run', 'promoted', '--param', 'source-folder=input', '--allow-open-with')
        self.assertIn('Output: Copied Files', output)
        self.assertEqual(b'original contents', (self.output / 'original.txt').read_bytes())

    @unittest.skipUnless(os.name == 'nt', 'Windows Startup and Script Host required')
    def test_promoted_startup_overrides_are_invocation_local(self):
        source = {'kind': 'input', 'parameters': {},
                  'port': {'id': 'src', 'label': 'Source', 'type': 'Files'}}
        other = self.folder / 'other files'
        other.mkdir()
        (other / 'manual.txt').write_bytes(b'manual contents')
        export = {'kind': 'output', 'parameters': {},
                  'port': {'id': 'result', 'label': 'Copied Files', 'type': 'Files'}}
        subnet = {'kind': 'subnet', 'name': 'Exported', 'parameters': {}, 'network': {
            'nodes': [source, node('copy', './output'), export],
            'links': [link(0, 1, 'port'), link(1, 2, 'files', 'port')]}}
        self.save([subnet], [], version=4, subnetExport=True)
        env = self.startup_environment()
        self.startup_cli(env, 'startup-schedule', self.project, '--param', 'source=input', code=0)
        config, = (Path(env['NODEDIR_CLI_HOME']) / 'startup').glob('*.json')
        snapshot = config.read_bytes()
        missing = self.run_cli('startup-run', self.project, env=env)
        self.assertNotEqual(0, missing.returncode, missing.stdout)
        self.assertFalse(self.output.exists())
        self.startup_cli(env, 'startup-run', self.project, '--param', 'source=other files')
        self.wait_for_startup_log(env, 'Run finished.')
        log, = config.parent.glob('*.log')
        lines = log.read_text(encoding='utf-8').splitlines()
        self.assertEqual(['Output: Copied Files (node 1.3): 1 file output.'],
                         [line for line in lines if line.endswith(' output.')])
        self.assertEqual(1, lines.count(f'  {self.output / "manual.txt"}'))
        self.assertEqual(b'manual contents', (self.output / 'manual.txt').read_bytes())
        self.assertFalse((self.output / 'original.txt').exists())
        self.assertEqual(snapshot, config.read_bytes())
        script, = Path(env['NODEDIR_STARTUP_FOLDER']).glob('*.vbs')
        host = Path(os.environ['SystemRoot']) / 'System32/wscript.exe'
        self.assertEqual(0, subprocess.run([str(host), '//B', str(script)], env=env, timeout=12).returncode)
        self.assertEqual(b'original contents', (self.output / 'original.txt').read_bytes())
        lines = log.read_text(encoding='utf-8').splitlines()
        self.assertEqual(['Output: Copied Files (node 1.3): 1 file output.'],
                         [line for line in lines if line.endswith(' output.')])
        self.assertEqual(1, lines.count(f'  {self.output / self.original.name}'))

    def test_promoted_export_preserves_outer_literal_and_accepts_opaque_override(self):
        port = {'id': 'prefix', 'label': 'Example Parameter (Value between 0 and 1)', 'type': 'String'}
        inside = {'kind': 'input', 'parameters': {}, 'port': {**port, 'parameter': {
            'id': 'prefix', 'label': port['label'], 'type': 'String', 'defaultValue': 'original'}}}
        output = {'kind': 'output', 'parameters': {},
                  'port': {'id': 'result', 'label': 'Result', 'type': 'String'}}
        subnet = {'kind': 'subnet', 'name': 'Exported', 'parameters': {'prefix': 'outer  value'},
                  'network': {'nodes': [inside, output], 'links': [link(0, 1, 'port', 'port')]}}
        self.save([subnet], [], version=4, subnetExport=True)
        env = self.startup_environment()
        details = self.startup_cli(env, 'show-components', self.project, '--detailed')
        self.assertIn('example-parameter (Input "Example Parameter (Value between 0 and 1)" from Output: Result)', details)
        self.assertIn('Output: Result (node 1.2): outer  value', self.startup_cli(env, 'run', self.project))
        self.assertIn('Output: Result (node 1.2): literal  {##} $(1 + 2)=end', self.startup_cli(env, 'run', self.project,
                      '--allow-open-with', '--param', 'example-parameter=literal  {##} $(1 + 2)=end'))

    def test_root_number_parameter_controls_counted_loop_iterations(self):
        repeat_count = {'kind': 'input', 'parameters': {'set-default': 'true', 'default-value': '3'},
                        'port': {'id': 'repeat-count', 'label': 'Repeat Count', 'type': 'Number'}}
        loop_id = '175504ee-a957-4e54-8ac5-0d8054fe848b'
        nodes = [repeat_count, {**node('for-loop-in', 'kept', iterations='2'), 'loopId': loop_id},
                 {'kind': 'for-loop-metadata', 'parameters': {}, 'loopId': loop_id},
                 {'kind': 'for-loop-out', 'parameters': {}, 'loopId': loop_id},
                 {'kind': 'output', 'parameters': {},
                  'port': {'id': 'result', 'label': 'Result', 'type': 'String'}}]
        before = self.save(nodes, [link(0, 1, 'port', 'iterations'), link(1, 3, 'item', 'result'),
                                   link(3, 4, 'result', 'port')])
        env = self.startup_environment()
        for args, trips in [((), 3), (('--param', 'repeat-count=5'), 5), (('--param', 'repeat-count=0'), 0)]:
            with self.subTest(args=args):
                result = self.run_cli('run', self.project, *args, env=env)
                self.assertEqual(0, result.returncode, result.stderr)
                self.assertIn(f'For Loop Out (node 4): {trips} succeeded, 0 failed, 0 skipped.', result.stdout)
                if trips:
                    self.assertIn('Output: Result (node 5): kept', result.stdout)
        for count in ('-1', '1.5', '2147483648'):
            with self.subTest(count=count):
                result = self.run_cli('run', self.project, '--param', f'repeat-count={count}', env=env)
                self.assertNotEqual(0, result.returncode)
                self.assertIn('ITERATIONS must be a non-negative whole number (up to 2147483647).', result.stderr)
        self.assertEqual(before, self.project.read_bytes())

    def test_exported_input_uses_saved_value_when_set_default_wire_is_inactive(self):
        port = {'id': 'message', 'label': 'Message', 'type': 'String'}
        promoted = {'kind': 'input', 'parameters': {'set-default': 'true', 'default-value': 'inner'},
                    'port': {**port, 'parameter': {**port, 'defaultValue': 'definition'}}}
        subnet = {'kind': 'subnet', 'name': 'Exported', 'parameters': {'message': 'outer'}, 'network': {
            'nodes': [node('goto', './input'), {'kind': 'branch', 'parameters': {'condition': 'false'}},
                      {'kind': 'count-files', 'parameters': {}}, node('compare', '0', right='1'), promoted,
                      {'kind': 'output', 'parameters': {}, 'port': port}],
            'links': [link(0, 1), link(1, 2, 'true'), link(2, 3, 'value', 'value'),
                      link(3, 4, 'value', 'set-default'), link(4, 5, 'port', 'port')]}}
        env = self.startup_environment()
        for arm, args, expected in [('true', (), 'outer'), ('false', (), 'inner'),
                                    ('true', ('--param', 'message=explicit'), 'explicit')]:
            with self.subTest(arm=arm, args=args):
                subnet['network']['links'][1]['source'] = arm
                before = self.save([subnet], [], version=4, subnetExport=True)
                result = self.run_cli('run', self.project, *args, env=env)
                self.assertEqual(0, result.returncode, result.stderr)
                self.assertEqual('', result.stderr)
                self.assertEqual([f'Output: Message (node 1.6): {expected}', 'Run finished.'],
                                 result.stdout.splitlines())
                self.assert_no_effects(before)

    def test_inactive_set_default_wire_does_not_make_required_input_optional(self):
        required = {'kind': 'input', 'parameters': {'set-default': 'true', 'default-value': 'inner'},
                    'port': {'id': 'message', 'label': 'Message', 'type': 'String'}}
        subnet = {'kind': 'subnet', 'name': 'Exported', 'parameters': {}, 'network': {
            'nodes': [node('copy', './output'), node('goto', './input'),
                      {'kind': 'branch', 'parameters': {'condition': 'false'}}, {'kind': 'count-files', 'parameters': {}},
                      node('compare', '0', right='1'), required],
            'links': [link(1, 0), link(1, 2), link(2, 3, 'true'), link(3, 4, 'value', 'value'),
                      link(4, 5, 'value', 'set-default')]}}
        before = self.save([subnet], [], version=4, subnetExport=True)
        result = self.run_cli('run', self.project, env=self.startup_environment())
        self.assertEqual(1, result.returncode, result.stdout)
        self.assertEqual('', result.stdout)
        self.assertEqual("Could not load project: Missing required project parameter 'message'.\n", result.stderr)
        self.assert_no_effects(before)

    def test_set_default_preflight_rejects_an_error_that_closes_a_supplier_gate(self):
        port = {'id': 'message', 'label': 'Message', 'type': 'String'}
        promoted = {'kind': 'input', 'parameters': {'set-default': 'true', 'default-value': 'inner'},
                    'port': {**port, 'parameter': {**port, 'defaultValue': 'definition'}}}
        subnet = {'kind': 'subnet', 'name': 'Exported', 'parameters': {'message': 'outer'}, 'network': {
            'nodes': [node('goto', './input'), node('copy', './output'), {'kind': 'on-failure', 'parameters': {}},
                      node('compare', '0', right='1'), promoted],
            'links': [link(0, 1), link(2, 3, 'count', 'value'), link(3, 4, 'value', 'set-default')]}}
        before = self.save([subnet], [], version=4, subnetExport=True)
        result = self.run_cli('run', self.project, env=self.startup_environment())
        self.assertEqual(1, result.returncode, result.stdout)
        self.assertEqual('', result.stdout)
        self.assertIn("Cannot verify Set Default for 'message' before effects.", result.stderr)
        self.assert_no_effects(before)

    def test_promoted_set_attribute_default_expands_masks_but_cli_override_is_literal(self):
        mask = 'tag-{##}'
        second = self.source / 'second.txt'
        second.write_bytes(b'second contents')
        tag = {'kind': 'input', 'parameters': {'set-default': 'true', 'default-value': mask},
               'port': {'id': 'tag', 'label': 'Tag', 'type': 'String'}}
        output = {'kind': 'output', 'parameters': {},
                  'port': {'id': 'result', 'label': 'Tags', 'type': 'String'}}
        before = self.save([node('goto', './input'), node('sort', 'System.FileName', descending='false'), tag,
                            node('set-attribute', 'dormant', attribute='Tag', type='String'),
                            {'kind': 'read-attribute', 'parameters': {'attribute': 'Tag', 'type': 'String'}}, output],
                           [link(0, 1), link(1, 3), link(2, 3, 'port', 'value'), link(3, 4),
                            link(4, 5, 'attribute', 'port')], version=4)
        env = self.startup_environment()
        for args, values in [((), ('tag-00', 'tag-01')), (('--param', f'tag={mask}'), (mask, mask))]:
            with self.subTest(args=args):
                result = self.run_cli('run', self.project, *args, env=env)
                self.assertEqual(0, result.returncode, result.stderr)
                self.assertEqual([f'Output: Tags (node 6): {path}: {value}'
                                  for path, value in zip((self.original, second), values)],
                                 [line for line in result.stdout.splitlines() if line.startswith('Output: ')])
                self.assertEqual(before, self.project.read_bytes())

    def test_named_outputs_distinguish_empty_series_from_inactive_outputs(self):
        def output(name, type_name):
            return {'kind': 'output', 'parameters': {},
                    'port': {'id': name.lower().replace(' ', '-'), 'label': name, 'type': type_name}}

        env = self.startup_environment()
        for exported in (False, True):
            for active in (True, False):
                with self.subTest(exported=exported, active=active):
                    branch = {'kind': 'branch', 'parameters': {'condition': str(active).lower()}}
                    nodes = [node('goto', './input'), branch, node('filter-by-extension', '.none')]
                    links = [link(0, 1), link(1, 2, 'true')]
                    expected = []

                    def add_output(source, port, label, type_name, text):
                        position = len(nodes)
                        nodes.append(output(label, type_name))
                        links.append(link(source, position, port, 'port'))
                        expected.append(f'Output: {label} (node {"1." if exported else ""}{position + 1}): {text}')

                    for type_name in ('String', 'Number', 'Boolean'):
                        reader = len(nodes)
                        nodes.append({'kind': 'read-attribute', 'parameters': {'attribute': 'Tag', 'type': type_name}})
                        links.append(link(2, reader))
                        add_output(reader, 'attribute', f'Empty {type_name}', type_name, '0 values output.')
                    add_output(2, 'files', 'Empty Files', 'Files', '0 files output.')
                    if not active:
                        expected.clear()
                    reader = len(nodes)
                    nodes.extend([{'kind': 'read-text', 'parameters': {}}, {'kind': 'count-files', 'parameters': {}}])
                    links.extend([link(0, reader), link(0, reader + 1)])
                    add_output(reader, 'text', 'Text', 'String', f'{self.original}: original contents')
                    add_output(reader + 1, 'value', 'Count', 'Number', '1')

                    if exported:
                        nodes = [{'kind': 'subnet', 'name': 'Exported', 'parameters': {},
                                  'network': {'nodes': nodes, 'links': links}}]
                        links = []
                    before = self.save(nodes, links, version=4, subnetExport=exported)
                    result = self.run_cli('run', self.project, env=env)
                    self.assertEqual(0, result.returncode, result.stderr)
                    self.assertEqual('', result.stderr)
                    self.assertCountEqual(expected, [line for line in result.stdout.splitlines()
                                                     if line.startswith('Output: ')])
                    self.assertEqual(before, self.project.read_bytes())

    def test_named_files_report_only_surviving_occurrences_in_final_run(self):
        env = self.startup_environment()
        stale = self.source / 'stale.tmp'
        other = self.source / 'other.txt'
        other.write_bytes(b'another survivor')
        replacement = self.folder / 'replacement'
        replacement.mkdir()
        (replacement / stale.name).write_bytes(b'replacement contents')
        source = {'kind': 'input', 'parameters': {},
                  'port': {'id': 'source', 'label': 'Source', 'type': 'Files'}}

        def output(label):
            return {'kind': 'output', 'parameters': {},
                    'port': {'id': label.lower().replace(' ', '-'), 'label': label, 'type': 'Files'}}

        def subnet(name, nodes, links):
            return {'kind': 'subnet', 'name': name, 'parameters': {}, 'network': {'nodes': nodes, 'links': links}}

        def check_output(lines, header, paths):
            indexes = [i for i, line in enumerate(lines) if line.startswith(header)]
            self.assertEqual(1, len(indexes), '\n'.join(lines))
            index, = indexes
            self.assertEqual(f'{header} {len(paths)} {"file" if len(paths) == 1 else "files"} output.', lines[index])
            self.assertEqual([f'  {path}' for path in paths], lines[index + 1:index + 1 + len(paths)])
            self.assertFalse(lines[index + 1 + len(paths)].startswith('  '), '\n'.join(lines))

        layouts = ('root', 'export', 'ordinary', 'nested export')
        for layout, conditional in ((layout, conditional) for layout in layouts for conditional in (False, True)):
            with self.subTest(layout=layout, conditional=conditional):
                stale.write_bytes(b'old contents')
                nodes = [source, output('Old'), node('filter-by-extension', '.tmp'),
                         {'kind': 'remove', 'parameters': {}}, node('goto', './replacement'),
                         node('copy', './input'), output('New')]
                links = [link(0, 1, 'port', 'port'), link(0, 2, 'port'), link(2, 3), link(4, 5),
                         link(5, 6, input_port='port')]
                if conditional:
                    nodes.append({'kind': 'branch', 'parameters': {'condition': 'true'}})
                    links[0:1] = [link(0, 7, 'port'), link(7, 1, 'true', 'port')]
                ordinary = layout in ('ordinary', 'nested export')
                if ordinary:
                    nodes = [source, subnet('Wrapper', nodes, links), output('Outer Old'), output('Outer New')]
                    links = [link(0, 1, 'port', 'source'), link(1, 2, 'old', 'port'), link(1, 3, 'new', 'port')]
                exported = layout in ('export', 'nested export')
                if exported:
                    nodes = [subnet('Exported', nodes, links)]
                    links = []
                before = self.save(nodes, links, subnetExport=exported)
                result = self.run_cli('run', self.project, '--param',
                                      'source=input/stale.tmp,input/original.txt,input/other.txt,input/original.txt', env=env)
                self.assertEqual(0, result.returncode, result.stderr)
                self.assertEqual('', result.stderr)
                self.assertEqual(b'replacement contents', stale.read_bytes())
                self.assertEqual(b'original contents', self.original.read_bytes())
                self.assertEqual(before, self.project.read_bytes())
                lines = result.stdout.splitlines()
                self.assertIn('Remove (node 4): 1 removed.', result.stdout)
                self.assertIn('Copy (node 6): 1 copied.', result.stdout)
                prefix = '1.' if exported else ''
                for label, position, paths in [('Old', 2, [self.original, other, self.original]), ('New', 7, [stale])]:
                    if ordinary:
                        outer_position = 3 if label == 'Old' else 4
                        check_output(lines, f'Output: Outer {label} (node {prefix}{outer_position}):', paths)
                        wrapper = 'Exported (node 1) / ' if exported else ''
                        check_output(lines, f'{wrapper}Wrapper (node 2) / {label}:', paths)
                    else:
                        check_output(lines, f'Output: {label} (node {prefix}{position}):', paths)

    def test_named_file_groups_omit_removed_rows_without_deduplicating_survivors(self):
        env = self.startup_environment()
        stale = self.source / 'stale.tmp'
        source = {'kind': 'input', 'parameters': {},
                  'port': {'id': 'source', 'label': 'Source', 'type': 'Files'}}
        output = {'kind': 'output', 'parameters': {},
                  'port': {'id': 'grouped', 'label': 'Grouped', 'type': 'FileGroups'}}
        for exported in (False, True):
            for remove in (False, True):
                with self.subTest(exported=exported, remove=remove):
                    stale.write_bytes(b'to be removed')
                    nodes = [source, node('group', 'Selection'), output,
                             node('filter-by-extension', '.tmp' if remove else '.unused'),
                             {'kind': 'remove', 'parameters': {}}]
                    links = [link(0, 1, 'port'), link(1, 2, 'groups', 'port'), link(0, 3, 'port'), link(3, 4)]
                    if exported:
                        nodes = [{'kind': 'subnet', 'name': 'Exported', 'parameters': {},
                                  'network': {'nodes': nodes, 'links': links}}]
                        links = []
                    before = self.save(nodes, links, version=4, subnetExport=exported)
                    result = self.run_cli('run', self.project, '--param',
                                          'source=input/stale.tmp,input/original.txt,input/original.txt', env=env)
                    self.assertEqual(0, result.returncode, result.stderr)
                    self.assertEqual('', result.stderr)
                    self.assertEqual(b'original contents', self.original.read_bytes())
                    self.assertEqual(not remove, stale.exists())
                    lines = result.stdout.splitlines()
                    header = f'Output: Grouped (node {"1." if exported else ""}3): group: Selection'
                    self.assertEqual(1, lines.count(header), result.stdout)
                    rows = []
                    for line in lines[lines.index(header) + 1:]:
                        if not line.startswith('  '):
                            break
                        rows.append(line)
                    self.assertEqual(([f'  {stale}'] if not remove else []) + [f'  {self.original}'] * 2, rows)
                    self.assertIn(f'Remove (node 5): {int(remove)} removed.', result.stdout)
                    self.assertEqual('Run finished.', lines[-1])
                    self.assertEqual(before, self.project.read_bytes())

    def test_named_file_groups_do_not_report_a_replacement_as_the_removed_row(self):
        replacement = self.folder / 'replacement'
        replacement.mkdir()
        (replacement / self.original.name).write_bytes(b'replacement contents')

        def group_output(label):
            return {'kind': 'output', 'parameters': {},
                    'port': {'id': label.lower(), 'label': label, 'type': 'FileGroups'}}

        before = self.save([node('goto', './input'), node('group', 'Old'), group_output('Old'),
                            {'kind': 'remove', 'parameters': {}}, node('goto', './replacement'),
                            node('copy', './input'), node('group', 'New'), group_output('New')],
                           [link(0, 1), link(1, 2, 'groups', 'port'), link(0, 3), link(4, 5),
                            link(5, 6), link(6, 7, 'groups', 'port')], version=4)
        result = self.run_cli('run', self.project, env=self.startup_environment())
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual('', result.stderr)
        self.assertEqual(b'replacement contents', self.original.read_bytes())
        self.assertEqual(['Output: Old (node 3): group: Old', 'Remove (node 4): 1 removed.',
                          'Copy (node 6): 1 copied.', 'Output: New (node 8): group: New',
                          f'  {self.original}', 'Run finished.'], result.stdout.splitlines())
        self.assertEqual(before, self.project.read_bytes())

    def test_sole_subnet_interface_respects_explicit_save_intent(self):
        private = {'kind': 'input', 'parameters': {'set-default': 'true', 'default-value': 'saved'},
                   'port': {'id': 'private', 'label': 'Private', 'type': 'String'}}
        duplicate = {**private, 'port': {**private['port'], 'id': 'duplicate', 'label': 'Pr!ivate (duplicate)'}}
        subnet = {'kind': 'subnet', 'name': 'Wrapper', 'parameters': {}, 'network': {
            'nodes': [private, node('goto', './input'), node('copy', './output')], 'links': [link(1, 2)]}}
        with_duplicate = {**subnet, 'network': {**subnet['network'], 'nodes': [*subnet['network']['nodes'], duplicate]}}
        env = self.startup_environment()
        for public in (False, True):
            with self.subTest(subnet_export=public):
                before = self.save([subnet], [], version=4, subnetExport=public)
                self.startup_cli(env, 'is-valid', self.project)
                details = self.startup_cli(env, 'show-components', self.project)
                self.assertEqual(public, 'private (Input' in details, details)
                override = self.run_cli('run', self.project, '--param', 'private= override ', env=env)
                if not public:
                    self.assertEqual(1, override.returncode)
                    self.assertIn("Unknown project parameter 'private'", override.stderr)
                    self.assertFalse(self.output.exists())
                    self.startup_cli(env, 'run', self.project)
                else:
                    self.assertEqual(0, override.returncode, override.stderr)
                self.assertEqual(b'original contents', (self.output / self.original.name).read_bytes())
                shutil.rmtree(self.output)
                self.assertEqual(before, self.project.read_bytes())

        for case, nodes, metadata in (
            ('declared export', [with_duplicate], {'subnetExport': True}),
            ('root interface', [private, duplicate], {}),
        ):
            before = self.save(nodes, [], version=4, **metadata)
            for command in ('is-valid', 'show-components', 'run'):
                with self.subTest(command=command, case=case):
                    result = self.run_cli(command, self.project, env=env)
                    self.assertEqual(1, result.returncode, result.stderr)
                    label = ("graph.nodes[1] (input): port.label" if case == 'root interface' else 'Input')
                    self.assertIn(f"{label} 'Pr!ivate (duplicate)' has an empty or duplicate CLI parameter name.", result.stderr)
                    self.assert_no_effects(before)

    def test_exported_subnet_runs_independent_copy_when_sole_export_is_inactive(self):
        export = {'kind': 'output', 'parameters': {},
                  'port': {'id': 'result', 'label': 'Inactive Files', 'type': 'Files'}}
        branch = {'kind': 'branch', 'parameters': {'condition': 'false'}}
        nodes = [node('goto', './input'), branch, export, node('copy', './output')]
        subnet = {'kind': 'subnet', 'name': 'Exported', 'parameters': {}, 'network': {
            'nodes': nodes, 'links': [link(0, 1), link(1, 2, 'true', 'port'), link(0, 3)]}}
        before = self.save([subnet], [], version=4, subnetExport=True)

        result = self.run_cli('run', self.project, env=self.startup_environment())

        self.assertEqual(0, result.returncode, result.stderr)
        self.assertTrue((self.output / self.original.name).is_file(), result.stdout)
        self.assertEqual(b'original contents', (self.output / self.original.name).read_bytes())
        self.assertNotIn('Output: Inactive Files', result.stdout)
        self.assertEqual(before, self.project.read_bytes())

    def test_exported_subnet_preserves_copy_queue_order_across_active_exports(self):
        other = self.folder / 'other'
        other.mkdir()
        (other / self.original.name).write_bytes(b'lower priority')
        late = {'kind': 'output', 'parameters': {},
                'port': {'id': 'late', 'label': 'Late Files', 'type': 'Files'}}
        early = {'kind': 'output', 'parameters': {},
                 'port': {'id': 'early', 'label': 'Early Files', 'type': 'Files'}}
        branch = {'kind': 'branch', 'parameters': {'condition': 'true'}}
        subnet = {'kind': 'subnet', 'name': 'Exported', 'parameters': {}, 'network': {
            'nodes': [node('goto', './other'), branch, node('run-queue', '20'),
                      node('copy', './output'), late, node('goto', './input'), node('run-queue', '-2'),
                      node('copy', './output'), early],
            'links': [link(0, 1), link(1, 2, 'true'), link(2, 3), link(3, 4, 'files', 'port'),
                      link(5, 6), link(6, 7), link(7, 8, 'files', 'port')]}}
        before = self.save([subnet], [], version=4, subnetExport=True)
        env = self.startup_environment()
        details = self.startup_cli(env, 'show-components', self.project)
        self.assertIn('1.5. Output: Late Files', details)
        self.assertIn('1.9. Output: Early Files', details)

        result = self.run_cli('run', self.project, env=env)

        self.assertEqual(0, result.returncode, result.stderr)
        copied = self.output / self.original.name
        self.assertEqual(b'original contents', copied.read_bytes(), result.stdout)
        summaries = [line for line in result.stdout.splitlines() if line.endswith(' output.')]
        self.assertEqual(['Output: Late Files (node 1.5): 0 files output.',
                          'Output: Early Files (node 1.9): 1 file output.'], summaries)
        self.assertEqual(1, result.stdout.splitlines().count(f'  {copied}'), result.stdout)
        self.assertEqual(before, self.project.read_bytes())

    def test_promoted_cli_wired_default_does_not_fall_back_to_saved_toggle(self):
        source = {'kind': 'input', 'parameters': {'set-default': 'true', 'default-value': 'input'},
                  'port': {'id': 'src', 'label': 'Source', 'type': 'Files'}}
        toggle = {**node('variable', 'false'), 'variableType': 'Boolean'}
        self.save([source, toggle, node('goto', './input'), node('copy', './output')],
                  [link(1, 0, 'value', 'set-default'), link(2, 3)], version=4)
        failed = self.run_cli('run', self.project)
        self.assertNotEqual(0, failed.returncode, failed.stdout)
        self.assertIn('Missing required project parameter', failed.stderr)
        self.assertFalse(self.output.exists())
        self.assertEqual(0, self.run_cli('run', self.project, '--param', 'source=input').returncode)
        self.assertTrue((self.output / 'original.txt').exists())
        (self.output / 'original.txt').unlink()
        self.save([source, {**node('variable', 'true'), 'variableType': 'Boolean'}, node('copy', './output')],
                  [link(1, 0, 'value', 'set-default'), link(0, 2, 'port')], version=4)
        result = self.run_cli('run', self.project)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual(b'original contents', (self.output / 'original.txt').read_bytes())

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

    @unittest.skipUnless(os.name == 'nt', 'Windows Startup required')
    def test_nested_watch_is_inspectable_but_cannot_run_at_root_or_startup(self):
        nodes, links = self.copy_graph()
        nested = node('watch-folder', './input')
        for name in ('Inner', 'Outer'):
            nested = {'kind': 'subnet', 'name': name, 'parameters': {},
                      'network': {'nodes': [nested], 'links': []}}
        env = self.startup_environment()
        before = self.save([*nodes, node('watch-folder', './input'), nested], links, version=4)
        self.startup_cli(env, 'is-valid', self.project)
        self.assertIn('Watch Folder', self.startup_cli(env, 'show-components', self.project))
        for command in ('run', 'startup-schedule'):
            with self.subTest(command=command):
                result = self.run_cli(command, self.project, env=env)
                self.assertEqual(1, result.returncode, result.stderr)
                self.assertIn('Place Watch Folder on the root graph, not inside a subnet.', result.stderr.splitlines()[-1])
                self.assertEqual('', result.stdout)
                self.assert_no_effects(before)
        self.assertEqual([], list(Path(env['NODEDIR_STARTUP_FOLDER']).glob('*')))
        self.assertEqual([], list((Path(env['NODEDIR_CLI_HOME']) / 'startup').glob('*')))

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

    def test_dependencies_observe_earlier_independent_effects(self):
        # The reverse-ordered dependencies read the earlier independent Copy's output.
        self.output.mkdir()
        nodes = [node('copy', 'output'), node('rename', '^original$', replacement='renamed'),
                 node('filter-by-extension', '.txt'), node('goto', 'output'), node('goto', 'input')]
        before = self.save(nodes, [link(4, 0), link(3, 2), link(2, 1)])

        result = self.run_cli('run', self.project)
        self.assertEqual(result.returncode, 0, result.stderr)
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

    def test_queue_ignores_overridden_default_without_running_its_supplier(self):
        source = {'kind': 'input', 'parameters': {'set-default': 'true'},
                  'port': {'id': 'src', 'label': 'Source', 'type': 'Files'}}
        nodes = [node('goto', 'input'), node('copy', 'fallback'), node('run-queue', '1'),
                 source, node('run-queue', '2'), node('copy', 'output')]
        links = [link(0, 1), link(1, 2), link(3, 4, 'port'), link(4, 5)]
        before = self.save(nodes, [*links, link(2, 3, input_port='default-value')], version=4)

        conflict = self.run_cli('run', self.project)
        self.assertEqual(1, conflict.returncode, conflict.stderr)
        self.assertIn('Conflicting Queue Order values', conflict.stderr)
        self.assertFalse((self.folder / 'fallback').exists())
        self.assertFalse(self.output.exists())

        overridden = self.run_cli('run', self.project, '--param', 'source=input')
        self.assertEqual(0, overridden.returncode, overridden.stderr)
        self.assertEqual(self.original.read_bytes(), (self.output / self.original.name).read_bytes())
        self.assertFalse((self.folder / 'fallback').exists())
        self.assertEqual(before, self.project.read_bytes())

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

    def test_alias_is_stored_in_project_and_can_run_from_another_directory(self):
        env = {**os.environ, 'NODEDIR_CLI_HOME': str(self.root / 'cli-state')}
        before = json.loads(self.save(*self.copy_graph()))
        added = self.run_cli('alias', self.project, 'My_Copy', env=env)
        self.assertEqual(0, added.returncode, added.stderr)
        self.assertEqual({**before, 'alias': 'My_Copy'}, json.loads(self.project.read_bytes()))
        result = self.run_cli('run', 'my_copy', env=env)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual(b'original contents', (self.output / self.original.name).read_bytes())
        removed = self.run_cli('alias-remove', 'MY_COPY', env=env)
        self.assertEqual(0, removed.returncode, removed.stderr)
        self.assertEqual(before, json.loads(self.project.read_bytes()))
        self.assertEqual(1, self.run_cli('run', 'My_Copy', env=env).returncode)

    def test_large_legacy_project_can_be_inspected_and_run_by_path_or_alias(self):
        env = self.startup_environment()
        nodes, links = self.copy_graph()
        self.save(nodes, links)
        self.startup_cli(env, 'alias', self.project, 'legacy')
        nodes.append(node('variable', 'x' * (16 * 1024 * 1024)))
        original = self.save(nodes, links, alias='legacy')

        self.assertIn('legacy', self.startup_cli(env, 'alias-list'))
        for reference in (self.project, 'legacy'):
            with self.subTest(reference=reference):
                self.startup_cli(env, 'is-valid', reference)
                self.startup_cli(env, 'run', reference)
                self.assertEqual(b'original contents', (self.output / self.original.name).read_bytes())
                shutil.rmtree(self.output)
        self.assertEqual(original, self.project.read_bytes())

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
        self.assertEqual(0, self.run_cli('alias-remove', other, env=env).returncode)
        self.assertEqual(json.loads(before), json.loads(other.read_bytes()))

    def test_alias_list_and_clear_update_only_registered_projects(self):
        env = {**os.environ, 'NODEDIR_CLI_HOME': str(self.root / 'alias-state')}
        original = json.loads(self.save(*self.copy_graph()))
        other = self.folder / 'another project.ndir'
        other.write_text(json.dumps(original), encoding='utf-8')
        for path, alias in [(self.project, 'second'), (other, 'First')]:
            result = self.run_cli('alias', path, alias, env=env)
            self.assertEqual(0, result.returncode, result.stderr)
        result = self.run_cli('alias-list', env=env)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual([f'First\t{other}', f'second\t{self.project}'], result.stdout.splitlines())
        result = self.run_cli('alias-clear', env=env)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertIn('Removed 2 alias(es)', result.stdout)
        for path in (self.project, other):
            self.assertEqual(original, json.loads(path.read_bytes()))
        self.assertIn('No registered', self.run_cli('alias-list', env=env).stdout)

    def test_alias_clear_keeps_invalid_project_and_continues_to_healthy_alias(self):
        env = self.startup_environment()
        before = self.save(*self.copy_graph())
        healthy = self.folder / 'healthy.ndir'
        healthy.write_bytes(before)
        self.startup_cli(env, 'alias', self.project, 'invalid')
        self.startup_cli(env, 'alias', healthy, 'healthy')
        document = json.loads(self.project.read_bytes())
        document['graph']['nodes'] = None
        self.project.write_text(json.dumps(document), encoding='utf-8')
        result = self.run_cli('alias-clear', env=env)
        self.assertEqual(1, result.returncode, result.stderr)
        self.assertIn('Removed 1 alias(es); could not clear:', result.stderr)
        self.assertEqual(document, json.loads(self.project.read_bytes()))
        self.assertEqual(json.loads(before), json.loads(healthy.read_bytes()))
        self.assertEqual(f'invalid\t{self.project}', self.startup_cli(env, 'alias-list').strip())

    @unittest.skipUnless(os.name == 'nt', 'Windows Startup and named events required')
    def test_startup_can_be_managed_by_alias_after_graph_becomes_invalid(self):
        env = self.startup_environment()
        self.save([node('watch-folder', './input')], [], version=4)
        self.startup_cli(env, 'alias', self.project, 'watch-demo')
        self.startup_cli(env, 'startup-schedule', 'watch-demo')
        try:
            self.startup_cli(env, 'startup-run', 'watch-demo')
            self.wait_for_startup_log(env, 'Watching.')
            document = json.loads(self.project.read_bytes())
            document['graph']['nodes'] = None
            self.project.write_text(json.dumps(document), encoding='utf-8')
            self.assertIn('Watching.', self.startup_cli(env, 'startup-log', 'watch-demo'))
            self.startup_cli(env, 'kill', 'watch-demo')
            self.wait_for_startup_log(env, 'Run stopped.')
            self.startup_cli(env, 'startup-remove', 'watch-demo')
            self.assertIn('No startup projects', self.startup_cli(env, 'startup-list'))
            self.assertEqual(1, self.run_cli('run', 'watch-demo', env=env).returncode)
        finally:
            self.run_cli('kill', self.project, env=env)
            self.run_cli('startup-clear', env=env)

    @unittest.skipUnless(os.name == 'nt', 'Windows Startup required')
    def test_startup_list_only_shows_alias_for_the_registered_path(self):
        env = self.startup_environment()
        self.save(*self.copy_graph())
        self.startup_cli(env, 'alias', self.project, 'original')
        copied = self.folder / 'copied project.ndir'
        shutil.copyfile(self.project, copied)
        for path in (self.project, copied):
            self.startup_cli(env, 'startup-schedule', path)
        rows = dict(line.split('\t')[:2] for line in self.startup_cli(env, 'startup-list').splitlines()[1:])
        self.assertEqual({str(self.project): 'original', str(copied): '-'}, rows)

    @unittest.skipUnless(os.name == 'nt', 'Windows Startup required')
    def test_startup_clear_leaves_launchers_from_another_cli_home(self):
        env = self.startup_environment()
        other = {**env, 'NODEDIR_CLI_HOME': str(self.root / 'another-state')}
        startup = Path(env['NODEDIR_STARTUP_FOLDER'])
        self.save(*self.copy_graph())
        self.startup_cli(env, 'startup-schedule', self.project)
        entry, = startup.glob('*.vbs')
        original = entry.read_bytes()
        self.startup_cli(other, 'startup-clear')
        self.assertTrue(entry.exists(), 'Clearing another CLI home deleted this launcher.')
        self.assertEqual(original, entry.read_bytes())
        self.startup_cli(other, 'startup-schedule', self.project)
        self.assertEqual(2, len(list(startup.glob('*.vbs'))))
        self.startup_cli(other, 'startup-clear')
        self.assertEqual([entry], list(startup.glob('*.vbs')))
        self.assertEqual(original, entry.read_bytes())
        self.assertIn('registered', self.startup_cli(env, 'startup-list'))

    @unittest.skipUnless(os.name == 'nt', 'Windows Script Host required')
    def test_startup_entry_replaces_stale_log_when_schedule_is_invalid(self):
        env = self.startup_environment()
        self.save(*self.copy_graph())
        self.startup_cli(env, 'startup-schedule', self.project)
        script, = Path(env['NODEDIR_STARTUP_FOLDER']).glob('*.vbs')
        config, = (Path(env['NODEDIR_CLI_HOME']) / 'startup').glob('*.json')
        previous_log = config.with_suffix('.log')
        previous_log.write_text('previous successful run', encoding='utf-8')
        config.write_text('{}', encoding='utf-8')
        host = Path(os.environ['SystemRoot']) / 'System32/wscript.exe'
        self.assertEqual(1, subprocess.run([str(host), '//B', str(script)], env=env, timeout=12).returncode)
        log = self.startup_cli(env, 'startup-log', self.project)
        self.assertIn('Startup run failed: Invalid NodeDir startup schedule.', log)
        self.assertNotIn('previous successful run', log)
        self.assertFalse(self.output.exists())

    @unittest.skipUnless(os.name == 'nt', 'Windows named events required')
    def test_kill_accepts_equivalent_verbatim_windows_project_path(self):
        env = self.startup_environment()
        self.save([node('watch-folder', './input')], [], version=4)
        self.startup_cli(env, 'startup-schedule', self.project)
        try:
            self.startup_cli(env, 'startup-run', self.project)
            self.wait_for_startup_log(env, 'Watching.')
            verbatim = '\\\\?\\' + str(self.project)
            self.assertEqual(self.project.read_bytes(), Path(verbatim).read_bytes())
            self.startup_cli(env, 'kill', verbatim)
            self.wait_for_startup_log(env, 'Run stopped.')
        finally:
            self.run_cli('kill', self.project, env=env)
            self.run_cli('startup-clear', env=env)

    @unittest.skipUnless(os.name == 'nt', 'Windows Startup and named events required')
    def test_concurrent_manual_startup_run_accepts_only_one_request(self):
        from concurrent.futures import ThreadPoolExecutor
        from threading import Barrier

        env = self.startup_environment()
        self.save([node('watch-folder', './input')], [], version=4)
        self.startup_cli(env, 'startup-schedule', self.project)
        callers = 6
        barrier = Barrier(callers)

        def launch(_):
            barrier.wait(timeout=5)
            return self.run_cli('startup-run', self.project, env=env)

        try:
            with ThreadPoolExecutor(max_workers=callers) as pool:
                results = list(pool.map(launch, range(callers)))
            self.wait_for_startup_log(env, 'Watching.')
            self.startup_cli(env, 'kill', self.project)
            self.wait_for_startup_log(env, 'Run stopped.')
            self.assertEqual([0] + [1] * (callers - 1), sorted(result.returncode for result in results),
                             [(result.stdout, result.stderr) for result in results])
            for result in results:
                if result.returncode != 0:
                    self.assertIn('already has an active CLI run', result.stderr)
        finally:
            self.run_cli('kill', self.project, env=env)
            self.run_cli('startup-clear', env=env)

    def startup_environment(self):
        return {**os.environ, 'NODEDIR_CLI_HOME': str(self.root / 'startup-state'),
                'NODEDIR_STARTUP_FOLDER': str(self.root / 'Sandbox Startup')}

    def startup_cli(self, env, *args, code=0):
        result = self.run_cli(*args, env=env)
        self.assertEqual(code, result.returncode, result.stderr + result.stdout)
        return result.stdout

    def wait_for_startup_log(self, env, marker):
        deadline = time.monotonic() + 10
        while time.monotonic() < deadline:
            for path in (Path(env['NODEDIR_CLI_HOME']) / 'startup').glob('*.log'):
                if marker in path.read_text(encoding='utf-8'):
                    return
            time.sleep(.05)
        self.fail(f'Background log did not contain {marker!r}')

    @unittest.skipUnless(os.name == 'nt', 'Windows Startup and named events required')
    def test_startup_runs_in_background_polls_logs_and_stops_by_alias(self):
        startup = self.root / 'Startup sandbóx'
        state = self.root / 'CLI stá te'
        env = {**os.environ, 'NODEDIR_CLI_HOME': str(state), 'NODEDIR_STARTUP_FOLDER': str(startup)}

        def invoke(*args, code=0):
            result = self.run_cli(*args, env=env)
            self.assertEqual(code, result.returncode, result.stderr + result.stdout)
            return result.stdout

        def wait_for_log(marker):
            deadline = time.monotonic() + 10
            while time.monotonic() < deadline:
                for path in (state / 'startup').glob('*.log'):
                    if marker in path.read_text(encoding='utf-8'):
                        return
                time.sleep(.05)
            self.fail(f'Background log did not contain {marker!r}')

        self.save([node('watch-folder', './input', **{'new-files-only': 'true'}), node('copy', './output')],
                  [link(0, 1)], version=4)
        invoke('alias', self.project, 'startup-demo')
        invoke('startup-schedule', 'startup-demo')
        self.assertIn('notifications\tregistered\tidle', invoke('startup-list'))
        invoke('startup-watchdelay', 'startup-demo', '3')
        invoke('startup-watchdelay', 'startup-demo', '0', code=2)
        script, = startup.glob('*.vbs')
        self.assertIn('0, True)', script.read_text(encoding='utf-16'))
        try:
            invoke('startup-run', 'startup-demo')
            wait_for_log('Watching.')
            self.assertIn('startup-demo\t3 s\tregistered\tactive', invoke('startup-list'))
            invoke('startup-run', self.project, code=1)
            (self.source / 'arrival.txt').write_bytes(b'new file')
            time.sleep(.6)
            self.assertFalse(self.output.exists())
            wait_for_log('1 copied.')
            self.assertEqual(b'new file', (self.output / 'arrival.txt').read_bytes())
            self.assertFalse((self.output / self.original.name).exists())
            self.assertIn('1 copied.', invoke('startup-log', self.project))
            invoke('kill', 'startup-demo')
            wait_for_log('Run stopped.')
            invoke('startup-remove', self.project)
            self.assertFalse(script.exists())
            self.assertIn('No startup projects', invoke('startup-list'))
        finally:
            self.run_cli('kill', self.project, env=env)
            self.run_cli('startup-clear', env=env)

    @unittest.skipUnless(os.name == 'nt', 'Windows Script Host required')
    def test_startup_entry_refuses_edited_graph_and_clear_preserves_unrelated_files(self):
        startup = self.root / 'Startup sandbóx'
        state = self.root / 'CLI stá te'
        env = {**os.environ, 'NODEDIR_CLI_HOME': str(state), 'NODEDIR_STARTUP_FOLDER': str(startup)}
        self.save(*self.copy_graph())
        result = self.run_cli('startup-schedule', self.project, env=env)
        self.assertEqual(0, result.returncode, result.stderr)
        script, = startup.glob('*.vbs')
        self.assertTrue(script.read_bytes().startswith(b'\xff\xfe'))
        config, = (state / 'startup').glob('*.json')
        self.assertTrue(config.read_bytes().startswith(b'{'))  # BOM-less JSON.
        unrelated = startup / 'unrelated.txt'
        unrelated.write_bytes(b'untouched')
        host = Path(os.environ['SystemRoot']) / 'System32/wscript.exe'

        def launch_entry():
            return subprocess.run([str(host), '//B', str(script)], env=env, timeout=12).returncode

        self.assertEqual(0, launch_entry())
        self.assertEqual(b'original contents', (self.output / self.original.name).read_bytes())
        changed = self.folder / 'unexpected'
        self.save([node('goto', './input'), node('copy', './unexpected')], [link(0, 1)], version=4)
        self.assertEqual(1, launch_entry())
        self.assertFalse(changed.exists())
        self.assertIn('project graph changed', self.run_cli('startup-log', self.project, env=env).stdout)
        result = self.run_cli('startup-clear', env=env)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual([unrelated], list(startup.iterdir()))
        self.assertEqual(b'untouched', unrelated.read_bytes())

    @unittest.skipUnless(os.name == 'nt', 'Windows Startup required')
    def test_startup_approval_requires_the_same_subnet_export_intent(self):
        env = self.startup_environment()
        child_nodes, child_links = self.copy_graph()
        child_nodes.append({'kind': 'output', 'parameters': {},
                            'port': {'id': 'selected', 'label': 'Selected', 'type': 'Files'}})
        child_links.append(link(1, 2, input_port='port'))
        wrapper = {'kind': 'subnet', 'name': 'Recipe', 'parameters': {},
                   'network': {'nodes': child_nodes, 'links': child_links}}
        self.save([wrapper], [])
        self.startup_cli(env, 'startup-schedule', self.project)
        script, = Path(env['NODEDIR_STARTUP_FOLDER']).glob('*.vbs')
        config, = (Path(env['NODEDIR_CLI_HOME']) / 'startup').glob('*.json')
        host = Path(os.environ['SystemRoot']) / 'System32/cscript.exe'

        def launch_entry():
            return subprocess.run([str(host), '//B', '//nologo', str(script)], env=env, timeout=15).returncode

        approved = config.read_bytes()
        self.assertEqual(0, launch_entry())
        copied = self.output / self.original.name
        self.assertEqual(self.original.read_bytes(), copied.read_bytes())
        copied.unlink()

        for export in (True, False):
            with self.subTest(export=export):
                self.save([wrapper], [], subnetExport=export)
                self.startup_cli(env, 'is-valid', self.project)
                self.assertEqual(1, launch_entry())
                self.assertIn('project graph changed', self.startup_cli(env, 'startup-log', self.project))
                self.assertFalse(copied.exists())
                self.assertEqual(approved, config.read_bytes())

                self.startup_cli(env, 'startup-schedule', self.project)
                self.assertNotEqual(approved, config.read_bytes())
                approved = config.read_bytes()
                self.assertEqual(0, launch_entry())
                self.assertEqual(self.original.read_bytes(), copied.read_bytes())
                copied.unlink()
        self.startup_cli(env, 'startup-remove', self.project)
        self.assertFalse(script.exists())
        self.assertFalse(config.exists())

    @unittest.skipUnless(os.name == 'nt', 'Windows Startup required')
    def test_startup_script_write_failure_rolls_back_schedule_and_cleans_temporary_files(self):
        before = self.save(*self.copy_graph())
        env = self.startup_environment()
        self.startup_cli(env, 'startup-schedule', self.project)
        script, = Path(env['NODEDIR_STARTUP_FOLDER']).glob('*.vbs')
        config, = (Path(env['NODEDIR_CLI_HOME']) / 'startup').glob('*.json')
        previous = config.read_bytes()
        script.unlink()
        script.mkdir()  # A file cannot be published over this directory.
        for replace in (True, False):
            with self.subTest(replace=replace):
                if not replace:
                    config.unlink()
                result = self.run_cli('startup-schedule', self.project, '--allow-open-with', env=env)
                self.assertEqual(1, result.returncode, result.stderr)
                self.assertEqual([script], list(script.parent.iterdir()))
                self.assertEqual([config] if replace else [], list(config.parent.iterdir()))
                if replace:
                    self.assertEqual(previous, config.read_bytes())
                self.assert_no_effects(before)

    @unittest.skipUnless(os.name == 'nt', 'Windows Startup and PowerShell required')
    def test_startup_effects_use_run_permissions_for_sign_in_and_manual_execution(self):
        startup = self.root / 'Startup approvals'
        state = self.root / 'approval-state'
        env = {**os.environ, 'NODEDIR_CLI_HOME': str(state), 'NODEDIR_STARTUP_FOLDER': str(startup)}
        finder = Path(os.environ['SystemRoot']) / 'System32/findstr.exe'
        tool = {'kind': 'run-tool', 'parameters': {'expression': "Write-Output 'approved startup tool'", 'use-shell': 'true'}}
        app = {'kind': 'open-with', 'parameters': {'application': str(finder)}}
        self.save([node('goto', './input'), node('copy', './output'), tool, app],
                  [link(0, 1), link(0, 2), link(0, 3)], version=4)
        flags = ['--allow-run-tool', '--allow-run-tool-shell', '--allow-open-with']
        for missing in flags:
            denied = self.run_cli('startup-schedule', self.project, *(flag for flag in flags if flag != missing), env=env)
            self.assertEqual(1, denied.returncode, denied.stderr)
            self.assertIn(f'requires {missing} ', denied.stderr)
            self.assertFalse(self.output.exists())
            self.assertEqual([], list(startup.glob('*.vbs')))
        scheduled = self.run_cli('startup-schedule', self.project, *flags, env=env)
        self.assertEqual(0, scheduled.returncode, scheduled.stderr)
        script, = startup.glob('*.vbs')
        config, = (state / 'startup').glob('*.json')
        approved = config.read_bytes()
        host = Path(os.environ['SystemRoot']) / 'System32/wscript.exe'
        self.assertEqual(0, subprocess.run([str(host), '//B', str(script)], env=env, timeout=15).returncode)
        log, = (state / 'startup').glob('*.log')
        self.assertIn('approved startup tool', log.read_text(encoding='utf-8'))
        self.assertIn('1 handed off.', log.read_text(encoding='utf-8'))
        self.assertEqual(b'original contents', (self.output / self.original.name).read_bytes())
        log.unlink()
        denied = self.run_cli('startup-run', self.project, '--allow-run-tool', '--allow-run-tool-shell', env=env)
        self.assertEqual(1, denied.returncode, denied.stderr)
        self.assertIn('requires --allow-open-with ', denied.stderr)
        self.assertFalse(log.exists())
        started = self.run_cli('startup-run', self.project, *flags, env=env)
        self.assertEqual(0, started.returncode, started.stderr)
        deadline = time.monotonic() + 10
        try:
            while time.monotonic() < deadline:
                if log.exists() and '1 handed off.' in log.read_text(encoding='utf-8'):
                    break
                time.sleep(.05)
            else:
                self.fail('Background run did not hand the file to the approved application.')
            self.assertIn('approved startup tool', log.read_text(encoding='utf-8'))
            self.assertEqual(approved, config.read_bytes())
        finally:
            self.run_cli('kill', self.project, env=env)
            self.run_cli('startup-clear', env=env)

    def test_help_lists_run_and_debug(self):
        result = self.run_cli('--help')
        self.assertEqual(result.returncode, 0, result.stderr)
        for heading in ('Run and inspect:', 'Project aliases:', 'Startup:', 'Execution options:', 'Examples:'):
            self.assertIn(f'{heading}\n', result.stdout)
        self.assertIn('nodedir run <project.ndir|alias>', result.stdout)
        self.assertIn('nodedir debug <project.ndir|alias>', result.stdout)
        self.assertIn('nodedir alias <project.ndir> <alias>', result.stdout)
        self.assertIn('nodedir alias-remove <project.ndir|alias>', result.stdout)
        self.assertIn('nodedir startup-watchdelay', result.stdout)
        self.assertIn('Ctrl+C', result.stdout)
        self.assertIn('--allow-open-with', result.stdout)
        self.assertEqual(result.stderr, '')
        self.assert_files_parameter_help(result.stdout)

    def test_run_help_lists_repeatable_parameters(self):
        for flag in ('--help', '-h'):
            with self.subTest(flag=flag):
                result = self.run_cli('run', flag)
                self.assertEqual(0, result.returncode, result.stderr)
                self.assertEqual('', result.stderr)
                self.assertIn(f'Usage: {USAGE}', result.stdout)
                self.assertIn('Repeat for multiple inputs.', result.stdout)
                self.assertNotIn('Project aliases:', result.stdout)
                self.assert_files_parameter_help(result.stdout)

    def test_execution_help_explains_literal_commas_in_files_parameters(self):
        result = self.run_cli('debug', '--help')
        self.assertEqual(0, result.returncode, result.stderr)
        self.assert_files_parameter_help(result.stdout)

    def assert_files_parameter_help(self, output):
        self.assertIn('inside the value', output)
        self.assertIn(r'CMD example: nodedir run delivery --param "files=\"report,final.txt\",notes.txt"', output)

    def test_files_parameter_quotes_preserve_literal_comma_inside_list(self):
        for name in ('report,final.txt', 'report', 'final.txt', 'notes.txt'):
            (self.folder / name).write_text(name, encoding='utf-8')
        source = {'kind': 'input', 'parameters': {},
                  'port': {'id': 'files', 'label': 'Files', 'type': 'Files'}}
        saved = self.save([source, node('copy', 'output')], [link(0, 1, 'port')], version=4)

        result = self.run_cli('run', self.project, '--param', 'files="report,final.txt",notes.txt')

        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual({'report,final.txt': b'report,final.txt', 'notes.txt': b'notes.txt'},
                         {p.name: p.read_bytes() for p in self.output.iterdir()})
        self.assertEqual(saved, self.project.read_bytes())

    def test_run_parameter_diagnostics_precede_effects(self):
        nodes, links = self.copy_graph()
        for name in ('first', 'second'):
            port = {'id': name, 'label': name, 'type': 'String'}
            index = len(nodes)
            nodes += [{'kind': 'input', 'parameters': {}, 'port': port},
                      {'kind': 'output', 'parameters': {}, 'port': port}]
            links.append(link(index, index + 1, 'port', 'port'))
        before = self.save(nodes, links)
        for options, diagnostic in (
            (('--param',), '--param requires name=value.'),
            (('--param', 'first'), '--param requires name=value.'),
            (('--param', ' =one'), '--param requires a nonempty name in name=value.'),
            (('--param', 'first=one', '--param', ' first =two'), "Duplicate project parameter 'first'."),
        ):
            with self.subTest(options=options):
                result = self.run_cli('run', self.project, *options)
                self.assertEqual(2, result.returncode, result.stderr)
                self.assertEqual([f'Invalid Syntax: {USAGE}', diagnostic], result.stderr.splitlines())
                self.assertEqual('', result.stdout)
                self.assert_no_effects(before)

        result = self.run_cli('run', self.project, '--param', 'first=two words=one', '--param', 'second=')
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertIn(': two words=one', result.stdout)
        self.assertIn('Output: second', result.stdout)
        self.assertEqual(b'original contents', (self.output / self.original.name).read_bytes())

    @unittest.skipUnless(os.name == 'nt', 'Debug uses Windows filesystem checkpoints')
    def test_debug_restores_one_shot_and_watch_changes_on_interrupt(self):
        from queue import Queue
        from threading import Thread

        for watching in (False, True):
            with self.subTest(watching=watching):
                source = node('watch-folder', './input') if watching else {
                    'kind': 'input', 'parameters': {}, 'port': {'id': 'source', 'label': 'Source', 'type': 'Files'}}
                overrides = [] if watching else ['--param', 'source=input']
                before = self.save([source, node('copy', './output'), {'kind': 'remove', 'parameters': {}}],
                                   [link(0, 1, 'files' if watching else 'port'),
                                    link(1, 2, 'copied-sources' if not watching else 'files')], version=4)
                env = {**os.environ, 'NODEDIR_CLI_HOME': str(self.root / 'cli-state')}
                reference = str(self.project)
                if not watching:
                    added = self.run_cli('alias', reference, 'debug-test', env=env)
                    self.assertEqual(0, added.returncode, added.stderr)
                    reference = 'debug-test'
                    before = self.project.read_bytes()
                with subprocess.Popen(['dotnet', str(CLI), 'debug', reference, *overrides], cwd=self.root, env=env,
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

    def test_invalid_syntax_never_executes_a_valid_project(self):
        before = self.save(*self.copy_graph())
        for args in [(), ('run',), ('run', 'other.json'), ('run', self.project, '--preview'),
                     ('preview', self.project),
                     ('debug',), ('debug', self.project, '--allow-run-tool')]:
            with self.subTest(args=args):
                result = self.run_cli(*args)
                self.assertEqual(result.returncode, 2, result.stderr)
                if not args:
                    message = "No command specified. See 'nodedir --help'."
                elif args[0] == 'run':
                    message = f'Invalid Syntax: {USAGE}'
                elif args[0] == 'debug':
                    message = 'Invalid Syntax: nodedir debug <project.ndir|alias> [--param name=value]...'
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


if __name__ == '__main__':
    unittest.main()
