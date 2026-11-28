using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace THL.Launcher.Services;

public record FabricLoaderVersion(string Version, bool Stable);
public record FabricInstallResult(Guid InstanceId, string GameVersion, string LoaderVersion,
    int Libraries, string MainClass);

/// <summary>
/// 只处理 Fabric Loader 的官方 profile 与 Maven 库，不承担 Mojang 原版安装。
/// 原版由 DownloadService 完成，实例字段由 AppStore 保存，LaunchService 读取 profile。
/// 学习重点：HTTP/JSON、Maven 坐标到路径的映射、SHA1 文件流和原子写入。
/// </summary>
public sealed class FabricService(IHttpClientFactory clients, AppStore store,
    GamePaths paths)
{
    private const string Meta = "https://meta.fabricmc.net/v2/versions/loader/";
    private const string Maven = "https://maven.fabricmc.net/";
    private readonly string _dataRoot = paths.Root;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<IReadOnlyList<FabricLoaderVersion>> ListAsync(Guid instanceId, CancellationToken ct)
    {
        var instance = ReadyInstance(instanceId);
        // Fabric Meta 对一些历史原版返回 400/404，表示没有加载器目录。
        // 页面应呈现“无兼容版本”，而不是把它误报成网络故障。
        JsonDocument json;
        try { json = await GetJsonAsync(Meta + Uri.EscapeDataString(instance.Version), ct); }
        catch (HttpRequestException ex) when (ex.StatusCode is
            HttpStatusCode.BadRequest or HttpStatusCode.NotFound) { return []; }
        using (json)
        return json.RootElement.EnumerateArray().Select(item =>
        {
            var loader = item.GetProperty("loader");
            return new FabricLoaderVersion(loader.GetProperty("version").GetString()!,
                loader.GetProperty("stable").GetBoolean());
        }).ToArray();
    }

    public async Task<FabricInstallResult> InstallAsync(Guid instanceId, string? requestedVersion,
        CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var instance = ReadyInstance(instanceId);
            if (instance.LoaderKind is not (null or "fabric"))
                throw new InvalidOperationException("此实例已有其他模组加载器。");
            var choices = await ListAsync(instanceId, ct);
            var selected = string.IsNullOrWhiteSpace(requestedVersion)
                ? choices.FirstOrDefault(x => x.Stable)
                : choices.FirstOrDefault(x => x.Version == requestedVersion);
            if (selected is null)
                throw new ArgumentException("Fabric Meta 未提供适配这个游戏版本的加载器。");
            var profileUrl = Meta + Uri.EscapeDataString(instance.Version) + "/" +
                Uri.EscapeDataString(selected.Version) + "/profile/json";
            using var profile = await GetJsonAsync(profileUrl, ct);
            var root = profile.RootElement;
            if (root.GetProperty("inheritsFrom").GetString() != instance.Version ||
                root.GetProperty("id").GetString() !=
                    $"fabric-loader-{selected.Version}-{instance.Version}")
                throw new InvalidDataException("Fabric profile 与游戏实例版本不一致。");
            var mainClass = root.GetProperty("mainClass").GetString() ?? "";
            if (mainClass is not ("net.fabricmc.loader.impl.launch.knot.KnotClient" or
                "net.fabricmc.loader.launch.knot.KnotClient"))
                throw new NotSupportedException("此 Fabric profile 使用尚未支持的客户端入口类。");
            var libraries = root.GetProperty("libraries").EnumerateArray().ToArray();
            foreach (var library in libraries)
            {
                ct.ThrowIfCancellationRequested();
                await EnsureLibraryAsync(library, ct);
            }
            // 另存标准 versions/<profile-id>/<profile-id>.json；其他启动器能从
            // E:\\.minecraft/versions 发现这份继承原版的 Fabric 描述。
            // 已有同名文件只读校验，不覆盖其他启动器安装的版本。
            var profileId = root.GetProperty("id").GetString()!;
            var sharedRoot = paths.VersionRoot(profileId);
            paths.EnsureWritableParent(Path.Combine(sharedRoot, profileId + ".json"));
            Directory.CreateDirectory(sharedRoot);
            var sharedPath = Path.Combine(sharedRoot, profileId + ".json");
            if (File.Exists(sharedPath))
            {
                using var existing = JsonDocument.Parse(await File.ReadAllTextAsync(sharedPath, ct));
                if (existing.RootElement.GetProperty("id").GetString() != profileId ||
                    existing.RootElement.GetProperty("inheritsFrom").GetString() != instance.Version ||
                    existing.RootElement.GetProperty("mainClass").GetString() != mainClass)
                    throw new InvalidDataException("共享游戏目录已有不同的同名 Fabric profile，未覆盖。");
            }
            else
            {
                var sharedTemp = sharedPath + ".thl.part";
                await File.WriteAllTextAsync(sharedTemp, root.GetRawText(), ct);
                File.Move(sharedTemp, sharedPath, overwrite: false);
            }
            var gameDir = paths.InstanceRoot(instance.Id);
            paths.EnsureWritableParent(paths.FabricProfilePath(instance.Id));
            Directory.CreateDirectory(gameDir);
            var target = paths.FabricProfilePath(instance.Id);
            var temp = target + ".part";
            await File.WriteAllTextAsync(temp, root.GetRawText(), ct);
            File.Move(temp, target, overwrite: true);
            // 所有依赖校验通过且 profile 落盘后才标记为 Fabric，避免半安装实例被启动。
            store.UpdateInstanceLoader(instance.Id, "fabric", selected.Version);
            return new(instance.Id, instance.Version, selected.Version, libraries.Length, mainClass);
        }
        finally { _gate.Release(); }
    }

    private GameInstance ReadyInstance(Guid id) =>
        store.Read().Instances.FirstOrDefault(x => x.Id == id && x.State == "已安装")
        ?? throw new ArgumentException("请先完整安装原版游戏实例，再安装 Fabric。");

    private async Task<JsonDocument> GetJsonAsync(string url, CancellationToken ct)
    {
        using var response = await clients.CreateClient("upstream").GetAsync(url, ct);
        response.EnsureSuccessStatusCode();
        return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct),
            cancellationToken: ct);
    }

    public string LibraryPath(JsonElement library)
    {
        var name = library.GetProperty("name").GetString() ?? "";
        var parts = name.Split(':');
        if (parts.Length != 3 ||
            !Regex.IsMatch(parts[0], "^[A-Za-z0-9_.-]+$") ||
            !Regex.IsMatch(parts[1], "^[A-Za-z0-9_.-]+$") ||
            !Regex.IsMatch(parts[2], "^[A-Za-z0-9_.+\\-]+$"))
            throw new InvalidDataException("Fabric Maven 坐标无效：" + name);
        var relative = parts[0].Replace('.', '/') + "/" + parts[1] + "/" + parts[2] +
            "/" + parts[1] + "-" + parts[2] + ".jar";
        return MinecraftLibraryResolver.SafeTarget(Path.Combine(_dataRoot, "libraries"), relative);
    }

    private async Task EnsureLibraryAsync(JsonElement library, CancellationToken ct)
    {
        var target = LibraryPath(library);
        var relative = Path.GetRelativePath(Path.Combine(_dataRoot, "libraries"), target)
            .Replace(Path.DirectorySeparatorChar, '/');
        var root = library.GetProperty("url").GetString();
        if (root != Maven) throw new InvalidDataException("Fabric 库来源不是官方 Maven。");
        var url = Maven + relative;
        var hash = library.TryGetProperty("sha1", out var sha) ? sha.GetString() : null;
        if (string.IsNullOrWhiteSpace(hash))
            hash = (await clients.CreateClient("upstream").GetStringAsync(url + ".sha1", ct))
                .Trim().Split(' ', '\t', '\r', '\n')[0];
        if (hash.Length != 40 || !hash.All(Uri.IsHexDigit))
            throw new InvalidDataException("Fabric 库缺少有效 SHA1：" + relative);
        var expectedSize = library.TryGetProperty("size", out var size) ? size.GetInt64() : 0;
        if (await IsVerifiedAsync(target, hash, expectedSize, ct)) return;
        if (File.Exists(target))
            throw new InvalidDataException("共享游戏目录已有不同 SHA1 的 Fabric 库，未覆盖：" + target);
        paths.EnsureWritableParent(target);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temp = target + ".fabric.part";
        try
        {
            using var response = await clients.CreateClient("upstream").GetAsync(url,
                HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            if (response.RequestMessage?.RequestUri is not Uri final ||
                final.Scheme != "https" ||
                !final.Host.Equals("maven.fabricmc.net", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Fabric 库下载被重定向到非官方地址。");
            await using (var input = await response.Content.ReadAsStreamAsync(ct))
            await using (var output = File.Create(temp))
                await DownloadStream.CopyWithIdleTimeoutAsync(input, output, ct);
            if (!await IsVerifiedAsync(temp, hash, expectedSize, ct))
                throw new InvalidDataException("Fabric 库 SHA1 或大小校验失败：" + relative);
            File.Move(temp, target, overwrite: false);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private static async Task<bool> IsVerifiedAsync(string path, string expectedHash,
        long expectedSize, CancellationToken ct)
    {
        if (!File.Exists(path)) return false;
        await using var input = File.OpenRead(path);
        if (expectedSize > 0 && input.Length != expectedSize) return false;
        return Convert.ToHexString(await SHA1.HashDataAsync(input, ct))
            .Equals(expectedHash, StringComparison.OrdinalIgnoreCase);
    }
}
