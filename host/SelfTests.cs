using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
namespace StreamUI;
internal static class SelfTests
{
    public static int Run(string[] args)
    {
        var index = Array.IndexOf(args, "--report");
        var report = index >= 0 && index + 1 < args.Length ? Path.GetFullPath(args[index + 1]) : Path.Combine(Path.GetTempPath(), "streamui-core-self-test.json");
        var checks = new List<string>();
        void Check(bool value, string name) { if (!value) throw new Exception(name); checks.Add(name); }
        try {
            HostSettings.Default.Validate();
            var json = JsonSerializer.Serialize(HostSettings.Default, SettingsStore.Json);
            Check(!json.Contains("obs") && !json.Contains("laplace") && !json.Contains("away") && !json.Contains("titles"), "Core settings have no integration or preset-specific fields");
            VerifyPackageSpecAndManifests(report, Check).GetAwaiter().GetResult();
            VerifyShortFolderAndLegacyMigration(report, Check).GetAwaiter().GetResult();
            Verify(report, Check).GetAwaiter().GetResult();
            VerifyTrayControls(report, Check).GetAwaiter().GetResult();
            File.WriteAllText(report, JsonSerializer.Serialize(new { passed = checks }, SettingsStore.Json)); return 0;
        } catch (Exception error) { File.WriteAllText(report, error.ToString()); return 1; }
    }
    private static async Task VerifyPackageSpecAndManifests(string report, Action<bool, string> check)
    {
        check(HostSettings.IsId("when.latenite") && HostSettings.IsId("when.latenite__ultrawide") && HostSettings.IsId("demo"),
            "HostSettings.IsId accepts both namespaced and legacy ids");
        check(!HostSettings.IsId("..") && !HostSettings.IsId(".") && !HostSettings.IsId("a..b") && !HostSettings.IsId("When.Latenite") && !HostSettings.IsId("when.foo.bar"),
            "HostSettings.IsId rejects traversal, uppercase and multi-dot ids");
        check(PackageSpec.TryParsePackageFileName("when.latenite.suipreset", out var presetPkg) && presetPkg is { Author: "when", Name: "latenite", Kind: PackageKind.Preset },
            "validates .suipreset author.name naming");
        check(PackageSpec.TryParsePackageFileName("when.obs-scenes.suiplugin", out var pluginPkg) && pluginPkg is { Author: "when", Name: "obs-scenes", Kind: PackageKind.Plugin },
            "validates .suiplugin author.name naming");
        check(PackageSpec.TryParsePackageFileName("when.starter.suipack", out var packPkg) && packPkg is { Author: "when", Name: "starter", Kind: PackageKind.Pack },
            "validates .suipack author.name naming");
        check(!PackageSpec.TryParsePackageFileName("latenite.suipreset", out _) && !PackageSpec.TryParsePackageFileName("when.latenite.v1.suipreset", out _) && !PackageSpec.TryParsePackageFileName("../when.latenite.suipreset", out _),
            "rejects non-conforming package file names");
        check(PackageSpec.ShortId("when.obs-scenes") == "obs-scenes" && PackageSpec.ShortId("uptime") == "uptime",
            "ShortId strips author prefix for UI display");
        check(new[] { "a.lnk", "a.jar", "a.msix", "a.jse", "a.ps1xml", "a.cab" }.All(PackageSpec.IsForbiddenPresetPath),
            "IsForbiddenPresetPath blocks extended executable and shortcut extensions");

        var root = Path.Combine(Path.GetDirectoryName(report)!, "spec-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var catalogDir = Path.Combine(root, "presets");
            var presetDir = Path.Combine(catalogDir, "when.static-demo");
            Directory.CreateDirectory(presetDir);
            File.WriteAllText(Path.Combine(presetDir, "index.html"), "<body>Static</body>");
            File.WriteAllText(Path.Combine(presetDir, "preview.png"), "png");
            var sha = new string('a', 64);
            var validPreset = new PresetManifest(1, 2, "when.static-demo", "Static Demo", "1.0.0", "No build",
                [new("main", "Main", "index.html")], "main",
                Plugins: [new("when.obs-scenes", "1.0.1", true, "https://example.com/when.obs-scenes.suiplugin", sha)],
                Author: "when", License: "MIT", Preview: "preview.png", Fonts: ["Hexin Pixel"], Build: new("none", ""));
            var presetJson = Path.Combine(presetDir, "preset.json");
            File.WriteAllText(presetJson, JsonSerializer.Serialize(validPreset, SettingsStore.Json));
            var discovered = new PresetCatalog(catalogDir, root).Items.Single();
            check(discovered.Available && discovered.Author == "when" && discovered.Preview == "presets/when.static-demo/preview.png" && discovered.Fonts is ["Hexin Pixel"],
                "PresetCatalog loads namespaced static preset with extended metadata");

            foreach (var invalid in new[]
            {
                validPreset with { Author = "" },
                validPreset with { Author = "other" },
                validPreset with { Preview = "missing.png" },
                validPreset with { Preview = "index.html" },
                validPreset with { Build = new("webpack", "") },
                validPreset with { Plugins = [new("when.obs-scenes", "1.0.1", true, "file:///C:/evil.suiplugin", sha)] },
                validPreset with { Plugins = [new("when.obs-scenes", "1.0.1", true, "https://example.com/a.suiplugin", "bad")] },
            })
            {
                File.WriteAllText(presetJson, JsonSerializer.Serialize(invalid, SettingsStore.Json));
                check(!new PresetCatalog(catalogDir, root).Items.Single().Available, "PresetCatalog rejects invalid extended preset manifest");
            }

            var pluginDir = Path.Combine(root, "plugins", "when.system-media");
            Directory.CreateDirectory(pluginDir);
            var pluginJson = Path.Combine(pluginDir, "plugin.json");
            File.WriteAllText(pluginJson, JsonSerializer.Serialize(new PluginManifest(
                "when.system-media", "System Media", "1.0.2", "SystemMedia.dll", "StreamUI.SystemMedia.Plugin",
                ["media.now-playing"], Author: "when", License: "MIT", SdkVersion: 1, Files: ["MediaSession.ps1"]), SettingsStore.Json));
            var pluginManifest = await PluginHost.ReadManifest(pluginDir, "when.system-media");
            check(pluginManifest.Author == "when" && pluginManifest.Files is ["MediaSession.ps1"], "PluginHost accepts namespaced plugin manifest with extra files");

            foreach (var badPlugin in new[]
            {
                new PluginManifest("when.system-media", "System Media", "1.0.2", "SystemMedia.dll", "T", ["c"], SdkVersion: 2),
                new PluginManifest("when.system-media", "System Media", "1.0.2", "SystemMedia.dll", "T", ["c"], Author: ""),
                new PluginManifest("when.system-media", "System Media", "1.0.2", "SystemMedia.dll", "T", ["c"], Author: "other"),
                new PluginManifest("when.system-media", "System Media", "1.0.2", "SystemMedia.dll", "T", ["c"], Files: ["../escape.ps1"]),
            })
            {
                File.WriteAllText(pluginJson, JsonSerializer.Serialize(badPlugin, SettingsStore.Json));
                var failed = false;
                try { await PluginHost.ReadManifest(pluginDir, "when.system-media"); } catch (ArgumentException) { failed = true; }
                check(failed, "PluginHost rejects invalid sdkVersion, mismatched author, or escaping files");
            }

            var pack = new PackManifest(1, "when.starter", "when", "Starter", "1.0.0", "Bundle", "MIT",
                [new("plugin", "when.obs-scenes.suiplugin", "when.obs-scenes", "OBS Scenes", "1.0.1", sha)]);
            check(PackageSpec.ValidatePackManifest(pack, packPkg).Id == "when.starter", "PackageSpec validates pack.json manifest");
            foreach (var badPack in new[]
            {
                pack with { Entries = [new("plugin", "other.obs-scenes.suiplugin", "when.obs-scenes", "OBS", "1.0.1", sha)] },
                pack with { Id = null! },
            })
            {
                var packRejected = false;
                try { PackageSpec.ValidatePackManifest(badPack, packPkg); }
                catch (ArgumentException) { packRejected = true; }
                check(packRejected, "PackageSpec rejects invalid pack manifest or null id with ArgumentException");
            }
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
    private static async Task VerifyShortFolderAndLegacyMigration(string report, Action<bool, string> check)
    {
        var root = Path.Combine(Path.GetDirectoryName(report)!, "legacy-mig-" + Guid.NewGuid().ToString("N"));
        try
        {
            var presetsDir = Path.Combine(root, "presets");
            var shortPreset = Path.Combine(presetsDir, "demo");
            var wrongPreset = Path.Combine(presetsDir, "wrong");
            Directory.CreateDirectory(Path.Combine(shortPreset, "ui"));
            Directory.CreateDirectory(Path.Combine(wrongPreset, "ui"));
            File.WriteAllText(Path.Combine(shortPreset, "ui", "index.html"), "<body>Short Dev Folder</body>");
            File.WriteAllText(Path.Combine(shortPreset, "defaults.json"), """{"title":"Author Default"}""");
            File.WriteAllText(Path.Combine(wrongPreset, "ui", "index.html"), "<body>Wrong</body>");
            var manifest = new PresetManifest(1, 2, "when.demo", "Demo", "2.0.0", "", [new("main", "Main", "ui/index.html", Defaults: "defaults.json")],
                "main", Defaults: "defaults.json", Author: "when", Build: new("none", ""), LegacyId: "demo");
            File.WriteAllText(Path.Combine(shortPreset, "preset.json"), JsonSerializer.Serialize(manifest, SettingsStore.Json));
            File.WriteAllText(Path.Combine(wrongPreset, "preset.json"), JsonSerializer.Serialize(manifest with { LegacyId = "" }, SettingsStore.Json));

            var catalogItems = new PresetCatalog(presetsDir, root).Items;
            check(catalogItems.Any(i => i.Id == "when.demo" && i.Available), "PresetCatalog loads namespaced preset from short dev folder");
            check(catalogItems.Any(i => i.Id == "wrong" && !i.Available), "PresetCatalog rejects unrelated folder name");
            Directory.Delete(wrongPreset, recursive: true);

            var pluginsDir = Path.Combine(root, "plugins");
            var shortPlugin = Path.Combine(pluginsDir, "probe");
            Directory.CreateDirectory(shortPlugin);
            File.WriteAllText(Path.Combine(shortPlugin, "settings.html"), "<body>Probe Settings</body>");
            File.WriteAllText(Path.Combine(shortPlugin, "plugin.json"), JsonSerializer.Serialize(new PluginManifest(
                "when.probe", "Probe", "2.0.0", "Probe.dll", "StreamUI.Probe.Plugin", ["probe"],
                SettingsPage: "settings.html", Author: "when", SdkVersion: 1, LegacyId: "probe"), SettingsStore.Json));

            Directory.CreateDirectory(Path.Combine(root, "plugin-settings"));
            Directory.CreateDirectory(Path.Combine(root, "plugin-data", "probe"));
            Directory.CreateDirectory(Path.Combine(root, "preset-settings"));
            Directory.CreateDirectory(Path.Combine(root, "scene-settings"));
            File.WriteAllText(Path.Combine(root, "plugin-settings", "probe.json"), """{"interval":250}""");
            File.WriteAllText(Path.Combine(root, "plugin-data", "probe", "state.txt"), "kept");
            File.WriteAllText(Path.Combine(root, "preset-settings", "demo.json"), """{"custom":"kept-preset"}""");
            File.WriteAllText(Path.Combine(root, "scene-settings", "demo__main.json"), """{"title":"User Title"}""");

            var store = new SettingsStore(root, presetsDir, pluginsDir);
            await store.Save(new()
            {
                ActivePresetId = "demo",
                SelectedSceneId = "demo__main",
                Scenes = [new("demo__main", "Main", "presets/demo/ui/index.html")],
                EnabledPlugins = ["probe"],
            });

            int Port() { var server = new TcpListener(IPAddress.Loopback, 0); server.Start(); var port = ((IPEndPoint)server.LocalEndpoint).Port; server.Stop(); return port; }
            await using var runtime = new HostRuntime(store, WebAssets.Resolve(root, null), Port(), Port());
            using var http = new HttpClient();
            await runtime.Start();

            using var state = JsonDocument.Parse(await http.GetStringAsync(runtime.ConfigUrl + "api/state"));
            check(state.RootElement.GetProperty("preset").GetProperty("id").GetString() == "when.demo",
                "migrates activePresetId from legacyId to namespaced id");
            check(state.RootElement.GetProperty("scene").GetProperty("activeId").GetString() == "when.demo__main",
                "migrates selectedSceneId from legacyId__scene to namespaced id");
            check(await http.GetStringAsync(runtime.ObsUrl + "user/presets/when.demo/ui/index.html") == "<body>Short Dev Folder</body>",
                "serves preset static files via namespaced URL even from short folder");
            check(await http.GetStringAsync(runtime.ConfigUrl + "user/plugins/when.probe/settings.html") == "<body>Probe Settings</body>",
                "serves plugin static files via namespaced URL even from short folder");

            using var presetValues = JsonDocument.Parse(await http.GetStringAsync(runtime.ConfigUrl + "api/presets/when.demo/settings"));
            check(presetValues.RootElement.GetProperty("custom").GetString() == "kept-preset", "migrates preset-settings by legacyId");
            using var sceneValues = JsonDocument.Parse(await http.GetStringAsync(runtime.ConfigUrl + "api/scenes/when.demo__main/settings"));
            check(sceneValues.RootElement.GetProperty("title").GetString() == "User Title", "migrates scene-settings by legacyId");
            using var pluginValues = JsonDocument.Parse(await http.GetStringAsync(runtime.ConfigUrl + "api/plugins/when.probe/settings"));
            check(pluginValues.RootElement.GetProperty("interval").GetInt32() == 250, "migrates plugin-settings by legacyId");
            check(File.ReadAllText(Path.Combine(root, "plugin-data", "when.probe", "state.txt")) == "kept", "migrates plugin-data by legacyId");
            check(File.Exists(Path.Combine(root, "core-settings.pre-namespace.json")) && File.Exists(Path.Combine(root, "preset-settings", "demo.json")),
                "retains pre-namespace backups after migration");
            check(new SettingsStore(root, presetsDir, pluginsDir).Current.EnabledPlugins.Contains("when.probe"),
                "migrates EnabledPlugins from legacyId to namespaced id");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
    private static async Task VerifyTrayControls(string report, Action<bool, string> check)
    {
        var root = Path.Combine(Path.GetDirectoryName(report)!, "tray-test-" + Guid.NewGuid().ToString("N"));
        var catalog = Path.Combine(root, "presets"); var preset = Path.Combine(catalog, "demo");
        Directory.CreateDirectory(preset);
        File.WriteAllText(Path.Combine(preset, "scene.html"), "<body>Tray control fixture</body>");
        File.WriteAllText(Path.Combine(preset, "defaults.json"), """{"title":"Original","controls":{"cover":false,"other":true}}""");
        var manifest = new PresetManifest(1, 2, "demo", "Demo", "1.0.0", "", [new("main", "Main", "scene.html")],
            "main", Defaults: "defaults.json", TrayControls: [new("显示遮罩", "controls.cover")]);
        var manifestFile = Path.Combine(preset, "preset.json");
        foreach (var control in new[] { new PresetTrayControl("Invalid", "title"), new("Invalid", "controls.missing"), new("Invalid", "controls..cover") }) {
            File.WriteAllText(manifestFile, JsonSerializer.Serialize(manifest with { TrayControls = [control] }, SettingsStore.Json));
            check(!new PresetCatalog(catalog, root).Items.Single().Available, "invalid tray binding is rejected: " + control.Setting);
        }
        File.WriteAllText(manifestFile, JsonSerializer.Serialize(manifest, SettingsStore.Json));
        var store = new SettingsStore(root, catalog, Path.Combine(root, "plugins"));
        int Port() { var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(); var port = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop(); return port; }
        await using var runtime = new HostRuntime(store, WebAssets.Resolve(root, null), Port(), Port());
        using var http = new HttpClient(); http.DefaultRequestHeaders.Add("X-StreamUI-Request", "1");
        StringContent Json(string value) => new(value, System.Text.Encoding.UTF8, "application/json");
        async Task<string> Scene(string query = "") {
            using var state = JsonDocument.Parse(await http.GetStringAsync(runtime.ConfigUrl + "api/state" + query));
            return state.RootElement.GetProperty("scene").GetRawText();
        }
        await runtime.Start();
        check(runtime.TrayControls.Length == 0, "no preset exposes no tray controls");
        (await http.PostAsync(runtime.ConfigUrl + "api/presets/activate", Json("""{"id":"demo"}"""))).EnsureSuccessStatusCode();
        check(runtime.TrayControls is [{ PresetId: "demo", Label: "显示遮罩", Setting: "controls.cover", Value: false }],
            "the active preset declares its tray label, binding and current value");
        (await http.PostAsync(runtime.ConfigUrl + "api/actions/scene", Json("""{"id":"demo__main","cue":"live-cue"}"""))).EnsureSuccessStatusCode();
        using var created = JsonDocument.Parse(await (await http.PostAsync(runtime.ConfigUrl + "api/previews", null)).Content.ReadAsStringAsync());
        var preview = "?preview=" + created.RootElement.GetProperty("id").GetString();
        (await http.PostAsync(runtime.ConfigUrl + "api/actions/scene" + preview, Json("""{"id":"demo__main","cue":"preview-cue"}"""))).EnsureSuccessStatusCode();
        var outputScene = await Scene(); var previewScene = await Scene(preview);
        using var outputEvents = new ClientWebSocket(); using var previewEvents = new ClientWebSocket();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        async Task<JsonDocument> Message(ClientWebSocket socket) {
            using var bytes = new MemoryStream(); var buffer = new byte[4096];
            WebSocketReceiveResult result;
            do { result = await socket.ReceiveAsync(buffer, timeout.Token); bytes.Write(buffer, 0, result.Count); } while (!result.EndOfMessage);
            return JsonDocument.Parse(bytes.ToArray());
        }
        await outputEvents.ConnectAsync(new Uri(runtime.ObsUrl.Replace("http:", "ws:") + "ws/events"), timeout.Token);
        await previewEvents.ConnectAsync(new Uri(runtime.ConfigUrl.Replace("http:", "ws:") + "ws/events" + preview), timeout.Token);
        using var initialOutput = await Message(outputEvents); using var initialPreview = await Message(previewEvents);
        await runtime.ToggleTrayControl("demo", "controls.cover");
        using var outputEvent = await Message(outputEvents); using var previewEvent = await Message(previewEvents);
        check(new[] { outputEvent, previewEvent }.All(value => value.RootElement.GetProperty("topic").GetString() == "preset.settingsChanged"),
            "native tray changes notify both the output and independent previews");
        check(runtime.TrayControls.Single().Value == true && outputScene == await Scene() && previewScene == await Scene(preview),
            "native tray toggles persist without changing output or preview scene clocks");
        var notifications = 0; runtime.Changed += () => Interlocked.Increment(ref notifications);
        (await http.PatchAsync(runtime.ConfigUrl + "api/presets/demo/settings", Json("""{"title":"Personal","controls":{"cover":false}}"""))).EnsureSuccessStatusCode();
        check(runtime.TrayControls.Single().Value == false && notifications > 0, "web control changes refresh the native tray state");
        await Task.WhenAll(runtime.ToggleTrayControl("demo", "controls.cover"), runtime.ToggleTrayControl("demo", "controls.cover"));
        using var values = JsonDocument.Parse(await http.GetStringAsync(runtime.ConfigUrl + "api/presets/demo/settings"));
        check(!values.RootElement.GetProperty("controls").GetProperty("cover").GetBoolean()
            && values.RootElement.GetProperty("controls").GetProperty("other").GetBoolean() && values.RootElement.GetProperty("title").GetString() == "Personal",
            "queued tray clicks preserve unrelated settings without losing toggles");
        var rejected = false;
        try { await runtime.ToggleTrayControl("demo", "controls.other"); } catch (ArgumentException) { rejected = true; }
        check(rejected, "tray actions cannot change an undeclared parameter");
        await runtime.ToggleTrayControl("demo", "controls.cover"); await runtime.Stop(); await runtime.Start();
        check(runtime.TrayControls.Single().Value == true, "tray toggle state survives a service restart");
        (await http.PostAsync(runtime.ConfigUrl + "api/presets/activate", Json("""{"id":null}"""))).EnsureSuccessStatusCode();
        rejected = false;
        try { await runtime.ToggleTrayControl("demo", "controls.cover"); } catch (InvalidOperationException) { rejected = true; }
        check(runtime.TrayControls.Length == 0 && rejected, "deactivating a preset removes its controls and rejects a stale menu action");
    }
    private static async Task Verify(string report, Action<bool, string> check)
    {
        var root = Path.Combine(Path.GetDirectoryName(report)!, "core-self-test-" + Guid.NewGuid().ToString("N"));
        var store = new SettingsStore(root, Path.Combine(root, "presets"), Path.Combine(root, "installed-plugins"));
        await store.Save(new() { Scenes = [new("one", "One", "scenes/one/index.html"), new("two", "Two", "scenes/two/index.html")], SelectedSceneId = "one" });
        Directory.CreateDirectory(Path.Combine(root, "scenes", "one")); Directory.CreateDirectory(Path.Combine(root, "scenes", "two"));
        File.WriteAllText(Path.Combine(root, "scenes", "one", "index.html"), "<script type=module>import { createClient } from '/sdk/streamui.js';</script>");
        File.WriteAllText(Path.Combine(root, "scenes", "two", "index.html"), "two");
        int Port() { var server = new TcpListener(IPAddress.Loopback, 0); server.Start(); var port = ((IPEndPoint)server.LocalEndpoint).Port; server.Stop(); return port; }
        await using var runtime = new HostRuntime(store, WebAssets.Resolve(root, null), Port(), Port());
        using var http = new HttpClient(); http.DefaultRequestHeaders.Add("X-StreamUI-Request", "1");
        await runtime.Start();
        var configuration = await http.GetStringAsync(runtime.ConfigUrl);
        check(new[] { "tab-preview", "tab-settings", "scene-navigation", "plugin-navigation" }.All(configuration.Contains),
            "configuration includes preview and grouped scene/plugin settings navigation");
        check((await http.GetStringAsync(runtime.ObsUrl + "sdk/streamui.js")).Contains("createClient"), "browser SDK is embedded");
        check((await http.GetAsync(runtime.ObsUrl + "api/settings")).StatusCode == HttpStatusCode.NotFound, "output pages cannot read plugin preferences");
        using var storage = JsonDocument.Parse(await http.GetStringAsync(runtime.ConfigUrl + "api/storage"));
        check(storage.RootElement.GetProperty("plugins").GetString() == store.PluginsDirectory, "plugins run from their installed repository");
        var before = File.ReadAllText(Path.Combine(root, "core-settings.json"));
        using var created = JsonDocument.Parse(await (await http.PostAsync(runtime.ConfigUrl + "api/previews", null)).Content.ReadAsStringAsync());
        var id = created.RootElement.GetProperty("id").GetString();
        using var selected = await http.PostAsync(runtime.ConfigUrl + "api/actions/scene?preview=" + id, new StringContent("{\"id\":\"two\"}", System.Text.Encoding.UTF8, "application/json"));
        check(selected.IsSuccessStatusCode && File.ReadAllText(Path.Combine(root, "core-settings.json")) == before, "preview selection does not change saved output");
        using var output = JsonDocument.Parse(await http.GetStringAsync(runtime.ObsUrl + "api/state"));
        check(output.RootElement.GetProperty("scene").GetProperty("activeId").GetString() == "one", "preview animation does not select the OBS output scene");
        File.WriteAllText(Path.Combine(root, "scenes", "one", "index.html"), "edited");
        await runtime.Stop(); await runtime.Start();
        check(await http.GetStringAsync(runtime.ObsUrl + "user/scenes/one/index.html") == "edited", "restart preserves editable source");
        check(new SettingsStore(root).Current.SelectedSceneId == "one", "restart preserves output selection");
    }
}
