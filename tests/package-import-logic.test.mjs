import test from 'node:test';
import assert from 'node:assert/strict';
import {
  computeBatchProvidedPlugins,
  formatHostLabel,
  hasInstallableSelection,
  orderPackageBatch,
  resolveDependencyState,
} from '../src/package-import-model.ts';
import { shortExtensionId } from '../src/sdk/client.ts';

test('package import model orders plugins and packs before presets and resolves cross-batch dependencies', () => {
  const presetItem = {
    key: 'preset:when.latenite',
    selectedEntries: new Set(),
    activate: true,
    urlSelections: new Set(),
    inspect: {
      fileName: 'when.latenite.suipreset', sha256: 'a'.repeat(64), size: 100, kind: 'preset',
      id: 'when.latenite', shortId: 'latenite', author: 'when', name: 'LATENITE', version: '2.2.7',
      description: '', license: 'MIT', installedVersion: null, isUpgrade: false, previewDataUrl: '',
      fonts: ['Hexin Pixel'], sceneCount: 3, assembly: '', capabilities: [], entries: [],
      dependencies: [
        { id: 'when.obs-scenes', shortId: 'obs-scenes', minimumVersion: '1.0.1', required: true, installed: false, installedVersion: null, satisfied: false, packageUrl: '', sha256: '' },
        { id: 'when.laplace', shortId: 'laplace', minimumVersion: '1.0.1', required: true, installed: false, installedVersion: null, satisfied: false, packageUrl: 'https://cdn.example.com/when.laplace.suiplugin', sha256: 'b'.repeat(64) },
        { id: 'when.desktop-audio', shortId: 'desktop-audio', minimumVersion: '1.0.3', required: true, installed: true, installedVersion: '1.0.3', satisfied: true, packageUrl: '', sha256: '' },
      ],
    },
  };

  const packItem = {
    key: 'pack:when.starter',
    selectedEntries: new Set(['when.obs-scenes.suiplugin']),
    activate: false,
    urlSelections: new Set(),
    inspect: {
      fileName: 'when.starter.suipack', sha256: 'c'.repeat(64), size: 200, kind: 'pack',
      id: 'when.starter', shortId: 'starter', author: 'when', name: 'Starter', version: '1.0.0',
      description: '', license: 'MIT', installedVersion: null, isUpgrade: false, previewDataUrl: '',
      fonts: [], sceneCount: 0, dependencies: [], assembly: '', capabilities: [],
      entries: [
        { kind: 'plugin', file: 'when.obs-scenes.suiplugin', id: 'when.obs-scenes', shortId: 'obs-scenes', author: 'when', name: 'OBS', version: '1.0.1', description: '', license: 'MIT', sha256: 'd'.repeat(64), installedVersion: null, isUpgrade: false, selectedByDefault: true, assembly: 'ObsScenes.dll', capabilities: [], previewDataUrl: '', fonts: [], sceneCount: 0, dependencies: [] },
        { kind: 'plugin', file: 'when.desktop-input.suiplugin', id: 'when.desktop-input', shortId: 'desktop-input', author: 'when', name: 'Input', version: '1.0.1', description: '', license: 'MIT', sha256: 'e'.repeat(64), installedVersion: null, isUpgrade: false, selectedByDefault: false, assembly: 'DesktopInput.dll', capabilities: [], previewDataUrl: '', fonts: [], sceneCount: 0, dependencies: [] },
      ],
    },
  };

  const ordered = orderPackageBatch([presetItem, packItem]);
  assert.deepEqual(ordered.map(x => x.inspect.kind), ['pack', 'preset']);

  let provided = computeBatchProvidedPlugins(ordered);
  assert.equal(resolveDependencyState(presetItem.inspect.dependencies[0], provided), 'pending');
  assert.equal(resolveDependencyState(presetItem.inspect.dependencies[1], provided), 'missing');
  assert.equal(resolveDependencyState(presetItem.inspect.dependencies[2], provided), 'installed');

  // Unchecking pack entry turns obs-scenes back to missing; checking URL download marks laplace pending.
  packItem.selectedEntries.clear();
  assert.equal(hasInstallableSelection([packItem]), false);
  presetItem.urlSelections.add('when.laplace');
  provided = computeBatchProvidedPlugins(ordered);
  assert.equal(resolveDependencyState(presetItem.inspect.dependencies[0], provided), 'missing');
  assert.equal(resolveDependencyState(presetItem.inspect.dependencies[1], provided), 'pending');
  assert.equal(hasInstallableSelection(ordered), true);

  assert.equal(formatHostLabel('https://cdn.example.com/when.laplace.suiplugin'), 'cdn.example.com');
  assert.equal(shortExtensionId('when.obs-scenes'), 'obs-scenes');
  assert.equal(shortExtensionId('uptime'), 'uptime');
});
