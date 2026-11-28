using System.Text.Json;

namespace THL.Launcher.Services;

public record ResourceItem(string Id, string Name, string Description, string IconUrl, int Downloads,
    string ProjectType, string Url);

// 搜索与下载职责分开：这个小服务只查项目目录，ResourceService 负责安装。
public sealed class ResourceSearchService(IHttpClientFactory clients)
{
    public async Task<IReadOnlyList<ResourceItem>> SearchAsync(string kind, string query, string? version, CancellationToken ct, string? loader = null)
    {
        var types = new HashSet<string> { "mod", "shader", "modpack", "resourcepack" };
        if (!types.Contains(kind)) throw new ArgumentException("不支持该资源类型。");
        // 学习提示：Uri.EscapeDataString 把用户输入安全编码进 URL；facets 是 Modrinth 的兼容过滤器。
        // 和前端的“资源中心”搜索框相连；学习 HTTP API、JSON、URL 编码。
        var facets = new List<string[]> { new[] { "project_type:" + kind } };
        if (!string.IsNullOrWhiteSpace(version)) facets.Add(new[] { "versions:" + version });
        if (!string.IsNullOrWhiteSpace(loader) && kind is "mod" or "shader" or "modpack")
            facets.Add(new[] { "categories:" + loader });
        var url = "https://api.modrinth.com/v2/search?limit=24&index=downloads&query="
            + Uri.EscapeDataString(query) + "&facets=" + Uri.EscapeDataString(JsonSerializer.Serialize(facets));
        using var response = await clients.CreateClient("upstream").GetAsync(url, ct);
        response.EnsureSuccessStatusCode();
        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        return json.RootElement.GetProperty("hits").EnumerateArray().Select(hit => new ResourceItem(
            hit.GetProperty("project_id").GetString()!, hit.GetProperty("title").GetString() ?? "",
            hit.GetProperty("description").GetString() ?? "",
            hit.TryGetProperty("icon_url", out var icon) ? icon.GetString() ?? "" : "",
            hit.GetProperty("downloads").GetInt32(), kind,
            "https://modrinth.com/" + kind + "/" + hit.GetProperty("slug").GetString())).ToArray();
    }
}
