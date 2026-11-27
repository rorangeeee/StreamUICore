import assert from 'node:assert/strict';
import { execFile, spawn } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { mkdir, readFile, rm } from 'node:fs/promises';
import { createServer } from 'node:net';
import path from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { promisify } from 'node:util';

const execFileAsync = promisify(execFile);
const hostPath = path.resolve(process.argv[2] ?? '.local/host-package/StreamUI.Core.exe');
const releaseDir = path.resolve(process.argv[3] ?? 'release');
const coreZip = path.join(releaseDir, 'StreamUICore-0.6.1-win-x64.zip');
const starterPack = path.join(releaseDir, 'when.starter.suipack');
const laplacePlugin = path.join(releaseDir, 'when.laplace.suiplugin');
const audioPlugin = path.join(releaseDir, 'when.desktop-audio.suiplugin');
const latenitePreset = path.join(releaseDir, 'when.latenite.suipreset');

const root = path.resolve('.local', 'stage1-acceptance-' + randomUUID());
const dataDir = path.join(root, 'data');
const presetsDir = path.join(root, 'presets');
const pluginsDir = path.join(root, 'plugins');

async function freePort() {
  const server = createServer();
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  const port = server.address().port;
  await new Promise(resolve => server.close(resolve));
  return port;
}

const obsPort = await freePort();
let configPort = await freePort();
while (configPort === obsPort) configPort = await freePort();
const configBase = `http://127.0.0.1:${configPort}`;

// 1. Verify Core release archive stays pure (0 plugins, 0 presets).
const zipCheckScript = [
  'Add-Type -AssemblyName System.IO.Compression.FileSystem',
  `$z = [IO.Compression.ZipFile]::OpenRead('${coreZip.replace(/'/g, "''")}')`,
  'try { @($z.Entries | Where-Object Name | ForEach-Object { $_.FullName.Replace("\\","/") }) | ConvertTo-Json } finally { $z.Dispose() }',
].join('; ');
const { stdout: coreEntriesRaw } = await execFileAsync('powershell.exe', ['-NoProfile', '-Command', zipCheckScript], { windowsHide: true });
assert.deepEqual(
  JSON.parse(coreEntriesRaw).sort(),
  ['README-Host.txt', 'StreamUI Core.exe', 'sdk/native/StreamUI.Contracts.dll', 'sdk/native/sdk.json'],
);

await mkdir(root, { recursive: true });
const host = spawn(hostPath, [
  '--headless', '--no-open', '--obs-port', String(obsPort), '--config-port', String(configPort),
  '--data-dir', dataDir, '--presets-dir', presetsDir, '--plugins-dir', pluginsDir,
], { windowsHide: true, stdio: 'ignore' });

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

async function uploadPkg(route, filePath, extraFields = {}, expected = 200) {
  const form = new FormData();
  form.append('file', new Blob([await readFile(filePath)]), path.basename(filePath));
  for (const [k, v] of Object.entries(extraFields)) form.append(k, v);
  const res = await fetch(configBase + route, {
    method: 'POST',
    headers: { 'X-StreamUI-Request': '1' },
    body: form,
  });
  const text = await res.text();
  assert.equal(res.status, expected, `${route} (${path.basename(filePath)}) -> ${res.status}: ${text}`);
  return text ? JSON.parse(text) : null;
}

try {
  let ready = false;
  for (let i = 0; i < 100 && host.exitCode === null; i++) {
    try { if ((await fetch(configBase + '/api/state')).ok) { ready = true; break; } } catch {}
    await delay(100);
  }
  assert.ok(ready, 'Host must start');

  // 2. Clean Core begins with 0 plugins and 0 presets.
  let state = await jsonReq('/api/state');
  assert.equal(state.plugins.length, 0);
  assert.equal(state.preset, null);
  assert.equal(state.scenes.length, 0);

  // 3. Import optional Starter bundle: exactly 3 generic plugins, no laplace/desktop-audio.
  const starterInspect = await uploadPkg('/api/packages/inspect', starterPack);
  assert.deepEqual(
    starterInspect.entries.map(e => e.id).sort(),
    ['when.desktop-input', 'when.obs-scenes', 'when.system-media'],
  );
  const starterImport = await uploadPkg('/api/packages/import', starterPack);
  assert.deepEqual(
    starterImport.installed.map(i => i.id).sort(),
    ['when.desktop-input', 'when.obs-scenes', 'when.system-media'],
  );

  // 4. Inspect LATENITE preset: detects missing when.laplace and when.desktop-audio.
  const lateniteInspect = await uploadPkg('/api/packages/inspect', latenitePreset);
  assert.equal(lateniteInspect.id, 'when.latenite');
  assert.equal(lateniteInspect.shortId, 'latenite');
  assert.deepEqual(lateniteInspect.fonts, ['Hexin Pixel']);
  const missing = lateniteInspect.dependencies.filter(d => d.required && !d.satisfied).map(d => d.id).sort();
  assert.deepEqual(missing, ['when.desktop-audio', 'when.laplace']);

  // 5. Install preset-paired plugins and activate LATENITE.
  await uploadPkg('/api/packages/import', laplacePlugin);
  await uploadPkg('/api/packages/import', audioPlugin);
  const presetImport = await uploadPkg('/api/packages/import', latenitePreset, { activate: 'true' });
  assert.equal(presetImport.activatedPresetId, 'when.latenite');

  state = await jsonReq('/api/state');
  assert.equal(state.preset.id, 'when.latenite');
  assert.equal(state.scene.activeId, 'when.latenite__ultrawide');
  for (const requiredId of ['when.desktop-audio', 'when.system-media', 'when.obs-scenes', 'when.laplace']) {
    assert.equal(state.plugins.find(p => p.id === requiredId)?.state, 'running', `${requiredId} must be running`);
  }

  // 6. Edit scene setting and re-import preset; user override survives upgrade.
  await jsonReq('/api/scenes/when.latenite__ultrawide/settings', 'PATCH', { titles: { chinese: ['保留用户标题'] } });
  const upgraded = await uploadPkg('/api/packages/import', latenitePreset);
  assert.equal(upgraded.installed[0].previousVersion, lateniteInspect.version);
  const sceneSettings = await jsonReq('/api/scenes/when.latenite__ultrawide/settings');
  assert.deepEqual(sceneSettings.titles.chinese, ['保留用户标题']);

  console.log('Stage 1 acceptance passed: pure Core -> Starter pack -> LATENITE + paired plugins -> upgrade preserved settings.');
} finally {
  try { await fetch(configBase + '/api/shutdown', { method: 'POST', headers: { 'X-StreamUI-Request': '1' } }); } catch { host.kill(); }
  await delay(300);
  if (host.exitCode === null) host.kill();
  await rm(root, { recursive: true, force: true });
}
