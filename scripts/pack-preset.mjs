import { createHash } from 'node:crypto';
import { execFile } from 'node:child_process';
import { lstat, mkdir, readdir, readFile, writeFile } from 'node:fs/promises';
import path from 'node:path';
import { pathToFileURL } from 'node:url';
import { promisify } from 'node:util';
import { deflateRawSync } from 'node:zlib';

const execFileAsync = promisify(execFile);
const SLUG = /^[a-z0-9][a-z0-9-]{0,29}$/;
const VERSION = /^\d+\.\d+\.\d+$/;
export const FORBIDDEN_PRESET_EXTENSIONS = new Set([
  '.dll', '.exe', '.ps1', '.psm1', '.psd1', '.bat', '.cmd', '.vbs', '.vbe',
  '.com', '.msi', '.msp', '.scr', '.pif', '.reg', '.hta', '.wsf', '.wsh',
  '.sys', '.ocx', '.cpl', '.node', '.so', '.dylib',
]);

const CRC_TABLE = (() => {
  const table = new Uint32Array(256);
  for (let i = 0; i < 256; i++) {
    let c = i;
    for (let j = 0; j < 8; j++) c = (c & 1) ? (0xedb88320 ^ (c >>> 1)) : (c >>> 1);
    table[i] = c >>> 0;
  }
  return table;
})();

function crc32(buffer) {
  let crc = 0xffffffff;
  for (let i = 0; i < buffer.length; i++) crc = CRC_TABLE[(crc ^ buffer[i]) & 0xff] ^ (crc >>> 8);
  return (crc ^ 0xffffffff) >>> 0;
}

function dosTimestamp(date = new Date()) {
  const year = Math.max(1980, date.getFullYear());
  const time = ((date.getHours() & 0x1f) << 11) | ((date.getMinutes() & 0x3f) << 5) | ((date.getSeconds() >> 1) & 0x1f);
  const day = (((year - 1980) & 0x7f) << 9) | (((date.getMonth() + 1) & 0x0f) << 5) | (date.getDate() & 0x1f);
  return { time, day };
}

function createZipBuffer(files) {
  const localParts = [];
  const centralParts = [];
  let offset = 0;
  const { time, day } = dosTimestamp();

  for (const { name, data } of files) {
    const nameBytes = Buffer.from(name, 'utf8');
    const crc = crc32(data);
    const deflated = deflateRawSync(data);
    const compress = deflated.length < data.length;
    const payload = compress ? deflated : data;
    const method = compress ? 8 : 0;

    const local = Buffer.alloc(30 + nameBytes.length);
    local.writeUInt32LE(0x04034b50, 0);
    local.writeUInt16LE(20, 4);
    local.writeUInt16LE(0x0800, 6);
    local.writeUInt16LE(method, 8);
    local.writeUInt16LE(time, 10);
    local.writeUInt16LE(day, 12);
    local.writeUInt32LE(crc, 14);
    local.writeUInt32LE(payload.length, 18);
    local.writeUInt32LE(data.length, 22);
    local.writeUInt16LE(nameBytes.length, 26);
    local.writeUInt16LE(0, 28);
    nameBytes.copy(local, 30);

    localParts.push(local, payload);

    const central = Buffer.alloc(46 + nameBytes.length);
    central.writeUInt32LE(0x02014b50, 0);
    central.writeUInt16LE(20, 4);
    central.writeUInt16LE(20, 6);
    central.writeUInt16LE(0x0800, 8);
    central.writeUInt16LE(method, 10);
    central.writeUInt16LE(time, 12);
    central.writeUInt16LE(day, 14);
    central.writeUInt32LE(crc, 16);
    central.writeUInt32LE(payload.length, 20);
    central.writeUInt32LE(data.length, 24);
    central.writeUInt16LE(nameBytes.length, 28);
    central.writeUInt16LE(0, 30);
    central.writeUInt16LE(0, 32);
    central.writeUInt16LE(0, 34);
    central.writeUInt16LE(0, 36);
    central.writeUInt32LE(0, 38);
    central.writeUInt32LE(offset, 42);
    nameBytes.copy(central, 46);
    centralParts.push(central);

    offset += local.length + payload.length;
  }

  const centralDirectory = Buffer.concat(centralParts);
  const eocd = Buffer.alloc(22);
  eocd.writeUInt32LE(0x06054b50, 0);
  eocd.writeUInt16LE(0, 4);
  eocd.writeUInt16LE(0, 6);
  eocd.writeUInt16LE(files.length, 8);
  eocd.writeUInt16LE(files.length, 10);
  eocd.writeUInt32LE(centralDirectory.length, 12);
  eocd.writeUInt32LE(offset, 16);
  eocd.writeUInt16LE(0, 20);

  return Buffer.concat([...localParts, centralDirectory, eocd]);
}

function isRelativePath(value) {
  return typeof value === 'string' && value.length > 0 && !value.includes('\\') && !value.includes(':')
    && !value.includes('?') && !value.includes('#')
    && value.split('/').every(part => part !== '' && part !== '.' && part !== '..');
}

function shouldExclude(relativePath, buildKind, includeSource) {
  const parts = relativePath.split('/');
  const top = parts[0];
  if (['.git', '.local', 'node_modules', 'tests', 'scripts', 'release'].includes(top)) return true;
  if (parts.length === 1 && ['package.json', 'package-lock.json', 'tsconfig.json', 'plugins.txt', '.gitignore', '.gitattributes'].includes(top)) return true;
  if (parts.length === 1 && /^vite\.config\./i.test(top)) return true;
  if (buildKind === 'vite' && !includeSource && top === 'source') return true;
  if (/\.(suipreset|suiplugin|suipack)$/i.test(relativePath)) return true;
  return false;
}

async function collectFiles(rootDir, currentDir, relativePrefix, buildKind, includeSource, output) {
  const items = await readdir(currentDir, { withFileTypes: true });
  for (const item of items) {
    const full = path.join(currentDir, item.name);
    const rel = relativePrefix ? `${relativePrefix}/${item.name}` : item.name;
    const info = await lstat(full);
    if (info.isSymbolicLink()) throw new Error(`Preset contains a symbolic link: ${rel}`);
    if (shouldExclude(rel, buildKind, includeSource)) continue;
    if (info.isDirectory()) {
      await collectFiles(rootDir, full, rel, buildKind, includeSource, output);
    } else if (info.isFile()) {
      const ext = path.extname(item.name).toLowerCase();
      if (FORBIDDEN_PRESET_EXTENSIONS.has(ext)) {
        throw new Error(`Preset package cannot contain native or script executable file: ${rel}`);
      }
      output.push({ name: rel, full });
    }
  }
}

export async function packPreset({ presetDir, outDir, includeSource = false, noBuild = false }) {
  const root = path.resolve(presetDir);
  const manifest = JSON.parse(await readFile(path.join(root, 'preset.json'), 'utf8'));
  if (manifest.formatVersion !== 1 || manifest.sdkVersion !== 2) {
    throw new Error('Preset manifest must specify formatVersion=1 and sdkVersion=2.');
  }
  if (!SLUG.test(manifest.author ?? '')) {
    throw new Error('Preset manifest must specify a valid lowercase slug "author".');
  }
  const dot = (manifest.id ?? '').indexOf('.');
  const shortName = dot > 0 ? manifest.id.slice(dot + 1) : '';
  if (dot <= 0 || !SLUG.test(shortName) || manifest.id !== `${manifest.author}.${shortName}`) {
    throw new Error(`Preset manifest id must match "<author>.<name>" (got "${manifest.id ?? ''}").`);
  }
  if (typeof manifest.name !== 'string' || !manifest.name.trim()) throw new Error('Preset manifest name is required.');
  if (!VERSION.test(manifest.version ?? '')) throw new Error('Preset manifest version must be x.y.z.');
  const buildKind = manifest.build?.kind ?? 'vite';
  if (buildKind !== 'vite' && buildKind !== 'none') throw new Error('Preset build.kind must be "vite" or "none".');

  if (buildKind === 'vite' && !noBuild) {
    if (process.platform === 'win32') await execFileAsync('cmd.exe', ['/d', '/c', 'npm.cmd', 'run', 'build'], { cwd: root, windowsHide: true });
    else await execFileAsync('npm', ['run', 'build'], { cwd: root });
  }

  const collected = [];
  await collectFiles(root, root, '', buildKind, includeSource, collected);
  collected.sort((a, b) => a.name.localeCompare(b.name));
  const included = new Set(collected.map(item => item.name));

  const requireAsset = (value, label) => {
    if (!value) return;
    if (!isRelativePath(value)) throw new Error(`Invalid relative path for ${label}: ${value}`);
    if (!included.has(value)) throw new Error(`Missing declared ${label} asset: ${value}`);
  };
  requireAsset(manifest.defaults, 'defaults');
  requireAsset(manifest.settingsPage, 'settingsPage');
  requireAsset(manifest.sidebarPage, 'sidebarPage');
  if (manifest.preview) {
    if (!/\.(png|webp)$/i.test(manifest.preview)) throw new Error('Preset preview must be .png or .webp.');
    requireAsset(manifest.preview, 'preview');
  }
  if (!Array.isArray(manifest.scenes) || !manifest.scenes.length) throw new Error('Preset scenes are required.');
  for (const scene of manifest.scenes) {
    requireAsset(scene.entry, `scene ${scene.id} entry`);
    if (!scene.entry) throw new Error(`Scene ${scene.id} entry is required.`);
    requireAsset(scene.transition, `scene ${scene.id} transition`);
    requireAsset(scene.settingsPage, `scene ${scene.id} settingsPage`);
    requireAsset(scene.defaults, `scene ${scene.id} defaults`);
  }

  const entries = await Promise.all(collected.map(async item => ({ name: item.name, data: await readFile(item.full) })));
  const archive = createZipBuffer(entries);
  const destinationDir = path.resolve(outDir ?? root);
  await mkdir(destinationDir, { recursive: true });
  const fileName = `${manifest.author}.${shortName}.suipreset`;
  const outputPath = path.join(destinationDir, fileName);
  await writeFile(outputPath, archive);
  const sha256 = createHash('sha256').update(archive).digest('hex');

  return {
    kind: 'preset',
    id: manifest.id,
    author: manifest.author,
    name: manifest.name,
    version: manifest.version,
    file: outputPath,
    fileName,
    sha256,
    entries: entries.map(entry => entry.name),
  };
}

function parseCli(argv) {
  let presetDir = '', outDir, includeSource = false, noBuild = false;
  for (let i = 0; i < argv.length; i++) {
    const arg = argv[i];
    if (arg === '--out' || arg === '-o') outDir = argv[++i];
    else if (arg === '--include-source') includeSource = true;
    else if (arg === '--no-build') noBuild = true;
    else if (!arg.startsWith('-') && !presetDir) presetDir = arg;
    else throw new Error(`Unknown argument: ${arg}`);
  }
  if (!presetDir) throw new Error('Usage: node scripts/pack-preset.mjs <preset-dir> [--out <dir>] [--include-source] [--no-build]');
  return { presetDir, outDir, includeSource, noBuild };
}

if (process.argv[1] && import.meta.url === pathToFileURL(path.resolve(process.argv[1])).href) {
  try {
    const result = await packPreset(parseCli(process.argv.slice(2)));
    console.log(JSON.stringify(result, null, 2));
  } catch (error) {
    console.error(error.message);
    process.exitCode = 1;
  }
}
