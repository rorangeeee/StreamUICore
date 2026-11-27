import assert from 'node:assert/strict';
import { execFile, spawn } from 'node:child_process';
import { createHash, randomUUID } from 'node:crypto';
import { createServer as createHttpServer } from 'node:http';
import { mkdir, readFile, readdir, rm, writeFile } from 'node:fs/promises';
import { createServer as createNetServer } from 'node:net';
import path from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { promisify } from 'node:util';
import { packPreset } from '../scripts/pack-preset.mjs';
import { subscriber } from './ws-fixture.mjs';

const execFileAsync = promisify(execFile);
const hostPath = path.resolve(process.argv[2] ?? '.local/host-package/StreamUI.Core.exe');
const root = path.resolve('.local', 'pkg-int-' + randomUUID());
const dataDir = path.join(root, 'data');
const presetsDir = path.join(root, 'presets');
const pluginsDir = path.join(root, 'plugins');
const workDir = path.join(root, 'work');
const outV1 = path.join(root, 'out-v1');
const outV2 = path.join(root, 'out-v2');

async function freePort() {
  const server = createNetServer();
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  const port = server.address().port;
  await new Promise(resolve => server.close(resolve));
  return port;
}

async function createZipFromMap(zipPath, entries) {
  const staging = path.join(workDir, 'zip-' + randomUUID());
  await mkdir(staging, { recursive: true });
  for (const [rel, content] of Object.entries(entries)) {
    const target = path.join(staging, rel);
    await mkdir(path.dirname(target), { recursive: true });
    await writeFile(target, content);
  }
  const script = [
    'Add-Type -AssemblyName System.IO.Compression',
    'Add-Type -AssemblyName System.IO.Compression.FileSystem',
    `$zip = [IO.Compression.ZipFile]::Open('${zipPath.replace(/'/g, "''")}', [IO.Compression.ZipArchiveMode]::Create)`,
    'try {',
    ...Object.keys(entries).map(rel =>
      `[IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, '${path.join(staging, rel).replace(/'/g, "''")}', '${rel}', [IO.Compression.CompressionLevel]::Optimal) | Out-Null`
    ),
    '} finally { $zip.Dispose() }',
  ].join('; ');
  await execFileAsync('powershell.exe', ['-NoProfile', '-Command', script], { windowsHide: true });
}

async function buildProbePlugin(id, version, outDir, legacyId = '') {
  const dir = path.join(workDir, `${id}-${version}`);
  await mkdir(dir, { recursive: true });
  const uptimeSource = await readFile(new URL('./fixtures/uptime/UptimePlugin.cs', import.meta.url), 'utf8');
  await writeFile(path.join(dir, 'UptimePlugin.cs'), uptimeSource);
  await writeFile(path.join(dir, 'Probe.csproj'),
    '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><Nullable>enable</Nullable><ImplicitUsings>enable</ImplicitUsings></PropertyGroup><ItemGroup><Reference Include="StreamUI.Contracts"><HintPath>$(StreamUISdkPath)/StreamUI.Contracts.dll</HintPath><Private>false</Private></Reference></ItemGroup></Project>');
  await writeFile(path.join(dir, 'NuGet.Config'), '<configuration><packageSources><clear /></packageSources></configuration>');
  await writeFile(path.join(dir, 'build.ps1'), [
    'param([Parameter(Mandatory=$true)][string]$SdkPath)',
    "$ErrorActionPreference = 'Stop'",
    'dotnet build -c Release --configfile NuGet.Config "-p:StreamUISdkPath=$SdkPath"',
    'if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }',
    "Copy-Item -LiteralPath 'bin/Release/net10.0/Probe.dll' -Destination '.' -Force",
    "Copy-Item -LiteralPath 'bin/Release/net10.0/Probe.deps.json' -Destination '.' -Force",
  ].join('\n'));
  await writeFile(path.join(dir, 'settings.html'), '<!doctype html><body>Probe Settings</body>');
  await writeFile(path.join(dir, 'plugin.json'), JSON.stringify({
    sdkVersion: 1,
    id,
    ...(legacyId ? { legacyId } : {}),
    author: 'when',
    name: `Probe ${id.split('.')[1]}`,
    version,
    license: 'MIT',
    assembly: 'Probe.dll',
    type: 'StreamUI.Examples.UptimePlugin',
    capabilities: ['uptime'],
    settingsPage: 'settings.html',
  }));
  const { stdout } = await execFileAsync('powershell.exe', [
    '-NoProfile', '-File', path.resolve('scripts/pack-plugin.ps1'),
    '-PluginDir', dir, '-OutDir', outDir,
  ], { windowsHide: true });
  return JSON.parse(stdout);
}

async function buildDemoPreset(version, outDir, probeBUrl, probeBSha) {
  const dir = path.join(workDir, `when.demo-${version}`);
  await mkdir(path.join(dir, 'ui'), { recursive: true });
  await mkdir(path.join(dir, 'settings'), { recursive: true });
  await writeFile(path.join(dir, 'ui', 'index.html'), `<!doctype html><body>Demo ${version}</body>`);
  await writeFile(path.join(dir, 'settings', 'live.html'), '<!doctype html><body>Live Settings</body>');
  await writeFile(path.join(dir, 'defaults.json'), JSON.stringify({ title: `Author ${version}` }));
  await writeFile(path.join(dir, 'preview.png'), 'png-preview-bytes');
  await writeFile(path.join(dir, 'preset.json'), JSON.stringify({
    formatVersion: 1,
    sdkVersion: 2,
    id: 'when.demo',
    author: 'when',
    name: 'Demo Preset',
    version,
    license: 'MIT',
    preview: 'preview.png',
    fonts: ['Hexin Pixel'],
    defaultScene: 'live',
    defaults: 'defaults.json',
    build: { kind: 'none' },
    scenes: [{ id: 'live', name: 'Live', entry: 'ui/index.html', settingsPage: 'settings/live.html' }],
    plugins: [
      { id: 'when.probe-a', minimumVersion: '1.0.0', required: true },
      { id: 'when.probe-b', minimumVersion: '1.0.0', required: true, packageUrl: probeBUrl, sha256: probeBSha },
    ],
  }));
  return packPreset({ presetDir: dir, outDir });
}

await mkdir(workDir, { recursive: true });
const probeA1 = await buildProbePlugin('when.probe-a', '1.0.0', outV1);
const probeA2 = await buildProbePlugin('when.probe-a', '2.0.0', outV2);
const probeB1 = await buildProbePlugin('when.probe-b', '1.0.0', outV1);

const starterOut = await execFileAsync('powershell.exe', [
  '-NoProfile', '-File', path.resolve('scripts/pack-bundle.ps1'),
  '-Author', 'when', '-Name', 'starter', '-DisplayName', 'Starter Test', '-Version', '1.0.0',
  '-Packages', [probeA1.file, probeB1.file].join(','),
  '-Optional', 'when.probe-b',
  '-OutDir', outV1,
], { windowsHide: true });
const starter = JSON.parse(starterOut.stdout);

const dlPort = await freePort();
const dlServer = createHttpServer(async (req, res) => {
  if (req.url === '/when.probe-b.suiplugin') {
    const bytes = await readFile(probeB1.file);
    res.writeHead(200, { 'Content-Type': 'application/octet-stream', 'Content-Length': bytes.length });
    res.end(bytes);
  } else {
    res.writeHead(404);
    res.end();
  }
});
await new Promise(resolve => dlServer.listen(dlPort, '127.0.0.1', resolve));

const probeBUrl = `http://127.0.0.1:${dlPort}/when.probe-b.suiplugin`;
const presetV1 = await buildDemoPreset('1.0.0', outV1, probeBUrl, probeB1.sha256);
const presetV2 = await buildDemoPreset('2.0.0', outV2, probeBUrl, probeB1.sha256);

const evilZip = path.join(workDir, 'when.evil.suipreset');
await createZipFromMap(evilZip, { '../escape.txt': 'bad' });
const dllPresetZip = path.join(workDir, 'when.badpreset.suipreset');
await createZipFromMap(dllPresetZip, { 'ui/evil.dll': 'mz' });
const tamperedPack = path.join(workDir, 'when.tampered.suipack');
await createZipFromMap(tamperedPack, {
  'pack.json': JSON.stringify({
    formatVersion: 1, id: 'when.tampered', author: 'when', name: 'Tampered', version: '1.0.0',
    entries: [{ kind: 'plugin', file: 'when.probe-a.suiplugin', id: 'when.probe-a', name: 'Probe', version: '1.0.0', sha256: '0'.repeat(64) }],
  }),
  'when.probe-a.suiplugin': await readFile(probeA1.file),
});

const obsPort = await freePort();
let configPort = await freePort();
while (configPort === obsPort) configPort = await freePort();
const configBase = `http://127.0.0.1:${configPort}`;
const outputBase = `http://127.0.0.1:${obsPort}`;
let host;

async function startHost() {
  host = spawn(hostPath, [
    '--headless', '--no-open', '--obs-port', String(obsPort), '--config-port', String(configPort),
    '--data-dir', dataDir, '--presets-dir', presetsDir, '--plugins-dir', pluginsDir,
  ], { windowsHide: true, stdio: 'ignore' });
  for (let i = 0; i < 100 && host.exitCode === null; i++) {
    try { if ((await fetch(configBase + '/api/state')).ok) return; } catch {}
    await delay(100);
  }
  throw Error('Host startup timeout. See ' + path.join(dataDir, 'host.log'));
}

async function stopHost() {
  if (!host || host.exitCode !== null) return;
  const exited = new Promise(resolve => host.once('exit', resolve));
  try {
    await fetch(configBase + '/api/shutdown', { method: 'POST', headers: { 'X-StreamUI-Request': '1' } });
  } catch {}
  await Promise.race([exited, delay(8000)]);
  if (host.exitCode === null) host.kill();
}

async function jsonReq(route, method = 'GET', body, expected = 200) {
  const res = await fetch(configBase + route, {
    method,
    headers: { 'Content-Type': 'application/json', 'X-StreamUI-Request': '1' },
    ...(body === undefined ? {} : { body: JSON.stringify(body) }),
  });
  const text = await res.text();
  assert.equal(res.status, expected, `${route} -> ${res.status}: ${text}`);
  return text ? JSON.parse(text) : null;
}

async function uploadPkg(route, filePath, uploadName, extraFields = {}, expected = 200, base = configBase) {
  const form = new FormData();
  const bytes = await readFile(filePath);
  form.append('file', new Blob([bytes]), uploadName ?? path.basename(filePath));
  for (const [k, v] of Object.entries(extraFields)) form.append(k, v);
  const res = await fetch(base + route, {
    method: 'POST',
    headers: { 'X-StreamUI-Request': '1' },
    body: form,
  });
  const text = await res.text();
  assert.equal(res.status, expected, `${route} (${uploadName ?? path.basename(filePath)}) -> ${res.status}: ${text}`);
  return text ? JSON.parse(text) : null;
}

try {
  await startHost();

  // Output port must reject package APIs with 404.
  await uploadPkg('/api/packages/inspect', presetV1.file, 'when.demo.suipreset', {}, 404, outputBase);

  // Reject invalid names, ZipSlip, executable preset files, and tampered pack sha256.
  await uploadPkg('/api/packages/inspect', presetV1.file, 'bad.suipreset', {}, 400);
  await uploadPkg('/api/packages/inspect', evilZip, 'when.evil.suipreset', {}, 400);
  await uploadPkg('/api/packages/inspect', dllPresetZip, 'when.badpreset.suipreset', {}, 400);
  await uploadPkg('/api/packages/inspect', tamperedPack, 'when.tampered.suipack', {}, 400);

  // Inspect Starter suipack and install only selected entry.
  const inspectedPack = await uploadPkg('/api/packages/inspect', starter.file);
  assert.equal(inspectedPack.kind, 'pack');
  assert.equal(inspectedPack.entries.length, 2);
  assert.equal(inspectedPack.entries.find(e => e.id === 'when.probe-a').selectedByDefault, true);
  assert.equal(inspectedPack.entries.find(e => e.id === 'when.probe-b').selectedByDefault, false);

  const importedPack = await uploadPkg('/api/packages/import', starter.file, undefined, {
    selected: JSON.stringify(['when.probe-a.suiplugin']),
  });
  assert.deepEqual(importedPack.installed.map(i => i.id), ['when.probe-a']);
  assert.deepEqual(await readdir(pluginsDir), ['when.probe-a']);

  // Inspect preset: check previewDataUrl, fonts, and dependency status.
  const inspectedPreset = await uploadPkg('/api/packages/inspect', presetV1.file);
  assert.equal(inspectedPreset.kind, 'preset');
  assert.equal(inspectedPreset.shortId, 'demo');
  assert.ok(inspectedPreset.previewDataUrl.startsWith('data:image/png;base64,'));
  assert.deepEqual(inspectedPreset.fonts, ['Hexin Pixel']);
  const depA = inspectedPreset.dependencies.find(d => d.id === 'when.probe-a');
  const depB = inspectedPreset.dependencies.find(d => d.id === 'when.probe-b');
  assert.equal(depA.satisfied, true);
  assert.equal(depB.satisfied, false);
  assert.equal(depB.packageUrl, probeBUrl);

  // import-url rejects bad sha256 and accepts valid sha256.
  await jsonReq('/api/packages/import-url', 'POST', { url: probeBUrl, expectedId: 'when.probe-b', expectedSha256: 'f'.repeat(64) }, 400);
  const dlImported = await jsonReq('/api/packages/import-url', 'POST', { url: probeBUrl, expectedId: 'when.probe-b', expectedSha256: probeB1.sha256 }, 200);
  assert.equal(dlImported.installed[0].id, 'when.probe-b');

  // Import and activate preset.
  const importedPreset = await uploadPkg('/api/packages/import', presetV1.file, undefined, { activate: 'true' });
  assert.equal(importedPreset.activatedPresetId, 'when.demo');
  let state = await jsonReq('/api/state');
  assert.equal(state.preset.id, 'when.demo');
  assert.equal(state.scene.activeId, 'when.demo__live');
  assert.equal(state.plugins.find(p => p.id === 'when.probe-a').state, 'running');
  assert.equal(state.plugins.find(p => p.id === 'when.probe-b').state, 'running');

  // Persist user customizations across preset & plugin upgrades.
  await jsonReq('/api/presets/when.demo/settings', 'PATCH', { title: 'My Custom Title' });
  await jsonReq('/api/scenes/when.demo__live/settings', 'PATCH', { subtitle: 'Keep Me' });
  await jsonReq('/api/plugins/when.probe-a/settings', 'PATCH', { interval: 456 });

  const upgradedPreset = await uploadPkg('/api/packages/import', presetV2.file);
  assert.equal(upgradedPreset.installed[0].previousVersion, '1.0.0');
  assert.equal(upgradedPreset.installed[0].version, '2.0.0');
  assert.equal((await jsonReq('/api/presets/when.demo/settings')).title, 'My Custom Title');
  assert.equal((await jsonReq('/api/scenes/when.demo__live/settings')).subtitle, 'Keep Me');

  // Upgrade running plugin.
  const upgradedPlugin = await uploadPkg('/api/packages/import', probeA2.file);
  assert.equal(upgradedPlugin.installed[0].previousVersion, '1.0.0');
  assert.equal(upgradedPlugin.installed[0].version, '2.0.0');
  if (upgradedPlugin.restartRequired) {
    await stopHost();
    await startHost();
  }
  state = await jsonReq('/api/state');
  const pluginA = state.plugins.find(p => p.id === 'when.probe-a');
  assert.equal(pluginA.version, '2.0.0');
  assert.equal(pluginA.state, 'running');
  assert.equal((await jsonReq('/api/plugins/when.probe-a/settings')).interval, 456);

  // Verify dotted plugin id events and binary WebSocket stream.
  const eventsWs = subscriber(outputBase.replace('http:', 'ws:') + '/ws/events');
  const rawWs = subscriber(outputBase.replace('http:', 'ws:') + '/ws/plugins/when.probe-a/raw');
  try {
    const tick = await eventsWs.next(msg => msg.type === 'event' && msg.topic === 'plugin.when.probe-a.tick');
    assert.ok(tick.data.uptimeMs > 0);
    const frame = await rawWs.next(buf => buf instanceof ArrayBuffer);
    assert.equal(frame.byteLength, 8);
  } finally {
    eventsWs.socket.close();
    rawWs.socket.close();
  }

  // Verify legacyId migration when importing a namespaced plugin & preset over existing short-id settings.
  await mkdir(path.join(dataDir, 'plugin-settings'), { recursive: true });
  await mkdir(path.join(dataDir, 'preset-settings'), { recursive: true });
  await mkdir(path.join(dataDir, 'scene-settings'), { recursive: true });
  await writeFile(path.join(dataDir, 'plugin-settings', 'legacy-probe.json'), JSON.stringify({ interval: 777 }));
  await writeFile(path.join(dataDir, 'preset-settings', 'legacy-demo.json'), JSON.stringify({ title: 'Legacy Title' }));
  await writeFile(path.join(dataDir, 'scene-settings', 'legacy-demo__live.json'), JSON.stringify({ subtitle: 'Legacy Sub' }));

  const legacyProbe = await buildProbePlugin('when.legacy-probe', '2.0.0', outV2, 'legacy-probe');
  const legacyPresetDir = path.join(workDir, 'when.legacy-demo');
  await mkdir(path.join(legacyPresetDir, 'ui'), { recursive: true });
  await writeFile(path.join(legacyPresetDir, 'ui', 'index.html'), '<!doctype html><body>Legacy Mig</body>');
  await writeFile(path.join(legacyPresetDir, 'defaults.json'), JSON.stringify({ title: 'Default' }));
  await writeFile(path.join(legacyPresetDir, 'preset.json'), JSON.stringify({
    formatVersion: 1, sdkVersion: 2, id: 'when.legacy-demo', legacyId: 'legacy-demo', author: 'when',
    name: 'Legacy Demo', version: '2.0.0', defaultScene: 'live', defaults: 'defaults.json',
    build: { kind: 'none' }, scenes: [{ id: 'live', name: 'Live', entry: 'ui/index.html' }],
  }));
  const legacyPresetPkg = await packPreset({ presetDir: legacyPresetDir, outDir: outV2 });
  await uploadPkg('/api/packages/import', legacyProbe.file);
  await uploadPkg('/api/packages/import', legacyPresetPkg.file, undefined, { activate: 'true' });
  assert.equal((await jsonReq('/api/plugins/when.legacy-probe/settings')).interval, 777);
  assert.equal((await jsonReq('/api/presets/when.legacy-demo/settings')).title, 'Legacy Title');
  assert.equal((await jsonReq('/api/scenes/when.legacy-demo__live/settings')).subtitle, 'Legacy Sub');

  console.log('Stage 1.2 package inspect/import/url/upgrade tests passed.');
} finally {
  await stopHost();
  dlServer.close();
  await rm(root, { recursive: true, force: true });
}
