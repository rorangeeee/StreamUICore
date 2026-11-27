using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Net.WebSockets;
using StreamUI.Contracts;

namespace StreamUI;

public record PluginManifest(string Id, string Name, string Version, string Assembly, string Type, string[] Capabilities,
    string SettingsPage = "", string LegacySettingsKey = "", string Author = "", string License = "", int SdkVersion = 1, string[]? Files = null, string LegacyId = "");
public record PluginInfo(string Id, string Name, string Version, string[] Capabilities, string SettingsPage,
    bool Enabled, string State, string? Error, IReadOnlyDictionary<string, JsonElement> Topics, string Author = "", string License = "");

public sealed class PluginHost : IAsyncDisposable
{
    private sealed class PluginLoadContext(string file) : AssemblyLoadContext(isCollectible: true)
    {
        private readonly AssemblyDependencyResolver resolver = new(file);
        protected override Assembly? Load(AssemblyName name)
        {
            if (name.Name == typeof(IStreamUIPlugin).Assembly.GetName().Name) return typeof(IStreamUIPlugin).Assembly;
            return resolver.ResolveAssemblyToPath(name) is { } path ? LoadFromAssemblyPath(path) : null;
        }
        protected override nint LoadUnmanagedDll(string name) => resolver.ResolveUnmanagedDllToPath(name) is { } path ? LoadUnmanagedDllFromPath(path) : 0;
    }
    private sealed class Entry(PluginManifest manifest, string folderName)
    {
        public PluginManifest Manifest = manifest;
        public string FolderName = folderName;
        public bool Enabled;
        public string State = "disabled";
        public string? Error;
        public IStreamUIPlugin? Instance;
        public PluginLoadContext? Loader;
        public CancellationTokenSource? Lifetime;
        public readonly ConcurrentDictionary<string, SocketHub> Binary = new();
        public readonly ConcurrentDictionary<string, JsonElement> Topics = new();
    }
    private sealed class Context(PluginHost owner, Entry entry, JsonElement settings, string dataDirectory) : IPluginContext
    {
        public string Id => entry.Manifest.Id;
        public string DataDirectory => dataDirectory;
        public JsonElement Settings => settings;
        public void Publish(string topic, object? data)
        {
            ValidateTopic(topic);
            if (entry.Lifetime?.IsCancellationRequested == false) {
                entry.Topics[topic] = JsonSerializer.SerializeToElement(data, SettingsStore.Json);
                owner.Publish?.Invoke("plugin." + Id + "." + topic, data);
            }
        }
        public void PublishBinary(string topic, ReadOnlyMemory<byte> data)
        {
            ValidateTopic(topic);
            if (entry.Lifetime?.IsCancellationRequested == false) entry.Binary.GetOrAdd(topic, _ => new(WebSocketMessageType.Binary, 2)).Publish(data.ToArray());
        }
    }
    private readonly UserContent content;
    private readonly ConcurrentDictionary<string, Entry> entries = new();
    public event Action<string, object?>? Publish;
    public event Action? Changed;
    public PluginHost(UserContent content) { this.content = content; }
    public PluginInfo[] Status => entries.Values.OrderBy(e => e.Manifest.Name).Select(e => new PluginInfo(
        e.Manifest.Id, e.Manifest.Name, e.Manifest.Version, e.Manifest.Capabilities, e.Manifest.SettingsPage,
        e.Enabled, e.State, e.Error, new Dictionary<string, JsonElement>(e.Topics), e.Manifest.Author, e.Manifest.License)).ToArray();
    public bool Contains(string id) => entries.ContainsKey(id);
    public bool TryGetFolder(string id, out string folderName)
    {
        if (entries.TryGetValue(id, out var entry)) { folderName = entry.FolderName; return true; }
        folderName = "";
        return false;
    }
    public IReadOnlyDictionary<string, string> LegacyIdMap => entries.Values
        .Where(e => e.Error is null && !string.IsNullOrEmpty(e.Manifest.LegacyId))
        .ToDictionary(e => e.Manifest.LegacyId, e => e.Manifest.Id, StringComparer.Ordinal);
    private static void ValidateTopic(string topic)
    {
        if (!Regex.IsMatch(topic, "^[a-z0-9][a-z0-9._-]{0,79}$")) throw new ArgumentException("事件名称无效。");
    }
    private static void ValidateRelativePath(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || Path.IsPathRooted(value) || value.Contains('\\') || value.Contains(':')
            || value.Split('/').Any(s => s is "" or "." or ".."))
            throw new ArgumentException("插件文件路径无效。");
    }
    private static void ValidateFile(string value, string extension)
    {
        ValidateRelativePath(value);
        if (!value.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("插件文件路径无效。");
    }
    internal static async Task<PluginManifest> ReadManifest(string directory, string? expectedId = null, CancellationToken cancellation = default)
    {
        var manifest = JsonSerializer.Deserialize<PluginManifest>(await File.ReadAllTextAsync(Path.Combine(directory, "plugin.json"), cancellation), SettingsStore.Json)
            ?? throw new ArgumentException("插件清单为空。");
        if (manifest.SdkVersion != 1) throw new ArgumentException("插件原生 SDK 版本不兼容，需要 SDK 1。");
        if (!HostSettings.IsId(manifest.Id) || (expectedId is not null && !PackageSpec.MatchesDirectoryName(expectedId, manifest.Id, manifest.Author))
            || string.IsNullOrWhiteSpace(manifest.Name) || string.IsNullOrWhiteSpace(manifest.Version)
            || string.IsNullOrWhiteSpace(manifest.Type) || manifest.Capabilities is null || manifest.SettingsPage is null
            || manifest.Author is null || manifest.License is null || manifest.LegacyId is null || manifest.License.Length > 100
            || (manifest.LegacyId.Length > 0 && (!HostSettings.IsSlug(manifest.LegacyId) || manifest.LegacyId == manifest.Id))
            || manifest.Capabilities.Any(c => string.IsNullOrWhiteSpace(c) || c.Length > 100)) throw new ArgumentException("插件清单无效。");
        PackageSpec.ValidateAuthorAndId(manifest.Id, manifest.Author);
        ValidateFile(manifest.Assembly, ".dll");
        if (manifest.SettingsPage.Length > 0) ValidateFile(manifest.SettingsPage, ".html");
        if (manifest.Files is not null)
        {
            if (manifest.Files.Length > 64) throw new ArgumentException("插件声明的附加文件过多。");
            foreach (var file in manifest.Files) ValidateRelativePath(file);
            if (manifest.Files.Distinct(StringComparer.OrdinalIgnoreCase).Count() != manifest.Files.Length)
                throw new ArgumentException("插件声明了重复的附加文件。");
        }
        return manifest;
    }
    internal static void ValidateRuntimeFiles(string directory, PluginManifest manifest)
    {
        var root = Path.GetFullPath(directory);
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) throw new ArgumentException("插件目录不能使用符号链接。");
        void RequireFile(string relative)
        {
            ValidateRelativePath(relative);
            var full = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
            if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || !File.Exists(full) || (File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
                throw new ArgumentException("插件缺少必需文件或包含符号链接：" + relative);
        }
        RequireFile(manifest.Assembly);
        if (manifest.SettingsPage.Length > 0) RequireFile(manifest.SettingsPage);
        if (manifest.Files is not null) foreach (var file in manifest.Files) RequireFile(file);
    }
    internal async Task Discover(string[] enabled)
    {
        if (!Directory.Exists(content.Plugins)) return;
        foreach (var directory in Directory.EnumerateDirectories(content.Plugins).Order())
        {
            var folder = Path.GetFileName(directory);
            if (!HostSettings.IsId(folder) || !File.Exists(Path.Combine(directory, "plugin.json"))) continue;
            try
            {
                var manifest = await ReadManifest(directory, folder);
                if (entries.TryGetValue(manifest.Id, out var existing) && (existing.FolderName == manifest.Id || folder != manifest.Id)) continue;
                entries[manifest.Id] = new(manifest, folder) { Enabled = enabled.Contains(manifest.Id) };
                var legacy = Path.Combine(content.Root, "core-settings.v1.json");
                if (!string.IsNullOrEmpty(manifest.LegacySettingsKey) && File.Exists(legacy)
                    && !File.Exists(Path.Combine(content.Root, "plugin-settings", manifest.Id + ".json"))) {
                    using var prior = JsonDocument.Parse(await File.ReadAllTextAsync(legacy));
                    if (prior.RootElement.TryGetProperty(manifest.LegacySettingsKey, out var values)) await content.SaveSettings("plugin", manifest.Id, values);
                }
            }
            catch (Exception error) when (error is JsonException or ArgumentException or IOException or UnauthorizedAccessException)
            {
                entries.TryAdd(folder, new(new(folder, PackageSpec.ShortId(folder), "", "", "", []), folder) { Enabled = enabled.Contains(folder), State = "error", Error = error.Message });
            }
        }
    }
    internal void MigrateLegacyData()
    {
        foreach (var entry in entries.Values)
        {
            if (entry.Error is not null || string.IsNullOrEmpty(entry.Manifest.LegacyId)) continue;
            var oldId = entry.Manifest.LegacyId;
            var newId = entry.Manifest.Id;
            var oldSettings = Path.Combine(content.Root, "plugin-settings", oldId + ".json");
            var newSettings = Path.Combine(content.Root, "plugin-settings", newId + ".json");
            if (File.Exists(oldSettings) && !File.Exists(newSettings))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(newSettings)!);
                File.Copy(oldSettings, newSettings);
            }
            var oldData = Path.Combine(content.Root, "plugin-data", oldId);
            var newData = Path.Combine(content.Root, "plugin-data", newId);
            if (Directory.Exists(oldData) && !Directory.Exists(newData)) CopyDirectory(oldData, newData);
        }
    }
    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
        foreach (var dir in Directory.EnumerateDirectories(source))
            CopyDirectory(dir, Path.Combine(destination, Path.GetFileName(dir)));
    }
    public async Task Reload(string[] enabled)
    {
        await StopAll();
        entries.Clear();
        await Discover(enabled);
        foreach (var entry in entries.Values.Where(e => e.Enabled && e.Error is null)) await Start(entry);
        Changed?.Invoke();
    }
    private async Task Start(Entry entry)
    {
        try
        {
            entry.State = "starting"; entry.Error = null;
            var root = Path.Combine(content.Plugins, entry.FolderName);
            entry.Lifetime = new();
            entry.Loader = new(Path.GetFullPath(Path.Combine(root, entry.Manifest.Assembly)));
            var assembly = entry.Loader.LoadFromAssemblyPath(Path.GetFullPath(Path.Combine(root, entry.Manifest.Assembly)));
            var type = assembly.GetType(entry.Manifest.Type, throwOnError: true)!;
            entry.Instance = Activator.CreateInstance(type) as IStreamUIPlugin ?? throw new ArgumentException("插件必须实现 IStreamUIPlugin。");
            var data = Path.Combine(content.Root, "plugin-data", entry.Manifest.Id);
            Directory.CreateDirectory(data);
            await entry.Instance.StartAsync(new Context(this, entry, content.ReadSettings("plugin", entry.Manifest.Id), data), entry.Lifetime.Token).WaitAsync(TimeSpan.FromSeconds(10));
            entry.State = "running";
        }
        catch (Exception error)
        {
            await Stop(entry);
            entry.State = "error"; entry.Error = error.GetBaseException().Message;
        }
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference? DetachLoader(Entry entry)
    {
        var loader = entry.Loader;
        entry.Instance = null;
        entry.Lifetime?.Dispose();
        entry.Lifetime = null;
        entry.Binary.Clear();
        entry.Topics.Clear();
        entry.Loader = null;
        entry.State = "disabled";
        if (loader is null) return null;
        var reference = new WeakReference(loader, trackResurrection: true);
        loader.Unload();
        return reference;
    }
    private static async Task<WeakReference?> Stop(Entry entry)
    {
        if (entry.Lifetime is { } lifetime) await lifetime.CancelAsync();
        if (entry.Instance is { } instance)
        {
            try { await instance.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (Exception error) { entry.Error = error.GetBaseException().Message; }
        }
        return DetachLoader(entry);
    }
    internal async Task<bool> UnloadForUpgrade(string id)
    {
        if (!entries.TryRemove(id, out var entry)) return false;
        var wasEnabled = entry.Enabled;
        var reference = await Stop(entry);
        if (reference is not null)
        {
            for (var attempt = 0; attempt < 8 && reference.IsAlive; attempt++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                if (reference.IsAlive) await Task.Delay(40);
            }
        }
        Changed?.Invoke();
        return wasEnabled;
    }
    internal async Task RefreshPlugin(string id, string[] enabled)
    {
        if (entries.TryRemove(id, out var previous)) await Stop(previous);
        var folder = id;
        var directory = Path.Combine(content.Plugins, folder);
        if (!File.Exists(Path.Combine(directory, "plugin.json")))
        {
            var shortId = PackageSpec.ShortId(id);
            if (shortId != id && File.Exists(Path.Combine(content.Plugins, shortId, "plugin.json")))
            {
                folder = shortId;
                directory = Path.Combine(content.Plugins, folder);
            }
        }
        if (HostSettings.IsId(id) && File.Exists(Path.Combine(directory, "plugin.json")))
        {
            try
            {
                var manifest = await ReadManifest(directory, folder);
                if (manifest.Id != id) throw new ArgumentException($"插件目录 {folder} 的清单 ID 为 {manifest.Id}，与期望 ID {id} 不符。");
                var entry = new Entry(manifest, folder) { Enabled = enabled.Contains(id) };
                entries[id] = entry;
                if (entry.Enabled) await Start(entry);
            }
            catch (Exception error) when (error is JsonException or ArgumentException or IOException or UnauthorizedAccessException)
            {
                entries[id] = new(new(id, PackageSpec.ShortId(id), "", "", "", []), folder) { Enabled = enabled.Contains(id), State = "error", Error = error.Message };
            }
        }
        Changed?.Invoke();
    }
    public async Task Restart(string id)
    {
        if (!entries.TryGetValue(id, out var entry)) throw new ArgumentException("插件不存在。");
        await Stop(entry);
        if (entry.Enabled) await Start(entry);
        Changed?.Invoke();
    }
    public Task HandleBinary(HttpContext context, string id, string topic, CancellationToken stopping)
    {
        ValidateTopic(topic);
        if (!entries.TryGetValue(id, out var entry) || entry.State != "running" || entry.Lifetime is not { } lifetime)
        { context.Response.StatusCode = 404; return Task.CompletedTask; }
        CancellationToken pluginToken;
        try { pluginToken = lifetime.Token; }
        catch (ObjectDisposedException) { context.Response.StatusCode = 404; return Task.CompletedTask; }
        return Handle(pluginToken);
        async Task Handle(CancellationToken token)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stopping, token);
            await entry.Binary.GetOrAdd(topic, _ => new(WebSocketMessageType.Binary, 2)).Handle(context, stopping: linked.Token);
        }
    }
    private async Task StopAll() { foreach (var entry in entries.Values) await Stop(entry); }
    public async ValueTask DisposeAsync() { await StopAll(); }
}
