using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace StreamUI;

public record PresetScene(string Id, string Name, string Entry, int Width = 1920, int Height = 1080,
    string Transition = "", string SettingsPage = "", string View = "", string RuntimeGroup = "", string Defaults = "", string Role = "scene");
public record PresetDependency(string Id, string MinimumVersion = "1.0.0", bool Required = true, string PackageUrl = "", string Sha256 = "");
public record PresetBuild(string Kind = "vite", string Output = "");
public record PresetTrayControl(string Label, string Setting);
public record PresetTrayControlState(string PresetId, string Label, string Setting, bool? Value);
public record PresetManifest(int FormatVersion, int SdkVersion, string Id, string Name, string Version,
    string Description, PresetScene[] Scenes, string DefaultScene,
    string SettingsPage = "", string Defaults = "", PresetDependency[]? Plugins = null, string SidebarPage = "",
    PresetTrayControl[]? TrayControls = null, string Author = "", string License = "", string Preview = "",
    string[]? Fonts = null, PresetBuild? Build = null, string LegacyId = "");
public record PresetInfo(string Id, string Name, string Version, string Description, int SceneCount,
    PresetDependency[] Plugins, bool Available, string? Error, string Author = "", string License = "",
    string Preview = "", string[]? Fonts = null);

public sealed class PresetCatalog
{
    private readonly Dictionary<string, PresetManifest> manifests = new();
    private readonly Dictionary<string, string> folders = new(StringComparer.Ordinal);
    private PresetInfo[] items = [];
    private readonly string data;
    public string Root { get; }
    public PresetInfo[] Items => items;
    public PresetCatalog(string root, string dataDirectory) { Root = Path.GetFullPath(root); data = dataDirectory; Reload(); }
    private static bool Slug(string? id) => HostSettings.IsSlug(id);
    private static bool PresetId(string? id) => Slug(id) || HostSettings.IsPackageId(id);
    public static string SceneId(string preset, string scene) => preset + "__" + scene;
    private static string Relative(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\\') || path.Contains(':') || path.Contains('%')
            || path.Contains('?') || path.Contains('#') || path.Split('/').Any(part => part is "" or "." or ".."))
            throw new ArgumentException("预设路径必须位于自己的目录内。");
        return path;
    }
    private static void CheckTree(string directory)
    {
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) throw new ArgumentException("预设不能使用符号链接。");
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) != 0) throw new ArgumentException("预设不能使用符号链接。");
            if ((attributes & FileAttributes.Directory) != 0) CheckTree(entry);
        }
    }
    private static void FileEntry(string directory, string value, string extension, bool optional = false)
    {
        if (optional && value == "") return;
        Relative(value);
        if (!value.EndsWith(extension, StringComparison.OrdinalIgnoreCase) || !File.Exists(Path.Combine(directory, value)))
            throw new ArgumentException("预设文件不存在或类型不匹配：" + value);
    }
    internal static PresetManifest ReadManifest(string directory, string? expectedId = null)
    {
        var manifest = JsonSerializer.Deserialize<PresetManifest>(File.ReadAllText(Path.Combine(directory, "preset.json")), SettingsStore.Json)
            ?? throw new ArgumentException("预设清单为空。");
        if (manifest.FormatVersion != 1 || manifest.SdkVersion != 2) throw new ArgumentException("预设格式或浏览器 SDK 版本不兼容。");
        if (!PresetId(manifest.Id) || (expectedId is not null && !PackageSpec.MatchesDirectoryName(expectedId, manifest.Id, manifest.Author))
            || string.IsNullOrWhiteSpace(manifest.Name) || !Version.TryParse(manifest.Version, out _)
            || manifest.Scenes is null || manifest.Scenes.Length is < 1 or > 100 || manifest.SettingsPage is null || manifest.Defaults is null
            || manifest.Author is null || manifest.License is null || manifest.Preview is null || manifest.LegacyId is null || manifest.License.Length > 100
            || (manifest.LegacyId.Length > 0 && (!Slug(manifest.LegacyId) || manifest.LegacyId == manifest.Id)))
            throw new ArgumentException("预设清单无效。");
        PackageSpec.ValidateAuthorAndId(manifest.Id, manifest.Author);
        if (manifest.Fonts is not null && (manifest.Fonts.Length > 32 || manifest.Fonts.Any(font => string.IsNullOrWhiteSpace(font) || font.Length > 120)))
            throw new ArgumentException("预设字体声明无效。");
        if (manifest.Build is not null)
        {
            if (manifest.Build.Kind is not ("vite" or "none") || manifest.Build.Output is null)
                throw new ArgumentException("预设构建配置无效。");
            if (manifest.Build.Output != "") Relative(manifest.Build.Output);
        }
        var dependencies = manifest.Plugins ?? [];
        if (dependencies.Any(p => p is null || !HostSettings.IsId(p.Id) || !Version.TryParse(p.MinimumVersion, out _)
            || p.PackageUrl is null || p.Sha256 is null
            || (p.PackageUrl.Length > 0 && !PackageSpec.IsSafePackageUrl(p.PackageUrl))
            || (p.Sha256.Length > 0 && !PackageSpec.IsSha256(p.Sha256)))
            || dependencies.Select(p => p.Id).Distinct().Count() != dependencies.Length) throw new ArgumentException("预设插件依赖无效。");
        return manifest;
    }
    internal static void ValidateFiles(string directory, PresetManifest manifest)
    {
        CheckTree(directory);
        if (manifest.Scenes.Any(s => s is null || !Slug(s.Id) || string.IsNullOrWhiteSpace(s.Name)
            || s.Entry is null || s.Transition is null || s.SettingsPage is null || s.RuntimeGroup is null || s.View is null || s.Defaults is null))
            throw new ArgumentException("预设场景无效。");
        if (manifest.Scenes.Select(s => s.Id).Distinct().Count() != manifest.Scenes.Length || !manifest.Scenes.Any(s => s.Id == manifest.DefaultScene && s.Role == "scene"))
            throw new ArgumentException("预设默认场景或场景 ID 无效。");
        foreach (var scene in manifest.Scenes)
        {
            FileEntry(directory, scene.Entry, ".html"); FileEntry(directory, scene.Transition, ".js", true); FileEntry(directory, scene.SettingsPage, ".html", true);
            FileEntry(directory, scene.Defaults, ".json", true);
            if (scene.RuntimeGroup != "" && !Slug(scene.RuntimeGroup)) throw new ArgumentException("场景运行组无效。");
        }
        FileEntry(directory, manifest.SettingsPage, ".html", true); FileEntry(directory, manifest.Defaults, ".json", true);
        FileEntry(directory, manifest.SidebarPage, ".html", true);
        if (manifest.Preview != "")
        {
            Relative(manifest.Preview);
            if (!(manifest.Preview.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || manifest.Preview.EndsWith(".webp", StringComparison.OrdinalIgnoreCase))
                || !File.Exists(Path.Combine(directory, manifest.Preview)))
                throw new ArgumentException("预设封面文件不存在或格式不支持：" + manifest.Preview);
        }
        var defaults = manifest.Defaults == "" ? new JsonObject() : Object(File.ReadAllText(Path.Combine(directory, manifest.Defaults)));
        var controls = manifest.TrayControls ?? [];
        if (controls.Length > 16 || controls.Any(control => control is null || string.IsNullOrWhiteSpace(control.Label)
            || control.Label.Length > 80 || string.IsNullOrWhiteSpace(control.Setting) || control.Setting.Length > 128
            || !Regex.IsMatch(control.Setting, @"^[a-zA-Z_][a-zA-Z0-9_-]*(\.[a-zA-Z_][a-zA-Z0-9_-]*)*$")
            || ToggleValue(defaults, control.Setting) is null)
            || controls.Select(control => control.Setting).Distinct().Count() != controls.Length)
            throw new ArgumentException("托盘开关必须绑定预设默认参数中的布尔值，且路径不能重复。");
        ApplyManifest(HostSettings.Default, manifest).Validate();
    }
    public void Reload()
    {
        manifests.Clear(); folders.Clear();
        var byId = new Dictionary<string, PresetInfo>(StringComparer.Ordinal);
        if (Directory.Exists(Root)) foreach (var directory in Directory.EnumerateDirectories(Root).Order())
        {
            var folder = Path.GetFileName(directory);
            if (!File.Exists(Path.Combine(directory, "preset.json"))) continue;
            try
            {
                var manifest = ReadManifest(directory, folder);
                ValidateFiles(directory, manifest);
                if (folders.TryGetValue(manifest.Id, out var existingFolder) && (existingFolder == manifest.Id || folder != manifest.Id))
                    continue;
                manifests[manifest.Id] = manifest;
                folders[manifest.Id] = folder;
                var preview = manifest.Preview == "" ? "" : $"presets/{manifest.Id}/{manifest.Preview}";
                byId[manifest.Id] = new(manifest.Id, manifest.Name, manifest.Version, manifest.Description ?? "", manifest.Scenes.Length,
                    manifest.Plugins ?? [], true, null, manifest.Author, manifest.License, preview, manifest.Fonts ?? []);
            }
            catch (Exception error) when (error is JsonException or ArgumentException or IOException or UnauthorizedAccessException)
            {
                if (!byId.ContainsKey(folder))
                    byId[folder] = new(folder, PackageSpec.ShortId(folder), "", "", 0, [], false, error.Message, "", "", "", []);
            }
        }
        items = byId.Values.OrderBy(item => item.Id, StringComparer.Ordinal).ToArray();
    }
    public bool TryGetFolder(string id, out string folderName) => folders.TryGetValue(id, out folderName!);
    public IReadOnlyDictionary<string, PresetManifest> LegacyManifestMap => manifests.Values
        .Where(m => !string.IsNullOrEmpty(m.LegacyId))
        .ToDictionary(m => m.LegacyId, m => m, StringComparer.Ordinal);
    internal void MigrateLegacyData()
    {
        foreach (var manifest in manifests.Values)
        {
            if (string.IsNullOrEmpty(manifest.LegacyId)) continue;
            var oldId = manifest.LegacyId;
            var newId = manifest.Id;
            var oldPresetFile = Path.Combine(data, "preset-settings", oldId + ".json");
            var newPresetFile = Path.Combine(data, "preset-settings", newId + ".json");
            if (File.Exists(oldPresetFile) && !File.Exists(newPresetFile))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(newPresetFile)!);
                File.Copy(oldPresetFile, newPresetFile);
            }
            foreach (var scene in manifest.Scenes)
            {
                var oldSceneFile = Path.Combine(data, "scene-settings", SceneId(oldId, scene.Id) + ".json");
                var newSceneFile = Path.Combine(data, "scene-settings", SceneId(newId, scene.Id) + ".json");
                if (File.Exists(oldSceneFile) && !File.Exists(newSceneFile))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(newSceneFile)!);
                    File.Copy(oldSceneFile, newSceneFile);
                }
            }
        }
    }
    public PresetManifest Get(string id) => manifests.GetValueOrDefault(id) ?? throw new ArgumentException("预设不可用或不存在。");
    public object? Active(string? id)
    {
        if (id is null || !manifests.TryGetValue(id, out var manifest)) return null;
        return new { manifest.Id, manifest.Name, manifest.Version, manifest.Description,
            manifest.Author, manifest.License,
            preview = manifest.Preview == "" ? "" : $"presets/{id}/{manifest.Preview}",
            fonts = manifest.Fonts ?? [],
            settingsPage = manifest.SettingsPage == "" ? "" : $"presets/{id}/{manifest.SettingsPage}",
            sidebarPage = manifest.SidebarPage == "" ? "" : $"presets/{id}/{manifest.SidebarPage}",
            requiredPlugins = Required(id) };
    }
    public string[] Required(string? id) => id is null || !manifests.TryGetValue(id, out var manifest) ? [] : (manifest.Plugins ?? []).Where(p => p.Required).Select(p => p.Id).ToArray();
    public string[] EffectivePlugins(HostSettings settings) => settings.EnabledPlugins.Concat(Required(settings.ActivePresetId)).Distinct().ToArray();
    internal static void RequirePluginVersion(PresetDependency dependency, string? installedVersion)
    {
        if (!Version.TryParse(installedVersion, out var version) || version < Version.Parse(dependency.MinimumVersion))
            throw new ArgumentException($"预设需要插件 {dependency.Id} {dependency.MinimumVersion} 或更高版本。");
    }
    public HostSettings Apply(HostSettings current, string? id, PluginInfo[] plugins)
    {
        if (id is null) return current with { ActivePresetId = null, Scenes = [], SelectedSceneId = null };
        var manifest = Get(id);
        foreach (var dependency in (manifest.Plugins ?? []).Where(p => p.Required))
            RequirePluginVersion(dependency, plugins.FirstOrDefault(p => p.Id == dependency.Id)?.Version);
        return ApplyManifest(current, manifest);
    }
    private static HostSettings ApplyManifest(HostSettings current, PresetManifest manifest) => current with
    {
        ActivePresetId = manifest.Id,
        Scenes = manifest.Scenes.Select(s => new SceneSlot(SceneId(manifest.Id, s.Id), s.Name, $"presets/{manifest.Id}/{s.Entry}",
            s.Width, s.Height, s.Transition == "" ? "" : $"presets/{manifest.Id}/{s.Transition}",
            s.SettingsPage == "" ? "" : $"presets/{manifest.Id}/{s.SettingsPage}", s.Defaults == "" ? "" : $"presets/{manifest.Id}/{s.Defaults}")
            { PresetId = manifest.Id, SceneId = s.Id, View = s.View, Role = s.Role, RuntimeGroup = s.RuntimeGroup == "" ? "" : SceneId(manifest.Id, s.RuntimeGroup) }).ToArray(),
        SelectedSceneId = SceneId(manifest.Id, manifest.DefaultScene)
    };
    private static JsonObject Object(string json) => JsonSettings.Object(json);
    private JsonObject Defaults(string id)
    {
        var manifest = Get(id);
        var folder = folders.GetValueOrDefault(id, id);
        return manifest.Defaults == "" ? new JsonObject() : Object(File.ReadAllText(Path.Combine(Root, folder, manifest.Defaults)));
    }
    public JsonObject ReadSettings(string id)
    {
        var defaults = Defaults(id);
        var file = Path.Combine(data, "preset-settings", id + ".json");
        if (File.Exists(file)) JsonSettings.Merge(defaults, Object(File.ReadAllText(file)));
        return defaults;
    }
    private static bool? ToggleValue(JsonObject settings, string path)
    {
        JsonNode? value = settings;
        foreach (var part in path.Split('.')) value = (value as JsonObject)?[part];
        return value is JsonValue scalar && scalar.TryGetValue<bool>(out var enabled) ? enabled : null;
    }
    public PresetTrayControlState[] TrayControls(string? id)
    {
        if (id is null || !manifests.TryGetValue(id, out var manifest) || manifest.TrayControls is not { Length: > 0 } controls) return [];
        JsonObject settings;
        try { settings = ReadSettings(id); }
        catch (Exception error) when (error is JsonException or ArgumentException or IOException or UnauthorizedAccessException) { settings = new(); }
        return controls.Select(control => new PresetTrayControlState(id, control.Label, control.Setting, ToggleValue(settings, control.Setting))).ToArray();
    }
    public async Task ToggleTrayControl(string id, string setting)
    {
        if (!(Get(id).TrayControls ?? []).Any(control => control.Setting == setting)) throw new ArgumentException("预设没有声明这个托盘开关。");
        var value = ToggleValue(ReadSettings(id), setting) ?? throw new ArgumentException("托盘开关对应的参数不是布尔值。");
        JsonNode patch = JsonValue.Create(!value)!;
        foreach (var part in setting.Split('.').Reverse()) patch = new JsonObject { [part] = patch };
        await SaveSettings(id, JsonSerializer.SerializeToElement(patch), true);
    }
    public async Task SaveSettings(string id, JsonElement value, bool patch = false)
    {
        var defaults = Defaults(id);
        var submitted = JsonSettings.Object(value);
        var directory = Path.Combine(data, "preset-settings"); Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, id + ".json");
        var values = patch && File.Exists(file) ? Object(File.ReadAllText(file)) : new JsonObject();
        JsonSettings.Merge(values, submitted);
        var overrides = JsonSettings.Overrides(values, defaults);
        await File.WriteAllTextAsync(file + ".tmp", overrides.ToJsonString(SettingsStore.Json)); File.Move(file + ".tmp", file, true);
    }
}
