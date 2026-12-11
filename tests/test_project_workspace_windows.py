"""Ordinary Windows workspace save metadata checks against the built CLI."""
import hashlib
import json
import os
from pathlib import Path
import subprocess
import tempfile
import unittest

import test_cli_mcp


ROOT = Path(__file__).resolve().parents[1]
CLI = Path(os.environ.get('NODEDIR_CLI_DLL', ROOT / 'src/NodeDir.Cli/bin/Debug/net10.0/NodeDir.Cli.dll'))
DOCUMENT = b'{"version":4,"subnetExport":false,"options":{},"graph":{"nodes":[],"links":[]}}'
UPDATED = DOCUMENT + b'\n'

# Use the same Core overload and ReplaceExisting mode as Desktop's same-path Save.
# The friend assembly name lets this fixture call it without changing the API.
CORE_SAVE_FIXTURE = r'''
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using NodeDir.Core;

var path = args[0];
if (args[1] == "save")
{
    ProjectFile.Save(path, new([], []), new(), preserveAlias: false);
    Inspect(path);
    var (graph, options, folder) = ProjectFile.Load(path);
    ProjectFile.Save(path, graph, options with { Autosave = true }, folder, true, false,
        ProjectSaveMode.ReplaceExisting, out _);
}
Inspect(path);

static void Inspect(string path)
{
    using var handle = File.OpenHandle(path);
    var access = Read(7);
    var sd = new RawSecurityDescriptor(access, 0);
    byte[]? dacl = sd.DiscretionaryAcl is { } acl ? new byte[acl.BinaryLength] : null;
    if (dacl != null) sd.DiscretionaryAcl!.GetBinaryForm(dacl, 0);
    Console.WriteLine(JsonSerializer.Serialize(new {
        Control = (int)sd.ControlFlags, Owner = sd.Owner?.Value, Group = sd.Group?.Value,
        Dacl = dacl == null ? null : Convert.ToHexString(dacl), Raw = Convert.ToHexString(access),
        Label = Convert.ToHexString(Read(0x10))
    }));

    byte[] Read(uint requested)
    {
        _ = GetSecurity(handle, requested, null, 0, out var size);
        var data = new byte[size];
        if (!GetSecurity(handle, requested, data, size, out _))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
        return data;
    }
}

[DllImport("advapi32.dll", EntryPoint = "GetKernelObjectSecurity", SetLastError = true)]
[return: MarshalAs(UnmanagedType.Bool)]
static extern bool GetSecurity(SafeFileHandle handle, uint requested, [Out] byte[]? data,
    uint size, out uint needed);
'''


@unittest.skipUnless(os.name == 'nt', 'Windows NTFS workspace required')
class WorkspaceMetadataTests(unittest.TestCase):
    def setUp(self):
        self.workspace = Path(self.enterContext(tempfile.TemporaryDirectory(prefix='nodedir-metadata-')))
        self.path = self.workspace / 'test.ndir'
        result = self.write(DOCUMENT)
        self.assertEqual(0, result.returncode, result.stderr)
        self.revision = json.loads(result.stdout)['revision']

    def write(self, document, revision=None):
        args = [] if revision is None else ['--expected-revision', revision]
        return subprocess.run(['dotnet', str(CLI), 'project', 'write', self.path.name, *args],
                              cwd=self.workspace, input=document, capture_output=True, timeout=15)

    def assert_original_only(self):
        self.assertEqual(DOCUMENT, self.path.read_bytes())
        self.assertEqual([self.path], list(self.workspace.iterdir()))

    def test_ordinary_save_replaces_the_document_without_residue(self):
        result = self.write(UPDATED, self.revision)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertNotEqual(self.revision, json.loads(result.stdout)['revision'])
        self.assertEqual(UPDATED, self.path.read_bytes())
        self.assertEqual([self.path], list(self.workspace.iterdir()))

    def test_desktop_core_save_can_be_edited_over_mcp_stdio(self):
        with tempfile.TemporaryDirectory(prefix='nodedir-core-save-fixture-') as temp:
            fixture = Path(temp)
            project = fixture / 'Fixture.csproj'
            project.write_text('''<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>
                <TargetFramework>net10.0-windows</TargetFramework><OutputType>Exe</OutputType>
                <AssemblyName>NodeDir.Tests</AssemblyName><Nullable>enable</Nullable>
                <UseAppHost>false</UseAppHost><NuGetAudit>false</NuGetAudit></PropertyGroup>
                <ItemGroup><Reference Include="NodeDir.Core"><HintPath>$(TestCoreDll)</HintPath>
                </Reference></ItemGroup></Project>''', encoding='utf-8')
            (fixture / 'Program.cs').write_text(CORE_SAVE_FIXTURE, encoding='utf-8')
            build = subprocess.run(['dotnet', 'build', str(project), '-o', str(fixture / 'out'),
                                    f'-p:TestCoreDll={CLI.resolve().with_name("NodeDir.Core.dll")}'],
                                   capture_output=True, timeout=60)
            self.assertEqual(0, build.returncode, build.stdout + build.stderr)
            command = ['dotnet', 'exec', '--depsfile', str(CLI.with_suffix('.deps.json')),
                       '--runtimeconfig', str(CLI.with_suffix('.runtimeconfig.json')),
                       str(fixture / 'out' / 'NodeDir.Tests.dll'), str(self.path)]
            self.path.unlink()
            fresh, saved = map(json.loads, subprocess.check_output([*command, 'save'], timeout=15).splitlines())
            saved_bytes = self.path.read_bytes()
            edited = json.loads(saved_bytes)
            self.assertTrue(edited['options']['autosave'])
            self.assertEqual([fresh[k] for k in ('Owner', 'Group', 'Label')],
                             [saved[k] for k in ('Owner', 'Group', 'Label')])

            client = test_cli_mcp.McpTests()
            self.addCleanup(client.doCleanups)
            client.workspace, client.root = self.workspace, self.workspace.parent
            client.start()
            read = client.call('read_project', path=self.path.name)
            self.assertEqual(saved_bytes, read['json'].encode('utf-8'))
            edited['options']['autosave'] = False
            update = json.dumps(edited)
            wrote = client.call('write_project', path=self.path.name, json=update, expectedRevision=read['revision'])
            self.assertEqual(hashlib.sha256(update.encode('utf-8')).hexdigest().upper(), wrote['revision'])
            self.assertEqual(update.encode('utf-8'), self.path.read_bytes())
            reread = client.call('read_project', path=self.path.name)
            self.assertEqual((update, wrote['revision']), (reread['json'], reread['revision']))
            after = json.loads(subprocess.check_output([*command, 'inspect'], timeout=15))
            self.assertEqual(saved, after)
            self.assertEqual([self.path], list(self.workspace.iterdir()))

    def assert_acl_change_blocks_write(self, *change):
        def acl(*args):
            return subprocess.check_output(['icacls.exe', str(self.path), *args], timeout=10)

        inherited = acl()
        acl(*change)
        changed = acl()
        self.assertNotEqual(inherited, changed)
        result = self.write(UPDATED, self.revision)
        self.assertEqual(1, result.returncode, result.stderr)
        self.assertIn(b'different security permissions', result.stderr)
        self.assert_original_only()
        self.assertEqual(changed, acl())

    def test_save_refuses_to_change_dacl_protection(self):
        self.assert_acl_change_blocks_write('/inheritance:d')

    def test_save_refuses_to_drop_an_explicit_access_rule(self):
        self.assert_acl_change_blocks_write('/grant', '*S-1-0-0:(R)')  # Null SID, not an account.

    def test_save_refuses_to_drop_a_named_stream(self):
        stream = Path(str(self.path) + ':editor-notes')
        for notes in (b'benign notes\x00\xff', b''):
            with self.subTest(notes=notes):
                stream.write_bytes(notes)
                result = self.write(UPDATED, self.revision)
                self.assertEqual(1, result.returncode, result.stderr)
                self.assertIn(b'named streams', result.stderr)
                self.assert_original_only()
                self.assertEqual(notes, stream.read_bytes())

    def test_save_refuses_to_change_an_explicit_integrity_label(self):
        def acl(*args):
            return subprocess.check_output(['icacls.exe', str(self.path), *args], timeout=10)

        inherited = acl()
        acl('/setintegritylevel', 'L')
        labeled = acl()
        self.assertNotEqual(inherited, labeled)
        result = self.write(UPDATED, self.revision)
        self.assertEqual(1, result.returncode, result.stderr)
        self.assertIn(b'mandatory integrity label', result.stderr)
        self.assert_original_only()
        self.assertEqual(labeled, acl())


if __name__ == '__main__':
    unittest.main()
