import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdir, rm, writeFile } from 'node:fs/promises';
import { randomUUID } from 'node:crypto';
import path from 'node:path';
import { validateExtensionRepository } from '../scripts/validate-extension-repo.mjs';

test('repository checks require buildable source and reject tracked runtime artifacts', async () => {
  const base = path.resolve('.local/repository-test-' + randomUUID());
  const root = path.join(base, 'demo');
  try {
    await mkdir(root, { recursive: true });
    await writeFile(path.join(root, 'plugin.json'), JSON.stringify({ id: 'demo', sdkVersion: 1, version: '1.0.0', build: { kind: 'dotnet', project: 'Demo.csproj' } }));
    const source = ['README.md', '.gitignore', 'plugin.json', 'build.ps1', 'NuGet.Config', 'Demo.csproj', 'Demo.cs'];
    assert.deepEqual(await validateExtensionRepository(root, source), []);
    const errors = await validateExtensionRepository(root, source.filter(name => name !== 'build.ps1').concat('Demo.dll', 'bin/Release/Demo.dll'));
    assert.ok(errors.some(error => error.includes('build.ps1')));
    assert.equal(errors.filter(error => error.startsWith('Generated artifact')).length, 2);
  } finally {
    await rm(base, { recursive: true, force: true });
  }
});

test('repository checks support namespaced ids, static build.kind=none presets, and extra plugin files', async () => {
  const base = path.resolve('.local/repository-test-' + randomUUID());
  const presetRoot = path.join(base, 'when.static-demo');
  const pluginRoot = path.join(base, 'system-media');
  try {
    await mkdir(presetRoot, { recursive: true });
    await writeFile(path.join(presetRoot, 'preset.json'), JSON.stringify({
      formatVersion: 1,
      sdkVersion: 2,
      id: 'when.static-demo',
      author: 'when',
      name: 'Static Demo',
      version: '1.0.0',
      preview: 'preview.png',
      fonts: ['Hexin Pixel'],
      build: { kind: 'none' },
      defaultScene: 'live',
      scenes: [{ id: 'live', name: 'Live', entry: 'ui/index.html' }],
      plugins: [{ id: 'when.system-media', minimumVersion: '1.0.0', required: true, packageUrl: 'https://example.com/when.system-media.suiplugin', sha256: 'a'.repeat(64) }],
    }));
    const presetTracked = ['README.md', '.gitignore', 'preset.json', 'plugins.txt', 'preview.png', 'ui/index.html'];
    assert.deepEqual(await validateExtensionRepository(presetRoot, presetTracked), []);
    const badPreset = await validateExtensionRepository(presetRoot, presetTracked.filter(file => file !== 'preview.png'));
    assert.ok(badPreset.some(error => error.includes('preview.png')));

    await mkdir(pluginRoot, { recursive: true });
    await writeFile(path.join(pluginRoot, 'plugin.json'), JSON.stringify({
      id: 'when.system-media',
      author: 'when',
      sdkVersion: 1,
      version: '1.0.2',
      files: ['MediaSession.ps1'],
      build: { kind: 'dotnet', project: 'SystemMedia.csproj' },
    }));
    const pluginTracked = ['README.md', '.gitignore', 'plugin.json', 'build.ps1', 'NuGet.Config', 'SystemMedia.csproj', 'Plugin.cs', 'MediaSession.ps1'];
    assert.deepEqual(await validateExtensionRepository(pluginRoot, pluginTracked), []);
    const missingExtra = await validateExtensionRepository(pluginRoot, pluginTracked.filter(file => file !== 'MediaSession.ps1'));
    assert.ok(missingExtra.some(error => error.includes('MediaSession.ps1')));

    await writeFile(path.join(presetRoot, 'preset.json'), JSON.stringify({
      formatVersion: 1,
      sdkVersion: 2,
      id: 'when.static-demo',
      license: 'x'.repeat(101),
      name: 'Invalid Metadata',
      version: '1.0.0',
      fonts: Array.from({ length: 33 }, (_, i) => `Font ${i}`),
      build: { kind: 'none' },
      defaultScene: 'live',
      scenes: [{ id: 'live', name: 'Live', entry: 'ui/index.html' }],
      plugins: [{ id: 'Invalid.Id', minimumVersion: '1.0.0', required: true }],
    }));
    const alignedErrors = await validateExtensionRepository(presetRoot, presetTracked);
    assert.ok(alignedErrors.some(error => error.includes('requires author')));
    assert.ok(alignedErrors.some(error => error.includes('license')));
    assert.ok(alignedErrors.some(error => error.includes('32')));
    assert.ok(alignedErrors.some(error => error.includes('Invalid plugin dependency id')));
  } finally {
    await rm(base, { recursive: true, force: true });
  }
});
