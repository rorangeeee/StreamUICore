import { readFile } from 'node:fs/promises';
import { execFile } from 'node:child_process';
import { promisify } from 'node:util';
import path from 'node:path';
import { pathToFileURL } from 'node:url';

const execute = promisify(execFile);
const SLUG = /^[a-z0-9][a-z0-9-]{0,29}$/;
const PACKAGE_ID = /^[a-z0-9][a-z0-9-]{0,29}\.[a-z0-9][a-z0-9-]{0,29}$/;
const HOST_ID = /^(?:[a-z0-9][a-z0-9_-]{0,63}|[a-z0-9][a-z0-9-]{0,29}\.[a-z0-9][a-z0-9_-]{0,63})$/;
const SHA256 = /^[0-9a-fA-F]{64}$/;

function isRelativePath(value) {
  return typeof value === 'string' && value.length > 0 && !value.includes('\\') && !value.includes(':')
    && !value.includes('?') && !value.includes('#')
    && value.split('/').every(part => part !== '' && part !== '.' && part !== '..');
}

function isSafePackageUrl(value) {
  if (typeof value !== 'string' || !value || /[\s\u0000-\u001f]/.test(value)) return false;
  try {
    const uri = new URL(value);
    const okScheme = uri.protocol === 'https:' || (uri.protocol === 'http:' && (uri.hostname === '127.0.0.1' || uri.hostname === 'localhost'));
    return okScheme && uri.hostname.length > 0 && uri.pathname.length > 1 && !uri.username && !uri.password && !uri.hash;
  } catch { return false; }
}

export async function validateExtensionRepository(root, tracked) {
  const errors = [], files = new Set(tracked);
  const requireFile = name => { if (!files.has(name)) errors.push('Missing tracked file: ' + name); };
  const read = async name => JSON.parse(await readFile(path.join(root, name), 'utf8'));
  for (const name of ['README.md', '.gitignore']) requireFile(name);
  const kind = files.has('preset.json') ? 'preset' : files.has('plugin.json') ? 'plugin' : null;
  if (!kind) {
    for (const name of files)
      if (/(^|\/)(node_modules|bin|obj|ui|release)\//.test(name) || /\.(dll|exe|pdb|deps\.json)$/i.test(name)) errors.push('Generated artifact must not be tracked: ' + name);
    return [...errors, 'Missing preset.json or plugin.json'];
  }
  const manifest = await read(kind + '.json');
  const buildKind = manifest.build?.kind;
  for (const name of files) {
    const generatedDir = kind === 'preset' && buildKind === 'none'
      ? /(^|\/)(node_modules|bin|obj|release)\//
      : /(^|\/)(node_modules|bin|obj|ui|release)\//;
    if (generatedDir.test(name) || /\.(dll|exe|pdb|deps\.json)$/i.test(name)) errors.push('Generated artifact must not be tracked: ' + name);
  }
  const id = manifest.id ?? '';
  const validId = SLUG.test(id) || PACKAGE_ID.test(id);
  const base = path.basename(root);
  const author = manifest.author;
  if (author !== undefined) {
    if (typeof author !== 'string' || !SLUG.test(author)) errors.push('author must be a lowercase slug');
    else if (id.includes('.') && !id.startsWith(author + '.')) errors.push('Namespaced manifest id must start with author.');
  } else if (id.includes('.')) {
    errors.push('Namespaced manifest id requires author');
  }
  // Source repos may use the short directory name locally while Core installs under full `<author>.<name>`.
  const matchesDir = base === id || (typeof author === 'string' && SLUG.test(author) && id === author + '.' + base);
  if (!validId || !matchesDir) errors.push('Directory name must match the manifest id');
  if (manifest.sdkVersion !== (kind === 'preset' ? 2 : 1)) errors.push('Use browser SDK 2 for presets or native SDK 1 for plugins');
  if (!/^\d+\.\d+\.\d+$/.test(manifest.version ?? '')) errors.push('version must have three numeric components');
  if (manifest.license !== undefined && (typeof manifest.license !== 'string' || manifest.license.length > 100))
    errors.push('license must be a string up to 100 characters');

  if (kind === 'preset') {
    requireFile('plugins.txt');
    if (buildKind === 'none') {
      if (!Array.isArray(manifest.scenes) || !manifest.scenes.length) errors.push('Static preset must declare scenes');
      else for (const scene of manifest.scenes) {
        if (!isRelativePath(scene?.entry)) errors.push('Invalid scene entry path');
        else requireFile(scene.entry);
      }
    } else if (buildKind === 'vite') {
      for (const name of ['package.json', 'package-lock.json', 'vite.config.ts', 'tsconfig.json', 'source/index.html']) requireFile(name);
      if (manifest.build?.output !== 'ui') errors.push('Preset build must declare kind=vite and output=ui');
      const pkg = files.has('package.json') ? await read('package.json') : {};
      if (!pkg.scripts?.build || !pkg.scripts?.check) errors.push('Preset package.json must provide build and check scripts');
    } else {
      errors.push('Preset build must declare kind=vite (output=ui) or kind=none');
    }
    if (manifest.defaults) {
      if (!isRelativePath(manifest.defaults)) errors.push('Invalid preset defaults path');
      else requireFile(manifest.defaults);
    } else if (buildKind !== 'none') {
      errors.push('Preset defaults must be tracked source JSON');
    }
    if (manifest.preview) {
      if (!isRelativePath(manifest.preview) || !/\.(png|webp)$/i.test(manifest.preview)) errors.push('Preset preview must be a relative .png or .webp path');
      else requireFile(manifest.preview);
    }
    if (manifest.fonts !== undefined) {
      if (!Array.isArray(manifest.fonts) || manifest.fonts.length > 32 || manifest.fonts.some(f => typeof f !== 'string' || !f.trim() || f.length > 120))
        errors.push('Preset fonts must be an array of at most 32 non-empty strings (<= 120 chars)');
    }
    if (Array.isArray(manifest.plugins)) {
      const seenDeps = new Set();
      for (const dep of manifest.plugins) {
        if (!dep || typeof dep.id !== 'string' || !HOST_ID.test(dep.id)) errors.push('Invalid plugin dependency id: ' + dep?.id);
        else if (seenDeps.has(dep.id)) errors.push('Duplicate plugin dependency id: ' + dep.id);
        else seenDeps.add(dep.id);
        if (typeof dep?.minimumVersion !== 'string' || !/^\d+\.\d+\.\d+$/.test(dep.minimumVersion)) errors.push('Invalid plugin dependency minimumVersion: ' + dep?.id);
        if (dep?.packageUrl && !isSafePackageUrl(dep.packageUrl)) errors.push('Invalid plugin dependency packageUrl: ' + dep.id);
        if (dep?.sha256 && !SHA256.test(dep.sha256)) errors.push('Invalid plugin dependency sha256: ' + dep.id);
      }
    }
  } else {
    for (const name of ['build.ps1', 'NuGet.Config']) requireFile(name);
    const project = manifest.build?.project;
    if (manifest.build?.kind !== 'dotnet' || typeof project !== 'string' || !/^[a-zA-Z0-9._-]+\.csproj$/.test(project)) errors.push('Plugin build must declare a root dotnet project');
    else requireFile(project);
    if (![...files].some(name => name.endsWith('.cs'))) errors.push('Plugin C# source is required');
    if (manifest.files !== undefined) {
      if (!Array.isArray(manifest.files) || manifest.files.length > 64) {
        errors.push('Plugin files must be an array of at most 64 relative paths');
      } else {
        const seenFiles = new Set();
        for (const item of manifest.files) {
          if (!isRelativePath(item)) errors.push('Invalid plugin file path: ' + item);
          else {
            const lower = item.toLowerCase();
            if (seenFiles.has(lower)) errors.push('Duplicate plugin file path: ' + item);
            seenFiles.add(lower);
            requireFile(item);
          }
        }
      }
    }
  }
  if (manifest.settingsPage) requireFile(manifest.settingsPage);
  return errors;
}

if (process.argv[1] && import.meta.url === pathToFileURL(path.resolve(process.argv[1])).href) {
  const roots = process.argv.slice(2);
  if (!roots.length) { console.error('Usage: npm run extensions:check -- <repository> [...]'); process.exitCode = 1; }
  for (const supplied of roots) {
    const root = path.resolve(supplied);
    try {
      const { stdout } = await execute('git', ['-C', root, 'ls-files', '-z']);
      const errors = await validateExtensionRepository(root, stdout.split('\0').filter(Boolean));
      console.log(JSON.stringify({ repository: root, valid: !errors.length, errors }, null, 2));
      if (errors.length) process.exitCode = 1;
    } catch (error) { console.error(root + ': ' + error.message); process.exitCode = 1; }
  }
}
