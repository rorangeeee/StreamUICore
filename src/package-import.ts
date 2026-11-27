import {
  computeBatchProvidedPlugins,
  formatHostLabel,
  hasInstallableSelection,
  orderPackageBatch,
  resolveDependencyState,
} from './package-import-model.ts';
import type { BatchItem } from './package-import-model.ts';
import { request, shortExtensionId } from './sdk/client.ts';
import type { PackageImportInstalledItem, PackageImportResult, PackageInspectResult } from './sdk/contracts.ts';

async function uploadPackage<T>(path: string, file: File, extra: Record<string, string> = {}): Promise<T> {
  const form = new FormData();
  form.append('file', file, file.name);
  for (const [k, v] of Object.entries(extra)) form.append(k, v);
  const response = await fetch(new URL(path, location.origin), {
    method: 'POST',
    headers: { 'X-StreamUI-Request': '1' },
    body: form,
  });
  if (!response.ok) {
    const error = await response.json().catch(() => null) as { error?: string } | null;
    throw new Error(error?.error ?? `请求失败 (${response.status})`);
  }
  return response.json() as Promise<T>;
}

function el<K extends keyof HTMLElementTagNameMap>(tag: K, className?: string, text?: string): HTMLElementTagNameMap[K] {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (text !== undefined) node.textContent = text;
  return node;
}

export function setupPackageImport(options: {
  onImported: (result: PackageImportResult) => Promise<void> | void;
}): void {
  const importButton = document.getElementById('import-package-btn') as HTMLButtonElement;
  const fileInput = document.getElementById('package-file-input') as HTMLInputElement;
  const dropOverlay = document.getElementById('drop-overlay') as HTMLElement;
  const dialog = document.getElementById('package-dialog') as HTMLDialogElement;
  const dialogBody = document.getElementById('package-dialog-body') as HTMLElement;
  const dialogStatus = document.getElementById('package-dialog-status') as HTMLElement;
  const closeButton = document.getElementById('package-dialog-close') as HTMLButtonElement;
  const cancelButton = document.getElementById('package-dialog-cancel') as HTMLButtonElement;
  const confirmButton = document.getElementById('package-dialog-confirm') as HTMLButtonElement;

  let items: BatchItem[] = [];
  let busy = false;
  let dragDepth = 0;

  function setStatus(message: string, isError = false): void {
    dialogStatus.textContent = message;
    if (isError) dialogStatus.dataset.error = 'true';
    else dialogStatus.removeAttribute('data-error');
  }

  function renderDialog(): void {
    const provided = computeBatchProvidedPlugins(items);
    const nodes: HTMLElement[] = [];

    for (const item of orderPackageBatch(items)) {
      if (item.error) {
        const card = el('section', 'pkg-card pkg-card-error');
        const head = el('div', 'pkg-title-row');
        head.append(el('strong', undefined, item.error.fileName));
        const remove = el('button', 'text-button', '移除');
        remove.type = 'button';
        remove.onclick = () => { items = items.filter(x => x !== item); if (!items.length) dialog.close(); else renderDialog(); };
        head.append(remove);
        card.append(head, el('p', 'pkg-desc', item.error.message));
        nodes.push(card);
        continue;
      }

      const info = item.inspect!;
      const card = el('section', 'pkg-card');
      const top = el('div', 'pkg-card-top');
      const summary = el('div');
      const titleRow = el('div', 'pkg-title-row');
      const kindLabel = info.kind === 'preset' ? '预设' : info.kind === 'plugin' ? '原生插件' : '组合包';
      titleRow.append(
        el('strong', undefined, info.name),
        el('span', 'pkg-badge', kindLabel),
        el('span', 'pkg-badge', shortExtensionId(info.id)),
      );
      if (info.isUpgrade && info.installedVersion) {
        titleRow.append(el('span', 'pkg-badge upgrade', `${info.installedVersion} → ${info.version}`));
      } else {
        titleRow.append(el('span', 'pkg-badge', `v${info.version}`));
      }
      summary.append(titleRow);

      const meta = el('div', 'pkg-meta');
      meta.append(el('span', undefined, `作者：${info.author}`));
      if (info.license) meta.append(el('span', undefined, `许可：${info.license}`));
      if (info.kind === 'preset') meta.append(el('span', undefined, `场景：${info.sceneCount}`));
      if (info.kind === 'plugin' && info.assembly) meta.append(el('span', undefined, `入口：${info.assembly}`));
      if (info.kind !== 'pack') meta.append(el('span', undefined, `SHA-256：${info.sha256.slice(0, 12)}…`));
      summary.append(meta);
      if (info.description) summary.append(el('p', 'pkg-desc', info.description));
      top.append(summary);

      if (info.kind === 'preset' && info.previewDataUrl) {
        const img = el('img', 'pkg-preview');
        img.src = info.previewDataUrl;
        img.alt = info.name;
        top.append(img);
      }
      card.append(top);

      if (info.kind === 'plugin' || (info.kind === 'pack' && info.entries.some(e => e.kind === 'plugin'))) {
        card.append(el('div', 'pkg-alert', '安全提示：原生插件以当前用户系统权限运行并可执行本地代码，请仅安装来自可信作者的插件。'));
      }

      if (info.kind === 'preset' && info.fonts.length) {
        const fonts = el('div', 'pkg-fonts');
        fonts.append(el('span', undefined, '声明字体：'));
        for (const font of info.fonts) fonts.append(el('span', 'pkg-badge', font));
        card.append(fonts);
      }

      if (info.kind === 'pack') {
        const list = el('div', 'pkg-list');
        for (const entry of info.entries) {
          const row = el('div', 'pkg-row');
          const label = el('label');
          const box = el('input');
          box.type = 'checkbox';
          box.checked = item.selectedEntries.has(entry.file);
          box.disabled = busy;
          box.onchange = () => {
            if (box.checked) item.selectedEntries.add(entry.file);
            else item.selectedEntries.delete(entry.file);
            renderDialog();
          };
          const textWrap = el('span');
          const tag = entry.kind === 'plugin' ? '插件' : '预设';
          const ver = entry.isUpgrade && entry.installedVersion ? `${entry.installedVersion} → ${entry.version}` : `v${entry.version}`;
          textWrap.append(document.createTextNode(`[${tag}] ${entry.name} (${shortExtensionId(entry.id)}) · ${ver}`));
          const sub = entry.kind === 'plugin'
            ? `入口 ${entry.assembly} · SHA-256 ${entry.sha256.slice(0, 12)}…`
            : `${entry.sceneCount} 个场景`;
          textWrap.append(el('span', 'pkg-row-sub', sub));
          label.append(box, textWrap);
          row.append(label);
          if (entry.installedVersion && !entry.isUpgrade) row.append(el('span', 'pkg-state', '覆盖'));
          list.append(row);
        }
        card.append(list);
      }

      if (info.kind === 'preset') {
        const missingRequired = info.dependencies.some(d => d.required && resolveDependencyState(d, provided) === 'missing');
        if (info.dependencies.length) {
          const depBox = el('div', 'pkg-dep-box');
          depBox.append(el('strong', undefined, '依赖插件'));
          const depList = el('div', 'pkg-list');
          for (const dep of info.dependencies) {
            const status = resolveDependencyState(dep, provided);
            const row = el('div', 'pkg-row');
            const left = el('div');
            left.append(document.createTextNode(`${shortExtensionId(dep.id)} (>= ${dep.minimumVersion})${dep.required ? ' · 必需' : ' · 可选'}`));
            if (status === 'missing' && dep.packageUrl) {
              const host = formatHostLabel(dep.packageUrl);
              const urlLabel = el('label', 'pkg-row-sub');
              urlLabel.style.display = 'flex';
              urlLabel.style.gap = '6px';
              urlLabel.style.alignItems = 'center';
              urlLabel.style.marginTop = '6px';
              const dlBox = el('input');
              dlBox.type = 'checkbox';
              dlBox.checked = item.urlSelections.has(dep.id);
              dlBox.disabled = busy;
              dlBox.onchange = () => {
                if (dlBox.checked) item.urlSelections.add(dep.id);
                else item.urlSelections.delete(dep.id);
                renderDialog();
              };
              const shaNote = dep.sha256 ? ` · SHA-256 ${dep.sha256.slice(0, 10)}…` : '';
              urlLabel.append(dlBox, document.createTextNode(`从 ${host} 下载并安装原生插件${shaNote}`));
              left.append(urlLabel);
            }
            const stateBadge = el('span', 'pkg-state',
              status === 'installed' ? `已就绪 (${dep.installedVersion})` : status === 'pending' ? '随本次补齐' : '缺失');
            stateBadge.dataset.status = status;
            row.append(left, stateBadge);
            depList.append(row);
          }
          depBox.append(depList);

          if (missingRequired) {
            const actions = el('div', 'pkg-dep-actions');
            actions.append(el('span', 'help', '缺少必需插件：可勾选上方下载地址，或直接拖入/选择本地 .suiplugin / .suipack 补齐。'));
            const browseBtn = el('button', 'button', '选择本地插件包补齐');
            browseBtn.type = 'button';
            browseBtn.disabled = busy;
            browseBtn.onclick = () => fileInput.click();
            actions.append(browseBtn);
            depBox.append(actions);
          }
          card.append(depBox);
        }

        const activateLabel = el('label', 'pkg-check');
        const activateBox = el('input');
        activateBox.type = 'checkbox';
        activateBox.disabled = busy || missingRequired;
        activateBox.checked = !missingRequired && item.activate;
        activateBox.onchange = () => { item.activate = activateBox.checked; };
        activateLabel.append(activateBox, document.createTextNode('安装后立即启用此预设'));
        card.append(activateLabel);
      }

      nodes.push(card);
    }

    dialogBody.replaceChildren(...nodes);
    confirmButton.disabled = busy || !hasInstallableSelection(items);
    cancelButton.disabled = busy;
    closeButton.disabled = busy;
  }

  async function inspectFiles(fileList: FileList | File[]): Promise<void> {
    const incoming = [...fileList];
    if (!incoming.length || busy) return;
    if (!dialog.open) {
      items = [];
      setStatus('正在检查安装包…');
      dialog.showModal();
    } else {
      setStatus('正在检查新增安装包…');
    }

    for (const file of incoming) {
      try {
        const inspect = await uploadPackage<PackageInspectResult>('/api/packages/inspect', file);
        const existingIndex = items.findIndex(x => x.inspect?.id === inspect.id && x.inspect?.kind === inspect.kind);
        const next: BatchItem = {
          key: `${inspect.kind}:${inspect.id}`,
          file,
          inspect,
          selectedEntries: new Set(inspect.entries.filter(e => e.selectedByDefault).map(e => e.file)),
          activate: inspect.kind === 'preset',
          urlSelections: new Set(),
        };
        if (existingIndex >= 0) items[existingIndex] = next;
        else items.push(next);
      } catch (error) {
        items.push({
          key: `error:${file.name}:${Date.now()}`,
          error: { fileName: file.name, message: (error as Error).message },
          selectedEntries: new Set(),
          activate: false,
          urlSelections: new Set(),
        });
      }
    }
    setStatus('');
    renderDialog();
  }

  async function confirmInstall(): Promise<void> {
    if (busy || !hasInstallableSelection(items)) return;
    busy = true;
    renderDialog();
    setStatus('正在安装扩展包…');
    const ordered = orderPackageBatch(items).filter(item => item.inspect && item.file);
    const allInstalled: PackageImportInstalledItem[] = [];
    let activatedPresetId: string | null = null;
    let restartRequired = false;

    try {
      for (const item of ordered) {
        if (item.inspect!.kind === 'preset') continue;
        if (item.inspect!.kind === 'pack' && !item.selectedEntries.size) continue;
        const extra: Record<string, string> = {};
        if (item.inspect!.kind === 'pack') extra.selected = JSON.stringify([...item.selectedEntries]);
        const res = await uploadPackage<PackageImportResult>('/api/packages/import', item.file!, extra);
        allInstalled.push(...res.installed);
        restartRequired = restartRequired || res.restartRequired;
      }

      for (const item of ordered) {
        if (item.inspect!.kind !== 'preset') continue;
        for (const depId of item.urlSelections) {
          const dep = item.inspect!.dependencies.find(d => d.id === depId);
          if (!dep?.packageUrl) continue;
          const res = await request<PackageImportResult>('/api/packages/import-url', 'POST', {
            url: dep.packageUrl,
            expectedId: dep.id,
            expectedSha256: dep.sha256 || null,
          });
          allInstalled.push(...res.installed);
          restartRequired = restartRequired || res.restartRequired;
        }
      }

      const provided = computeBatchProvidedPlugins(ordered);
      for (const item of ordered) {
        if (item.inspect!.kind !== 'preset') continue;
        const missingRequired = item.inspect!.dependencies.some(d => d.required && resolveDependencyState(d, provided) === 'missing');
        const shouldActivate = item.activate && !missingRequired;
        const res = await uploadPackage<PackageImportResult>('/api/packages/import', item.file!, {
          activate: String(shouldActivate),
        });
        allInstalled.push(...res.installed);
        if (res.activatedPresetId) activatedPresetId = res.activatedPresetId;
        restartRequired = restartRequired || res.restartRequired;
      }

      dialog.close();
      items = [];
      await options.onImported({ installed: allInstalled, activatedPresetId, restartRequired });
    } catch (error) {
      setStatus((error as Error).message, true);
    } finally {
      busy = false;
      if (dialog.open) renderDialog();
    }
  }

  importButton.onclick = () => fileInput.click();
  fileInput.onchange = () => {
    if (fileInput.files?.length) void inspectFiles(fileInput.files);
    fileInput.value = '';
  };
  closeButton.onclick = () => { if (!busy) dialog.close(); };
  cancelButton.onclick = () => { if (!busy) dialog.close(); };
  confirmButton.onclick = () => void confirmInstall();

  const hasFiles = (event: DragEvent) => Boolean(event.dataTransfer?.types?.includes('Files'));
  window.addEventListener('dragenter', event => {
    if (!hasFiles(event)) return;
    event.preventDefault();
    dragDepth++;
    dropOverlay.hidden = false;
  });
  window.addEventListener('dragover', event => {
    if (!hasFiles(event)) return;
    event.preventDefault();
    if (event.dataTransfer) event.dataTransfer.dropEffect = 'copy';
  });
  window.addEventListener('dragleave', event => {
    if (!hasFiles(event)) return;
    dragDepth = Math.max(0, dragDepth - 1);
    if (dragDepth === 0 || event.relatedTarget === null) {
      dragDepth = 0;
      dropOverlay.hidden = true;
    }
  });
  window.addEventListener('drop', event => {
    if (!hasFiles(event)) return;
    event.preventDefault();
    dragDepth = 0;
    dropOverlay.hidden = true;
    if (event.dataTransfer?.files?.length) void inspectFiles(event.dataTransfer.files);
  });
}
