import test from 'node:test';
import assert from 'node:assert/strict';
import { execFile } from 'node:child_process';
import { createHash, randomUUID } from 'node:crypto';
import { mkdir, readFile, rm, writeFile } from 'node:fs/promises';
import path from 'node:path';
import { promisify } from 'node:util';
import { FORBIDDEN_PRESET_EXTENSIONS, packPreset } from '../scripts/pack-preset.mjs';

const execFileAsync = promisify(execFile);

async function readZipEntries(zipPath) {
  const script = [
    'Add-Type -AssemblyName System.IO.Compression.FileSystem',
    `$zip = [IO.Compression.ZipFile]::OpenRead('${zipPath.replace(/'/g, "''")}')`,
    'try {',
    '  $names = @($zip.Entries | ForEach-Object { $_.FullName })',
    '  $packEntry = $zip.GetEntry("pack.json")',
    '  $packJson = $null',
    '  if ($packEntry) { $r = [IO.StreamReader]::new($packEntry.Open(), [Text.Encoding]::UTF8); $packJson = $r.ReadToEnd(); $r.Dispose() }',
    '  $presetEntry = $zip.GetEntry("preset.json")',
    '  $presetJson = $null',
    '  if ($presetEntry) { $r = [IO.StreamReader]::new($presetEntry.Open(), [Text.Encoding]::UTF8); $presetJson = $r.ReadToEnd(); $r.Dispose() }',
    '  @{ entries = $names; packJson = $packJson; presetJson = $presetJson } | ConvertTo-Json -Depth 4',
    '} finally { $zip.Dispose() }',
  ].join('; ');
  const { stdout } = await execFileAsync('powershell.exe', ['-NoProfile', '-Command', script], { windowsHide: true });
  return JSON.parse(stdout);
}

test('preset forbidden extensions list stays identical between C# PackageSpec and JS pack-preset', async () => {
  const cs = await readFile(path.resolve('host/PackageSpec.cs'), 'utf8');
  const match = cs.match(/ForbiddenPresetExtensions[\s\S]*?\{([\s\S]*?)\};/);
  assert.ok(match, 'ForbiddenPresetExtensions found in host/PackageSpec.cs');
  const csExtensions = new Set([...match[1].matchAll(/"(\.[a-z0-9]+)"/gi)].map(m => m[1].toLowerCase()));
  assert.deepEqual([...FORBIDDEN_PRESET_EXTENSIONS].sort(), [...csExtensions].sort());
});

test('three-tier packing scripts produce compliant, deterministic, and case-strict archives', async () => {
  const root = path.resolve('.local', 'pack-test-' + randomUUID());
  const presetDir = path.join(root, 'when.static-demo');
  const viteDir = path.join(root, 'when.vite-demo');
  const pluginDir = path.join(root, 'when.dummy-plugin');
  const outDir = path.join(root, 'out');
  try {
    await mkdir(path.join(presetDir, 'settings'), { recursive: true });
    await mkdir(path.join(presetDir, 'ui'), { recursive: true });
    await mkdir(path.join(presetDir, 'scripts'), { recursive: true });
    await mkdir(path.join(presetDir, '.vscode'), { recursive: true });
    await writeFile(path.join(presetDir, 'ui', 'index.html'), '<!doctype html><body>Static Preset</body>');
    await writeFile(path.join(presetDir, 'scripts', 'main.js'), 'console.log("static runtime");');
    await writeFile(path.join(presetDir, 'settings', 'live.html'), '<!doctype html><body>Settings</body>');
    await writeFile(path.join(presetDir, 'defaults.json'), JSON.stringify({ title: 'Hello' }));
    await writeFile(path.join(presetDir, 'preview.png'), 'png-bytes');
    await writeFile(path.join(presetDir, '.env'), 'SECRET=1');
    await writeFile(path.join(presetDir, '.npmrc'), '//registry/:_authToken=secret');
    await writeFile(path.join(presetDir, '.vscode', 'settings.json'), '{}');
    await writeFile(path.join(presetDir, 'preset.json'), JSON.stringify({
      formatVersion: 1,
      sdkVersion: 2,
      id: 'when.static-demo',
      author: 'when',
      name: '静态预设示例',
      version: '1.2.3',
      license: 'MIT',
      preview: 'preview.png',
      fonts: ['Hexin Pixel'],
      defaultScene: 'live',
      defaults: 'defaults.json',
      build: { kind: 'none' },
      scenes: [{ id: 'live', name: 'Live', entry: 'ui/index.html', settingsPage: 'settings/live.html' }],
    }));

    const presetResult = await packPreset({ presetDir, outDir });
    assert.equal(presetResult.fileName, 'when.static-demo.suipreset');
    const presetArchive = await readZipEntries(presetResult.file);
    assert.deepEqual(
      presetArchive.entries.sort(),
      ['defaults.json', 'preset.json', 'preview.png', 'scripts/main.js', 'settings/live.html', 'ui/index.html'],
    );
    assert.equal(JSON.parse(presetArchive.presetJson).id, 'when.static-demo');

    const secondRun = await packPreset({ presetDir, outDir });
    assert.equal(secondRun.sha256, presetResult.sha256);

    await mkdir(path.join(viteDir, 'ui'), { recursive: true });
    await mkdir(path.join(viteDir, 'scripts'), { recursive: true });
    await writeFile(path.join(viteDir, 'ui', 'index.html'), '<!doctype html><body>Vite</body>');
    await writeFile(path.join(viteDir, 'scripts', 'helper.js'), '// build script');
    await writeFile(path.join(viteDir, 'preset.json'), JSON.stringify({
      formatVersion: 1, sdkVersion: 2, id: 'when.vite-demo', author: 'when', name: 'Vite Demo', version: '1.0.0',
      defaultScene: 'live', build: { kind: 'vite', output: 'ui' }, scenes: [{ id: 'live', name: 'Live', entry: 'ui/index.html' }],
    }));
    const viteResult = await packPreset({ presetDir: viteDir, outDir, noBuild: true });
    assert.deepEqual((await readZipEntries(viteResult.file)).entries.sort(), ['preset.json', 'ui/index.html']);

    await writeFile(path.join(presetDir, 'ui', 'bad.dll'), 'mz');
    await assert.rejects(() => packPreset({ presetDir, outDir }), /native or script executable/);
    await rm(path.join(presetDir, 'ui', 'bad.dll'));

    await writeFile(path.join(presetDir, 'preset.json'), JSON.stringify({
      formatVersion: 1, sdkVersion: 2, id: 'other.static-demo', author: 'when', name: 'Bad', version: '1.0.0',
      defaultScene: 'live', build: { kind: 'none' }, scenes: [{ id: 'live', name: 'Live', entry: 'ui/index.html' }],
    }));
    await assert.rejects(() => packPreset({ presetDir, outDir }), /author/);

    await mkdir(pluginDir, { recursive: true });
    await writeFile(path.join(pluginDir, 'plugin.json'), JSON.stringify({
      sdkVersion: 1,
      id: 'when.dummy-plugin',
      author: 'when',
      name: '示例插件',
      version: '1.0.5',
      assembly: 'Dummy.dll',
      type: 'StreamUI.Dummy.Plugin',
      capabilities: ['demo.tick'],
      settingsPage: 'settings.html',
      files: ['MediaSession.ps1'],
    }));
    await writeFile(path.join(pluginDir, 'Dummy.dll'), 'dummy-dll');
    await writeFile(path.join(pluginDir, 'Helper.dll'), 'helper-dll');
    await writeFile(path.join(pluginDir, 'StreamUI.Contracts.dll'), 'shared-contracts');
    await writeFile(path.join(pluginDir, 'Dummy.deps.json'), JSON.stringify({
      targets: {
        'net10.0': {
          'Dummy/1.0.0': { runtime: { 'Dummy.dll': {} } },
          'Helper/1.0.0': { runtime: { 'lib/net10.0/Helper.dll': {} } },
          'StreamUI.Contracts/1.0.0': { runtime: { 'StreamUI.Contracts.dll': {} } },
        },
      },
    }));
    await writeFile(path.join(pluginDir, 'settings.html'), '<body>Plugin Settings</body>');
    await writeFile(path.join(pluginDir, 'MediaSession.ps1'), 'Write-Output ok');
    await writeFile(path.join(pluginDir, 'Dummy.cs'), '// should not be packaged');
    await writeFile(path.join(pluginDir, 'build.ps1'), '# should not be packaged');

    // Trailing directory separator must work cleanly.
    const pluginOut = await execFileAsync('powershell.exe', [
      '-NoProfile', '-File', path.resolve('scripts/pack-plugin.ps1'),
      '-PluginDir', pluginDir + path.sep, '-OutDir', outDir, '-NoBuild',
    ], { windowsHide: true });
    const pluginResult = JSON.parse(pluginOut.stdout);
    assert.equal(pluginResult.fileName, 'when.dummy-plugin.suiplugin');
    const pluginArchive = await readZipEntries(pluginResult.file);
    assert.deepEqual(
      pluginArchive.entries.sort(),
      ['Dummy.deps.json', 'Dummy.dll', 'Helper.dll', 'MediaSession.ps1', 'plugin.json', 'settings.html'],
    );

    // Uppercase id in plugin.json must be rejected (-cmatch / -cne).
    await writeFile(path.join(pluginDir, 'plugin.json'), JSON.stringify({
      sdkVersion: 1, id: 'when.Dummy', author: 'when', name: 'Bad Case', version: '1.0.0',
      assembly: 'Dummy.dll', type: 'T', capabilities: ['c'],
    }));
    await assert.rejects(() => execFileAsync('powershell.exe', [
      '-NoProfile', '-File', path.resolve('scripts/pack-plugin.ps1'),
      '-PluginDir', pluginDir, '-OutDir', outDir, '-NoBuild',
    ], { windowsHide: true }));

    // Single-entry bundle and multi-entry bundle with -Optional.
    const singleBundleOut = await execFileAsync('powershell.exe', [
      '-NoProfile', '-File', path.resolve('scripts/pack-bundle.ps1'),
      '-Author', 'when', '-Name', 'single', '-DisplayName', 'Single Bundle', '-Version', '1.0.0',
      '-Packages', pluginResult.file, '-OutDir', outDir,
    ], { windowsHide: true });
    assert.equal(JSON.parse(singleBundleOut.stdout).entries.length, 1);

    const bundleOut = await execFileAsync('powershell.exe', [
      '-NoProfile', '-File', path.resolve('scripts/pack-bundle.ps1'),
      '-Author', 'when', '-Name', 'starter', '-DisplayName', 'StreamUI Starter', '-Version', '1.0.0',
      '-Description', 'Starter bundle', '-License', 'MIT',
      '-Packages', [pluginResult.file, presetResult.file].join(','),
      '-Optional', 'when.static-demo',
      '-OutDir', outDir,
    ], { windowsHide: true });
    const bundleResult = JSON.parse(bundleOut.stdout);
    assert.equal(bundleResult.fileName, 'when.starter.suipack');
    const bundleArchive = await readZipEntries(bundleResult.file);
    assert.deepEqual(bundleArchive.entries.sort(), ['pack.json', 'when.dummy-plugin.suiplugin', 'when.static-demo.suipreset']);
    const packManifest = JSON.parse(bundleArchive.packJson);
    assert.equal(packManifest.id, 'when.starter');
    assert.equal(packManifest.author, 'when');
    const expectedPluginHash = createHash('sha256').update(await readFile(pluginResult.file)).digest('hex');
    const pluginEntry = packManifest.entries.find(e => e.id === 'when.dummy-plugin');
    const presetEntry = packManifest.entries.find(e => e.id === 'when.static-demo');
    assert.equal(pluginEntry.sha256, expectedPluginHash);
    assert.equal(pluginEntry.selectedByDefault, true);
    assert.equal(presetEntry.selectedByDefault, false);

    // Unknown -Optional or uppercase author in pack-bundle.ps1 must fail.
    await assert.rejects(() => execFileAsync('powershell.exe', [
      '-NoProfile', '-File', path.resolve('scripts/pack-bundle.ps1'),
      '-Author', 'when', '-Name', 'starter', '-DisplayName', 'Starter', '-Version', '1.0.0',
      '-Packages', pluginResult.file, '-Optional', 'when.nonexistent', '-OutDir', outDir,
    ], { windowsHide: true }));
    await assert.rejects(() => execFileAsync('powershell.exe', [
      '-NoProfile', '-File', path.resolve('scripts/pack-bundle.ps1'),
      '-Author', 'When', '-Name', 'starter', '-DisplayName', 'Starter', '-Version', '1.0.0',
      '-Packages', pluginResult.file, '-OutDir', outDir,
    ], { windowsHide: true }));
  } finally {
    await rm(root, { recursive: true, force: true });
  }
});
