using System.Text.Json;

namespace THL.Launcher.Services;

public record MinecraftVersion(string Id, string Type, DateTimeOffset ReleaseTime, string Url, string Sha1);

public sealed class VersionService(IHttpClientFactory clients)
{
    public const string ManifestUrl = "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json";
    private IReadOnlyList<MinecraftVersion>? _cache;
    private DateTimeOffset _updated;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public async Task<IReadOnlyList<MinecraftVersion>> ListAsync(CancellationToken ct)
    {
        if (_cache is not null && DateTimeOffset.UtcNow - _updated < TimeSpan.FromMinutes(15)) return _cache;
        await _lock.WaitAsync(ct);
        try
        {
            if (_cache is not null && DateTimeOffset.UtcNow - _updated < TimeSpan.FromMinutes(15)) return _cache;
            // 学习提示：HTTP + JSON 解析官方清单，而不是把游戏版本写死在代码里。
            // DownloadService 使用这里的 URL/SHA1 下载版本元数据；学习 async/await、HttpClient 和缓存。
            using var response = await clients.CreateClient("upstream").GetAsync(ManifestUrl, ct);
            response.EnsureSuccessStatusCode();
            using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            _cache = json.RootElement.GetProperty("versions").EnumerateArray()
                .Select(v => new MinecraftVersion(
                    v.GetProperty("id").GetString()!, v.GetProperty("type").GetString()!,
                    v.GetProperty("releaseTime").GetDateTimeOffset(), v.GetProperty("url").GetString()!,
                    v.GetProperty("sha1").GetString()!)).ToArray();
            _updated = DateTimeOffset.UtcNow;
            return _cache;
        }
        finally { _lock.Release(); }
    }
}
