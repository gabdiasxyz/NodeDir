import os
from pathlib import Path
import struct
import subprocess
from tempfile import TemporaryDirectory
import unittest
import wave
import zlib

ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / 'src/NodeDir.Cli/bin/Debug/net10.0/NodeDir.Cli.dll'


class PipelineTests(unittest.TestCase):
    def setUp(self):
        temp = TemporaryDirectory(prefix='nodedir-pipeline-', dir=ROOT)
        self.addCleanup(temp.cleanup)
        self.folder = Path(temp.name) / 'test photos'
        self.folder.mkdir()
        self.contents = {'00.txt': b'notes', '01.JPG': b'one', '02.jpg': b'two', '03.jpg': b'three'}
        for name, content in self.contents.items():
            (self.folder / name).write_bytes(content)

    def run_cli(self, *args):
        self.assertTrue(CLI.is_file(), 'Run dotnet build first.')
        return subprocess.run(['dotnet', str(CLI), *args], cwd=ROOT, capture_output=True,
                              text=True, encoding='utf-8', errors='backslashreplace', timeout=10)

    def assert_selection(self, result, names):
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(result.stdout.splitlines(), [str(self.folder / name) for name in names])
        self.assertEqual(result.stderr, '')
        self.assertEqual({p.name: p.read_bytes() for p in self.folder.iterdir()}, self.contents)

    def test_scan_then_range(self):
        self.assert_selection(self.run_cli('goto', str(self.folder), '--', 'scan', '.jpg',
                                           '--', 'group-range', '0', '1'), ['01.JPG', '02.jpg'])

    def test_reversing_stages_changes_selection(self):
        self.assert_selection(self.run_cli('goto', str(self.folder.relative_to(ROOT)), '--',
                                           'group-range', '0', '1', '--', 'scan', '.jpg'), ['01.JPG'])

    def test_goto_only_lists_folder(self):
        self.assert_selection(self.run_cli('goto', str(self.folder)), list(self.contents))

    def test_no_matches_stays_empty(self):
        self.assert_selection(self.run_cli('goto', str(self.folder), '--', 'scan', '.png',
                                           '--', 'group-range', '0', '1'), [])

    def test_invalid_stages_are_rejected_without_output(self):
        for stage in [('--',), ('scan', '.jpg'), ('--', 'scan'), ('--', 'unknown'),
                      ('--', 'group-range', '2', '1'), ('--', 'scan', 'jpg')]:
            with self.subTest(stage=stage):
                result = self.run_cli('goto', str(self.folder), *stage)
                self.assertEqual(result.returncode, 2, result.stderr)
                self.assertEqual(result.stdout, '')

    def test_missing_folder_is_reported(self):
        result = self.run_cli('goto', str(self.folder / 'missing'), '--', 'scan', '.jpg')
        self.assertEqual(result.returncode, 1, result.stderr)
        self.assertEqual(result.stdout, '')
        self.assertTrue(result.stderr.startswith('Could not list the directory: '), result.stderr)

    def test_help_is_in_english(self):
        result = self.run_cli('--help')
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertTrue(result.stdout.startswith('Usage:'), result.stdout)
        self.assertIn('scan <extension>', result.stdout)
        self.assertNotIn('nodedir ', result.stdout)

    def test_syntax_errors_show_only_the_matching_command(self):
        path = str(self.folder)
        cases = [
            (('goto',), 'goto <folder>'),
            (('goto', path, '--', 'scan', 'png'), 'scan <extension>'),
            (('goto', path, '--', 'scan', '.png', 'extra'), 'scan <extension>'),
            (('goto', path, '--', 'sort', 'System.Size', 'desc'), 'sort <property> <asc/dsc>'),
            (('goto', path, '--', 'group-range', '2', '1'), 'group-range <start> <end>'),
        ]
        for args, syntax in cases:
            with self.subTest(args=args):
                result = self.run_cli(*args)
                self.assertEqual(result.returncode, 2)
                self.assertEqual(result.stdout, '')
                self.assertEqual(result.stderr.splitlines(), [f'Invalid Syntax: {syntax}'])

    def test_invalid_scan_stops_before_later_stages_and_folder_access(self):
        result = self.run_cli('goto', str(self.folder / 'missing'), '--', 'scan', 'jpg',
                              '--', 'sort', 'System.NotANodeDirProperty', 'asc', '--', 'group-range', '9', '0')
        self.assertEqual(result.returncode, 2)
        self.assertEqual(result.stdout, '')
        self.assertEqual(result.stderr.splitlines(), ['Invalid Syntax: scan <extension>'])

    def test_unrecognized_stage_shows_only_the_error(self):
        result = self.run_cli('goto', str(self.folder), '--', 'unknown')
        self.assertEqual(result.returncode, 2)
        self.assertEqual(result.stdout, '')
        self.assertEqual(result.stderr.splitlines(), ['Unknown command: unknown'])

    def test_any_node_can_start_at_the_system_drive_root(self):
        drive_root = Path(os.environ['SystemRoot']).anchor
        files = sorted(str(p) for p in Path(drive_root).iterdir() if not p.is_dir())
        cases = [
            (('scan', '.nodedir_nonexistent_fixture_extension'), []),
            (('group-range', '0', '1'), files[:2]),
            (('sort', 'System.FileName', 'asc', '--', 'group-range', str(len(files)), str(len(files))), []),
        ]
        for args, expected in cases:
            with self.subTest(args=args):
                result = self.run_cli(*args)
                self.assertEqual(result.returncode, 0, result.stderr)
                self.assertEqual(result.stderr, '')
                self.assertEqual(result.stdout.splitlines(), expected)

    def test_goto_later_in_the_pipeline_resets_the_selection(self):
        self.assert_selection(self.run_cli('scan', '.nodedir_nonexistent_fixture_extension', '--',
                                           'goto', str(self.folder), '--', 'group-range', '0', '1'),
                              ['00.txt', '01.JPG'])

    def test_command_typos_are_not_guessed(self):
        for args, command in [(('nodedir', 'got'), 'nodedir'), (('got',), 'got'),
                              (('goto', str(self.folder), '--', 'srot'), 'srot')]:
            result = self.run_cli(*args)
            self.assertEqual(result.returncode, 2)
            self.assertEqual(result.stdout, '')
            self.assertEqual(result.stderr.splitlines(), [f'Unknown command: {command}'])

    def test_sort_size_before_selecting_range(self):
        self.contents['03.jpg'] = b'largest file'
        (self.folder / '03.jpg').write_bytes(self.contents['03.jpg'])
        self.assert_selection(self.run_cli('goto', str(self.folder), '--', 'sort', 'System.Size',
                                           'dsc', '--', 'group-range', '0', '1'), ['03.jpg', '00.txt'])

    def test_sort_width_warns_with_only_missing_extensions_and_keeps_those_files_last(self):
        folder = self.folder.parent / 'mixed media'
        folder.mkdir()
        for name, width in [('02-wide.png', 12), ('03-small.PNG', 3), ('04-wide-tie.png', 12)]:
            (folder / name).write_bytes(make_png(width))
        for name in ['00-tone.WAV', '01-tone.wav']:
            with wave.open(str(folder / name), 'wb') as audio:
                audio.setparams((1, 1, 8000, 0, 'NONE', 'not compressed'))
                audio.writeframes(bytes([128]) * 80)
        (folder / '05-notes.txt').write_text('notes', encoding='utf-8')
        before = {p.name: p.read_bytes() for p in folder.iterdir()}

        for direction, first in [('asc', ['03-small.PNG', '02-wide.png', '04-wide-tie.png']),
                                 ('dsc', ['02-wide.png', '04-wide-tie.png', '03-small.PNG'])]:
            with self.subTest(direction=direction):
                result = self.run_cli('goto', str(folder), '--', 'sort', 'System.Image.HorizontalSize', direction)
                self.assertEqual(result.returncode, 0, result.stderr)
                self.assertEqual(result.stderr, '')
                self.assertEqual(result.stdout.splitlines(), [
                    'Some files in the current group does not support this property: .txt, .wav',
                    *[str(folder / name) for name in first + ['00-tone.WAV', '01-tone.wav', '05-notes.txt']],
                ])
        self.assertEqual({p.name: p.read_bytes() for p in folder.iterdir()}, before)

    def test_sort_unknown_property_is_rejected(self):
        result = self.run_cli('goto', str(self.folder), '--', 'sort', 'System.NotANodeDirProperty', 'asc')
        self.assertEqual(result.returncode, 2, result.stderr)
        self.assertIn('Unknown Windows property: System.NotANodeDirProperty', result.stderr)
        self.assertNotIn('Invalid Syntax:', result.stderr)
        self.assertEqual(result.stdout, '')

    def test_sort_file_name_uses_text_order(self):
        self.assert_selection(self.run_cli('goto', str(self.folder), '--', 'sort', 'System.FileName',
                                           'dsc'), ['03.jpg', '02.jpg', '01.JPG', '00.txt'])

    def test_sort_modified_date(self):
        for name, timestamp in [('00.txt', 1_700_000_000), ('01.JPG', 1_710_000_000),
                                ('02.jpg', 1_705_000_000), ('03.jpg', 1_702_000_000)]:
            os.utime(self.folder / name, (timestamp, timestamp))
        self.assert_selection(self.run_cli('goto', str(self.folder), '--', 'sort', 'System.DateModified',
                                           'asc'), ['00.txt', '03.jpg', '02.jpg', '01.JPG'])

    def test_sort_warning_only_considers_the_current_group(self):
        result = self.run_cli('goto', str(self.folder), '--', 'scan', '.txt', '--',
                              'sort', 'System.Image.HorizontalSize', 'asc')
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(result.stdout.splitlines(), [
            'Some files in the current group does not support this property: .txt',
            str(self.folder / '00.txt'),
        ])


    def test_sort_width_distinguishes_an_empty_png_from_an_unsupported_extension(self):
        folder = self.folder.parent / 'screenshots'
        folder.mkdir()
        (folder / '00-empty.png').touch()
        (folder / '01-image.png').write_bytes(make_png(12))
        (folder / 'desktop.ini').write_bytes(b'[Settings]')
        result = self.run_cli('goto', str(folder), '--', 'sort', 'System.Image.HorizontalSize', 'dsc')
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(result.stdout.splitlines(), [
            'Some files in the current group does not support this property: .ini',
            'Some files in the current group are empty: .png',
            *[str(folder / name) for name in ['01-image.png', '00-empty.png', 'desktop.ini']],
        ])


def make_png(width):
    def chunk(kind, data):
        return struct.pack('>I', len(data)) + kind + data + struct.pack('>I', zlib.crc32(kind + data))

    return (b'\x89PNG\r\n\x1a\n'
            + chunk(b'IHDR', struct.pack('>IIBBBBB', width, 1, 8, 0, 0, 0, 0))
            + chunk(b'IDAT', zlib.compress(bytes(width + 1)))
            + chunk(b'IEND', b''))


if __name__ == '__main__':
    unittest.main()
