using System.Security.Cryptography;
using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace THL.Launcher.Services;

public record ResourceVersionItem(string Id, string Name, string VersionNumber, string VersionType,
    DateTimeOffset PublishedAt, string[] Loaders, string[] GameVersions, string[] Files);
public record ResourceInstallResult(Guid InstanceId, string ProjectId, string VersionId, string Kind,
    string[] Files, string[] Dependencies, string Message);

/// <summary>
/// 把 Modrinth 上兼容的客户端资源放入一个已经安装好的游戏实例。
/// Program.cs 调用此类的公开方法；AppStore 提供实例版本与状态。
/// 学习顺序：HTTP 与 JSON、递归依赖图、文件流与哈希、SemaphoreSlim 并发控制。
/// </summary>
public sealed partial class ResourceService(IHttpClientFactory clients, AppStore store, GamePaths paths)
{
    private const string Api = "https://api.modrinth.com/v2";
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ResourceSearchService _search = new(clients);
    // 资源下载不自动追随重定向：每一跳都要重新检查是否仍在官方 CDN，避免越界请求。
    private static readonly HttpClient CdnClient = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromMinutes(15)
    };
    private readonly HttpClient? _testCdnClient;
    // 仅程序集内的隔离测试可提供受控 HTTP handler；ASP.NET DI 使用上面的公开构造函数。
    // 生产请求始终使用禁止自动重定向的 CdnClient，网页也不能指定下载客户端。
    internal ResourceService(IHttpClientFactory factory, AppStore appStore, GamePaths gamePaths,
        HttpClient testCdnClient) : this(factory, appStore, gamePaths) => _testCdnClient = testCdnClient;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

    public Task<IReadOnlyList<ResourceItem>> SearchAsync(string kind, string query, string? version,
        CancellationToken ct, string? loader = null) => _search.SearchAsync(kind, query, version, ct, loader);

    /// <summary>按实例的游戏版本筛选具体发布版，避免把“项目搜索命中”误当作可安装。</summary>
    public async Task<IReadOnlyList<ResourceVersionItem>> ListVersionsForInstanceAsync(Guid instanceId,
        string projectId, CancellationToken ct)
    {
        var instance = ReadyInstance(instanceId);
        var project = await GetProjectAsync(projectId, ct);
        var releases = await GetReleasesAsync(project.Id, instance.Version,
            QueryLoader(project, instance), ct);
        return releases.Where(x => project.Kind != "mod" ||
                x.Loaders.Contains(instance.LoaderKind ?? "", StringComparer.OrdinalIgnoreCase))
            .Select(x => new ResourceVersionItem(x.Id, x.Name, x.Number, x.Channel,
            x.Published, x.Loaders, x.GameVersions, x.Files.Select(f => f.Name).ToArray())).ToArray();
    }

    /// <summary>
    /// 整合包会创建自己的实例，浏览发布版时不要求用户先选择已有游戏。
    /// 返回上游版本声明；安装前仍重新检查包内索引的精确依赖。
    /// </summary>
    public async Task<IReadOnlyList<ResourceVersionItem>> ListModpackVersionsAsync(string projectId,
        CancellationToken ct)
    {
        var project = await GetProjectAsync(projectId, ct);
        if (project.Kind != "modpack") throw new ArgumentException("请选择整合包项目。");
        using var json = await GetJsonAsync(Api + "/project/" + project.Id + "/version", ct);
        return json.RootElement.EnumerateArray().Select(ParseRelease)
            .OrderByDescending(release => release.Published)
            .Select(release => new ResourceVersionItem(release.Id, release.Name, release.Number,
                release.Channel, release.Published, release.Loaders, release.GameVersions,
                release.Files.Select(file => file.Name).ToArray())).ToArray();
    }

    /// <summary>
    /// 先递归解析版本级 required 依赖，所有文件下载到 .part 并校验后再移入实例目录。
    /// 原版实例拒绝 mod；已校验的 Fabric/Quilt/Forge/NeoForge 实例只接收对应 loader 的 JAR。
    /// </summary>
    public async Task<ResourceInstallResult> InstallAsync(Guid instanceId, string projectId,
        string? versionId, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var instance = ReadyInstance(instanceId);
            var project = await GetProjectAsync(projectId, ct);
            EnsureSupportedType(project, instance);
            var release = string.IsNullOrWhiteSpace(versionId)
                ? (await GetReleasesAsync(project.Id, instance.Version,
                    QueryLoader(project, instance), ct)).FirstOrDefault()
                    ?? throw new InvalidOperationException("此项目没有兼容该游戏版本的发布版。")
                : await GetReleaseByIdAsync(versionId, ct);
            if (release.ProjectId != project.Id) throw new InvalidDataException("发布版不属于所选项目。");
            if (project.Kind == "modpack")
                return await InstallModpackAsync(instance, project, release, ct);

            // 必须与 LaunchService 的 --gameDir 完全一致，否则资源虽下载成功，游戏却看不到。
            var game = paths.InstanceRoot(instance.Id);
            var ledgerPath = Path.Combine(game, "thl-resources.json");
            var ledger = ReadLedger(ledgerPath);
            var plan = new List<Planned>();
            await ResolveAsync(project, release, instance, ledger, plan,
                new Dictionary<string, string>(StringComparer.Ordinal), ct);
            await CheckConflictsAsync(plan, ledger, ct);
            var replacing = ledger.Where(x => plan.Any(p => p.Project.Id == x.ProjectId))
                .Select(x => x.RelativePath).ToArray();
            var cleanupWarning = false;
            var staged = new List<(Planned Resource, string Temp, string Target)>();
            try
            {
                foreach (var resource in plan)
                {
                    var folder = resource.Project.Kind switch
                    {
                        "mod" => "mods", "shader" => "shaderpacks", _ => "resourcepacks"
                    };
                    var directory = Path.Combine(game, folder);
                    paths.EnsureWritableParent(Path.Combine(directory, ".thl-check"));
                    Directory.CreateDirectory(directory);
                    var target = Path.Combine(directory, resource.Project.Id + "-" +
                        SafeName(resource.File.Name, resource.Project.Kind));
                    var temp = target + "." + Guid.NewGuid().ToString("N") + ".part";
                    await DownloadVerifiedAsync(resource.File, resource.Project.Kind, temp, ct,
                        instance.LoaderKind);
                    staged.Add((resource, temp, target));
                }

                foreach (var item in staged)
                {
                    File.Move(item.Temp, item.Target, overwrite: true);
                    ledger.RemoveAll(x => x.ProjectId == item.Resource.Project.Id);
                    ledger.Add(new Installed(item.Resource.Project.Id, item.Resource.Release.Id,
                        item.Resource.Project.Kind, Path.GetRelativePath(game, item.Target)));
                }
                WriteLedger(ledgerPath, ledger);
                // 只有新版本已经通过校验并写入清单后，才清理同一项目的旧 ZIP/JAR。
                // 限定在已知的实例资源目录内，避免清单被手工改写后删除其他文件。
                var keep = staged.Select(x => Path.GetFullPath(x.Target)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var old in replacing)
                {
                    var path = Path.GetFullPath(Path.Combine(game, old));
                    var packs = Path.GetFullPath(Path.Combine(game, "resourcepacks")) + Path.DirectorySeparatorChar;
                    var shaders = Path.GetFullPath(Path.Combine(game, "shaderpacks")) + Path.DirectorySeparatorChar;
                    var mods = Path.GetFullPath(Path.Combine(game, "mods")) + Path.DirectorySeparatorChar;
                    if (!keep.Contains(path) &&
                        ((path.StartsWith(packs, StringComparison.OrdinalIgnoreCase) ||
                          path.StartsWith(shaders, StringComparison.OrdinalIgnoreCase)) &&
                         path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
                         path.StartsWith(mods, StringComparison.OrdinalIgnoreCase) &&
                         path.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) && File.Exists(path))
                    {
                        try { File.Delete(path); }
                        catch (IOException) { cleanupWarning = true; }
                        catch (UnauthorizedAccessException) { cleanupWarning = true; }
                    }
                }
            }
            finally
            {
                foreach (var item in staged)
                    if (File.Exists(item.Temp)) File.Delete(item.Temp);
            }

            return new ResourceInstallResult(instance.Id, project.Id, release.Id, project.Kind,
                staged.Select(x => x.Target).ToArray(),
                plan.Where(x => x.Project.Id != project.Id).Select(x => x.Project.Id).Distinct().ToArray(),
                (project.Kind switch
                {
                    "shader" => "光影包已保存到此实例；安装兼容的光影加载器后才能在游戏中启用。",
                    "mod" => $"{instance.LoaderKind} 模组及必需依赖已安装到此实例的 mods 目录。",
                    _ => "材质包已保存到此实例；进入游戏后可在资源包界面启用。"
                })
                + (cleanupWarning ? " 旧版本文件被占用，请手动清理该实例的旧 ZIP/JAR。" : ""));
        }
        finally { _gate.Release(); }
    }

    private GameInstance ReadyInstance(Guid id) =>
        store.Read().Instances.FirstOrDefault(x => x.Id == id && x.State == "已安装")
        ?? throw new ArgumentException("请先完成原版游戏实例安装，再安装资源。");

    private string? QueryLoader(Project project, GameInstance instance) => project.Kind switch
    {
        "resourcepack" => "minecraft",
        "mod" or "modpack" when instance.LoaderKind is "fabric" or "quilt" or "forge" or "neoforge"
            => instance.LoaderKind,
        _ => null
    };

    private void EnsureSupportedType(Project project, GameInstance instance)
    {
        if (project.Kind == "mod")
        {
            // .mrpack 的 JAR 使用作者指定的文件名，普通资源清单不记录这些项目 ID。
            // 混用两种安装方式会留下同一模组的两个版本，因此保护整合包的固定依赖。
            if (File.Exists(Path.Combine(paths.InstanceRoot(instance.Id), "thl-modpack.json")))
                throw new InvalidOperationException("此实例已安装整合包。为保护其固定依赖，请在其他实例单独添加或替换模组。");
            // AppStore 只有在加载器的 profile 与库全部校验落盘后才写 LoaderKind。
            // 再检查本地 profile 是否仍存在，防止用户手工删除后把 JAR 装到不可启动的实例。
            if (instance.LoaderKind is not ("fabric" or "quilt" or "forge" or "neoforge") ||
                string.IsNullOrWhiteSpace(instance.LoaderVersion))
                throw new NotSupportedException("此实例尚未安装受支持的模组加载器，不能安装模组。");
            var profile = Path.Combine(paths.InstanceRoot(instance.Id),
                instance.LoaderKind + "-profile.json");
            if (!File.Exists(profile))
                throw new NotSupportedException("此实例的加载器文件不完整，请重新安装加载器。");
            try
            {
                using var stream = File.OpenRead(profile);
                using var json = JsonDocument.Parse(stream);
                var root = json.RootElement;
                var parent = root.TryGetProperty("inheritsFrom", out var inherits) ? inherits.GetString() : null;
                var id = root.TryGetProperty("id", out var idValue) ? idValue.GetString() : null;
                var main = root.TryGetProperty("mainClass", out var mainValue) ? mainValue.GetString() : null;
                // Forge 系官方安装器可生成不同 mainClass；用安装器实际 profile 的
                // id、父版本和非空入口校验，不把某个发布版的入口类硬编码到资源模块。
                var matchingProfile = instance.LoaderKind switch
                {
                    "fabric" => id == $"fabric-loader-{instance.LoaderVersion}-{instance.Version}" &&
                        main is "net.fabricmc.loader.impl.launch.knot.KnotClient" or
                            "net.fabricmc.loader.launch.knot.KnotClient",
                    "quilt" => id == $"quilt-loader-{instance.LoaderVersion}-{instance.Version}" &&
                        main == "org.quiltmc.loader.impl.launch.knot.KnotClient",
                    "forge" => id == $"{instance.Version}-forge-{instance.LoaderVersion}" &&
                        !string.IsNullOrWhiteSpace(main),
                    "neoforge" => (id == $"neoforge-{instance.LoaderVersion}" ||
                        id == $"{instance.Version}-forge-{instance.LoaderVersion}") &&
                        !string.IsNullOrWhiteSpace(main),
                    _ => false
                };
                if (parent != instance.Version || !matchingProfile)
                    throw new InvalidDataException("实例加载器 profile 与游戏版本或加载器版本不一致。");
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException("实例加载器 profile 已损坏，请重新安装加载器。", ex);
            }
        }
        if (project.Kind is not ("mod" or "shader" or "resourcepack" or "modpack"))
            throw new ArgumentException("此项目类型不支持直接安装。");
    }

    private async Task ResolveAsync(Project project, Release release, GameInstance instance,
        List<Installed> ledger, List<Planned> plan, Dictionary<string, string> visited, CancellationToken ct)
    {
        if (visited.Count > 64) throw new InvalidDataException("依赖数量过多，已停止安装。");
        if (visited.TryGetValue(project.Id, out var oldVersion))
        {
            if (oldVersion != release.Id) throw new InvalidDataException("依赖要求同一项目的不同发布版。");
            return;
        }
        visited[project.Id] = release.Id;
        if (project.Kind == "modpack")
            throw new NotSupportedException("整合包必须安装到自己的独立实例，不能作为普通资源的依赖写入。");
        EnsureSupportedType(project, instance);
        if (!release.GameVersions.Contains(instance.Version, StringComparer.Ordinal))
            throw new InvalidDataException($"{project.Title} 的 {release.Name} 不兼容 Minecraft {instance.Version}。");
        if (project.Kind == "mod" && !release.Loaders.Contains(instance.LoaderKind ?? "", StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException("所选模组发布版没有声明与此实例加载器兼容。");
        if (project.Kind == "resourcepack" && !release.Loaders.Contains("minecraft", StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException("材质包未声明 Minecraft 原版兼容性。");

        // Modrinth 把 required/optional/incompatible/embedded 放在版本对象上。
        // 只递归 required；embedded 已包含在主文件，optional 由用户自行选择。
        foreach (var dependency in release.Dependencies)
        {
            if (dependency.Type == "incompatible") continue; // 完整计划生成后统一检查。
            if (dependency.Type != "required") continue;
            Project requiredProject;
            Release requiredRelease;
            if (dependency.VersionId is not null)
            {
                requiredRelease = await GetReleaseByIdAsync(dependency.VersionId, ct);
                if (dependency.ProjectId is not null && dependency.ProjectId != requiredRelease.ProjectId)
                    throw new InvalidDataException("必需依赖的项目 ID 与发布版 ID 不一致。");
                requiredProject = await GetProjectAsync(requiredRelease.ProjectId, ct);
            }
            else if (dependency.ProjectId is not null)
            {
                requiredProject = await GetProjectAsync(dependency.ProjectId, ct);
                EnsureSupportedType(requiredProject, instance);
                requiredRelease = (await GetReleasesAsync(requiredProject.Id, instance.Version,
                    QueryLoader(requiredProject, instance), ct)).FirstOrDefault()
                    ?? throw new InvalidDataException("必需依赖没有兼容发布版：" + requiredProject.Title);
            }
            else throw new InvalidDataException("必需依赖没有项目或版本 ID，无法安全下载。");
            await ResolveAsync(requiredProject, requiredRelease, instance, ledger, plan, visited, ct);
        }
        var file = release.Files.FirstOrDefault(x => x.Primary) ?? release.Files.FirstOrDefault()
            ?? throw new InvalidDataException("资源发布版没有下载文件。");
        plan.Add(new Planned(project, release, file));
    }

    private async Task CheckConflictsAsync(List<Planned> plan, List<Installed> ledger, CancellationToken ct)
    {
        // 解析结束后再检查一遍，才能发现 A 声明与 B 冲突，而 B 经由 A 的其他依赖才进入计划的情况。
        // 同时读取已安装发布版，检查它们是否声明与待装资源冲突。
        var replacing = plan.Select(x => x.Project.Id).ToHashSet(StringComparer.Ordinal);
        var releases = plan.Select(x => x.Release).ToList();
        foreach (var installed in ledger.Where(x => !replacing.Contains(x.ProjectId)))
            releases.Add(await GetReleaseByIdAsync(installed.VersionId, ct));
        foreach (var source in releases)
        foreach (var conflict in source.Dependencies.Where(x => x.Type == "incompatible"))
        {
            if (releases.Any(candidate => candidate.Id != source.Id &&
                (conflict.VersionId is not null ? candidate.Id == conflict.VersionId
                    : conflict.ProjectId is not null && candidate.ProjectId == conflict.ProjectId)))
                throw new InvalidDataException($"资源 {source.ProjectId} 与所选资源或已有资源冲突。");
        }
    }

    private async Task<Project> GetProjectAsync(string id, CancellationToken ct)
    {
        ValidateId(id);
        using var json = await GetJsonAsync(Api + "/project/" + id, ct);
        var root = json.RootElement;
        var returnedId = root.GetProperty("id").GetString()!;
        ValidateId(returnedId); // 服务响应中的 ID 最终会进入文件名，同样必须验证。
        return new Project(returnedId, root.GetProperty("title").GetString() ?? id,
            root.GetProperty("project_type").GetString() ?? "");
    }

    private async Task<IReadOnlyList<Release>> GetReleasesAsync(string projectId, string gameVersion,
        string? loader, CancellationToken ct)
    {
        ValidateId(projectId);
        var url = Api + "/project/" + projectId + "/version?game_versions="
            + Uri.EscapeDataString(JsonSerializer.Serialize(new[] { gameVersion }));
        if (loader is not null) url += "&loaders=" + Uri.EscapeDataString(JsonSerializer.Serialize(new[] { loader }));
        using var json = await GetJsonAsync(url, ct);
        return json.RootElement.EnumerateArray().Select(ParseRelease).OrderByDescending(x => x.Published).ToArray();
    }

    private async Task<Release> GetReleaseByIdAsync(string id, CancellationToken ct)
    {
        ValidateId(id);
        using var json = await GetJsonAsync(Api + "/version/" + id, ct);
        return ParseRelease(json.RootElement);
    }

    private static Release ParseRelease(JsonElement root)
    {
        var files = root.GetProperty("files").EnumerateArray().Select(file => new Asset(
            file.GetProperty("url").GetString()!, file.GetProperty("filename").GetString()!,
            file.GetProperty("size").GetInt64(),
            OptionalString(file.GetProperty("hashes"), "sha512"),
            OptionalString(file.GetProperty("hashes"), "sha1"),
            file.TryGetProperty("primary", out var primary) && primary.GetBoolean())).ToArray();
        var dependencies = root.GetProperty("dependencies").EnumerateArray().Select(dep => new Dependency(
            OptionalString(dep, "project_id"), OptionalString(dep, "version_id"),
            dep.GetProperty("dependency_type").GetString() ?? "")).ToArray();
        return new Release(root.GetProperty("id").GetString()!, root.GetProperty("project_id").GetString()!,
            root.GetProperty("name").GetString() ?? "", root.GetProperty("version_number").GetString() ?? "",
            root.GetProperty("version_type").GetString() ?? "", root.GetProperty("date_published").GetDateTimeOffset(),
            root.GetProperty("game_versions").EnumerateArray().Select(x => x.GetString() ?? "").ToArray(),
            root.GetProperty("loaders").EnumerateArray().Select(x => x.GetString() ?? "").ToArray(),
            dependencies, files);
    }

    private static string? OptionalString(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private async Task<JsonDocument> GetJsonAsync(string url, CancellationToken ct)
    {
        using var response = await clients.CreateClient("upstream").GetAsync(url, ct);
        response.EnsureSuccessStatusCode();
        return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
    }

    private static void ValidateId(string id)
    {
        if (!Regex.IsMatch(id, "^[A-Za-z0-9]{1,64}$")) throw new ArgumentException("项目或发布版 ID 无效。");
    }

    private static string SafeName(string name, string kind)
    {
        var extension = kind switch { "mod" => ".jar", "modpack" => ".mrpack", _ => ".zip" };
        if (string.IsNullOrWhiteSpace(name) || name.Length > 180 || name != Path.GetFileName(name)
            || name.Contains("..") || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || name.EndsWith(' ') || name.EndsWith('.')
            || !name.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("资源文件名或格式不安全，已停止下载。");
        return name;
    }

    private async Task DownloadVerifiedAsync(Asset file, string kind, string temp, CancellationToken ct,
        string? loader = null)
    {
        SafeName(file.Name, kind);
        if (!Uri.TryCreate(file.Url, UriKind.Absolute, out var uri) || uri.Scheme != "https"
            || !uri.Host.Equals("cdn.modrinth.com", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("资源下载地址不是 Modrinth 官方 CDN。");
        if (file.Size <= 0 || file.Size > 2L * 1024 * 1024 * 1024)
            throw new InvalidDataException("资源大小无效或超过 2 GiB 限制。");
        if (file.Sha512 is null && file.Sha1 is null)
            throw new InvalidDataException("资源没有 SHA 哈希，无法校验。");

        using var response = await GetCdnResponseAsync(uri, ct);
        response.EnsureSuccessStatusCode();
        try
        {
            if (response.Content.Headers.ContentLength is long declared && declared != file.Size)
                throw new InvalidDataException("资源响应大小与元数据不符。");
            await using (var source = await response.Content.ReadAsStreamAsync(ct))
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                65536, FileOptions.Asynchronous))
            {
                var buffer = new byte[65536];
                long total = 0;
                int read;
                while ((read = await ReadDownloadChunkAsync(source, buffer, ct, total == 0)) != 0)
                {
                    total += read;
                    if (total > file.Size) throw new InvalidDataException("资源响应超过声明大小，已停止下载。");
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                }
            }
            if (new FileInfo(temp).Length != file.Size) throw new InvalidDataException("资源文件大小与元数据不符。");
            // 双重校验直接读取文件流，内存用量不随文件大小增加。
            if (file.Sha512 is not null)
            {
                await using var input = File.OpenRead(temp);
                if (!Convert.ToHexString(await SHA512.HashDataAsync(input, ct)).Equals(file.Sha512,
                    StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("资源 SHA512 校验失败。");
            }
            if (file.Sha1 is not null)
            {
                await using var input = File.OpenRead(temp);
                if (!Convert.ToHexString(await SHA1.HashDataAsync(input, ct)).Equals(file.Sha1,
                    StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("资源 SHA1 校验失败。");
            }
            // JAR 也是 ZIP 格式；这里只读取目录，不解压，所以恶意条目名无法写出目标目录。
            // Fabric 模组应含 fabric.mod.json，材质包应含 pack.mcmeta；否则游戏无法识别。
            using var archive = ZipFile.OpenRead(temp);
            var modMetadata = loader switch
            {
                "fabric" => archive.Entries.Any(x => x.FullName == "fabric.mod.json"),
                "quilt" => archive.Entries.Any(x => x.FullName is "fabric.mod.json" or "quilt.mod.json"),
                "forge" => archive.Entries.Any(x => x.FullName is "META-INF/mods.toml" or "mcmod.info"),
                "neoforge" => archive.Entries.Any(x => x.FullName is "META-INF/neoforge.mods.toml" or
                    "META-INF/mods.toml"),
                _ => false
            };
            if (archive.Entries.Count == 0 ||
                kind == "resourcepack" && !archive.Entries.Any(x => x.FullName == "pack.mcmeta") ||
                kind == "mod" && !modMetadata ||
                kind == "modpack" && !archive.Entries.Any(x => x.FullName == "modrinth.index.json"))
                throw new InvalidDataException("资源文件缺少必要的游戏识别信息。");
        }
        catch
        {
            if (File.Exists(temp)) File.Delete(temp);
            throw;
        }
    }

    private async Task<HttpResponseMessage> GetCdnResponseAsync(Uri uri, CancellationToken ct)
    {
        for (var hop = 0; hop < 5; hop++)
        {
            if (uri.Scheme != "https" || !uri.Host.Equals("cdn.modrinth.com", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("资源重定向离开 Modrinth 官方 CDN，已停止下载。");
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd("THL-Launcher/0.5 (local desktop client)");
            var response = await (_testCdnClient ?? CdnClient).SendAsync(request,
                HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
            {
                var next = response.Headers.Location
                    ?? throw new InvalidDataException("资源重定向缺少目标地址。");
                uri = next.IsAbsoluteUri ? next : new Uri(uri, next);
                response.Dispose();
                continue;
            }
            return response;
        }
        throw new InvalidDataException("资源重定向次数过多。");
    }

    private static async Task<int> ReadDownloadChunkAsync(Stream source, Memory<byte> buffer,
        CancellationToken ct, bool firstChunk)
    {
        // ResponseHeadersRead 收到响应头后 HttpClient.Timeout 就不再约束正文读取。
        // 慢源首次建立正文传输给 120 秒，之后每次读取允许 60 秒无数据。
        // 持续有进度的大文件可以继续，断流则及时返回可重试错误。
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var seconds = firstChunk ? 120 : 60;
        idle.CancelAfter(TimeSpan.FromSeconds(seconds));
        try { return await source.ReadAsync(buffer, idle.Token); }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        { throw new HttpRequestException($"资源服务器连续 {seconds} 秒未返回数据，请重试下载。", ex); }
    }

    private static List<Installed> ReadLedger(string path) => File.Exists(path)
        ? JsonSerializer.Deserialize<List<Installed>>(File.ReadAllText(path), JsonOptions) ?? [] : [];

    private static void WriteLedger(string path, List<Installed> items)
    {
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(items, JsonOptions));
        File.Move(temp, path, overwrite: true);
    }

    private sealed record Project(string Id, string Title, string Kind);
    private sealed record Release(string Id, string ProjectId, string Name, string Number, string Channel,
        DateTimeOffset Published, string[] GameVersions, string[] Loaders, Dependency[] Dependencies, Asset[] Files);
    private sealed record Dependency(string? ProjectId, string? VersionId, string Type);
    private sealed record Asset(string Url, string Name, long Size, string? Sha512, string? Sha1, bool Primary);
    private sealed record Planned(Project Project, Release Release, Asset File);
    private sealed record Installed(string ProjectId, string VersionId, string Kind, string RelativePath);
}
