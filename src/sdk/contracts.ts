export interface SceneSlot {
  id: string; name: string; entry: string; width: number; height: number;
  transition: string; settingsPage: string; defaults: string;
  presetId?: string; sceneId?: string; view?: string; runtimeGroup?: string;
  role?: 'scene' | 'overlay';
}
export interface PluginInfo {
  id: string; name: string; version: string; capabilities: string[];
  settingsPage: string; enabled: boolean; state: string; error: string | null;
  topics: Record<string, unknown>;
  author?: string; license?: string;
}
export interface PresetPluginDependency {
  id: string; minimumVersion: string; required: boolean;
  packageUrl?: string; sha256?: string;
}
export interface ScenePlayback { id: string; startedAt: number; animate: boolean }
export interface SceneState { activeId: string | null; previousId: string | null; revision: number; playback: ScenePlayback | null }
export interface PublicState {
  apiVersion: 2; scenes: SceneSlot[]; scene: SceneState; preview: boolean;
  preset: {
    id: string; name: string; version: string; description: string;
    settingsPage: string; sidebarPage: string; requiredPlugins: string[];
    author?: string; license?: string; preview?: string; fonts?: string[];
  } | null;
  presetError: string | null; plugins: PluginInfo[]; outputUrl: string; configUrl: string; startup: boolean;
}
export interface PresetInfo {
  id: string; name: string; version: string; description: string; sceneCount: number;
  plugins: PresetPluginDependency[]; available: boolean; error: string | null;
  author?: string; license?: string; preview?: string; fonts?: string[];
}
export interface CoreSettings { enabledPlugins: string[] }
export interface SceneSelection { animate?: boolean; cue?: string; startedAt?: number }
export interface TransitionContext { container: HTMLElement; from: SceneSlot | null; to: SceneSlot; signal: AbortSignal; covered(): void }
export interface TransitionModule { play(context: TransitionContext): Promise<void> }
export interface PackageDependencyStatus {
  id: string; shortId: string; minimumVersion: string; required: boolean;
  installed: boolean; installedVersion: string | null; satisfied: boolean;
  packageUrl: string; sha256: string;
}
export interface PackageInspectEntry {
  kind: 'preset' | 'plugin'; file: string; id: string; shortId: string; author: string; name: string;
  version: string; description: string; license: string; sha256: string;
  installedVersion: string | null; isUpgrade: boolean; selectedByDefault: boolean;
  assembly: string; capabilities: string[]; previewDataUrl: string; fonts: string[];
  sceneCount: number; dependencies: PackageDependencyStatus[];
}
export interface PackageInspectResult {
  fileName: string; sha256: string; size: number; kind: 'preset' | 'plugin' | 'pack';
  id: string; shortId: string; author: string; name: string; version: string;
  description: string; license: string; installedVersion: string | null; isUpgrade: boolean;
  previewDataUrl: string; fonts: string[]; sceneCount: number;
  dependencies: PackageDependencyStatus[]; assembly: string; capabilities: string[];
  entries: PackageInspectEntry[];
}
export interface PackageImportInstalledItem {
  kind: 'preset' | 'plugin'; id: string; shortId: string; name: string;
  version: string; previousVersion: string | null; restartRequired: boolean;
}
export interface PackageImportResult {
  installed: PackageImportInstalledItem[]; activatedPresetId: string | null; restartRequired: boolean;
}
