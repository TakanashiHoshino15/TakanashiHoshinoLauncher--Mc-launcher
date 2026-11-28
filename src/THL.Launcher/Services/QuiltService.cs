using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace THL.Launcher.Services;

public sealed record QuiltLoaderVersion(string Version, bool Stable);
public sealed record QuiltInstallResult(Guid InstanceId, string GameVersion,
    string LoaderVersion, int Libraries, string MainClass);

/// <summary>
/// 使用 Quilt 官方 Meta profile 安装加载器，而不猜测下载地址或启动参数。
/// 原版由 DownloadService 安装；本类只保存 Quilt 库和 profile；LaunchService
/// 负责把 profile 叠加到原版启动计划。学习重点：JSON、异步下载、SHA1 和原子写入。
/// </summary>
public sealed class QuiltService(IHttpClientFactory clients, AppStore store, GamePaths paths)
{
    private const string Meta = "https://meta.quiltmc.org/v3/versions/loader/";
    private const string QuiltMaven = "https://maven.quiltmc.org/repository/release/";
    private const string FabricMaven = "https://maven.fabricmc.net/";
    private readonly SemaphoreSlim _installGate = new(1, 1);

    public async Task<IReadOnlyList<QuiltLoaderVersion>> ListAsync(string gameVersion,
        CancellationToken ct)
    {
        CheckVersionId(gameVersion);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        JsonDocument response;
        try { response = await GetJsonAsync(Meta + Uri.EscapeDataString(gameVersion), timeout.Token); }
        // Meta 对没有映射的游戏版本返回 400 或 404；界面显示无可选版本。
        catch (HttpRequestException ex) when (ex.StatusCode is
            HttpStatusCode.BadRequest or HttpStatusCode.NotFound) { return []; }
        using (response)
        {
            return response.RootElement.EnumerateArray().Select(item =>
            {
                var version = item.GetProperty("loader").GetProperty("version").GetString() ?? "";
                return new QuiltLoaderVersion(version, !version.Contains('-', StringComparison.Ordinal));
            }).Where(item => item.Version.Length > 0)
                // Quilt Meta 的游戏专用数组未按新旧排序；稳定版优先，数值版本降序。
                .OrderByDescending(item => item.Stable)
                .ThenByDescending(item => ParseVersion(item.Version)).ToArray();
        }
    }

    public async Task<QuiltInstallResult> InstallAsync(Guid instanceId, string? requestedVersion,
        CancellationToken ct)
    {
        await _installGate.WaitAsync(ct);
        try
        {
            var instance = store.Read().Instances.FirstOrDefault(item =>
                item.Id == instanceId && item.State == "已安装")
                ?? throw new ArgumentException("请先完整安装原版游戏实例，再安装 Quilt。");
            if (instance.LoaderKind is not (null or "quilt"))
                throw new InvalidOperationException("此实例已有其他模组加载器。");
            var choices = await ListAsync(instance.Version, ct);
            var selected = string.IsNullOrWhiteSpace(requestedVersion)
                ? choices.FirstOrDefault(item => item.Stable)
                : choices.FirstOrDefault(item => item.Version == requestedVersion);
            if (selected is null)
                throw new ArgumentException("Quilt Meta 未提供适配此游戏版本的加载器。");

            var url = Meta + Uri.EscapeDataString(instance.Version) + "/" +
                Uri.EscapeDataString(selected.Version) + "/profile/json";
            using var document = await GetJsonAsync(url, ct);
            var profile = document.RootElement;
            var profileId = $"quilt-loader-{selected.Version}-{instance.Version}";
            if (profile.GetProperty("inheritsFrom").GetString() != instance.Version ||
                profile.GetProperty("id").GetString() != profileId)
                throw new InvalidDataException("Quilt profile 与游戏版本或加载器版本不一致。");
            var mainClass = profile.GetProperty("mainClass").GetString() ?? "";
            if (mainClass != "org.quiltmc.loader.impl.launch.knot.KnotClient")
                throw new NotSupportedException("此 Quilt profile 使用尚未支持的客户端入口类。");
            if (!profile.TryGetProperty("arguments", out var arguments) ||
                !arguments.TryGetProperty("jvm", out _) ||
                !arguments.TryGetProperty("game", out _))
                throw new InvalidDataException("Quilt profile 缺少启动参数。");

            var json = profile.GetRawText();
            var sharedProfile = Path.Combine(paths.VersionRoot(profileId), profileId + ".json");
            await CheckProfileConflictAsync(sharedProfile, json, ct);
            var libraries = profile.GetProperty("libraries").EnumerateArray().ToArray();
            if (libraries.Length == 0) throw new InvalidDataException("Quilt profile 缺少库清单。");
            foreach (var library in libraries)
            {
                ct.ThrowIfCancellationRequested();
                await EnsureLibraryAsync(library, ct);
            }

            var internalProfile = Path.Combine(paths.InstanceRoot(instanceId), "quilt-profile.json");
            await SaveProfileAsync(internalProfile, json, ct);
            await SaveProfileAsync(sharedProfile, json, ct);
            // 直到所有库与两份 profile 都核对成功，才把实例改为 Quilt。
            store.UpdateInstanceLoader(instanceId, "quilt", selected.Version);
            return new(instanceId, instance.Version, selected.Version, libraries.Length, mainClass);
        }
        finally { _installGate.Release(); }
    }

    /// <summary>LaunchService 用相同的 Maven 坐标规则生成 classpath 路径。</summary>
    public string LibraryPath(JsonElement library)
    {
        var coordinate = library.GetProperty("name").GetString() ?? "";
        var parts = coordinate.Split(':');
        if (parts.Length != 3 || parts.Any(part => part.Contains("..", StringComparison.Ordinal)) ||
            !Regex.IsMatch(parts[0], "^[A-Za-z0-9_]+(\\.[A-Za-z0-9_]+)*$") ||
            !Regex.IsMatch(parts[1], "^[A-Za-z0-9_.-]+$") ||
            !Regex.IsMatch(parts[2], "^[A-Za-z0-9_.+\\-]+$"))
            throw new InvalidDataException("Quilt Maven 坐标无效：" + coordinate);
        var relative = parts[0].Replace('.', '/') + "/" + parts[1] + "/" + parts[2] +
            "/" + parts[1] + "-" + parts[2] + ".jar";
        return MinecraftLibraryResolver.SafeTarget(paths.LibrariesRoot, relative);
    }

    private async Task EnsureLibraryAsync(JsonElement library, CancellationToken ct)
    {
        var target = LibraryPath(library);
        var relative = Path.GetRelativePath(paths.LibrariesRoot, target)
            .Replace(Path.DirectorySeparatorChar, '/');
        var baseUrl = library.GetProperty("url").GetString();
        if (baseUrl is not (QuiltMaven or FabricMaven))
            throw new InvalidDataException("Quilt 库来源不是官方 Maven。");
        var url = baseUrl + relative;
        var expected = (await ReadTextAsync(url + ".sha1", baseUrl, ct))
            .Trim().Split(' ', '\t', '\r', '\n')[0];
        if (expected.Length != 40 || !expected.All(Uri.IsHexDigit))
            throw new InvalidDataException("Quilt 库缺少有效 SHA1：" + relative);

        if (File.Exists(target))
        {
            // 共用 .minecraft 时，已有文件可能属于其他启动器；不覆写不同哈希。
            if (!await MatchesSha1Async(target, expected, ct))
                throw new InvalidDataException("共享库与 Quilt 官方 SHA1 不一致：" + target);
            return;
        }
        paths.EnsureWritableParent(target);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temp = target + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            using var response = await GetOfficialAsync(url, baseUrl, ct);
            await using (var input = await response.Content.ReadAsStreamAsync(ct))
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 65536, FileOptions.Asynchronous))
                await DownloadStream.CopyWithIdleTimeoutAsync(input, output, ct);
            if (!await MatchesSha1Async(temp, expected, ct))
                throw new InvalidDataException("Quilt 库 SHA1 校验失败：" + relative);
            File.Move(temp, target, overwrite: false);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private async Task<JsonDocument> GetJsonAsync(string url, CancellationToken ct)
    {
        using var response = await clients.CreateClient("upstream").GetAsync(url, ct);
        response.EnsureSuccessStatusCode();
        return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct),
            cancellationToken: ct);
    }

    private async Task<string> ReadTextAsync(string url, string baseUrl, CancellationToken ct)
    {
        using var response = await GetOfficialAsync(url, baseUrl, ct);
        return await response.Content.ReadAsStringAsync(ct);
    }

    private async Task<HttpResponseMessage> GetOfficialAsync(string url, string baseUrl,
        CancellationToken ct)
    {
        var response = await clients.CreateClient("upstream").GetAsync(url,
            HttpCompletionOption.ResponseHeadersRead, ct);
        try
        {
            response.EnsureSuccessStatusCode();
            if (response.RequestMessage?.RequestUri is not Uri final ||
                final.Scheme != "https" ||
                !final.Host.Equals(new Uri(baseUrl).Host, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Quilt 库下载被重定向到非官方地址。");
            return response;
        }
        catch { response.Dispose(); throw; }
    }

    private static async Task<bool> MatchesSha1Async(string path, string hash, CancellationToken ct)
    {
        await using var file = File.OpenRead(path);
        return Convert.ToHexString(await SHA1.HashDataAsync(file, ct))
            .Equals(hash, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task CheckProfileConflictAsync(string path, string json,
        CancellationToken ct)
    {
        if (!File.Exists(path)) return;
        var existing = await File.ReadAllTextAsync(path, ct);
        try
        {
            if (Normalize(existing) != Normalize(json))
                throw new InvalidDataException("共享 .minecraft 中已有不同内容的 Quilt profile：" + path);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("共享 .minecraft 中已有损坏的 Quilt profile：" + path, ex);
        }
    }

    private async Task SaveProfileAsync(string path, string json, CancellationToken ct)
    {
        if (File.Exists(path))
        {
            await CheckProfileConflictAsync(path, json, ct);
            return;
        }
        paths.EnsureWritableParent(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            await File.WriteAllTextAsync(temp, json, ct);
            File.Move(temp, path, overwrite: false);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private static string Normalize(string json)
    {
        using var parsed = JsonDocument.Parse(json);
        return JsonSerializer.Serialize(parsed.RootElement);
    }

    private static Version ParseVersion(string version) =>
        Version.TryParse(version.Split('-')[0], out var parsed) ? parsed : new Version(0, 0);

    private static void CheckVersionId(string version)
    {
        // 官方清单里确有 "1.14.2 Pre-Release 4" 等带空格的 ID。
        // 只排除路径危险字符；URL 仍由 EscapeDataString 编码。
        if (string.IsNullOrWhiteSpace(version) || version.Length > 100 ||
            version is "." or ".." || version.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            version.Contains('/') || version.Contains('\\'))
            throw new ArgumentException("游戏版本 ID 无效。");
    }
}
