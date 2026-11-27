using System.Text.RegularExpressions;

namespace StreamUI;

public enum PackageKind { Preset, Plugin, Pack }

public record ParsedPackageName(string Author, string Name, PackageKind Kind)
{
    public string Id => $"{Author}.{Name}";
}

public record PackEntry(string Kind, string File, string Id, string Name, string Version, string Sha256, bool SelectedByDefault = true);

public record PackManifest(int FormatVersion, string Id, string Author, string Name, string Version, string Description = "", string License = "", PackEntry[]? Entries = null);

public static class PackageSpec
{
    public static readonly HashSet<string> ForbiddenPresetExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".dll", ".exe", ".ps1", ".psm1", ".psd1", ".ps1xml", ".bat", ".cmd",
        ".vbs", ".vbe", ".jse", ".com", ".msi", ".msp", ".msix", ".appx",
        ".scr", ".pif", ".lnk", ".url", ".reg", ".hta", ".wsf", ".wsh",
        ".msc", ".scf", ".inf", ".cab", ".jar", ".sys", ".ocx", ".cpl",
        ".node", ".so", ".dylib"
    };

    public static bool TryParsePackageFileName(string fileName, out ParsedPackageName? parsed)
    {
        parsed = null;
        if (string.IsNullOrEmpty(fileName) || fileName.Contains('/') || fileName.Contains('\\')) return false;

        PackageKind kind;
        string stem;
        if (fileName.EndsWith(".suipreset", StringComparison.Ordinal)) { kind = PackageKind.Preset; stem = fileName[..^".suipreset".Length]; }
        else if (fileName.EndsWith(".suiplugin", StringComparison.Ordinal)) { kind = PackageKind.Plugin; stem = fileName[..^".suiplugin".Length]; }
        else if (fileName.EndsWith(".suipack", StringComparison.Ordinal)) { kind = PackageKind.Pack; stem = fileName[..^".suipack".Length]; }
        else return false;

        var dot = stem.IndexOf('.');
        if (dot <= 0 || dot == stem.Length - 1 || stem.IndexOf('.', dot + 1) >= 0) return false;
        var author = stem[..dot];
        var name = stem[(dot + 1)..];
        if (!HostSettings.IsSlug(author) || !HostSettings.IsSlug(name)) return false;

        parsed = new ParsedPackageName(author, name, kind);
        return true;
    }

    public static string ShortId(string id)
    {
        var dot = id.IndexOf('.');
        return dot >= 0 ? id[(dot + 1)..] : id;
    }

    public static bool MatchesDirectoryName(string folderName, string id, string author) =>
        string.Equals(folderName, id, StringComparison.Ordinal)
        || (!string.IsNullOrEmpty(author) && string.Equals(id, $"{author}.{folderName}", StringComparison.Ordinal));

    public static bool IsSha256(string? value) => value is not null && Regex.IsMatch(value, @"\A[0-9a-fA-F]{64}\z");

    public static bool IsSafePackageUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))) return false;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) return false;
        var allowedScheme = uri.Scheme == "https" || (uri.Scheme == "http" && uri.Host is "127.0.0.1" or "localhost");
        return allowedScheme && uri.Host.Length > 0 && uri.AbsolutePath.Length > 1 && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0;
    }

    public static bool IsForbiddenPresetPath(string relativePath)
    {
        var extension = Path.GetExtension(relativePath);
        return !string.IsNullOrEmpty(extension) && ForbiddenPresetExtensions.Contains(extension);
    }

    public static void ValidateAuthorAndId(string? id, string? author, bool requireAuthor = false)
    {
        if (string.IsNullOrEmpty(id)) throw new ArgumentException("清单缺少 id 字段。");
        if ((requireAuthor || id.Contains('.')) && string.IsNullOrEmpty(author)) throw new ArgumentException("清单缺少 author 字段。");
        if (!string.IsNullOrEmpty(author))
        {
            if (!HostSettings.IsSlug(author)) throw new ArgumentException("author 必须为小写字母、数字和短横线组成的标识。");
            if (id.Contains('.') && !id.StartsWith(author + ".", StringComparison.Ordinal))
                throw new ArgumentException($"清单 id（{id}）必须以 {author}. 开头。");
        }
        if (requireAuthor && !HostSettings.IsPackageId(id)) throw new ArgumentException("发行包清单的 id 必须为 <author>.<name> 格式。");
    }

    public static PackManifest ValidatePackManifest(PackManifest manifest, ParsedPackageName? expected = null)
    {
        if (manifest.FormatVersion != 1) throw new ArgumentException("组合包格式版本不受支持。");
        if (manifest.Id is null || manifest.Author is null || manifest.License is null || manifest.Description is null
            || manifest.Version is null || manifest.License.Length > 100)
            throw new ArgumentException("组合包清单元数据无效。");
        ValidateAuthorAndId(manifest.Id, manifest.Author, requireAuthor: true);
        if (expected is not null && (manifest.Id != expected.Id || manifest.Author != expected.Author))
            throw new ArgumentException($"组合包文件名与清单标识不匹配（期望 {expected.Id}）。");
        if (string.IsNullOrWhiteSpace(manifest.Name) || !Version.TryParse(manifest.Version, out _))
            throw new ArgumentException("组合包名称或版本号无效。");
        if (manifest.Entries is null || manifest.Entries.Length is < 1 or > 32)
            throw new ArgumentException("组合包必须包含 1 到 32 个子包条目。");

        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenEntries = new HashSet<(string Kind, string Id)>();
        foreach (var entry in manifest.Entries)
        {
            if (entry is null || entry.Kind is not ("plugin" or "preset") || entry.Id is null || entry.File is null || entry.Version is null
                || string.IsNullOrWhiteSpace(entry.Name) || !Version.TryParse(entry.Version, out _) || !IsSha256(entry.Sha256)
                || !TryParsePackageFileName(entry.File, out var parsed) || parsed is null)
                throw new ArgumentException("组合包条目无效。");
            var expectedKind = entry.Kind == "plugin" ? PackageKind.Plugin : PackageKind.Preset;
            if (parsed.Kind != expectedKind || parsed.Id != entry.Id)
                throw new ArgumentException($"组合包条目 {entry.File} 与声明的类型或 ID 不一致。");
            if (!seenFiles.Add(entry.File) || !seenEntries.Add((entry.Kind, entry.Id)))
                throw new ArgumentException($"组合包包含重复条目：{entry.File}。");
        }
        return manifest;
    }
}
