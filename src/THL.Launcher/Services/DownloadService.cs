using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace THL.Launcher.Services;

public record DownloadJob(Guid Id, Guid InstanceId, string Version, string State, string Stage,
    long Completed, long Total, string? Error);

/// <summary>
/// 下载官方版本 JSON、客户端、库、资源和 Java 运行时，逐个校验后才把实例标为“已安装”。
/// 页面通过 Jobs 轮询进度；LaunchService 从同一个 data 目录读取结果。
/// 学习重点：async/await、后台任务、SemaphoreSlim 限流、SHA1 流式校验和失败恢复。
/// </summary>
public sealed class DownloadService
{
    private const string RuntimeIndexUrl =
        "https://launchermeta.mojang.com/v1/products/java-runtime/2ec0cc96c44e5a76b9c8b7c39df7210883d12871/all.json";
    private readonly IHttpClientFactory _clients;
    private readonly VersionService _versions;
    private readonly AppStore _store;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly GamePaths _paths;
    private readonly MetadataPinStore _pins;
    private readonly string _dataRoot;
    private readonly string _jobsPath;
    private readonly ConcurrentDictionary<Guid, DownloadJob> _jobs = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _fileLocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _versionLocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _jobsGate = new();
    private DateTimeOffset _lastJobsSave;

    public DownloadService(IHttpClientFactory clients, VersionService versions, AppStore store,
        GamePaths paths, IHostApplicationLifetime lifetime)
    {
        _clients = clients;
        _versions = versions;
        _store = store;
        _lifetime = lifetime;
        _paths = paths;
        _pins = new MetadataPinStore(paths.StateRoot);
        _dataRoot = paths.Root;
        Directory.CreateDirectory(paths.StateRoot);
        _jobsPath = Path.Combine(paths.StateRoot, "download-jobs.json");
        RestoreJobs();
    }

    public IEnumerable<DownloadJob> Jobs => _jobs.Values.OrderByDescending(j => j.Id);

    public async Task<DownloadJob> StartInstallAsync(CreateInstance input, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(input.Name) || input.Name.Trim().Length > 60)
            throw new ArgumentException("实例名称需为 1–60 个字符。");
        var version = await FindVersionAsync(input.Version, ct);
        var instance = _store.AddInstance(input.Name.Trim(), version.Id, "等待安装");
        return Queue(instance, version);
    }

    public async Task<DownloadJob> RetryAsync(Guid instanceId, CancellationToken ct)
    {
        var instance = _store.Read().Instances.FirstOrDefault(i => i.Id == instanceId)
            ?? throw new ArgumentException("实例不存在。");
        if (_jobs.Values.Any(j => j.InstanceId == instanceId && j.State is "queued" or "running"))
            throw new ArgumentException("此实例正在安装。");
        var version = await FindVersionAsync(instance.Version, ct);
        return Queue(instance, version);
    }

    private async Task<MinecraftVersion> FindVersionAsync(string id, CancellationToken ct)
    {
        var version = (await _versions.ListAsync(ct)).FirstOrDefault(v => v.Id == id)
            ?? throw new ArgumentException("版本不在官方清单中。");
        // 版本 ID 将进入目录名。虽然来自官方清单，仍限制路径分隔符与 Windows 保留字符。
        if (version.Id is "." or ".." || version.Id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            version.Id.Contains('/') || version.Id.Contains('\\'))
            throw new ArgumentException("版本 ID 不能作为本地目录名。");
        return version;
    }

    private DownloadJob Queue(GameInstance instance, MinecraftVersion version)
    {
        var job = new DownloadJob(Guid.NewGuid(), instance.Id, version.Id, "queued", "等待下载", 0, 0, null);
        _jobs[job.Id] = job;
        _store.UpdateInstanceState(instance.Id, "等待安装");
        SaveJobs(force: true);
        // 后台任务使用程序生命周期令牌，而不是 HTTP 请求令牌；浏览器关闭不会中断安装。
        // RunInstallAsync 自己捕获异常并写入任务状态，避免 Task.Run 的异常无处处理。
        _ = Task.Run(() => RunInstallAsync(job.Id, version, _lifetime.ApplicationStopping));
        return job;
    }

    private async Task RunInstallAsync(Guid jobId, MinecraftVersion version, CancellationToken ct)
    {
        var versionGate = _versionLocks.GetOrAdd(version.Id, _ => new SemaphoreSlim(1, 1));
        try
        {
            await versionGate.WaitAsync(ct);
            try
            {
                var job = _jobs[jobId];
                _store.UpdateInstanceState(job.InstanceId, "正在安装");
                SetStage(jobId, "读取版本元数据", 1);
                var versionDir = Path.Combine(_dataRoot, "versions", version.Id);
                var versionFile = Path.Combine(versionDir, version.Id + ".json");
                // 首次安装记录清单的 SHA1/URL；已安装实例则继续使用 pin。
                // 这样官方以后重发同 ID 的 JSON，也不会把共享目录的旧文件视为损坏。
                var metadataPin = _pins.Read(version.Id);
                if (metadataPin is null && File.Exists(versionFile) &&
                    _store.Read().Instances.Any(i => i.Version == version.Id && i.State == "已安装"))
                {
                    var oldBackup = Path.Combine(_paths.StateRoot, "versions", version.Id,
                        version.Id + ".json");
                    if (File.Exists(oldBackup) &&
                        !File.ReadAllBytes(versionFile).AsSpan().SequenceEqual(File.ReadAllBytes(oldBackup)))
                        throw new InvalidDataException(
                            "已安装 THL 实例的旧版本元数据与共享目录不同，未改用其他启动器的文件：" +
                            versionFile);
                }
                if (metadataPin is null && File.Exists(versionFile) &&
                    !await IsVerifiedAsync(versionFile, version.Sha1, 0, ct))
                    metadataPin = await AdoptLegacyMetadataAsync(version, versionFile, ct);
                await EnsureFileAsync(new(metadataPin?.Url ?? version.Url, versionFile,
                    metadataPin?.Sha1 ?? version.Sha1, 0), ct);
                Advance(jobId);
                // 共享目录可能被另一个程序同时改写。对实际要解析的字节再做一次 SHA1，
                // 避免“校验通过后、读取之前”发生替换，却把新内容当作旧 pin 使用。
                var versionBytes = await File.ReadAllBytesAsync(versionFile, ct);
                if (!Convert.ToHexString(SHA1.HashData(versionBytes)).Equals(
                    metadataPin?.Sha1 ?? version.Sha1, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("版本元数据在读取时发生变化，未继续安装：" + versionFile);
                using var versionJson = JsonDocument.Parse(versionBytes);
                var metadata = versionJson.RootElement;

                // 官方 JSON 指定各类文件的 URL、SHA1 和大小；不猜测客户端或依赖版本。
                var libraryPlan = MinecraftLibraryResolver.Select(metadata, _dataRoot);
                var coreFiles = new List<MinecraftDownload>();
                var client = metadata.GetProperty("downloads").GetProperty("client");
                coreFiles.Add(ReadDownload(client, Path.Combine(versionDir, version.Id + ".jar")));
                var assetInfo = metadata.GetProperty("assetIndex");
                var assetId = assetInfo.GetProperty("id").GetString() ?? throw new InvalidDataException("缺少资源索引 ID。");
                var assetSha1 = assetInfo.GetProperty("sha1").GetString()
                    ?? throw new InvalidDataException("资源索引缺少 SHA1。");
                if (metadataPin is not null &&
                    (metadataPin.AssetIndexId != assetId ||
                     !metadataPin.AssetIndexSha1.Equals(assetSha1, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("版本元数据与 THL 已保存的资源索引 pin 不一致。");
                _pins.Save(metadataPin ?? new VersionMetadataPin(
                    version.Id, version.Sha1, version.Url, assetId, assetSha1));
                coreFiles.Add(ReadDownload(assetInfo, MinecraftLibraryResolver.SafeTarget(
                    Path.Combine(_dataRoot, "assets", "indexes"), assetId + ".json")));
                coreFiles.AddRange(libraryPlan.Downloads);
                if (metadata.TryGetProperty("logging", out var logging) &&
                    logging.TryGetProperty("client", out var loggingClient) &&
                    loggingClient.TryGetProperty("file", out var logFile))
                {
                    var logId = logFile.GetProperty("id").GetString() ?? throw new InvalidDataException("缺少日志配置 ID。");
                    coreFiles.Add(ReadDownload(logFile, MinecraftLibraryResolver.SafeTarget(
                        Path.Combine(_dataRoot, "assets", "log_configs"), logId)));
                }
                await DownloadManyAsync(jobId, "下载客户端与依赖库", coreFiles, ct);

                var assetIndexFile = Path.Combine(_dataRoot, "assets", "indexes", assetId + ".json");
                var assetIndexBytes = await File.ReadAllBytesAsync(assetIndexFile, ct);
                if (!Convert.ToHexString(SHA1.HashData(assetIndexBytes)).Equals(
                    assetSha1, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("资源索引在读取时发生变化，未继续安装：" + assetIndexFile);
                using var assets = JsonDocument.Parse(assetIndexBytes);
                var assetFiles = new Dictionary<string, MinecraftDownload>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in assets.RootElement.GetProperty("objects").EnumerateObject())
                {
                    var hash = entry.Value.GetProperty("hash").GetString() ?? throw new InvalidDataException("资源缺少哈希。");
                    if (hash.Length != 40 || !hash.All(Uri.IsHexDigit)) throw new InvalidDataException("资源哈希格式错误。");
                    var target = Path.Combine(_dataRoot, "assets", "objects", hash[..2], hash);
                    assetFiles.TryAdd(hash, new("https://resources.download.minecraft.net/" + hash[..2] + "/" + hash,
                        target, hash, entry.Value.GetProperty("size").GetInt64()));
                }
                await DownloadManyAsync(jobId, "下载游戏资源", assetFiles.Values, ct);
                await InstallRuntimeAsync(jobId, metadata, ct);

                SetStage(jobId, "整理原生库与旧版资源", 1);
                ExtractNatives(_paths.NativeRoot(version.Id), libraryPlan.NativeEntries);
                MaterializeLegacyAssets(assets.RootElement, _jobs[jobId].InstanceId, ct);
                Advance(jobId);
                _store.UpdateInstanceState(_jobs[jobId].InstanceId, "已安装");
                Change(jobId, j => j with { State = "completed", Stage = "安装完成", Error = null }, force: true);
            }
            finally { versionGate.Release(); }
        }
        catch (Exception ex)
        {
            var message = ex is OperationCanceledException ? "安装被程序关闭中断，可点击重试。" : ex.Message;
            try { _store.UpdateInstanceState(_jobs[jobId].InstanceId, "安装失败"); } catch { }
            Change(jobId, j => j with { State = "failed", Stage = "安装失败", Error = message }, force: true);
        }
    }

    /// <summary>
    /// 旧 THL 安装时还没有 pin。官方清单后来修改同一个版本 ID 时，不能直接拿新 SHA1
    /// 覆盖共享 .minecraft。只有旧 THL 备份、共享文件和 Mojang 旧包逐字节一致，
    /// 且 THL 确实有已安装实例，才把这份旧版 JSON 补记为可信 pin。
    /// 资源索引同样要与旧备份一致并通过旧 JSON 给出的 SHA1。
    /// </summary>
    private async Task<VersionMetadataPin> AdoptLegacyMetadataAsync(
        MinecraftVersion current, string sharedVersionFile, CancellationToken ct)
    {
        var conflict = new InvalidDataException(
            "共享版本元数据与当前官方清单不同，且无法证明是 THL 已安装的旧官方文件；未覆盖：" +
            sharedVersionFile);
        if (!_store.Read().Instances.Any(i => i.Version == current.Id && i.State == "已安装"))
            throw conflict;
        var backupVersionFile = Path.Combine(_paths.StateRoot, "versions", current.Id, current.Id + ".json");
        if (!File.Exists(backupVersionFile)) throw conflict;
        var sharedBytes = await File.ReadAllBytesAsync(sharedVersionFile, ct);
        var backupBytes = await File.ReadAllBytesAsync(backupVersionFile, ct);
        if (!sharedBytes.AsSpan().SequenceEqual(backupBytes)) throw conflict;
        var oldSha1 = Convert.ToHexString(SHA1.HashData(sharedBytes)).ToLowerInvariant();

        using var oldJson = JsonDocument.Parse(sharedBytes);
        var old = oldJson.RootElement;
        if (old.GetProperty("id").GetString() != current.Id) throw conflict;
        var oldAsset = old.GetProperty("assetIndex");
        var assetId = oldAsset.GetProperty("id").GetString() ?? throw conflict;
        var assetSha1 = oldAsset.GetProperty("sha1").GetString() ?? throw conflict;
        if (assetSha1.Length != 40 || !assetSha1.All(Uri.IsHexDigit)) throw conflict;
        var sharedIndex = MinecraftLibraryResolver.SafeTarget(
            Path.Combine(_dataRoot, "assets", "indexes"), assetId + ".json");
        var backupIndex = MinecraftLibraryResolver.SafeTarget(
            Path.Combine(_paths.StateRoot, "assets", "indexes"), assetId + ".json");
        if (!File.Exists(sharedIndex) || !File.Exists(backupIndex)) throw conflict;
        var indexBytes = await File.ReadAllBytesAsync(sharedIndex, ct);
        var backupIndexBytes = await File.ReadAllBytesAsync(backupIndex, ct);
        if (!indexBytes.AsSpan().SequenceEqual(backupIndexBytes) ||
            !Convert.ToHexString(SHA1.HashData(indexBytes)).Equals(assetSha1,
                StringComparison.OrdinalIgnoreCase))
            throw conflict;

        // 官方版本 URL 的 /v1/packages/{sha1}/{文件名} 是内容地址。
        // 从当前清单仅借用文件名，旧 SHA1 的包仍要从 Mojang 取回并逐字节比对，
        // 不能因为本机有两份相同文件就把任意修改过的 JSON 当成官方版本。
        var currentUrl = new Uri(current.Url);
        var prefix = "/v1/packages/" + current.Sha1 + "/";
        if (currentUrl.Scheme != "https" || currentUrl.Host != "piston-meta.mojang.com" ||
            !currentUrl.AbsolutePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw conflict;
        var fileName = currentUrl.AbsolutePath[prefix.Length..];
        if (string.IsNullOrWhiteSpace(fileName) || fileName.Contains('/')) throw conflict;
        var oldUrl = "https://piston-meta.mojang.com/v1/packages/" + oldSha1 + "/" + fileName;
        var officialBytes = await _clients.CreateClient("upstream").GetByteArrayAsync(oldUrl, ct);
        if (!officialBytes.AsSpan().SequenceEqual(sharedBytes)) throw conflict;
        return new VersionMetadataPin(current.Id, oldSha1, oldUrl, assetId, assetSha1);
    }

    private async Task InstallRuntimeAsync(Guid jobId, JsonElement metadata, CancellationToken ct)
    {
        var component = metadata.TryGetProperty("javaVersion", out var java) &&
                        java.TryGetProperty("component", out var componentJson)
            ? componentJson.GetString() ?? "jre-legacy" : "jre-legacy";
        if (component is "." or ".." || component.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            component.Contains('/') || component.Contains('\\'))
            throw new InvalidDataException("Java 运行环境名称不合法。");

        using var response = await _clients.CreateClient("upstream").GetAsync(RuntimeIndexUrl, ct);
        response.EnsureSuccessStatusCode();
        using var index = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        if (!index.RootElement.TryGetProperty("windows-x64", out var windows) ||
            !windows.TryGetProperty(component, out var releases) || releases.GetArrayLength() == 0)
            throw new InvalidDataException($"官方 Java 运行环境目录中没有 Windows x64 的 {component}。");
        var selected = releases[0].GetProperty("manifest");
        var runtimeRoot = Path.Combine(_dataRoot, "runtime", component);
        var manifestPath = Path.Combine(runtimeRoot, "runtime-manifest.json");
        SetStage(jobId, "读取 Java 运行环境清单", 1);
        await EnsureFileAsync(ReadDownload(selected, manifestPath), ct);
        Advance(jobId);
        using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath, ct));
        var files = new List<MinecraftDownload>();
        foreach (var entry in manifest.RootElement.GetProperty("files").EnumerateObject())
        {
            var item = entry.Value;
            var target = MinecraftLibraryResolver.SafeTarget(runtimeRoot, entry.Name);
            switch (item.GetProperty("type").GetString())
            {
                case "directory":
                    Directory.CreateDirectory(target);
                    break;
                case "file":
                    if (!item.GetProperty("downloads").TryGetProperty("raw", out var raw))
                        throw new InvalidDataException($"Java 文件没有可用的 raw 下载：{entry.Name}");
                    files.Add(ReadDownload(raw, target));
                    break;
                case "link":
                    // Windows 官方运行环境通常没有软链接；若以后出现，显式拒绝，避免错误布局。
                    throw new NotSupportedException("该 Java 运行环境包含尚未支持的软链接。");
            }
        }
        await DownloadManyAsync(jobId, "下载 Java 运行环境", files, ct);
        if (!File.Exists(Path.Combine(runtimeRoot, "bin", "java.exe")))
            throw new InvalidDataException("Java 运行环境缺少 bin/java.exe。");
    }

    private async Task DownloadManyAsync(Guid jobId, string stage, IEnumerable<MinecraftDownload> files,
        CancellationToken ct)
    {
        var unique = files.DistinctBy(f => f.Target, StringComparer.OrdinalIgnoreCase).ToArray();
        SetStage(jobId, stage, unique.Length);
        // Select 生成一组异步任务，Task.WhenAll 等全部完成；SemaphoreSlim 把同时进行的
        // HTTP 下载限制为 8 个。资源索引可能有数千项，不限流会压垮本机与资源服务器。
        using var limit = new SemaphoreSlim(8, 8);
        await Task.WhenAll(unique.Select(async file =>
        {
            await limit.WaitAsync(ct);
            try { await EnsureFileAsync(file, ct); Advance(jobId); }
            finally { limit.Release(); }
        }));
    }

    private static MinecraftDownload ReadDownload(JsonElement info, string target) =>
        new(info.GetProperty("url").GetString() ?? throw new InvalidDataException("下载地址缺失。"), target,
            info.TryGetProperty("sha1", out var sha) ? sha.GetString() ?? "" : "",
            info.TryGetProperty("size", out var size) ? size.GetInt64() : 0);

    private async Task EnsureFileAsync(MinecraftDownload file, CancellationToken ct)
    {
        if (!Uri.TryCreate(file.Url, UriKind.Absolute, out var uri) || uri.Scheme != "https")
            throw new InvalidDataException("官方清单中的下载 URL 必须使用 HTTPS。");
        var gate = _fileLocks.GetOrAdd(file.Target, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            // 多个实例共用 libraries/assets/runtime。同一路径用锁串行化，
            // 再检查已有文件的 SHA1；这样重试可复用正确文件，也不会并写同一个 .part。
            var hash = file.Sha1;
            if (string.IsNullOrWhiteSpace(hash))
            {
                // 旧 Maven 坐标无 SHA1 时向同仓库请求旁边的 .sha1 文件；校验不可跳过。
                hash = (await _clients.CreateClient("upstream").GetStringAsync(file.Url + ".sha1", ct))
                    .Trim().Split(' ', '\t', '\r', '\n')[0];
            }
            if (hash.Length != 40 || !hash.All(Uri.IsHexDigit))
                throw new InvalidDataException("文件 SHA1 缺失或格式错误：" + file.Url);
            if (await IsVerifiedAsync(file.Target, hash, file.Size, ct)) return;
            // 共享 E:\\.minecraft 可能由其他启动器维护。不同内容的同名文件
            // 必须保留并报告冲突，不能像私有缓存那样直接覆盖。
            if (File.Exists(file.Target))
                throw new InvalidDataException("共享游戏目录已有内容与官方 SHA1 不符，未覆盖：" + file.Target);
            _paths.EnsureWritableParent(file.Target);
            Directory.CreateDirectory(Path.GetDirectoryName(file.Target)!);
            var temp = file.Target + ".part";
            for (var attempt = 1; attempt <= 3; attempt++)
            {
                try
                {
                    using var response = await _clients.CreateClient("upstream").GetAsync(
                        file.Url, HttpCompletionOption.ResponseHeadersRead, ct);
                    response.EnsureSuccessStatusCode();
                    // await using 在异步复制后自动关闭网络流和磁盘流。
                    // 写到 .part，只有大小与 SHA1 全通过后才原子改名成正式文件。
                    await using (var source = await response.Content.ReadAsStreamAsync(ct))
                    await using (var dest = File.Create(temp))
                        await DownloadStream.CopyWithIdleTimeoutAsync(source, dest, ct);
                    if (!await IsVerifiedAsync(temp, hash, file.Size, ct))
                        throw new InvalidDataException("文件 SHA1 或大小不匹配：" + file.Url);
                    try { File.Move(temp, file.Target, overwrite: false); }
                    catch (IOException)
                    {
                        if (!File.Exists(file.Target)) throw;
                        if (!await IsVerifiedAsync(file.Target, hash, file.Size, ct))
                            throw new InvalidDataException("共享游戏目录出现同名不同内容文件，未覆盖：" + file.Target);
                        File.Delete(temp);
                    }
                    return;
                }
                catch when (attempt < 3 && !ct.IsCancellationRequested)
                {
                    if (File.Exists(temp)) File.Delete(temp);
                    await Task.Delay(TimeSpan.FromSeconds(attempt), ct);
                }
            }
        }
        finally { gate.Release(); }
    }

    private static async Task<bool> IsVerifiedAsync(string path, string hash, long size, CancellationToken ct)
    {
        if (!File.Exists(path)) return false;
        await using var input = File.OpenRead(path);
        if (size > 0 && input.Length != size) return false;
        return Convert.ToHexString(await SHA1.HashDataAsync(input, ct))
            .Equals(hash, StringComparison.OrdinalIgnoreCase);
    }

    private void ExtractNatives(string nativeRoot, IReadOnlyList<MinecraftNativeArchive> archives)
    {
        _paths.EnsureWritableParent(Path.Combine(nativeRoot, ".thl-check"));
        Directory.CreateDirectory(nativeRoot);
        foreach (var old in Directory.EnumerateFiles(nativeRoot, "*", SearchOption.AllDirectories)) File.Delete(old);
        foreach (var archive in archives)
        {
            using var zip = ZipFile.OpenRead(archive.Path);
            foreach (var entry in zip.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name) ||
                    archive.Excludes.Any(prefix => entry.FullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                    continue;
                var target = MinecraftLibraryResolver.SafeTarget(nativeRoot, entry.FullName);
                _paths.EnsureWritableParent(target);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                entry.ExtractToFile(target, overwrite: true);
            }
        }
    }

    private void MaterializeLegacyAssets(JsonElement index, Guid instanceId, CancellationToken ct)
    {
        var isVirtual = index.TryGetProperty("virtual", out var virtualJson) && virtualJson.GetBoolean();
        var mapToResources = index.TryGetProperty("map_to_resources", out var mapJson) && mapJson.GetBoolean();
        if (!isVirtual && !mapToResources) return;
        var virtualRoot = Path.Combine(_dataRoot, "assets", "virtual", "legacy");
        var resourcesRoot = Path.Combine(_paths.InstanceRoot(instanceId), "resources");
        foreach (var entry in index.GetProperty("objects").EnumerateObject())
        {
            ct.ThrowIfCancellationRequested();
            var hash = entry.Value.GetProperty("hash").GetString()!;
            var source = Path.Combine(_dataRoot, "assets", "objects", hash[..2], hash);
            foreach (var root in isVirtual && mapToResources ? new[] { virtualRoot, resourcesRoot } :
                         isVirtual ? new[] { virtualRoot } : new[] { resourcesRoot, virtualRoot })
            {
                var target = MinecraftLibraryResolver.SafeTarget(root, entry.Name);
                _paths.EnsureWritableParent(target);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                // 共享目录的旧版虚拟资源也可能由其他启动器创建。已有文件先比 SHA1；
                // 不同内容必须报冲突并保留，正确内容直接复用。
                if (File.Exists(target))
                {
                    using var input = File.OpenRead(target);
                    if (!Convert.ToHexString(SHA1.HashData(input)).Equals(hash,
                        StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("旧版资源与现有文件冲突，未覆盖：" + target);
                }
                else File.Copy(source, target, overwrite: false);
            }
        }
    }

    private void SetStage(Guid id, string stage, long total) =>
        Change(id, j => j with { State = "running", Stage = stage, Completed = 0, Total = total, Error = null },
            force: true);

    private void Advance(Guid id) =>
        Change(id, j => j with { Completed = j.Completed + 1 });

    private void Change(Guid id, Func<DownloadJob, DownloadJob> update, bool force = false)
    {
        // AddOrUpdate 原子替换不可变 record；并发下载的多个完成回调不会互相丢失计数。
        // 前端轮询同一份 _jobs，AppStore 则保存实例的最终可启动状态。
        _jobs.AddOrUpdate(id, _ => throw new KeyNotFoundException(), (_, old) => update(old));
        SaveJobs(force);
    }

    private void RestoreJobs()
    {
        if (!File.Exists(_jobsPath)) return;
        try
        {
            foreach (var job in JsonSerializer.Deserialize<List<DownloadJob>>(File.ReadAllText(_jobsPath)) ?? [])
            {
                var restored = job.State is "queued" or "running"
                    ? job with { State = "failed", Stage = "安装已中断", Error = "启动器上次退出时下载未完成，可以重试。" }
                    : job;
                _jobs[restored.Id] = restored;
                if (restored != job)
                    try { _store.UpdateInstanceState(job.InstanceId, "安装失败"); } catch { }
            }
            SaveJobs(force: true);
        }
        catch (JsonException) { /* 损坏的进度缓存不影响实例或已下载文件；重试会逐个重新校验。 */ }
    }

    private void SaveJobs(bool force = false)
    {
        lock (_jobsGate)
        {
            if (!force && DateTimeOffset.UtcNow - _lastJobsSave < TimeSpan.FromSeconds(2)) return;
            var temp = _jobsPath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_jobs.Values.ToArray()));
            File.Move(temp, _jobsPath, overwrite: true);
            _lastJobsSave = DateTimeOffset.UtcNow;
        }
    }
}
