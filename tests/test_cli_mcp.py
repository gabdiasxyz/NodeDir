from codecs import BOM_UTF8
import hashlib
import json
import os
from pathlib import Path
from queue import Queue
import re
import subprocess
from tempfile import TemporaryDirectory
from threading import Thread
import unittest
import zipfile

ROOT = Path(__file__).resolve().parents[1]
CLI = Path(os.environ.get('NODEDIR_CLI_DLL', ROOT / 'src/NodeDir.Cli/bin/Debug/net10.0/NodeDir.Cli.dll'))
CLI_COMMAND = [os.environ['NODEDIR_CLI_EXE']] if 'NODEDIR_CLI_EXE' in os.environ else ['dotnet', str(CLI)]
DOCUMENT = {'version': 4, 'subnetExport': False, 'options': {}, 'graph': {'nodes': [], 'links': []}}


class McpTests(unittest.TestCase):
    def setUp(self):
        temp = TemporaryDirectory(prefix='nodedir-mcp-')
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.workspace = self.root / 'workspace folder'
        self.workspace.mkdir()

    def cli(self, *args, input=None, cwd=None):
        return subprocess.run([*CLI_COMMAND, *args], cwd=cwd or self.workspace,
                              capture_output=True, encoding='utf-8', input=input, timeout=10)

    def start(self, explicit=True):
        args = ['--workspace', str(self.workspace)] if explicit else []
        proc = subprocess.Popen([*CLI_COMMAND, 'mcp', 'start', *args],
                                cwd=self.root if explicit else self.workspace,
                                stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                                encoding='utf-8')
        self.proc = proc
        self.addCleanup(self.close, proc)
        self.lines = Queue()
        Thread(target=self.collect, args=(proc, self.lines), daemon=True).start()
        self.sequence = 0
        reply = self.rpc('initialize', {'protocolVersion': '2025-11-25', 'capabilities': {},
                                        'clientInfo': {'name': 'NodeDir integration', 'version': '1'}})
        self.assertEqual('nodedir', reply['serverInfo']['name'])
        self.assertIn('tools', reply['capabilities'])
        self.send('notifications/initialized')
        return proc

    @staticmethod
    def collect(proc, lines):
        for line in proc.stdout:
            lines.put(line)
        lines.put(None)

    def close(self, proc):
        try:
            if proc.poll() is None:
                proc.stdin.close()
                try:
                    proc.wait(timeout=7)
                except subprocess.TimeoutExpired:
                    proc.kill()  # Test teardown only; the CLI never kills the server.
                    proc.wait(timeout=5)
        finally:
            for stream in (proc.stdin, proc.stdout, proc.stderr):
                stream.close()

    def send(self, method, params=None, request_id=None):
        request = {'jsonrpc': '2.0', 'method': method}
        if params is not None:
            request['params'] = params
        if request_id is not None:
            request['id'] = request_id
        assert self.proc.stdin is not None
        self.proc.stdin.write(json.dumps(request) + '\n')
        self.proc.stdin.flush()

    def rpc(self, method, params=None):
        self.sequence += 1
        self.send(method, params, self.sequence)
        line = self.lines.get(timeout=10)
        if line is None:
            assert self.proc.stderr is not None
            self.fail(f'MCP session closed before replying: {self.proc.stderr.read()}')
        reply = json.loads(line)
        self.assertEqual('2.0', reply['jsonrpc'])
        self.assertEqual(self.sequence, reply['id'])
        self.assertNotIn('error', reply, reply)
        return reply['result']

    def call(self, name, *, error=False, **arguments):
        reply = self.rpc('tools/call', {'name': name, 'arguments': arguments})
        self.assertEqual(error, reply.get('isError', False), reply)
        if error:
            return reply
        return reply['structuredContent']

    def test_real_stdio_discovery(self):
        proc = self.start(explicit=False)
        tools = {tool['name']: tool for tool in self.rpc('tools/list')['tools']}
        self.assertEqual({'list_nodes', 'describe_node', 'describe_project_format', 'list_examples', 'get_example',
                          'read_project', 'validate_project', 'write_project'}, tools.keys())
        for name in ('describe_node', 'describe_project_format', 'list_examples', 'get_example'):
            self.assertTrue(tools[name]['annotations']['readOnlyHint'])
            self.assertFalse(tools[name]['annotations']['openWorldHint'])
        self.assertEqual(['kind'], tools['describe_node']['inputSchema']['required'])
        nodes = {item['kind']: item for item in self.call('list_nodes')['nodes']}
        self.assertTrue(nodes['copy']['settings'])
        self.assertTrue(nodes['copy']['inputs'])
        self.assertTrue(nodes['copy']['outputs'])
        proc.stdin.close()
        self.assertEqual(0, proc.wait(timeout=7), proc.stderr.read())
        self.assertIsNone(self.lines.get(timeout=2), 'stdout contained non-protocol output')

    def test_catalog_can_query_one_exact_kind(self):
        self.start()
        all_nodes = self.call('list_nodes')['nodes']
        expected = [node for node in all_nodes if node['kind'] == 'build-string']
        self.assertEqual(1, len(expected))
        self.assertEqual(expected, self.call('list_nodes', kind='build-string')['nodes'])
        self.call('list_nodes', kind='not-a-node', error=True)

    def test_catalog_explains_why_subnet_is_not_a_registry_entry(self):
        self.start()
        tool = next(tool for tool in self.rpc('tools/list')['tools'] if tool['name'] == 'list_nodes')
        for fragment in ('registry', 'subnet', 'network'):
            self.assertIn(fragment, tool['description'])
        result = self.call('list_nodes', kind='subnet', error=True)
        message = '\n'.join(item['text'] for item in result['content'])
        self.assertIn('network', message)

    def test_detail_covers_every_catalog_kind_and_subnet(self):
        self.start()
        nodes = {node['kind']: node for node in self.call('list_nodes')['nodes']}
        self.assertNotIn('subnet', nodes)
        for kind in [*nodes, 'subnet']:
            with self.subTest(kind=kind):
                node = nodes.get(kind, {})
                detail = self.call('describe_node', kind=kind)
                self.assertEqual(kind, detail['kind'])
                for key in ('behavior', 'example'):
                    self.assertTrue(detail[key].strip())
                for key in ('hasEffects', 'inputs', 'outputs'):
                    if key in node:
                        self.assertEqual(node[key], detail[key])
                for summary, setting in zip(node.get('settings', []), detail['settings'], strict=True):
                    self.assertEqual(summary['id'], setting['id'])
                    self.assertEqual(summary['type'], setting['type'])
                    self.assertEqual(not summary['optional'], setting['required'])
                    self.assertEqual(summary['defaultValue'], setting['defaultValue'])
                    self.assertEqual(summary['choices'], setting['choices'])
        self.call('describe_node', kind='Build-String', error=True)
        dynamic = self.call('describe_node', kind='build-string')['dynamicInputs']
        self.assertEqual('buildStringInputOrder', dynamic['orderField'])
        self.assertEqual('input-a', dynamic['operand']['id'])
        self.assertTrue(dynamic['operand']['required'] and dynamic['operand']['connectable'])
        self.assertEqual('input-a-type', dynamic['typeSelector']['id'])
        self.assertTrue(dynamic['typeSelector']['required'])
        self.assertFalse(dynamic['typeSelector']['connectable'])
        self.assertEqual(['String', 'Number', 'Boolean'], dynamic['typeSelector']['choiceValues'])
        boundary = self.call('describe_node', kind='input')['boundary']
        number_shape = next(option['shape'] for option in boundary['variants'] if option['type'] == 'Number')
        self.assertEqual('Number', number_shape['outputs'][0]['type'])
        branches = self.call('describe_node', kind='branch')['selectorVariants']
        groups = next(option for option in branches if option['settingId'] == 'type' and option['value'] == 'File Groups')
        self.assertEqual({'FileGroups'}, {port['type'] for port in groups['shape']['outputs']})
        severity = next(field for field in self.call('describe_node', kind='throw-message')['settings']
                        if field['id'] == 'severity')
        self.assertEqual(['Message', 'Warning', 'Error'], severity['choices'])
        self.assertEqual(['0', '1', '2'], severity['choiceValues'])

    def test_project_format_is_discoverable_and_uses_saved_wire_ids(self):
        self.start()
        spec = self.call('describe_project_format')
        self.assertEqual(4, spec['version'])
        self.assertEqual({'version', 'subnetExport', 'options', 'graph'}, set(spec['documentFields']))
        self.assertEqual(['nodes', 'links'], spec['graphFields'])
        self.assertEqual(['kind', 'parameters'], spec['nodeFields'])
        self.assertEqual({'from', 'to', 'source', 'target'}, set(spec['linkFields']))
        self.assertEqual(0, spec['nodeIndexBase'])
        self.assertEqual('port', spec['internalBoundaryPortId'])
        self.assertIn('loopId', spec['loops'])
        self.assertIn('port.parameter', spec['subnets'])

    def test_saved_authoring_examples_round_trip_and_run(self):
        self.start()
        examples = self.call('list_examples')['examples']
        expected_results = {'input': ('Result', '42'), 'build-string': ('Result', 'Hello Ada: 42'),
                            'subnet': ('Result', 'Hello, Ada')}
        self.assertLessEqual({'node:' + kind for kind in expected_results}, {entry['id'] for entry in examples})
        self.assertFalse(list(self.workspace.iterdir()))
        forbidden = self.workspace / 'outside.ndir'
        forbidden.write_text(json.dumps(DOCUMENT), encoding='utf-8')
        for unknown in ('outside.ndir', '../outside.ndir', 'Build-String', 'typed-ports',
                        'counted-loop', 'build-string', 'promoted-subnet'):
            self.call('get_example', id=unknown, error=True)
        for name, (label, expected) in expected_results.items():
            with self.subTest(example=name):
                path = f'{name}.ndir'
                example_id = 'node:' + name
                reply = self.call('get_example', id=example_id)
                entry = next(entry for entry in examples if entry['id'] == example_id)
                self.assertEqual(entry, reply['example'])
                self.assertNotIn('json', entry)
                example = reply['json']
                self.assertFalse((self.workspace / path).exists())
                self.assertTrue(self.call('validate_project', json=example)['valid'])
                created = self.call('write_project', path=path, json=example)
                read = self.call('read_project', path=path)
                self.assertEqual(created['revision'], read['revision'])
                self.assertEqual(json.loads(example), json.loads(read['json']))
                result = self.cli('run', path)
                self.assertEqual(0, result.returncode, result.stdout + result.stderr)
                self.assertRegex(result.stdout, rf'(?m)^Output: {re.escape(label)} \(node \d+\): {re.escape(expected)}$')

    def test_counted_loop_example_runs_with_promoted_repeat_count(self):
        self.start()
        kind = 'for-loop-in'
        example = self.call('get_example', id='node:' + kind)['json']
        self.assertTrue(self.call('validate_project', json=example)['valid'])
        path = 'counted-loop.ndir'
        created = self.call('write_project', path=path, json=example)
        saved = self.workspace / path
        self.assertEqual(created['revision'], hashlib.sha256(saved.read_bytes()).hexdigest().upper())
        document = json.loads(saved.read_text(encoding='utf-8-sig'))
        self.assertEqual(json.loads(example), document)
        self.assertTrue(document['subnetExport'])
        subnet, = document['graph']['nodes']
        self.assertEqual('subnet', subnet['kind'])
        self.assertEqual('3', subnet['parameters']['repeat-count'])
        network = subnet['network']
        (source, repeat_count), = [(i, node) for i, node in enumerate(network['nodes'])
                                  if node['kind'] == 'input' and node['port']['id'] == 'repeat-count']
        self.assertEqual({'id': 'repeat-count', 'label': 'Repeat Count', 'type': 'Number', 'defaultValue': '3'},
                         repeat_count['port']['parameter'])
        target, = [i for i, node in enumerate(network['nodes']) if node['kind'] == kind]
        self.assertIn({'from': source, 'to': target, 'source': 'port', 'target': 'iterations'}, network['links'])

        behavior = self.call('describe_node', kind=kind)['behavior']
        self.assertIn('scalar nonnegative integer', behavior)
        self.assertIn('fallback when unwired', behavior)
        for args, trips, trace in [((), 3, '012'), (('--param', 'repeat-count=5'), 5, '01234'),
                                   (('--param', 'repeat-count=0'), 0, None)]:
            with self.subTest(trips=trips):
                result = self.cli('run', str(saved), *args, cwd=self.root)
                self.assertEqual(0, result.returncode, result.stdout + result.stderr)
                self.assertRegex(result.stdout,
                                 rf'(?m) / For Loop Out \(node \d+\): {trips} succeeded, 0 failed, 0 skipped\.$')
                if trace is not None:
                    self.assertRegex(result.stdout, rf'(?m)^Output: Index Trace \(node \d+\.\d+\): {trace}$')
                else:
                    self.assertNotIn('Output: Index Trace', result.stdout)
        self.assertEqual(created['revision'], hashlib.sha256(saved.read_bytes()).hexdigest().upper())

    def test_example_inventory_is_exhaustive_and_every_document_is_structurally_valid(self):
        self.start()
        kinds = [item['kind'] for item in self.call('list_nodes')['nodes']] + ['subnet']
        sources = {}
        for path in (ROOT / 'src/NodeDir.Core/Templates').rglob('*.ndir'):
            wrapper, = json.loads(path.read_text(encoding='utf-8-sig'))['graph']['nodes']
            key = 'template:' + wrapper['templateId']
            self.assertNotIn(key, sources)
            sources[key] = wrapper
        examples = self.call('list_examples')['examples']
        expected = [*('node:' + kind for kind in kinds), *sources]
        self.assertCountEqual(expected, [entry['id'] for entry in examples])
        self.assertCountEqual(sources, [entry['id'] for entry in self.call('list_examples', category='template')['examples']])
        self.assertEqual(['node:copy'], [entry['id'] for entry in self.call('list_examples', kind='copy')['examples']])
        self.assertEqual(['template:move'], [entry['id'] for entry in self.call('list_examples', kind='template:move')['examples']])
        self.assertEqual([], self.call('list_examples', kind='template:move', category='node')['examples'])
        self.call('list_examples', category='Template', error=True)
        self.call('describe_node', kind='template:MOVE', error=True)

        def all_nodes(graph):
            for node in graph['nodes']:
                yield node
                if 'network' in node:
                    yield from all_nodes(node['network'])

        for entry in examples:
            example_id = entry['id']
            with self.subTest(example=example_id):
                reply = self.call('get_example', id=example_id)
                self.assertEqual(entry, reply['example'])
                self.assertTrue(entry['description'].strip())
                doc = json.loads(reply['json'])
                self.assertEqual(4, doc['version'])
                self.assertTrue(self.call('validate_project', json=reply['json'])['valid'])
                nodes = list(all_nodes(doc['graph']))
                if example_id.startswith('node:'):
                    kind = example_id.removeprefix('node:')
                    self.assertIn(kind, [node['kind'] for node in nodes])
                    self.assertIn(example_id, self.call('describe_node', kind=kind)['projectExamples'])
                elif example_id in sources:
                    original = sources[example_id]
                    wrapper, = [node for node in nodes if node.get('templateId') == original['templateId']]
                    self.assertEqual('subnet', wrapper['kind'])
                    self.assertEqual(original['network'], wrapper['network'])
                    self.assertEqual(original['parameters'].keys(), wrapper['parameters'].keys())
                    self.assertGreater(len(doc['graph']['nodes']), 1)
                    spec = self.call('describe_node', kind=example_id)
                    self.assertEqual('subnet', spec['savedKind'])
                    self.assertEqual(original['templateId'], spec['templateId'])
                    self.assertEqual([example_id], spec['projectExamples'])
                    for key in ('setup', 'expectedOutput', 'warnings', 'composition'):
                        self.assertTrue(reply['usage'][key])
                    self.assertEqual(reply['usage']['composition'], spec['usage']['composition'])
        self.assertEqual([], list(self.workspace.iterdir()))

    def test_template_examples_use_the_fixture_only_on_explicit_run(self):
        self.start()
        fixture = self.workspace / 'fixture'
        for name in ('in', 'work', 'out'):
            (fixture / name).mkdir(parents=True)
        original = fixture / 'in/note.txt'
        original.write_bytes(b'sample handoff')
        (fixture / 'todo.txt').write_bytes(b'Pending')
        (fixture / 'done.txt').write_bytes(b'READY')

        for name in ('filter-by-text', 'prepare-handoff', 'move'):
            reply = self.call('get_example', id='template:' + name)
            path = name + '.ndir'
            self.call('write_project', path=path, json=reply['json'])
            self.assertEqual(json.loads(reply['json']), json.loads(self.call('read_project', path=path)['json']))
        self.assertEqual(b'sample handoff', original.read_bytes())
        self.assertEqual([], list((fixture / 'out').iterdir()))

        filtered = self.cli('run', 'filter-by-text.ndir')
        self.assertEqual(0, filtered.returncode, filtered.stdout + filtered.stderr)
        self.assertRegex(filtered.stdout, r'(?m)^Output: Matched \(node \d+\): 1 file\b')
        self.assertRegex(filtered.stdout, r'(?m)^Output: Unmatched \(node \d+\): 1 file\b')
        self.assertIn('done.txt', filtered.stdout)
        self.assertIn('todo.txt', filtered.stdout)
        self.assertEqual(b'READY', (fixture / 'done.txt').read_bytes())
        self.assertEqual(b'Pending', (fixture / 'todo.txt').read_bytes())

        handoff = self.cli('run', 'prepare-handoff.ndir')
        self.assertEqual(0, handoff.returncode, handoff.stdout + handoff.stderr)
        with zipfile.ZipFile(fixture / 'out/handoff.zip') as archive:
            self.assertCountEqual(['note.txt', 'manifest.json'], archive.namelist())
            self.assertEqual(b'sample handoff', archive.read('note.txt'))
            self.assertEqual(['note.txt'], json.loads(archive.read('manifest.json')))
        self.assertEqual(b'sample handoff', original.read_bytes())

        moved = self.cli('run', 'move.ndir')
        self.assertEqual(0, moved.returncode, moved.stdout + moved.stderr)
        self.assertFalse(original.exists())
        self.assertEqual(b'sample handoff', (fixture / 'out/note.txt').read_bytes())

    def test_registry_copy_example_runs_as_documented(self):
        self.start()
        source = self.workspace / 'example-data/note.txt'
        destination = source.parent / 'copies/note.txt'
        source.parent.mkdir()
        source.write_bytes(b'copy fixture')
        example = self.call('get_example', id='node:copy')
        self.call('write_project', path='copy.ndir', json=example['json'])
        self.assertFalse(destination.parent.exists())

        result = self.cli('run', 'copy.ndir')
        self.assertEqual(0, result.returncode, result.stdout + result.stderr)
        self.assertEqual(b'copy fixture', destination.read_bytes())
        self.assertEqual(b'copy fixture', source.read_bytes())

    def test_invalid_graph_diagnostics_locate_the_bad_field_or_port(self):
        self.start()
        source = {'kind': 'input', 'parameters': {}, 'port': {'id': 'count', 'label': 'Count', 'type': 'Number'}}
        target = {'kind': 'output', 'parameters': {}, 'port': {'id': 'result', 'label': 'Result', 'type': 'Number'}}
        wire = {'from': 0, 'to': 1, 'source': 'port', 'target': 'port'}
        nested = {'kind': 'subnet', 'name': 'Child', 'parameters': {},
                  'network': {'nodes': [{**target, 'port': {**target['port'], 'label': ''}}], 'links': []}}
        for nodes, links, fragments in [
            ([source, {**target, 'kind': 'unregistered'}], [], ['nodes[1]', 'unregistered', 'kind']),
            ([{**source, 'parameters': {'set-default': 'yes'}}, target], [], ['nodes[0]', 'input', 'set-default', 'true']),
            ([source, nested], [], ['graph.nodes[1].network.nodes[0]', 'output', 'port.label']),
            ([source, target], [{**wire, 'target': 'missing'}], ['links[0]', 'target', 'nodes[1]', 'output', 'missing']),
            ([source, {**target, 'port': {**target['port'], 'type': 'String'}}], [wire],
             ['links[0]', 'Number', 'String', 'nodes[0]', 'nodes[1]']),
        ]:
            with self.subTest(fragments=fragments):
                raw = json.dumps({**DOCUMENT, 'graph': {'nodes': nodes, 'links': links}})
                result = self.call('validate_project', json=raw, error=True)
                message = '\n'.join(item['text'] for item in result['content'])
                for fragment in fragments:
                    self.assertIn(fragment, message)

    def test_numeric_choice_diagnostic_lists_persisted_values_not_labels(self):
        self.start()
        settings = {'severity': '1', 'message': 'Check severity'}
        node = {'kind': 'throw-message', 'parameters': settings}
        document = {**DOCUMENT, 'graph': {'nodes': [node], 'links': []}}
        raw = json.dumps(document)
        self.assertTrue(self.call('validate_project', json=raw)['valid'])
        accepted = self.cli('project', 'validate', input=raw)
        self.assertEqual(0, accepted.returncode, accepted.stderr)

        settings['severity'] = 'Warning'
        raw = json.dumps(document)
        rejected = self.cli('project', 'validate', input=raw)
        self.assertNotEqual(0, rejected.returncode)
        result = self.call('validate_project', json=raw, error=True)
        for surface, message in [('CLI', rejected.stderr),
                                 ('MCP', '\n'.join(item['text'] for item in result['content']))]:
            with self.subTest(surface=surface):
                self.assertIn("graph.nodes[0] (throw-message): parameters['severity'] must be one of: 0, 1, 2.",
                              message)

    def test_link_requires_each_endpoint_even_when_zero_is_valid(self):
        self.start()
        source = {'kind': 'input', 'parameters': {}, 'port': {'id': 'count', 'label': 'Count', 'type': 'Number'}}
        target = {'kind': 'output', 'parameters': {}, 'port': {'id': 'result', 'label': 'Result', 'type': 'Number'}}
        for missing, nodes, endpoints, location in [
            ('from', [source, target], {'from': 0, 'to': 1}, 'graph.links[0]'),
            ('to', [target, source], {'from': 1, 'to': 0}, 'graph.nodes[0].network.links[0]'),
        ]:
            with self.subTest(missing=missing):
                wire = {**endpoints, 'source': 'port', 'target': 'port'}
                graph = {'nodes': nodes, 'links': [wire]}
                if missing == 'to':
                    graph = {'nodes': [{'kind': 'subnet', 'name': 'Child', 'parameters': {}, 'network': graph}],
                             'links': []}
                doc = {**DOCUMENT, 'graph': graph}
                self.assertTrue(self.call('validate_project', json=json.dumps(doc))['valid'])
                del wire[missing]
                result = self.call('validate_project', json=json.dumps(doc), error=True)
                message = '\n'.join(item['text'] for item in result['content'])
                self.assertIn(location, message)
                self.assertRegex(message, rf"['\"]{missing}['\"]")

    def test_raw_write_removes_utf8_bom_and_returns_new_byte_revision(self):
        self.start()
        path = self.workspace / 'bom.ndir'
        original = BOM_UTF8 + json.dumps(DOCUMENT).encode('utf-8')
        path.write_bytes(original)
        read = self.call('read_project', path=path.name)
        self.assertEqual(hashlib.sha256(original).hexdigest(), read['revision'].lower())
        write = self.call('write_project', path=path.name, json=read['json'], expectedRevision=read['revision'])
        self.assertEqual(original[len(BOM_UTF8):], path.read_bytes())
        self.assertEqual(hashlib.sha256(path.read_bytes()).hexdigest(), write['revision'].lower())
        self.assertNotEqual(read['revision'], write['revision'])

    def test_cli_and_mcp_authoring_cannot_read_or_replace_a_large_legacy_file(self):
        self.start()
        path = self.workspace / 'large.ndir'
        original = json.dumps({**DOCUMENT, 'metadata': 'x' * (16 * 1024 * 1024)}).encode('utf-8')
        path.write_bytes(original)
        revision = hashlib.sha256(original).hexdigest().upper()
        replacement = json.dumps(DOCUMENT)
        message = 'may not exceed 16777216 bytes'

        for args, payload in ((('read', path.name), None),
                              (('write', path.name, '--expected-revision', revision), replacement)):
            result = self.cli('project', *args, input=payload)
            self.assertEqual(1, result.returncode, result.stderr)
            self.assertIn(message, result.stderr)

        for tool, arguments in (('read_project', {'path': path.name}),
                                ('write_project', {'path': path.name, 'json': replacement, 'expectedRevision': revision})):
            result = self.call(tool, error=True, **arguments)
            self.assertIn(message, '\n'.join(item['text'] for item in result['content']))
        self.assertEqual(original, path.read_bytes())

    def test_full_document_edit_and_revision_conflict(self):
        self.start()
        project = self.workspace / 'workflow.ndir'
        source = self.workspace / 'source'
        source.mkdir()
        original_input = source / 'input.txt'
        original_input.write_bytes(b'original input')
        graph = {'nodes': [{'kind': 'goto', 'x': 0, 'y': 0, 'parameters': {'value': './source'}},
                           {'kind': 'copy', 'x': 0, 'y': 0, 'parameters': {'value': './output'}}],
                 'links': [{'from': 0, 'to': 1, 'source': 'files', 'target': 'files'}]}
        payload = json.dumps({**DOCUMENT, 'graph': graph, 'alias': 'sample'})
        project.write_text(payload, encoding='utf-8')
        original = project.read_bytes()
        read = self.call('read_project', path=project.name)
        self.assertEqual(json.loads(payload), json.loads(read['json']))
        self.assertTrue(self.call('validate_project', json=read['json'])['valid'])
        self.call('validate_project', json='{}', error=True)
        self.call('write_project', path=project.name, json='{}', expectedRevision=read['revision'], error=True)
        self.assertEqual(original, project.read_bytes())
        self.call('write_project', path=project.name, json=json.dumps(DOCUMENT), error=True)
        updated = self.call('write_project', path=project.name, json=json.dumps(DOCUMENT),
                            expectedRevision=read['revision'])
        self.assertNotEqual(read['revision'], updated['revision'])
        self.assertEqual('sample', json.loads(project.read_bytes())['alias'])
        self.assertEqual([], json.loads(project.read_bytes())['graph']['nodes'])
        snapshot = project.read_bytes()
        self.call('write_project', path=project.name, json=payload, expectedRevision=read['revision'], error=True)
        self.assertEqual(snapshot, project.read_bytes())
        created = self.call('write_project', path='source/created.ndir', json=json.dumps(DOCUMENT))
        self.assertEqual(created['revision'], self.call('read_project', path='source/created.ndir')['revision'])
        self.assertFalse((self.workspace / 'output').exists())
        self.assertEqual(b'original input', original_input.read_bytes())

    def test_workspace_boundary(self):
        self.start()
        outside = self.root / 'outside.ndir'
        outside.write_text(json.dumps(DOCUMENT), encoding='utf-8')
        original = outside.read_bytes()
        for path in ('../outside.ndir', '../absent.ndir', str(outside), 'sub/../inside.ndir', 'file.txt',
                     'file.ndir:stream', 'NUL.ndir', '//localhost/share/target.ndir'):
            with self.subTest(path=path):
                self.call('read_project', path=path, error=True)
                self.call('write_project', path=path, json=json.dumps(DOCUMENT), error=True)
        if os.name == 'nt':
            junction = self.workspace / 'redirect'
            subprocess.run(['cmd.exe', '/d', '/c', 'mklink', '/J', str(junction), str(self.root)],
                           check=True, capture_output=True, timeout=8)
            try:
                self.call('read_project', path='redirect/outside.ndir', error=True)
                self.call('write_project', path='redirect/absent.ndir', json=json.dumps(DOCUMENT), error=True)
            finally:
                junction.rmdir()
        hardlink = self.workspace / 'linked.ndir'
        os.link(outside, hardlink)
        self.call('read_project', path=hardlink.name, error=True)
        self.assertEqual(original, outside.read_bytes())
        self.assertFalse((self.root / 'absent.ndir').exists())
        self.assertFalse((self.workspace / 'inside.ndir').exists())

    def test_create_edit_and_run_without_desktop(self):
        self.start()
        source = self.workspace / 'source'
        source.mkdir()
        (source / 'entrée.txt').write_bytes(b'NodeDir payload')
        path = 'created.ndir'
        graph = {'nodes': [{'kind': 'goto', 'x': 0, 'y': 0, 'parameters': {'value': './source'}},
                           {'kind': 'copy', 'x': 150, 'y': 0, 'parameters': {'value': './first'}}],
                 'links': [{'from': 0, 'to': 1, 'source': 'files', 'target': 'files'}]}
        created = self.call('write_project', path=path, json=json.dumps({**DOCUMENT, 'graph': graph}))
        read = self.call('read_project', path=path)
        self.assertEqual(created['revision'], read['revision'])
        edited = json.loads(read['json'])
        edited['graph']['nodes'][1]['parameters']['value'] = './second'
        self.call('write_project', path=path, json=json.dumps(edited), expectedRevision=read['revision'])
        self.assertFalse((self.workspace / 'second').exists())
        run = self.cli('run', path)
        self.assertEqual(0, run.returncode, run.stderr)
        self.assertEqual(b'NodeDir payload', (self.workspace / 'second' / 'entrée.txt').read_bytes())
        self.assertEqual(b'NodeDir payload', (source / 'entrée.txt').read_bytes())
        self.assertFalse((self.workspace / 'first').exists())

    def test_workspace_scoped_lifecycle_reloads_without_reconnecting(self):
        proc = self.start()
        options = ['--workspace', str(self.workspace)]
        status = self.cli('mcp', 'status', *options, cwd=self.root)
        self.assertEqual(0, status.returncode, status.stderr)
        self.assertIn(str(proc.pid), status.stdout)
        self.assertNotEqual(0, self.cli('mcp', 'stop', cwd=self.root).returncode)
        duplicate = self.cli('mcp', 'start', *options)
        self.assertNotEqual(0, duplicate.returncode)
        self.assertEqual('', duplicate.stdout)
        project = self.workspace / 'workflow.ndir'
        project.write_text(json.dumps(DOCUMENT), encoding='utf-8')
        prior = self.call('read_project', path=project.name)['revision']
        project.write_text(json.dumps({**DOCUMENT, 'options': {'editedOutside': True}}), encoding='utf-8')
        reload = self.cli('mcp', 'reload', *options, cwd=self.root)
        self.assertEqual(0, reload.returncode, reload.stderr)
        self.assertIn(str(proc.pid), reload.stdout)
        self.assertNotEqual(prior, self.call('read_project', path=project.name)['revision'])
        removed = self.workspace.rename(self.root / 'temporarily removed')
        try:
            self.workspace.write_text('Not a directory', encoding='utf-8')
            missing = self.cli('mcp', 'reload', *options, cwd=self.root)
            self.assertNotEqual(0, missing.returncode)
            self.assertIn('could not revalidate', missing.stderr)
            invalid_start = self.cli('mcp', 'start', *options, cwd=self.root)
            self.assertNotEqual(0, invalid_start.returncode)
            reason = invalid_start.stderr.removeprefix('mcp start: ').strip()
            self.assertTrue(reason, invalid_start)
            self.assertIn(reason, missing.stderr)
            self.assertEqual('', missing.stdout)
            self.assertTrue(self.call('list_nodes')['nodes'])
            self.assertIsNone(proc.poll())
        finally:
            self.workspace.unlink(missing_ok=True)
            removed.rename(self.workspace)
        restored = self.cli('mcp', 'reload', *options, cwd=self.root)
        self.assertEqual(0, restored.returncode, restored.stderr)
        self.assertTrue(self.call('read_project', path=project.name)['revision'])
        stop = self.cli('mcp', 'stop', *options, cwd=self.root)
        self.assertEqual(0, stop.returncode, stop.stderr)
        self.assertIn(str(proc.pid), stop.stdout)
        self.assertEqual(0, proc.wait(timeout=7), proc.stderr.read())
        self.assertNotEqual(0, self.cli('mcp', 'status', *options).returncode)

    def test_direct_project_commands_share_document_contract(self):
        raw = json.dumps(DOCUMENT)
        validate = self.cli('project', 'validate', input=raw)
        self.assertEqual(0, validate.returncode, validate.stderr)
        create = self.cli('project', 'write', 'sample.ndir', input=raw)
        self.assertEqual(0, create.returncode, create.stderr)
        read = self.cli('project', 'read', 'sample.ndir')
        self.assertEqual(0, read.returncode, read.stderr)
        document = json.loads(read.stdout)
        self.assertEqual(DOCUMENT, json.loads(document['json']))
        self.assertEqual(json.loads(create.stdout)['revision'], document['revision'])
        stale = self.cli('project', 'write', 'sample.ndir', '--expected-revision', 'stale', input=raw)
        self.assertNotEqual(0, stale.returncode)


if __name__ == '__main__':
    unittest.main()
