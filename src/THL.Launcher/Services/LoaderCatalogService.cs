using System.Net;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace THL.Launcher.Services;

public sealed record LoaderCatalogVersion(string Version, bool Stable);
public sealed record LoaderCatalogEntry(string Kind, string Name, bool Installable,
    string? Reason, IReadOnlyList<LoaderCatalogVersion> Versions);

/// <summary>
/// 按一个 Minecraft 版本查询四种加载器的官方目录。这里只给出真实可用的
/// 发布版；Installable 表示 THL 的安装与启动链路是否已经接通，而非项目存在与否。
/// Program.cs 的版本安装页面读取此服务；学习重点：并发 HTTP、XML/JSON 与
/// 把外部“有版本”和本程序“能安装”分成两个状态。
/// </summary>
public sealed class LoaderCatalogService(IHttpClientFactory clients, QuiltService quilt)
{
    private const string FabricMeta = "https://meta.fabricmc.net/v2/versions/loader/";
    private const string ForgeMetadata =
        "https://maven.minecraftforge.net/net/minecraftforge/forge/maven-metadata.xml";
    private const string NeoForgeMetadata =
        "https://maven.neoforged.net/releases/net/neoforged/neoforge/maven-metadata.xml";
    private const string NeoForgeOldMetadata =
        "https://maven.neoforged.net/releases/net/neoforged/forge/maven-metadata.xml";

    public async Task<IReadOnlyList<LoaderCatalogEntry>> ListAsync(string gameVersion,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(gameVersion) || gameVersion.Length > 100 ||
            gameVersion is "." or ".." ||
            gameVersion.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            gameVersion.Contains('/') || gameVersion.Contains('\\'))
            throw new ArgumentException("游戏版本 ID 无效。");
        // 四个来源互不依赖，一个官方站点不可用时其余选项仍可展示。
        var fabricTask = ReadFabricAsync(gameVersion, ct);
        var quiltTask = ReadQuiltAsync(gameVersion, ct);
        var forgeTask = ReadForgeAsync(gameVersion, ct);
        var neoTask = ReadNeoForgeAsync(gameVersion, ct);
        await Task.WhenAll(fabricTask, quiltTask, forgeTask, neoTask);
        return
        [
            new("vanilla", "原版", true, null,
                [new LoaderCatalogVersion(gameVersion, true)]),
            await fabricTask,
            await forgeTask,
            await neoTask,
            await quiltTask
        ];
    }

    private async Task<LoaderCatalogEntry> ReadFabricAsync(string version, CancellationToken ct)
    {
        try
        {
            using var response = await GetJsonAsync(FabricMeta + Uri.EscapeDataString(version), ct);
            var versions = response.RootElement.EnumerateArray().Select(item =>
            {
                var loader = item.GetProperty("loader");
                return new LoaderCatalogVersion(loader.GetProperty("version").GetString() ?? "",
                    loader.GetProperty("stable").GetBoolean());
            }).Where(item => item.Version.Length > 0)
                .OrderByDescending(item => item.Stable)
                .ThenByDescending(item => ParseVersion(item.Version)).ToArray();
            return new("fabric", "Fabric", versions.Length > 0,
                versions.Length > 0 ? null : "Fabric 官方目录没有此游戏版本的加载器。", versions);
        }
        catch (HttpRequestException ex) when (ex.StatusCode is
            HttpStatusCode.BadRequest or HttpStatusCode.NotFound)
        {
            return new("fabric", "Fabric", false, "Fabric 官方目录没有此游戏版本的加载器。", []);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
        {
            return new("fabric", "Fabric", false, "Fabric 官方目录暂不可用。", []);
        }
    }

    private async Task<LoaderCatalogEntry> ReadQuiltAsync(string version, CancellationToken ct)
    {
        try
        {
            var versions = (await quilt.ListAsync(version, ct))
                .Select(item => new LoaderCatalogVersion(item.Version, item.Stable)).ToArray();
            return new("quilt", "Quilt", versions.Length > 0,
                versions.Length > 0 ? null : "Quilt 官方目录没有此游戏版本的加载器。", versions);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
        {
            return new("quilt", "Quilt", false, "Quilt 官方目录暂不可用。", []);
        }
    }

    private async Task<LoaderCatalogEntry> ReadForgeAsync(string version, CancellationToken ct)
    {
        try
        {
            var all = await GetMavenVersionsAsync(ForgeMetadata, ct);
            var prefix = version + "-";
            var selected = all.Where(item => item.StartsWith(prefix, StringComparison.Ordinal))
                .Select(item => item[prefix.Length..])
                .Select(item => new LoaderCatalogVersion(item, IsStable(item)))
                .OrderByDescending(item => item.Stable)
                .ThenByDescending(item => ParseVersion(item.Version)).ToArray();
            // 旧版 Forge 安装器使用不同的 profile/补丁格式，目前只开放已接通的
            // 现代格式。目录仍可查看旧版，避免把“有发布版”误写成“可安装”。
            var supported = ParseVersion(version) >= new Version(1, 17);
            return new("forge", "Forge", selected.Length > 0 && supported,
                selected.Length == 0 ? "Forge 官方目录没有此游戏版本的加载器。" :
                supported ? null : "此旧版 Forge 安装格式尚未接入 THL。", selected);
        }
        catch (Exception ex) when (ex is HttpRequestException or XmlException or TaskCanceledException)
        {
            return new("forge", "Forge", false, "Forge 官方目录暂不可用。", []);
        }
    }

    private async Task<LoaderCatalogEntry> ReadNeoForgeAsync(string version, CancellationToken ct)
    {
        try
        {
            string[] selected;
            if (version == "1.20.1")
            {
                var old = await GetMavenVersionsAsync(NeoForgeOldMetadata, ct);
                selected = old.Where(item => item.StartsWith("1.20.1-", StringComparison.Ordinal))
                    .Select(item => item["1.20.1-".Length..]).ToArray();
            }
            else
            {
                var prefix = NeoForgePrefix(version);
                var all = await GetMavenVersionsAsync(NeoForgeMetadata, ct);
                selected = prefix is null ? [] : all.Where(item =>
                    item.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
            }
            var releases = selected.Select(item => new LoaderCatalogVersion(item, IsStable(item)))
                .OrderByDescending(item => item.Stable)
                .ThenByDescending(item => ParseVersion(item.Version)).ToArray();
            return new("neoforge", "NeoForge", releases.Length > 0,
                releases.Length == 0 ? "NeoForge 官方目录没有此游戏版本的加载器。" : null,
                releases);
        }
        catch (Exception ex) when (ex is HttpRequestException or XmlException or TaskCanceledException)
        {
            return new("neoforge", "NeoForge", false, "NeoForge 官方目录暂不可用。", []);
        }
    }

    private async Task<JsonDocument> GetJsonAsync(string url, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        using var response = await clients.CreateClient("upstream").GetAsync(url, timeout.Token);
        response.EnsureSuccessStatusCode();
        return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(timeout.Token),
            cancellationToken: timeout.Token);
    }

    private async Task<string[]> GetMavenVersionsAsync(string url, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        using var response = await clients.CreateClient("upstream").GetAsync(url, timeout.Token);
        response.EnsureSuccessStatusCode();
        var xml = await response.Content.ReadAsStringAsync(timeout.Token);
        // XML 不执行外部实体，避免官方元数据发生异常时读取本机文件。
        using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null
        });
        var document = XDocument.Load(reader);
        return document.Descendants("versions").Elements("version")
            .Select(item => item.Value).ToArray();
    }

    private static string? NeoForgePrefix(string gameVersion)
    {
        var parts = gameVersion.Split('.');
        if (parts.Length is < 2 or > 3 || parts.Any(part => !int.TryParse(part, out _)))
            return null;
        if (parts[0] == "1")
            return parts[1] + "." + (parts.Length == 3 ? parts[2] : "0") + ".";
        // 新式 Minecraft 年度版本（例如 26.3）的 NeoForge 坐标使用 26.3.0.x。
        return gameVersion + (parts.Length == 2 ? ".0." : ".");
    }

    private static bool IsStable(string version) =>
        !version.Contains('-', StringComparison.Ordinal);

    private static Version ParseVersion(string version) =>
        Version.TryParse(version.Split('-')[0], out var parsed) ? parsed : new Version(0, 0);
}
