import type { PackageDependencyStatus, PackageInspectResult } from './sdk/contracts.ts';

export interface BatchItem {
  key: string;
  file?: File;
  inspect?: PackageInspectResult;
  error?: { fileName: string; message: string };
  selectedEntries: Set<string>;
  activate: boolean;
  urlSelections: Set<string>;
}

export type DependencyResolution = 'installed' | 'pending' | 'missing';

export function orderPackageBatch(items: BatchItem[]): BatchItem[] {
  const rank = (item: BatchItem) => {
    if (!item.inspect) return 3;
    if (item.inspect.kind === 'plugin') return 0;
    if (item.inspect.kind === 'pack') return 1;
    return 2;
  };
  return [...items].sort((a, b) => rank(a) - rank(b));
}

export function computeBatchProvidedPlugins(items: BatchItem[]): Set<string> {
  const provided = new Set<string>();
  for (const item of items) {
    const inspect = item.inspect;
    if (!inspect) continue;
    if (inspect.kind === 'plugin') {
      provided.add(inspect.id);
    } else if (inspect.kind === 'pack') {
      for (const entry of inspect.entries) {
        if (entry.kind === 'plugin' && item.selectedEntries.has(entry.file)) {
          provided.add(entry.id);
        }
      }
    } else if (inspect.kind === 'preset') {
      for (const depId of item.urlSelections) provided.add(depId);
    }
  }
  return provided;
}

export function resolveDependencyState(dep: PackageDependencyStatus, batchProvided: Set<string>): DependencyResolution {
  if (dep.satisfied) return 'installed';
  if (batchProvided.has(dep.id)) return 'pending';
  return 'missing';
}

export function formatHostLabel(packageUrl: string): string {
  if (!packageUrl) return '';
  try { return new URL(packageUrl).host; }
  catch { return ''; }
}

export function hasInstallableSelection(items: BatchItem[]): boolean {
  for (const item of items) {
    if (!item.inspect) continue;
    if (item.inspect.kind !== 'pack' || item.selectedEntries.size > 0) return true;
  }
  return false;
}
