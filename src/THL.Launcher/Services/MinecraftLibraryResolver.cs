using System.Text.Json;
using System.Text.RegularExpressions;

namespace THL.Launcher.Services;

public sealed record MinecraftDownload(string Url, string Target, string Sha1, long Size);
public sealed record MinecraftNativeArchive(string Path, IReadOnlyList<string> Excludes);
public sealed record MinecraftLibrarySelection(
    IReadOnlyList<MinecraftDownload> Downloads,
    IReadOnlyList<string> Classpath,
    IReadOnlyList<string> NativeArchives,
    IReadOnlyList<MinecraftNativeArchive> NativeEntries);

/// <summary>
/// 将官方版本 JSON 中的库清单翻译成当前 Windows x64 所需的文件。
/// 安装与启动都调用 Select，避免一处下载了库、另一处却使用不同的规则筛选。
/// 学习重点：静态纯函数、JSON 遍历、集合，以及用一份规则复用两个模块。
/// </summary>
public static class MinecraftLibraryResolver
{
    public static MinecraftLibrarySelection Select(JsonElement version, string dataRoot)
    {
        var downloads = new List<MinecraftDownload>();
        var classpath = new List<string>();
        var nativeArchives = new List<string>();
        var nativeEntries = new List<MinecraftNativeArchive>();
        if (!version.TryGetProperty("libraries", out var libraries))
            return new(downloads, classpath, nativeArchives, nativeEntries);

        foreach (var library in libraries.EnumerateArray())
        {
            if (!IsAllowed(library)) continue;
            var name = library.GetProperty("name").GetString() ?? "";
            // 新版清单把 Windows 的 x64、x86、ARM64 原生 JAR 都列成独立 artifact，
            // 而 rules 只写了 windows。这里按目标机器架构再筛一次，否则会混装不同 DLL。
            if (name.EndsWith(":natives-windows-x86", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(":natives-windows-arm64", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(":natives-windows-32", StringComparison.OrdinalIgnoreCase)) continue;
            if (TryGetDownload(library, "artifact", null, dataRoot, out var artifact))
            {
                downloads.Add(artifact);
                classpath.Add(artifact.Target);
                if (name.Contains(":natives-windows", StringComparison.OrdinalIgnoreCase))
                {
                    nativeArchives.Add(artifact.Target);
                    nativeEntries.Add(new(artifact.Target, GetExcludes(library)));
                }
            }

            if (!library.TryGetProperty("natives", out var natives) ||
                !natives.TryGetProperty("windows", out var nativeName)) continue;
            var classifier = (nativeName.GetString() ?? "").Replace("${arch}", "64");
            if (!TryGetDownload(library, "classifiers", classifier, dataRoot, out var native))
                throw new InvalidDataException($"库 {library.GetProperty("name").GetString()} 缺少 {classifier} 原生库。");
            downloads.Add(native);
            nativeArchives.Add(native.Target);
            nativeEntries.Add(new(native.Target, GetExcludes(library)));
        }
        return new(downloads, classpath, nativeArchives, nativeEntries);
    }

    /// <summary>
    /// 官方 rules 按顺序覆盖：没有 rules 默认允许；存在 rules 则只有匹配的 allow 才允许。
    /// 启动参数也有同样的规则格式，所以 LaunchService 可以复用此方法。
    /// </summary>
    public static bool IsAllowed(JsonElement item)
    {
        if (!item.TryGetProperty("rules", out var rules)) return true;
        var allowed = false;
        foreach (var rule in rules.EnumerateArray())
        {
            if (!Matches(rule)) continue;
            allowed = rule.GetProperty("action").GetString() == "allow";
        }
        return allowed;
    }

    private static bool Matches(JsonElement rule)
    {
        if (rule.TryGetProperty("os", out var os))
        {
            if (os.TryGetProperty("name", out var name) && name.GetString() != "windows") return false;
            if (os.TryGetProperty("arch", out var arch))
            {
                var required = arch.GetString();
                if (required is not ("x64" or "amd64" or "64")) return false;
            }
            if (os.TryGetProperty("version", out var version))
            {
                try
                {
                    if (!Regex.IsMatch(Environment.OSVersion.Version.ToString(), version.GetString() ?? "")) return false;
                }
                catch (ArgumentException) { return false; }
            }
        }
        // THL 未开启演示版、快速游玩等可选 feature；所需值为 false 的规则仍应匹配。
        if (rule.TryGetProperty("features", out var features) &&
            features.EnumerateObject().Any(f => f.Value.ValueKind != JsonValueKind.False)) return false;
        return true;
    }

    private static IReadOnlyList<string> GetExcludes(JsonElement library) =>
        library.TryGetProperty("extract", out var extract) &&
        extract.TryGetProperty("exclude", out var excluded)
            ? excluded.EnumerateArray().Select(e => e.GetString() ?? "").ToArray()
            : ["META-INF/"];

    private static bool TryGetDownload(JsonElement library, string key, string? classifier,
        string dataRoot, out MinecraftDownload result)
    {
        result = null!;
        JsonElement entry = default;
        if (library.TryGetProperty("downloads", out var all))
        {
            // 某些旧版库只有 classifiers（原生 JAR），没有普通 artifact。
            // 这时官方清单已经完整描述了该库，不应臆造一个 Maven 普通 JAR。
            if (!all.TryGetProperty(key, out var group)) return false;
            if (classifier is null) entry = group;
            else if (!group.TryGetProperty(classifier, out entry)) return false;
        }
        else if (classifier is not null) return false;

        if (entry.ValueKind == JsonValueKind.Undefined)
        {
            // 极少数旧清单只给 Maven 坐标；仍按官方仓库的路径规则解析。
            var parts = (library.GetProperty("name").GetString() ?? "").Split(':');
            if (parts.Length < 3) return false;
            var path = parts[0].Replace('.', '/') + "/" + parts[1] + "/" + parts[2] + "/" + parts[1] + "-" + parts[2] + ".jar";
            var root = library.TryGetProperty("url", out var custom) ? custom.GetString() : null;
            result = new MinecraftDownload((root ?? "https://libraries.minecraft.net/").TrimEnd('/') + "/" + path,
                SafeTarget(Path.Combine(dataRoot, "libraries"), path), "", 0);
            return true;
        }

        var relative = entry.GetProperty("path").GetString() ?? throw new InvalidDataException("库文件缺少 path。");
        result = new MinecraftDownload(entry.GetProperty("url").GetString() ?? throw new InvalidDataException("库文件缺少 URL。"),
            SafeTarget(Path.Combine(dataRoot, "libraries"), relative),
            entry.TryGetProperty("sha1", out var hash) ? hash.GetString() ?? "" : "",
            entry.TryGetProperty("size", out var size) ? size.GetInt64() : 0);
        return true;
    }

    // 防止元数据中的相对路径逃出 data/libraries；原生库解压也使用类似检查。
    public static string SafeTarget(string root, string relative)
    {
        var fullRoot = Path.GetFullPath(root);
        var target = Path.GetFullPath(Path.Combine(fullRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!target.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("下载路径超出游戏目录。");
        return target;
    }
}
