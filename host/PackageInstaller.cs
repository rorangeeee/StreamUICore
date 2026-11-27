using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace StreamUI;

public record PackageDependencyStatus(string Id, string ShortId, string MinimumVersion, bool Required,
    bool Installed, string? InstalledVersion, bool Satisfied, string PackageUrl, string Sha256);

public record PackageInspectEntry(string Kind, string File, string Id, string ShortId, string Author, string Name,
    string Version, string Description, string License, string Sha256, string? InstalledVersion, bool IsUpgrade,
    bool SelectedByDefault, string Assembly, string[] Capabilities, string PreviewDataUrl, string[] Fonts,
    int SceneCount, PackageDependencyStatus[] Dependencies);

public record PackageInspectResult(string FileName, string Sha256, long Size, string Kind, string Id, string ShortId,
    string Author, string Name, string Version, string Description, string License, string? InstalledVersion,
    bool IsUpgrade, string PreviewDataUrl, string[] Fonts, int SceneCount, PackageDependencyStatus[] Dependencies,
    string Assembly, string[] Capabilities, PackageInspectEntry[] Entries);

public record PackageImportInstalledItem(string Kind, string Id, string ShortId, string Name, string Version,
    string? PreviousVersion, bool RestartRequired);

public record PackageImportResult(PackageImportInstalledItem[] Installed, string? ActivatedPresetId, bool RestartRequired);

internal sealed class PackageInstaller(SettingsStore store, PresetCatalog presets, PluginHost plugins, SemaphoreSlim mutations)
{
    public const long MaxUploadBytes = 100L * 1024 * 1024;
    private const int MaxEntries = 2000;
    private const long MaxExtractedBytes = 256L * 1024 * 1024;
    private const int MaxPreviewBytes = 5 * 1024 * 1024;
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(60) };
    private readonly SemaphoreSlim operations = new(1);

    private sealed record StagedPackage(ParsedPackageName Parsed, string Sha256, long Size, string StageDir,
        PresetManifest? Preset, PluginManifest? Plugin, PackManifest? Pack, List<StagedChild> Children);

    private sealed record StagedChild(PackEntry Entry, StagedPackage Package);

    public async Task<PackageInspectResult> Inspect(string archivePath, string fileName, CancellationToken cancellation)
    {
        var temp = CreateTempDir("inspect");
        try
        {
            var staged = await StageAndValidate(archivePath, fileName, temp, "root", cancellation);
            return await BuildInspectResult(staged, fileName, cancellation);
        }
        finally { DeleteDirectory(temp); }
    }

    public async Task<PackageImportResult> Import(string archivePath, string fileName, string[]? selectedEntries,
        bool activate, Func<string?, Task> activatePreset, Func<Task> migrateLegacy, Action broadcast, CancellationToken cancellation)
    {
        await operations.WaitAsync(cancellation);
        var temp = CreateTempDir("import");
        try
        {
            var staged = await StageAndValidate(archivePath, fileName, temp, "root", cancellation);
            var plan = BuildImportPlan(staged, selectedEntries);
            var installed = new List<PackageImportInstalledItem>();
            string? activatedPreset = null;

            await mutations.WaitAsync(cancellation);
            try
            {
                foreach (var item in plan)
                {
                    if (item.Parsed.Kind == PackageKind.Plugin)
                        installed.Add(await InstallPlugin(item, cancellation));
                    else if (item.Parsed.Kind == PackageKind.Preset)
                        installed.Add(await InstallPreset(item));
                }

                await migrateLegacy();

                if (activate)
                {
                    var presetItems = plan.Where(p => p.Parsed.Kind == PackageKind.Preset).ToArray();
                    if (presetItems.Length == 1)
                    {
                        var targetId = presetItems[0].Parsed.Id;
                        await activatePreset(targetId);
                        activatedPreset = targetId;
                    }
                }
                broadcast();
            }
            finally { mutations.Release(); }

            var restartRequired = installed.Any(item => item.RestartRequired);
            return new PackageImportResult(installed.ToArray(), activatedPreset, restartRequired);
        }
        finally
        {
            DeleteDirectory(temp);
            operations.Release();
        }
    }

    public async Task<PackageImportResult> ImportFromUrl(string? url, string? expectedId, string? expectedSha256,
        Func<Task> migrateLegacy, Action broadcast, CancellationToken cancellation)
    {
        if (!PackageSpec.IsSafePackageUrl(url))
            throw new ArgumentException("插件下载地址无效，仅支持 https 地址。");
        if (!string.IsNullOrEmpty(expectedSha256) && !PackageSpec.IsSha256(expectedSha256))
            throw new ArgumentException("期望的 SHA-256 校验和格式无效。");

        var uri = new Uri(url!);
        var fileName = Uri.UnescapeDataString(Path.GetFileName(uri.AbsolutePath));
        if (!PackageSpec.TryParsePackageFileName(fileName, out var parsed) || parsed is null || parsed.Kind != PackageKind.Plugin)
            throw new ArgumentException("下载地址必须指向符合 <author>.<name>.suiplugin 规范的插件包。");
        if (!string.IsNullOrEmpty(expectedId) && parsed.Id != expectedId)
            throw new ArgumentException($"下载地址文件名（{parsed.Id}）与期望插件（{expectedId}）不一致。");

        var tempFile = Path.Combine(Path.GetTempPath(), $"streamui-dl-{Guid.NewGuid():N}.suiplugin");
        try
        {
            using var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellation);
            if (!response.IsSuccessStatusCode)
                throw new ArgumentException($"下载插件失败（HTTP {(int)response.StatusCode}）。");
            if (response.Content.Headers.ContentLength > MaxUploadBytes)
                throw new ArgumentException("插件包体积超过 100 MB 限制。");

            await using (var remote = await response.Content.ReadAsStreamAsync(cancellation))
            await using (var local = new FileStream(tempFile, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = await remote.ReadAsync(buffer, cancellation)) > 0)
                {
                    total += read;
                    if (total > MaxUploadBytes) throw new ArgumentException("插件包体积超过 100 MB 限制。");
                    await local.WriteAsync(buffer.AsMemory(0, read), cancellation);
                }
            }

            if (!string.IsNullOrEmpty(expectedSha256))
            {
                var actualSha = await ComputeSha256(tempFile, cancellation);
                if (!string.Equals(actualSha, expectedSha256, StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException($"下载文件校验和不匹配（期望 {expectedSha256[..12]}…，实际 {actualSha[..12]}…）。");
            }

            return await Import(tempFile, fileName, null, false, _ => Task.CompletedTask, migrateLegacy, broadcast, cancellation);
        }
        finally
        {
            try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch (IOException) { }
        }
    }

    public static void ApplyPendingUpgrades(SettingsStore store)
    {
        var pendingRoot = Path.Combine(store.DirectoryPath, "pending-upgrades", "plugins");
        if (!Directory.Exists(pendingRoot)) return;
        Directory.CreateDirectory(store.PluginsDirectory);
        foreach (var stagedDir in Directory.EnumerateDirectories(pendingRoot))
        {
            var id = Path.GetFileName(stagedDir);
            if (!HostSettings.IsId(id) || !File.Exists(Path.Combine(stagedDir, "plugin.json")))
            {
                DeleteDirectory(stagedDir);
                continue;
            }
            var dest = Path.Combine(store.PluginsDirectory, id);
            var backup = Path.Combine(store.PluginsDirectory, $".pending-backup-{id}-{Guid.NewGuid():N}");
            var backedUp = false;
            try
            {
                if (Directory.Exists(dest)) { Directory.Move(dest, backup); backedUp = true; }
                MoveOrCopyDirectory(stagedDir, dest);
                if (backedUp) DeleteDirectory(backup);
            }
            catch (Exception error)
            {
                Trace.TraceWarning($"Applying pending upgrade for {id} failed: {error.Message}");
                if (backedUp && !Directory.Exists(dest) && Directory.Exists(backup))
                    try { Directory.Move(backup, dest); } catch (IOException) { }
            }
        }
        try { if (Directory.Exists(pendingRoot) && !Directory.EnumerateFileSystemEntries(pendingRoot).Any()) Directory.Delete(pendingRoot, false); }
        catch (IOException) { }
    }

    private static List<StagedPackage> BuildImportPlan(StagedPackage staged, string[]? selectedEntries)
    {
        if (staged.Parsed.Kind != PackageKind.Pack) return [staged];
        var manifest = staged.Pack!;
        var entries = manifest.Entries!;
        List<StagedChild> chosen;
        if (selectedEntries is null)
        {
            chosen = staged.Children.Where(c => c.Entry.SelectedByDefault).ToList();
        }
        else
        {
            var requested = new HashSet<string>(selectedEntries.Where(s => !string.IsNullOrWhiteSpace(s)), StringComparer.OrdinalIgnoreCase);
            var matched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            chosen = [];
            foreach (var child in staged.Children)
            {
                var hitFile = requested.Contains(child.Entry.File);
                var hitId = requested.Contains(child.Entry.Id);
                if (hitFile) matched.Add(child.Entry.File);
                if (hitId) matched.Add(child.Entry.Id);
                if (hitFile || hitId) chosen.Add(child);
            }
            var unknown = requested.Where(r => !matched.Contains(r)).ToArray();
            if (unknown.Length > 0) throw new ArgumentException("组合包中不存在所选条目：" + string.Join("、", unknown));
        }
        if (chosen.Count == 0) throw new ArgumentException("请至少选择一个要安装的项目。");
        return chosen
            .OrderBy(c => c.Package.Parsed.Kind == PackageKind.Plugin ? 0 : 1)
            .Select(c => c.Package)
            .ToList();
    }

    private async Task<PackageImportInstalledItem> InstallPlugin(StagedPackage item, CancellationToken cancellation)
    {
        var manifest = item.Plugin!;
        var id = manifest.Id;
        Directory.CreateDirectory(store.PluginsDirectory);
        var destination = Path.Combine(store.PluginsDirectory, id);
        var previousVersion = plugins.Status.FirstOrDefault(p => p.Id == id)?.Version;
        if (string.IsNullOrEmpty(previousVersion) && File.Exists(Path.Combine(destination, "plugin.json")))
        {
            try { previousVersion = (await PluginHost.ReadManifest(destination, id, cancellation)).Version; }
            catch (Exception) { previousVersion = null; }
        }

        if (!Directory.Exists(destination))
        {
            MoveOrCopyDirectory(item.StageDir, destination);
            await plugins.RefreshPlugin(id, presets.EffectivePlugins(store.Current));
            return new PackageImportInstalledItem("plugin", id, PackageSpec.ShortId(id), manifest.Name, manifest.Version, previousVersion, false);
        }

        await plugins.UnloadForUpgrade(id);
        var backup = Path.Combine(store.PluginsDirectory, $".upgrade-backup-{id}-{Guid.NewGuid():N}");
        var movedToBackup = false;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                Directory.Move(destination, backup);
                movedToBackup = true;
                break;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (attempt < 4) await Task.Delay(100, cancellation);
            }
        }

        if (!movedToBackup)
        {
            var pendingDir = Path.Combine(store.DirectoryPath, "pending-upgrades", "plugins", id);
            DeleteDirectory(pendingDir);
            Directory.CreateDirectory(Path.GetDirectoryName(pendingDir)!);
            MoveOrCopyDirectory(item.StageDir, pendingDir);
            await plugins.RefreshPlugin(id, presets.EffectivePlugins(store.Current));
            return new PackageImportInstalledItem("plugin", id, PackageSpec.ShortId(id), manifest.Name, manifest.Version, previousVersion, true);
        }

        try
        {
            MoveOrCopyDirectory(item.StageDir, destination);
            await plugins.RefreshPlugin(id, presets.EffectivePlugins(store.Current));
            DeleteDirectory(backup);
            return new PackageImportInstalledItem("plugin", id, PackageSpec.ShortId(id), manifest.Name, manifest.Version, previousVersion, false);
        }
        catch
        {
            DeleteDirectory(destination);
            if (Directory.Exists(backup)) Directory.Move(backup, destination);
            await plugins.RefreshPlugin(id, presets.EffectivePlugins(store.Current));
            throw;
        }
    }

    private async Task<PackageImportInstalledItem> InstallPreset(StagedPackage item)
    {
        var manifest = item.Preset!;
        var id = manifest.Id;
        Directory.CreateDirectory(store.PresetsDirectory);
        var destination = Path.Combine(store.PresetsDirectory, id);
        var previousVersion = presets.Items.FirstOrDefault(p => p.Id == id)?.Version;
        var backup = Path.Combine(store.PresetsDirectory, $".upgrade-backup-{id}-{Guid.NewGuid():N}");
        var hadExisting = Directory.Exists(destination);
        if (hadExisting) Directory.Move(destination, backup);

        try
        {
            MoveOrCopyDirectory(item.StageDir, destination);
            presets.Reload();
            var loaded = presets.Items.FirstOrDefault(p => p.Id == id);
            if (loaded is null || !loaded.Available)
                throw new ArgumentException(loaded?.Error ?? $"预设 {id} 校验失败。");

            if (store.Current.ActivePresetId == id)
            {
                var previous = store.Current;
                var next = presets.Apply(previous, id, plugins.Status);
                if (previous.SelectedSceneId is not null && next.Scenes.Any(s => s.Id == previous.SelectedSceneId && s.Role == "scene"))
                    next = next with { SelectedSceneId = previous.SelectedSceneId };
                next.Validate();
                await store.Save(next);
            }
            if (hadExisting) DeleteDirectory(backup);
            return new PackageImportInstalledItem("preset", id, PackageSpec.ShortId(id), manifest.Name, manifest.Version, previousVersion, false);
        }
        catch
        {
            DeleteDirectory(destination);
            if (hadExisting && Directory.Exists(backup)) Directory.Move(backup, destination);
            presets.Reload();
            throw;
        }
    }

    private async Task<StagedPackage> StageAndValidate(string archivePath, string fileName, string tempRoot, string slot, CancellationToken cancellation)
    {
        if (!File.Exists(archivePath)) throw new ArgumentException("安装包文件不存在。");
        var cleanName = Path.GetFileName(fileName);
        if (!string.Equals(cleanName, fileName, StringComparison.Ordinal) || !PackageSpec.TryParsePackageFileName(cleanName, out var parsed) || parsed is null)
            throw new ArgumentException("安装包文件名必须符合 <author>.<name>.(suipreset|suiplugin|suipack) 规范，例如 when.latenite.suipreset。");

        var size = new FileInfo(archivePath).Length;
        if (size <= 0 || size > MaxUploadBytes) throw new ArgumentException("安装包体积无效或超过 100 MB 限制。");
        var sha256 = await ComputeSha256(archivePath, cancellation);

        var stageDir = Path.Combine(tempRoot, slot);
        Directory.CreateDirectory(stageDir);
        await SafeExtract(archivePath, stageDir, parsed.Kind, cancellation);

        if (parsed.Kind == PackageKind.Preset)
        {
            if (!File.Exists(Path.Combine(stageDir, "preset.json")))
                throw new ArgumentException("预设包根目录缺少 preset.json。");
            var manifest = PresetCatalog.ReadManifest(stageDir, parsed.Id);
            PackageSpec.ValidateAuthorAndId(manifest.Id, manifest.Author, requireAuthor: true);
            if (manifest.Author != parsed.Author)
                throw new ArgumentException($"预设清单 author（{manifest.Author}）与文件名作者（{parsed.Author}）不一致。");
            PresetCatalog.ValidateFiles(stageDir, manifest);
            return new StagedPackage(parsed, sha256, size, stageDir, manifest, null, null, []);
        }

        if (parsed.Kind == PackageKind.Plugin)
        {
            if (!File.Exists(Path.Combine(stageDir, "plugin.json")))
                throw new ArgumentException("插件包根目录缺少 plugin.json。");
            var manifest = await PluginHost.ReadManifest(stageDir, parsed.Id, cancellation);
            PackageSpec.ValidateAuthorAndId(manifest.Id, manifest.Author, requireAuthor: true);
            if (manifest.Author != parsed.Author)
                throw new ArgumentException($"插件清单 author（{manifest.Author}）与文件名作者（{parsed.Author}）不一致。");
            PluginHost.ValidateRuntimeFiles(stageDir, manifest);
            return new StagedPackage(parsed, sha256, size, stageDir, null, manifest, null, []);
        }

        var packJsonPath = Path.Combine(stageDir, "pack.json");
        if (!File.Exists(packJsonPath)) throw new ArgumentException("组合包根目录缺少 pack.json。");
        var pack = JsonSerializer.Deserialize<PackManifest>(await File.ReadAllTextAsync(packJsonPath, cancellation), SettingsStore.Json)
            ?? throw new ArgumentException("组合包清单为空。");
        PackageSpec.ValidatePackManifest(pack, parsed);

        var expectedTop = new HashSet<string>(pack.Entries!.Select(e => e.File), StringComparer.OrdinalIgnoreCase) { "pack.json" };
        foreach (var entryPath in Directory.EnumerateFileSystemEntries(stageDir))
        {
            var entryName = Path.GetFileName(entryPath);
            if (Directory.Exists(entryPath) || !expectedTop.Contains(entryName))
                throw new ArgumentException($"组合包根目录包含未声明的文件或目录：{entryName}。");
        }

        var children = new List<StagedChild>();
        for (var index = 0; index < pack.Entries!.Length; index++)
        {
            var entry = pack.Entries[index];
            var childPath = Path.Combine(stageDir, entry.File);
            if (!File.Exists(childPath)) throw new ArgumentException($"组合包缺少声明的子包：{entry.File}");
            var child = await StageAndValidate(childPath, entry.File, tempRoot, $"{slot}_child_{index}", cancellation);
            if (!string.Equals(child.Sha256, entry.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"组合包子包 {entry.File} 校验和与 pack.json 不一致。");
            var actualName = child.Preset?.Name ?? child.Plugin!.Name;
            var actualVersion = child.Preset?.Version ?? child.Plugin!.Version;
            if (actualName != entry.Name || actualVersion != entry.Version)
                throw new ArgumentException($"组合包子包 {entry.File} 元数据与 pack.json 不一致。");
            children.Add(new StagedChild(entry, child));
        }
        return new StagedPackage(parsed, sha256, size, stageDir, null, null, pack, children);
    }

    private async Task<PackageInspectResult> BuildInspectResult(StagedPackage staged, string fileName, CancellationToken cancellation)
    {
        if (staged.Parsed.Kind == PackageKind.Preset)
        {
            var m = staged.Preset!;
            var installedVersion = presets.Items.FirstOrDefault(p => p.Id == m.Id)?.Version;
            if (string.IsNullOrEmpty(installedVersion)) installedVersion = null;
            var previewUrl = await ReadPreviewDataUrl(staged.StageDir, m.Preview, cancellation);
            var deps = BuildDependencies(m.Plugins ?? []);
            return new PackageInspectResult(
                fileName, staged.Sha256, staged.Size, "preset", m.Id, PackageSpec.ShortId(m.Id),
                m.Author, m.Name, m.Version, m.Description ?? "", m.License, installedVersion,
                installedVersion is not null, previewUrl, m.Fonts ?? [], m.Scenes.Length, deps, "", [], []);
        }

        if (staged.Parsed.Kind == PackageKind.Plugin)
        {
            var m = staged.Plugin!;
            var installedVersion = plugins.Status.FirstOrDefault(p => p.Id == m.Id)?.Version;
            if (string.IsNullOrEmpty(installedVersion)) installedVersion = null;
            return new PackageInspectResult(
                fileName, staged.Sha256, staged.Size, "plugin", m.Id, PackageSpec.ShortId(m.Id),
                m.Author, m.Name, m.Version, "", m.License, installedVersion,
                installedVersion is not null, "", [], 0, [], m.Assembly, m.Capabilities, []);
        }

        var pack = staged.Pack!;
        var entries = new List<PackageInspectEntry>();
        foreach (var child in staged.Children)
        {
            var detail = await BuildInspectResult(child.Package, child.Entry.File, cancellation);
            entries.Add(new PackageInspectEntry(
                detail.Kind, child.Entry.File, detail.Id, detail.ShortId, detail.Author, detail.Name,
                detail.Version, detail.Description, detail.License, detail.Sha256, detail.InstalledVersion,
                detail.IsUpgrade, child.Entry.SelectedByDefault, detail.Assembly, detail.Capabilities,
                detail.PreviewDataUrl, detail.Fonts, detail.SceneCount, detail.Dependencies));
        }

        return new PackageInspectResult(
            fileName, staged.Sha256, staged.Size, "pack", pack.Id, PackageSpec.ShortId(pack.Id),
            pack.Author, pack.Name, pack.Version, pack.Description, pack.License, null, false,
            "", [], 0, [], "", [], entries.ToArray());
    }

    private PackageDependencyStatus[] BuildDependencies(PresetDependency[] dependencies)
    {
        var installedPlugins = plugins.Status.ToDictionary(p => p.Id, StringComparer.Ordinal);
        return dependencies.Select(dep =>
        {
            installedPlugins.TryGetValue(dep.Id, out var installed);
            var hasVersion = installed is not null && Version.TryParse(installed.Version, out var actual)
                && Version.TryParse(dep.MinimumVersion, out var required) && actual >= required;
            return new PackageDependencyStatus(
                dep.Id, PackageSpec.ShortId(dep.Id), dep.MinimumVersion, dep.Required,
                installed is not null, string.IsNullOrEmpty(installed?.Version) ? null : installed.Version,
                hasVersion, dep.PackageUrl, dep.Sha256);
        }).ToArray();
    }

    private static async Task<string> ReadPreviewDataUrl(string stageDir, string previewRelative, CancellationToken cancellation)
    {
        if (string.IsNullOrEmpty(previewRelative)) return "";
        var path = Path.GetFullPath(Path.Combine(stageDir, previewRelative.Replace('/', Path.DirectorySeparatorChar)));
        if (!File.Exists(path)) return "";
        var info = new FileInfo(path);
        if (info.Length == 0 || info.Length > MaxPreviewBytes) return "";
        var mime = previewRelative.EndsWith(".webp", StringComparison.OrdinalIgnoreCase) ? "image/webp" : "image/png";
        var bytes = await File.ReadAllBytesAsync(path, cancellation);
        return $"data:{mime};base64,{Convert.ToBase64String(bytes)}";
    }

    private static async Task SafeExtract(string archivePath, string destinationDir, PackageKind kind, CancellationToken cancellation)
    {
        var fullRoot = Path.GetFullPath(destinationDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        ZipArchive archive;
        try { archive = ZipFile.OpenRead(archivePath); }
        catch (InvalidDataException error) { throw new ArgumentException("安装包不是有效的 ZIP 归档文件。", error); }

        using (archive)
        {
            if (archive.Entries.Count > MaxEntries) throw new ArgumentException("安装包内文件数量超出限制。");
            long totalBytes = 0;
            var buffer = new byte[81920];
            foreach (var entry in archive.Entries)
            {
                cancellation.ThrowIfCancellationRequested();
                if (((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
                    throw new ArgumentException($"安装包不能包含符号链接：{entry.FullName}");

                var rawName = entry.FullName;
                if (rawName.Contains('\\')) throw new ArgumentException("安装包路径不能包含反斜杠。");
                if (rawName.EndsWith('/'))
                {
                    var trimmed = rawName.TrimEnd('/');
                    if (trimmed.Length > 0) ValidateZipRelativePath(trimmed);
                    continue;
                }

                ValidateZipRelativePath(rawName);
                if (kind == PackageKind.Preset && PackageSpec.IsForbiddenPresetPath(rawName))
                    throw new ArgumentException($"预设包严禁包含原生或脚本可执行文件：{rawName}");

                var destPath = Path.GetFullPath(Path.Combine(fullRoot, rawName.Replace('/', Path.DirectorySeparatorChar)));
                if (!destPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("安装包路径越界。");

                Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
                await using var input = entry.Open();
                await using var output = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                int read;
                while ((read = await input.ReadAsync(buffer, cancellation)) > 0)
                {
                    totalBytes += read;
                    if (totalBytes > MaxExtractedBytes) throw new ArgumentException("安装包解压后总大小超出 256 MB 限制。");
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellation);
                }
            }
        }
    }

    private static void ValidateZipRelativePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains(':') || path.Contains('?') || path.Contains('#')
            || path.Split('/').Any(part => part is "" or "." or ".."))
            throw new ArgumentException($"安装包内文件路径无效：{path}");
    }

    private static async Task<string> ComputeSha256(string filePath, CancellationToken cancellation)
    {
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var hash = await SHA256.HashDataAsync(stream, cancellation);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static void MoveOrCopyDirectory(string source, string destination)
    {
        try
        {
            Directory.Move(source, destination);
        }
        catch (IOException)
        {
            CopyDirectory(source, destination);
            DeleteDirectory(source);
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

    private static string CreateTempDir(string prefix)
    {
        var path = Path.Combine(Path.GetTempPath(), $"streamui-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteDirectory(string path)
    {
        if (!Directory.Exists(path)) return;
        try
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                var attrs = File.GetAttributes(file);
                if ((attrs & FileAttributes.ReadOnly) != 0) File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
            }
            Directory.Delete(path, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning(error.Message);
        }
    }
}
