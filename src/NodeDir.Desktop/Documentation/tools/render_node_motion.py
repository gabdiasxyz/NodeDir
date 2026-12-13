"""Generate the illustrated fixture GIFs with Python 3.10+, Pillow and .NET SDK.

    python -m pip install 'Pillow>=10.1'
    python src/NodeDir.Desktop/Documentation/tools/render_node_motion.py [copy ...]

No workflow is evaluated. Storyboards summarize the bundled examples;
[[kind.parameter]] interpolates saved settings directly from the fixture.
"""
import argparse
from functools import lru_cache
import json
import os
from pathlib import Path
import re
import subprocess
from tempfile import TemporaryDirectory
from xml.sax.saxutils import escape

from PIL import Image, ImageColor, ImageDraw, ImageFont

ROOT = Path(__file__).resolve().parents[4]
EXAMPLES = ROOT / 'src/NodeDir.Cli/examples-mcp/nodes.json'
GROUP_EXAMPLE = ROOT / 'src/NodeDir.Cli/examples-mcp/for-each-group.ndir'
OUTPUT = ROOT / 'src/NodeDir.Desktop/Documentation/site/motion'
WIDTH, PANEL = 860, 383
BG, CANVAS, SURFACE = '#161616', '#121212', '#1c1c1c'
LINE, TEXT, MUTED = '#454545', '#f0f0f0', '#b4b4b4'

# Metadata only: use the same inferred wire types and node names as Core.
# Never evaluate a node or launch the workflow runner.
METADATA = r'''
using System.Text.Json;
using System.Text.Json.Serialization;
using NodeDir.Core;
var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
options.Converters.Add(new JsonStringEnumConverter());
using var document = JsonDocument.Parse(File.ReadAllText(args[0]));
var maps = document.RootElement.EnumerateObject().ToDictionary(e => e.Name, e =>
    Describe(e.Value.GetProperty("document").GetProperty("graph").Deserialize<GraphData>(options)!));
using var group = JsonDocument.Parse(File.ReadAllText(args[2]));
maps.Add("for-each-group", Describe(group.RootElement.GetProperty("graph").Deserialize<GraphData>(options)!));
File.WriteAllText(args[1], JsonSerializer.Serialize(maps, options));
object Describe(GraphData graph)
{
    var types = GraphPorts.ResolveInferredTypes(graph);
    return graph.Nodes.Select((node, index) => {
        var type = types.GetValueOrDefault(index, PortType.String);
        var definition = GraphPorts.Describe(node);
        return new {
            title = definition.Name,
            inputs = GraphPorts.Inputs(node, type).ToDictionary(p => p.Id, Port),
            outputs = GraphPorts.Outputs(node, type).ToDictionary(p => p.Id, Port),
            settings = definition.Parameters.ToDictionary(p => p.Id, p => new { p.Label, p.Type, p.Choices }),
            child = node.Network is { } child ? Describe(child) : null
        };
    }).ToArray();
}
object Port(GraphPort port) => new { port.Label, port.Type };
'''


def metadata():
    core = ROOT/'src/NodeDir.Core/NodeDir.Core.csproj'
    framework = re.findall(r'<TargetFramework>([^<]+)', core.read_text(encoding='utf-8'))[0]
    with TemporaryDirectory(prefix='nodedir-motion-') as directory:
        tmp = Path(directory)
        project = tmp/'MotionMetadata.csproj'
        project.write_text(f'''<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>
          <TargetFramework>{framework}</TargetFramework><OutputType>Exe</OutputType>
          <ImplicitUsings>enable</ImplicitUsings></PropertyGroup><ItemGroup>
          <ProjectReference Include="{escape(core.as_posix())}" />
          </ItemGroup></Project>''', encoding='utf-8')
        (tmp/'Program.cs').write_text(METADATA, encoding='utf-8')
        result = tmp/'ports.json'
        subprocess.run(['dotnet', 'run', '--project', str(project), '--artifacts-path', str(tmp/'artifacts'),
                        '--', str(EXAMPLES), str(result), str(GROUP_EXAMPLE)], check=True)
        return json.loads(result.read_text(encoding='utf-8'))

# id | palette key | input rows | operation mark | expected rows
# Each semicolon starts a new row. Use the matching fixture's document and
# description, not the separate general-purpose prose example field.
STORIES = r'''
abs|Number|Number: [[input.default-value]]|ABS(−3.5)|Number: 3.5
add|Number|Left: [[input.default-value]];Right: [[add.right]]|+|Number: 12
aggregate|Number|low.json / Qty: 3;high.json / Qty: 7|AVERAGE: (3 + 7) / 2|Number: 5
and|Boolean|Left: [[input.default-value]];Right: [[and.right]]|true AND false|Boolean: false
any-true|Boolean|low.json / 3 ≥ 5: false;high.json / 7 ≥ 5: true|ANY TRUE|Boolean: true
attribute-to-value|Number|Index 0 / low.json: 3;Index 1 / high.json: 7|SELECT INDEX [[attribute-to-value.index]]|Number: 7
branch|Files|[[select-files.value]];Keep Files: [[input.default-value]]|TRUE ARM|Kept Files: note.txt;Alternate Files: inactive
build-path|String|Base: [[build-path.base]];Name: [[input.default-value]]|JOIN + MAKE ABSOLUTE|<project>/example-data/;↳ reports/daily.txt
build-string|String|InputC: "[[build-string.input-c]]";InputA: [[input.default-value]];[[build-string.value]]|SUBSTITUTE C · EVALUATE A + 1|String: "Hello Ada: 42"
check-application|Boolean|example-data/[[build-path.relative]]|CHECK PATH · NO LAUNCH|Present: true;Absent: false + warning
compare|Boolean|InputA: [[input.default-value]];InputB: [[compare.right]]|[[compare.condition]]|Boolean: true
compare-folders|Files|left/notes.txt;left/sub/shared.txt;right/extra.txt;right/sub/shared.txt|MATCH BY RELATIVE PATH|Left only: notes.txt;Right only: extra.txt;Shared left: sub/shared.txt;Shared right: sub/shared.txt
concat|String|Left: "[[input.default-value]]";Right: "[[concat.right]]"|LEFT + RIGHT|String: "Hello, Ada!"
contains|Boolean|"[[input.default-value]]";Find: "[[contains.search]]"|SUBSTRING?|Boolean: true
convert|Number|[[convert.input-type]]: "[[input.default-value]]"|[[convert.input-type]] → [[convert.output-type]]|[[convert.output-type]]: 42
copy|Files|[[select-files.value]];Destination: [[copy.value]]|COPY · NO OVERWRITE|copies/note.txt — new copy;note.txt — original kept
count-files|Number|note.txt;second.txt|COUNT FILES|Number: 2
create-folder|Files|[[build-path.base]]/[[build-path.relative]]/;Folder absent|CREATE ON RUN|example-data/reports/;Full path returned
 default-attribute|Number|note.txt / Priority: 0;second.txt / Priority: missing|FILL MISSING WITH [[default-attribute.value]]|note.txt / Priority: 0;second.txt / Priority: 5
 distinct-files|Files|01  note.txt;02  second.txt;03  note.txt|KEEP FIRST OCCURRENCE|01  note.txt;02  second.txt
 divide|Number|Left: [[input.default-value]];Right: [[divide.right]]|÷|Number: 3.75
 edit-json|String|settings.json;{"scope":{"enabled":false}}|[[edit-json.field]] := [[edit-json.value]]|{"scope":{"enabled":true}};Returned as text, not saved
 ends-with|Boolean|Name: "[[input.default-value]]";Suffix: "[[ends-with.search]]"|ENDS WITH?|Boolean: true
 extract-json-field|Number|settings.json;{"items":[{"quantity":3}]}|READ [[extract-json-field.field]]|settings.json / Qty: 3
 file-set-operations|Files|A: note.txt, second.txt;B: second.txt, extra.txt|A ∩ B|Shared Files: second.txt
 filter-by-extension|Files|note.txt;photo.jpg|EXTENSION = [[filter-by-extension.value]]|note.txt
 flatten-groups|FileGroups|Group: [[group.value]];Members: note.txt, second.txt|FILE GROUP → FILES|note.txt;second.txt
 floor|Number|Number: [[input.default-value]]|⌊−2.7⌋|Number: −3
 for-each-in|Files|Selection: [note.txt, second.txt]|ONE FILE PER TRIP|Trip 0 / Item: note.txt;Trip 1 / Item: second.txt
 for-each-metadata|String|Trip 0 / note.txt;Trip 1 / second.txt|CURRENT ITEM BASENAME|Index 0 / Name: note.txt;Index 1 / Name: second.txt
 for-each-out|Files|Trip 0 / annotated note.txt;Trip 1 / annotated second.txt|COLLECT IN INPUT ORDER|note.txt / ItemName: note.txt;second.txt / ItemName: second.txt
 for-each-group|FileGroups|[[group.value]];├ note.txt;└ second.txt|COLLECT · 1 ITERATION|Packets: Packet;├ note.txt;└ second.txt
 for-loop-in|Number|Counted Loop / Repeat Count: [[subnet.repeat-count]];Unwired fallback: [[for-loop-in.iterations]]|PROMOTED REPEAT COUNT → ITERATIONS|Trips: 0, 1, 2;Index Trace: "012"
 for-loop-metadata|Number|Iterations: [[for-loop-in.iterations]]|ZERO-BASED INDEX|Trip 1 / Index: 0;Trip 2 / Index: 1;Trip 3 / Index: 2
 for-loop-out|String|Trip 0 / result: "0";Trip 1 / result: "01";Trip 2 / result: "012"|RETURN LAST SUCCESS|Index Trace: "012"
 format-string|String|"[[input.default-value]]"|EXTRACT DIGIT RUNS|String: "007 3 14"
 goto|Files|[[input.default-value]]/;├ top-level file;└ subfolder/…|DIRECT FILES ONLY|top-level file
 group|FileGroups|note.txt;second.txt|GROUP AS [[group.value]]|Packet;├ note.txt;└ second.txt
 group-by-attribute|FileGroups|low.json / Qty: 3;high.json / Qty: 7|GROUP BY [[group-by-attribute.attribute]]|Qty_0: low.json;Qty_1: high.json
 group-set-operations|FileGroups|Packet: note.txt;packet: second.txt|APPEND BY GROUP NAME|Packet;├ note.txt;└ second.txt
 has-attribute|Boolean|note.txt / Reviewed: false;second.txt / Reviewed: missing|HAS [[has-attribute.attribute]]?|note.txt: true;second.txt: false
 hash-files|String|[[select-files.value]];Bytes: abc (no newline)|SHA-256 → ATTRIBUTE HASH|BA7816BF8F01CFEA414140DE5DAE2223;B00361A396177A9CB410FF61F20015AD
 input|Number|Count default: [[input.default-value]];Type: Number|EMIT SAVED DEFAULT|Number: 42
 is-bool|Boolean|Boolean: [[input.default-value]]|TYPE = BOOLEAN?|Boolean: true
 is-number|Boolean|Number: [[input.default-value]]|TYPE = NUMBER?|Boolean: true
 is-string|Boolean|String: "[[input.default-value]]"|TYPE = STRING?|Boolean: true
 join-by-attribute|Files|Left codes: X, Y, Z;Right codes: X, Z, Z|JOIN ON [[join-by-attribute.left-attribute]]|X / left-match.json → right-match.json;Y / left-missing.json: unmatched;Z / left-many.json: ambiguous
 max|Number|Left: [[variable.value]];Right: [[max.right]]|MAX(−3.5, −8)|Number: −3.5
 min|Number|Left: [[variable.value]];Right: [[min.right]]|MIN(80, 50)|Number: 50
 modulo|Number|Left: [[variable.value]];Right: [[modulo.right]]|%|Number: −1
 multiply|Number|Left: [[variable.value]];Right: [[multiply.right]]|×|Number: 10
 not|Boolean|Boolean: [[variable.value]]|NOT true|Boolean: false
 null|Number|Number: [[variable.value]]|PASS THROUGH|Number: 12 (unchanged)
 on-failure|IterationFailures|bad.txt / index 0: 12 ÷ 0;good.txt / index 1: 12 ÷ 1|RECOVER FAILED ORIGINAL|Failed: bad.txt;Failure Count: 1;Successful: good.txt
 open-with|Files|[[select-files.value]];Application: Windows Notepad|HAND OFF ON APPROVED RUN|Handed off: hello.txt;Preview: no launch
 or|Boolean|Left: [[variable.value]];Right: [[variable#2.value]]|false OR true|Boolean: true
 output|Number|Number from Variable: [[variable.value]]|EXPOSE AS TOTAL|Total: 42
 placeholder-visibility|Files|Watch Preview / sample TEXT.txt;Visible: [[placeholder-visibility.value]]|HIDE SAMPLE ROW|Display: sample hidden;Selection: sample retained
 read-attribute|Number|[[select-files.value]] / Score: [[set-attribute.value]]|READ [[read-attribute.attribute]]|notes.txt / Number: 12
 read-property|Number|[[select-files.value]];Bytes: abc|READ [[read-property.value]]|report.txt / Bytes: 3
 read-text|String|[[select-files.value]];UTF-8: Status: Ready|DECODE AS TEXT|notes.txt / Text: "Status: Ready"
 regex|String|"[[variable.value]]";[[regex.pattern]]|CAPTURE [[regex.group]]|String: "042"
 regex-match|Boolean|"[[variable.value]]";[[regex-match.pattern]]|REGEX MATCH?|Boolean: true
 regex-replace|String|"[[variable.value]]";[[regex-replace.pattern]]|REPLACE WITH [[regex-replace.replacement]]|String: "12:cat 34:dog"
 remove|Files|[[select-files.value]]|DELETE ON RUN|throwaway.txt — removed;Related Copies: empty
 remove-attribute|Number|[[select-files.value]] / Score: [[set-attribute.value]]|REMOVE [[remove-attribute.attribute]]|notes.txt / Score: missing;File retained
 rename|Files|draft-01.txt;notes.txt;[[rename.value]]|RENAME TO [[rename.replacement]]|final-01.txt — renamed;notes.txt — unchanged
 rename-attribute|Number|[[select-files.value]];Size: Number from System.Size|Size → [[rename-attribute.attribute]]|Bytes: same Number;File unchanged
 rename-group|FileGroups|[[group.value]];└ a.txt|RENAME GROUP ONLY|[[rename-group.new-name]];└ a.txt
 replace-match|String|"[[variable.value]]"|"[[replace-match.find]]" → "[[replace-match.replacement]]" · EXACT CASE|String: "Draft ready ready"
 replace-text|String|[[select-files.value]] / UTF-8: Draft;Incoming Text attribute: Final|WRITE TEXT ON RUN|notes.txt / UTF-8: Final
 run-queue|Number|Saved first: late/report.txt / 10;Saved second: early/report.txt / 0|ORDER 0 BEFORE 10|out/report.txt ← early/report.txt;late/report.txt: collision
 run-tool|Files|[[select-files.value]] / ASCII: Hello;Tool: findstr.exe;Shell: [[run-tool.use-shell]]|SEARCH ON APPROVED RUN|Success: original hello.txt;Preview: no launch
 select-files|Files|[[select-files.value]]|KEEP ORDER AND DUPLICATES|01  b.txt;02  a.txt;03  b.txt
 select-group|FileGroups|Review: a.txt, b.txt;Name: "[[select-group.value]]"|MATCH NAME IGNORING CASE|a.txt;b.txt
 select-range|Files|0: a.txt    1: b.txt;2: c.txt    3: d.txt;4: e.txt|[[select-range.value]]…[[select-range.end]] INCLUSIVE · STRIDE [[select-range.interval]]|1: b.txt;3: d.txt
 set-attribute|String|a.txt / Stage: missing;b.txt / Stage: missing|[[set-attribute.attribute]] := "[[set-attribute.value]]"|a.txt / Stage: "review";b.txt / Stage: "review"
 set-placeholder-attribute|Number|Watch Preview / sample Score: [[set-attribute.value]];Real files / Score: [[set-attribute.value]]|SAMPLE SCORE := [[set-placeholder-attribute.value]]|Sample Score: 99;Real Score: 12
 sort|Files|01  c.txt;02  a.txt;03  b.txt|ASCENDING [[sort.value]]|01  a.txt;02  b.txt;03  c.txt
 split|Files|notes.txt / Ext: .txt;cover.png / Ext: .png|[[split.value]]|Matched: notes.txt;Unmatched: cover.png
 starts-with|Boolean|"[[variable.value]]";Prefix: "[[starts-with.search]]"|PREFIX? · IGNORE CASE|Boolean: true
 subnet|String|Promoted Prefix: "[[subnet.prefix]]";Inner Concat right: "[[concat.right]]"|PASS INTO GREETING · EXPOSE OUTPUT|Child Greeting: "Hello, Ada";Parent Result: "Hello, Ada"
 subtract|Number|Left: [[variable.value]];Right: [[subtract.right]]|−|Number: −2
 throw-message|Number|Number: [[variable.value]];Severity: Warning|EMIT WARNING · PASS NUMBER|"[[throw-message.message]]";Number: 3 (unchanged)
 trim-string|String|"[[variable.value]]"|KEEP ZERO-BASED [[trim-string.start]]…[[trim-string.end]]|String: "123"
 unzip|Files|[[select-files.value]];└ docs/readme.txt;Destination: [[unzip.value]]/|EXTRACT · KEEP ARCHIVE|unpacked/docs/readme.txt;sample.zip — original kept
 validate-json|Files|ok.json / {"name":"Ada"};bad.json / {}|SCHEMA REQUIRES name|Valid: ok.json;Invalid: bad.json
 variable|Number|Saved text: "[[variable.value]]";Variable type: Number|PROVIDE TYPED VALUE|Number: 2.5
 watch-folder|Files|Watch: [[watch-folder.value]]/;Startup files skipped;Arrival: inbox/new.txt|EMIT NEW ARRIVAL|Watch output: inbox/new.txt;Downstream Copy: out/new.txt
 write-text-file|Files|Path: [[write-text-file.value]];Text: "[[variable.value]]"|WRITE UTF-8 · NO OVERWRITE|out/greeting.txt;Bytes: Hello, Ada! (no newline)
 zip|Files|a.txt;b.txt;Archive: [[zip.value]]|ZIP · KEEP SOURCES|handoff.zip;├ a.txt;└ b.txt
'''

# Intermediate values from the same documented example, keyed to the exact
# endpoint kinds/ports. These are illustrations, not resolver/evaluator output.
WIRE_VALUES = {
    'any-true': {
        ('extract-json-field', 'attribute', 'compare', 'value'): 'Qty   ·   low.json: 3   ·   high.json: 7',
        ('compare', 'value', 'any-true', 'value'): '3 ≥ 5: false   ·   7 ≥ 5: true',
        ('any-true', 'value', 'output', 'port'): 'true',
    },
    'compare-folders': {
        ('compare-folders', port, 'output', 'port'): path for port, path in (
            ('only-a', 'left/notes.txt'), ('only-b', 'right/extra.txt'),
            ('common-a', 'left/sub/shared.txt'), ('common-b', 'right/sub/shared.txt'))
    },
    'default-attribute': {
        ('file-set-operations', 'files', 'default-attribute', 'files'): 'Priority   ·   note.txt: 0   ·   second.txt: missing',
        ('default-attribute', 'files', 'read-attribute', 'files'): 'Priority   ·   note.txt: 0   ·   second.txt: 5',
    },
    'join-by-attribute': {
        ('extract-json-field', 'files', 'join-by-attribute', 'files-left'): 'Left Code   ·   match: X   ·   missing: Y   ·   many: Z',
        ('extract-json-field', 'files', 'join-by-attribute', 'files-right'): 'Right Code   ·   match: X   ·   many-a: Z   ·   many-b: Z',
        ('join-by-attribute', 'matched', 'read-attribute', 'files'): 'X  ·  left-match.json ↔ right-match.json',
        ('join-by-attribute', 'unmatched', 'output', 'port'): 'Y  ·  left-missing.json  ·  0 matches',
        ('join-by-attribute', 'ambiguous', 'output', 'port'): 'Z  ·  left-many.json  ·  2 matches',
    },
    'replace-text': {
        ('read-text', 'text', 'replace-match', 'value'): '"Draft"',
        ('replace-match', 'value', 'set-attribute', 'value'): '"Final"',
        ('set-attribute', 'files', 'replace-text', 'files'): 'notes.txt   ·   Text: "Final"',
    },
    'for-each-group': {
        ('group', 'groups', 'for-each-in', 'items'): '1 group   ·   Packet: [note.txt, second.txt]',
        ('for-each-out', 'result', 'output', 'port'): 'Packets   ·   Packet: [note.txt, second.txt]',
    },
    'for-loop-in': {('input', 'port', 'for-loop-in', 'iterations'): 'Repeat Count: 3   ·   effective Iterations: 3'},
}


def palette(colors):
    # A fixed palette makes unchanged pixels identical, enabling GIF delta crops.
    tones = {(v,)*3 for v in range(0,256,3)} | {ImageColor.getrgb(c) for c in (BG,CANVAS,SURFACE,LINE,TEXT,MUTED)}
    for value in colors.values():
        ink = ImageColor.getrgb(value)
        tones.add(ink)
        for base in (18,28):
            tones.update(tuple(round(base+(c-base)*mix/12) for c in ink) for mix in range(1,12))
        tones.update(tuple(round(c+(240-c)*mix/6) for c in ink) for mix in range(1,6))
    assert len(tones) <= 256
    image = Image.new('P',(1,1))
    image.putpalette([c for tone in sorted(tones) for c in tone])
    return image


@lru_cache
def font(size, role='ui'):
    folder = Path(os.environ.get('WINDIR', 'C:/Windows')) / 'Fonts'
    names = {'ui': ('segoeui.ttf', 'DejaVuSans.ttf'), 'strong': ('seguisb.ttf', 'DejaVuSans-Bold.ttf'),
             'mono': ('consola.ttf', 'DejaVuSansMono.ttf')}
    for name in (str(folder / names[role][0]), names[role][1]):
        try:
            return ImageFont.truetype(name, size)
        except OSError:
            pass
    return ImageFont.load_default(size=size)


def text(draw, xy, value, size=16, color=TEXT, role='ui', anchor='lt'):
    draw.text(xy, value, font=font(size, role), fill=color, anchor=anchor)


def wrap(value, width, size=17, role='ui'):
    face = font(size, role)
    rows, row = [], ''
    for word in value.split():
        candidate = f'{row} {word}' if row else word
        if face.getlength(candidate) <= width:
            row = candidate
            continue
        if row:
            rows.append(row)
        while face.getlength(word) > width:
            split = max(i for i in range(1, len(word)) if face.getlength(word[:i]) <= width)
            rows.append(word[:split])
            word = word[split:]
        row = word
    return [*rows, row] if row else rows


def iter_nodes(graph):
    for node in graph['nodes']:
        yield node
        if 'network' in node:
            yield from iter_nodes(node['network'])


def fill_slots(value, nodes):
    def load(match):
        kind, position, key = match.groups()
        node = [n for n in nodes if n['kind'] == kind][int(position or '1') - 1]
        return node['parameters'][key].replace('\n', ' · ')
    return re.sub(r'\[\[([\w-]+)(?:#(\d+))?\.([\w-]+)\]\]', load, value)


def graph_levels(root, info, identifier):
    yield root, info, 'SAVED GRAPH'
    for node, meta in zip(root['nodes'], info, strict=True):
        if 'network' in node and (node['kind'] == identifier or any(
                n['kind'] == identifier for n in iter_nodes(node['network']))):
            for graph, child_meta, trail in graph_levels(node['network'], meta['child'], identifier):
                crumb = 'INSIDE ' + node['name'].upper()
                yield graph, child_meta, crumb if trail == 'SAVED GRAPH' else crumb + ' / ' + trail.removeprefix('INSIDE ')


def targets(nodes, identifier):
    if identifier == 'for-each-group':
        return {i for i, n in enumerate(nodes) if n['kind'] in {'for-each-in', 'for-each-out', 'for-each-metadata'}}
    return {i for i, n in enumerate(nodes) if n['kind'] == identifier or ('network' in n and any(
        child['kind'] == identifier for child in iter_nodes(n['network'])))}


def dependency_steps(graph):
    """A visual reading order, independent of runtime execution or branch activation."""
    nodes, links = graph['nodes'], graph['links']
    pending, seen = set(range(len(nodes))), set()
    layer = 0
    while pending:
        ready = {i for i in pending if all(l['from'] in seen for l in links if l['to'] == i)}
        if not ready:
            raise ValueError('Fixture has a dependency cycle')
        layer += 1
        for i in sorted(ready, key=lambda i: (nodes[i].get('y', 0), nodes[i].get('x', 0), i)):
            for edge, link in enumerate(links):
                if link['to'] == i:
                    yield layer, edge
        pending -= ready
        seen |= ready


def settings_for(graph, meta, i):
    node = graph['nodes'][i]
    settings = meta[i]['settings']
    wired = {l['target'] for l in graph['links'] if l['to'] == i}
    values = dict(node.get('parameters', {}))
    if node.get('variableType'):
        values = {'type': node['variableType'], **values}
    promoted = node.get('port', {}).get('parameter')
    if promoted and 'defaultValue' in promoted:
        values.setdefault('default-value', promoted['defaultValue'])
    fields = []
    for key, value in values.items():
        if key in wired or key == 'set-default' or value == '':
            continue
        setting = settings.get(key, {})
        label = setting.get('label', key.replace('-', ' ')).strip().capitalize()
        choices = setting.get('choices')
        if choices and setting.get('type') == 'Number' and value.isdecimal() and int(value) < len(choices):
            value = choices[int(value)]
        fields.append(f'{label}: {value.replace(chr(10), " · ")}')
    return '   ·   '.join(fields)


def loop_steps(identifier):
    if identifier.startswith('for-loop-'):
        return [('ITERATION '+str(i+1)+' / 3', f'Index {i}    ·    Previous "{"012"[:i]}"    →    Result "{"012"[:i+1]}"')
                for i in range(3)]
    if identifier in {'for-each-in', 'for-each-out', 'for-each-metadata'}:
        return [(f'ITERATION {i+1} / 2', f'Index {i}    ·    Item {name}    →    ItemName "{name}"')
                for i, name in enumerate(('note.txt', 'second.txt'))]
    if identifier == 'for-each-group':
        return [('ITERATION 1 / 1', 'Index 0    ·    Item [[group.value]]    ·    2 members    →    Collect [[group.value]]')]
    if identifier == 'on-failure':
        return [('ITERATION 1 / 2', 'Index 0    ·    bad.txt    ·    12 ÷ 0    →    failure'),
                ('ITERATION 2 / 2', 'Index 1    ·    good.txt    ·    12 ÷ 1    →    Score 12')]
    return []


def graph_layout(nodes, meta, identifier):
    xs = sorted({n.get('x', 0) for n in nodes})
    ys = sorted({n.get('y', 0) for n in nodes})
    w = min(165, (WIDTH-64-24*(len(xs)-1))//len(xs))
    step = (WIDTH-64-w)/max(1, len(xs)-1)
    cols = [round(32+xs.index(n.get('x', 0))*step) if len(xs)>1 else (WIDTH-w)//2 for n in nodes]
    rows = [ys.index(n.get('y', 0)) for n in nodes]
    labels = [wrap(m['title'] if n['kind'] == identifier else n.get('port', {}).get('label', m['title']),
                   w-12, 13, 'strong')
              for n, m in zip(nodes, meta, strict=True)]
    h = max(35, 12+max(map(len, labels))*14)
    rects = [(x, 41+row*(h+14)) for x, row in zip(cols, rows, strict=True)]
    return w, h, rects, labels


def draw_graph(draw, level, identifier, colors, accent, edge, pulse, emphasis, graph_bottom, marker):
    graph, meta, crumb = level
    nodes, links = graph['nodes'], graph['links']
    w, h, rects, labels = graph_layout(nodes, meta, identifier)
    focus = targets(nodes, identifier)
    if identifier == 'subnet' and not focus:
        focus = {i for i, n in enumerate(nodes) if n['kind'] in {'input', 'output'}}
    ink = ImageColor.getrgb(accent)
    wash = tuple(round(28+(c-28)*.13) for c in ink)
    draw.rounded_rectangle((12, 12, WIDTH-12, graph_bottom), 7, fill=CANVAS, outline=LINE)
    for x in range(19, WIDTH-15, 13):
        for y in range(36, graph_bottom-4, 13):
            draw.point((x, y), '#272727')
    text(draw, (24, 20), crumb, 11, MUTED, 'mono')
    text(draw, (WIDTH-24, 20), 'ILLUSTRATIVE · NOT A RUN', 11, MUTED, 'mono', 'rt')
    if marker:
        text(draw, (WIDTH//2, 20), marker, 11, TEXT, 'mono', 'mt')
    source_ids = {i: sorted({l['source'] for l in links if l['from']==i}) for i in range(len(nodes))}
    target_ids = {i: sorted({l['target'] for l in links if l['to']==i}) for i in range(len(nodes))}

    def yport(i, port, ids):
        return rects[i][1]+round(h*(ids[i].index(port)+1)/(len(ids[i])+1))

    pins = []
    spotlight = set(emphasis)
    for index in sorted(range(len(links)), key=lambda index: index == edge):
        link = links[index]
        s, t, out, inp = (link[key] for key in ('from', 'to', 'source', 'target'))
        ax, ay = rects[s][0]+w, yport(s, out, source_ids)
        bx, by = rects[t][0], yport(t, inp, target_ids)
        color = colors[meta[s]['outputs'][out]['type']]
        active = index == edge
        if active:
            spotlight.update((s,t))
        wire = color if active else tuple(round(18+(c-18)*.70) for c in ImageColor.getrgb(color))
        mid = (ax+bx)//2
        blocked = any(min(ax, bx)<x<max(ax, bx) and y<=max(ay, by) and y+h>=min(ay, by)
                      for i,(x,y) in enumerate(rects) if i not in (s,t))
        lane = max(rects[s][1], rects[t][1])+h+6
        path = [(ax,ay), (ax+8,ay), (ax+13,lane), (bx-13,lane), (bx-8,by), (bx,by)] if blocked else [
            (ax,ay), (mid-4,ay), (mid+4,by), (bx,by)]
        if active:
            draw.line(path, fill=tuple(round(18+(c-18)*.24) for c in ImageColor.getrgb(color)), width=7, joint='curve')
        draw.line(path, fill=wire, width=3 if active else 2, joint='curve')
        if active and pulse is not None:
            lengths = [((x2-x1)**2+(y2-y1)**2)**.5 for (x1,y1),(x2,y2) in zip(path,path[1:])]
            distance = sum(lengths)*pulse
            for (x1,y1),(x2,y2),length in zip(path,path[1:],lengths):
                if length and distance <= length:
                    x, y = x1+(x2-x1)*distance/length, y1+(y2-y1)*distance/length
                    draw.ellipse((x-4,y-4,x+4,y+4), fill=color, outline=TEXT)
                    break
                distance -= length
        pins.extend([(ax,ay,color), (bx,by,color)])
    for i, ((x,y), label) in enumerate(zip(rects, labels, strict=True)):
        outline = accent if i in focus else MUTED if i in spotlight else LINE
        draw.rounded_rectangle((x,y,x+w,y+h), 6, fill=wash if i in focus else '#323232' if i in spotlight else SURFACE,
                               outline=outline, width=2 if i in focus or i in spotlight else 1)
        for j, line in enumerate(label):
            text(draw, (x+w//2,y+(h-14*len(label))//2+j*14), line, 13, TEXT, 'strong', 'mt')
    for x,y,color in pins:
        draw.ellipse((x-3,y-3,x+3,y+3), fill=CANVAS, outline=color)


def render(identifier, example, story, info, colors, output, gif_palette):
    root = example['document']['graph']
    levels = list(graph_levels(root, info, identifier))
    nodes = list(iter_nodes(root))
    category, before, rule, after = (fill_slots(item, nodes) for item in story)
    color = colors[category]
    wash = tuple(round(28 + (c-28) * .13) for c in ImageColor.getrgb(color))
    tree = identifier in {'copy', 'create-folder', 'for-each-group', 'goto', 'group', 'group-set-operations', 'rename-group',
                          'unzip', 'watch-folder', 'write-text-file', 'zip'}
    arithmetic = identifier in {'add', 'divide', 'modulo', 'multiply', 'subtract'}
    size = 18 if category == 'Number' else 17

    def rows(value):
        return [wrap(row.strip(), PANEL-47, size, 'mono') for row in value.split(';')]

    before_rows, after_rows = rows(before), rows(after)
    assert all(before_rows + after_rows), identifier
    layouts = [graph_layout(g['nodes'], m, identifier) for g,m,_ in levels]
    graph_bottom = 91+max(max(y for _,y in rects)+h for _,h,rects,_ in layouts)
    top = graph_bottom+(13 if arithmetic else 43)
    bottom = top+90 if arithmetic else top+50+max(sum(21*len(r)+13 for r in p) for p in (before_rows, after_rows))
    height = bottom+32
    states = loop_steps(identifier)
    timeline = []

    def add(level, phase, delay, *, edge=None, pulse=None, marker='', heading='', detail='', focus=(), visible=0):
        timeline.append((delay, level, phase, edge, pulse, marker, heading, detail, focus, visible))

    for level in levels:
        graph, meta, _ = level
        steps = list(dependency_steps(graph))
        focus = sorted(targets(graph['nodes'], identifier))
        configuration = settings_for(graph, meta, focus[0]) if focus else ''
        add(level, 'before', 1500 if level is levels[0] else 1150, marker='OVERVIEW',
            heading='SAVED SETTINGS' if configuration else '', detail=configuration)
        loop_nodes = [i for i,n in enumerate(graph['nodes']) if 'loopId' in n]
        last_loop_node = next((i for i in loop_nodes if graph['nodes'][i]['kind'].endswith('-out')), None)
        loop_added = False

        def illustrate_iterations():
            for heading, detail in states:
                add(level, 'apply', 1500, marker=heading, heading='LOOP STATE',
                    detail=fill_slots(detail, nodes), focus=loop_nodes)

        for step, (layer, index) in enumerate(steps, 1):
            link = graph['links'][index]
            s, t = link['from'], link['to']
            if states and not loop_added and s == last_loop_node:
                illustrate_iterations()
                loop_added = True
            source = meta[s]['outputs'][link['source']]
            target = meta[t]['inputs'][link['target']]
            heading = f'{source["label"]}  →  {target["label"]}   /   {source["type"]}'
            signature = graph['nodes'][s]['kind'], link['source'], graph['nodes'][t]['kind'], link['target']
            values = WIRE_VALUES.get(identifier, {}).get(signature)
            detail = '   /   '.join(part for part in (values,settings_for(graph, meta, s)) if part)
            marker = f'STAGE {layer-1}  ·  WIRE {step}/{len(steps)}' if len(steps)>3 else f'WIRE {step}/{len(steps)}'
            if identifier == 'branch' and graph['nodes'][t].get('port', {}).get('label') == 'Alternate Files':
                add(level, 'apply', 1300, edge=index, marker=marker, heading=heading, detail='INACTIVE · Keep Files: true')
                continue
            # A single active wire in each frame; independent branches get their own readable hold.
            for pulse, delay in ((.20,110), (.54,110), (.86,1350 if detail else 1000)):
                add(level, 'apply', delay, edge=index, pulse=pulse, marker=marker, heading=heading, detail=detail)
            if t in focus and (configuration := settings_for(graph, meta, t)):
                if not any(graph['links'][j]['to'] == t for _,j in steps[step:]):
                    add(level, 'apply', 1250, marker='FOCUS', heading='EFFECTIVE SETTINGS',
                        detail=configuration, focus=(t,))
        if states and loop_nodes and not loop_added:
            illustrate_iterations()

    final_level = levels[0] if identifier == 'subnet' else levels[-1]
    final_focus = sorted(targets(final_level[0]['nodes'], identifier))
    final_settings = settings_for(final_level[0], final_level[1], final_focus[0]) if final_focus else ''
    final_detail = ('   ·   '.join((states[-1][0],fill_slots(states[-1][1], nodes))) if states else final_settings)
    for i in range(1,len(after_rows)+1):
        add(final_level, 'reveal', 390, marker='RESULT', visible=i)
    add(final_level, 'after', 3600, marker='RESULT', visible=len(after_rows), detail=final_detail,
        heading=('FINAL LOOP STATE' if states else 'EFFECTIVE SETTINGS') if final_detail else '')

    def frame(level, phase, edge, pulse, marker, heading, detail, focus, visible):
        image = Image.new('RGB', (WIDTH, height), BG)
        draw = ImageDraw.Draw(image)
        stage = {'before': 0, 'apply': 1, 'reveal': 2, 'after': 2}[phase]
        draw_graph(draw, level, identifier, colors, color, edge, pulse, focus, graph_bottom, marker)
        floor = graph_bottom-69
        if heading or detail:
            draw.rounded_rectangle((24,floor,WIDTH-24,graph_bottom-11), 6, fill=SURFACE, outline=LINE)
        if heading:
            text(draw, (35, floor+8), heading, 15, TEXT, 'strong')
        if detail:
            detail_rows = wrap(detail, WIDTH-72, 13, 'mono')
            if len(detail_rows) > 2:
                detail_rows[1] = detail_rows[1].rstrip(' .')+' …'
                while font(13, 'mono').getlength(detail_rows[1]) > WIDTH-72:
                    detail_rows[1] = detail_rows[1][:-3].rstrip()+' …'
            for j, line in enumerate(detail_rows[:2]):
                text(draw, (35, floor+28+j*13), line, 13, MUTED, 'mono')

        def panel(x, heading, content, limit, highlight):
            draw.rounded_rectangle((x, top, x+PANEL, bottom), 8, fill=CANVAS, outline=LINE)
            text(draw, (x+13, top+12), heading, 13, MUTED, 'mono')
            draw.line((x+13, top+34, x+PANEL-13, top+34), fill=LINE)
            y = top+40
            for j, row in enumerate(content):
                row_height = 21*len(row)+13
                if j == highlight or highlight == -1:
                    draw.rounded_rectangle((x+8, y, x+PANEL-8, y+row_height-1), 4, fill=wash)
                if j >= limit:
                    draw.rounded_rectangle((x+13, y+10, x+62+(j%3)*26, y+15), 2, fill='#303030')
                else:
                    if tree and not row[0].startswith(('├','└','↳')):
                        draw.line((x+16, y+3, x+16, y+14, x+23, y+14), fill=color)
                    elif not tree:
                        draw.ellipse((x+15, y+13, x+19, y+17), fill=color)
                    for line_no, line in enumerate(row):
                        text(draw, (x+29, y+7+line_no*21), line, size, TEXT, 'mono')
                y += row_height

        if arithmetic:
            draw.rounded_rectangle((24,top,WIDTH-24,bottom), 8, fill=CANVAS, outline=LINE)
            values = [row.split(': ',1)[1] for row in (*before.split(';'),after)]
            if not visible:
                values[-1] = '—'
            for x, label, value in zip((142,430,718),('LEFT','RIGHT','EXPECTED RESULT'),values, strict=True):
                text(draw, (x,top+14), label, 12, MUTED, 'mono', 'mt')
                text(draw, (x,top+37), value, 34, color if x==718 and visible else TEXT, 'mono', 'mt')
            for x, sign in ((286,rule),(574,'=')):
                text(draw, (x,top+42), sign, 25, color if stage else MUTED, 'mono', 'mt')
        else:
            text(draw, (WIDTH//2,graph_bottom+13), rule, 16, color if stage else MUTED, 'mono', 'mt')
            panel(24, 'EXAMPLE INPUT', before_rows, len(before_rows), -1 if phase == 'apply' else None)
            panel(WIDTH-PANEL-24, 'EXPECTED RESULT', after_rows, visible, visible-1 if phase == 'reveal' else None)
            cy = (top+bottom)//2
            ink = color if stage else LINE
            draw.line((WIDTH//2-11, cy, WIDTH//2+10, cy), fill=ink, width=2)
            draw.line((WIDTH//2+4, cy-6, WIDTH//2+10, cy, WIDTH//2+4, cy+6), fill=ink, width=2)
        for i in range(3):
            x = 24+22*i
            draw.rounded_rectangle((x, height-16, x+16, height-13), 2,
                                   fill=color if stage == i else LINE)
        return image.quantize(palette=gif_palette, dither=Image.Dither.NONE)

    frames = [frame(*args) for _, *args in timeline]
    frames[0].save(output/f'{identifier}.gif', save_all=True, append_images=frames[1:],
                   duration=[ms for ms, *_ in timeline], loop=0, optimize=True, disposal=1)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('ids', nargs='*', help='fixture IDs to render (default: all)')
    parser.add_argument('--output', type=Path, default=OUTPUT)
    args = parser.parse_args()
    examples = json.loads(EXAMPLES.read_text(encoding='utf-8'))
    examples['for-each-group'] = {'document': json.loads(GROUP_EXAMPLE.read_text(encoding='utf-8'))}
    stories = {}
    for line in STORIES.strip().splitlines():
        identifier, *story = line.strip().split('|')
        if identifier in stories or len(story) != 4:
            raise ValueError(f'Invalid storyboard: {line}')
        stories[identifier] = story
    ids = args.ids or list(examples)
    if wrong := set(ids) - (examples.keys() & stories.keys()):
        parser.error(f'no fixture/storyboard: {", ".join(sorted(wrong))}')
    if not args.ids and stories.keys() != examples.keys():
        parser.error('fixture IDs and storyboard IDs differ')
    scheme = (ROOT/'src/NodeDir.Desktop/Editor/VisualSchemeColor.cs').read_text(encoding='utf-8')
    colors = {name: '#'+color for name, color in re.findall(
        r'nameof\(PortType\.(\w+)\), "[^"]+", 0x([0-9A-Fa-f]{6})', scheme)}
    ports = metadata()
    gif_palette = palette(colors)
    args.output.mkdir(parents=True, exist_ok=True)
    for identifier in ids:
        render(identifier, examples[identifier], stories[identifier], ports[identifier], colors, args.output, gif_palette)
        print(identifier, flush=True)


if __name__ == '__main__':
    main()
