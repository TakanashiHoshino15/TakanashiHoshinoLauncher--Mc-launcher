using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace THL.Launcher.Services;

public sealed record ForgeFamilyInstallResult(Guid InstanceId, string GameVersion,
    string LoaderKind, string LoaderVersion, string ProfileId, int Libraries);
public sealed record ForgeInstalledFile(string Path, string Sha1, long Size);
public sealed record ForgeInstalledManifest(string LoaderKind, string LoaderVersion,
    string GameVersion, ForgeInstalledFile[] Files);

/// <summary>
/// Forge 与 NeoForge 的官方安装器会运行补丁处理器，不能只下载几个 Maven JAR。
/// 本服务先在 THL 私有临时目录运行经 SHA1 校验的官方安装器，再验证其产出的
/// profile 与启动库，最后逐个复制到通用 .minecraft。LaunchService 读取同一份
/// profile。学习重点：Process.ArgumentList、ZipArchive、哈希与“最后提交状态”。
/// </summary>
public sealed class ForgeFamilyService(IHttpClientFactory clients, AppStore store,
    GamePaths paths, LoaderCatalogService catalog)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<ForgeFamilyInstallResult> InstallAsync(Guid instanceId, string kind,
        string? requestedVersion, CancellationToken ct)
    {
        if (kind is not ("forge" or "neoforge"))
            throw new ArgumentException("未知的模组加载器。");
        await _gate.WaitAsync(ct);
        try
        {
            var instance = store.Read().Instances.FirstOrDefault(x => x.Id == instanceId &&
                x.State == "已安装") ?? throw new ArgumentException("请先安装完整的原版游戏。");
            if (instance.LoaderKind is not null && instance.LoaderKind != kind)
                throw new InvalidOperationException("此实例已有其他模组加载器，请另建实例。");

            // 使用官方 Maven 目录确认版本归属；不能让浏览器构造任意下载地址。
            var entry = (await catalog.ListAsync(instance.Version, ct))
                .Single(x => x.Kind == kind);
            if (!entry.Installable)
                throw new NotSupportedException(entry.Reason ?? "此加载器尚不能安装。");
            var options = entry.Versions;
            var selected = string.IsNullOrWhiteSpace(requestedVersion)
                ? options.FirstOrDefault(x => x.Stable) ?? options.FirstOrDefault()
                : options.FirstOrDefault(x => x.Version == requestedVersion);
            if (selected is null || !Regex.IsMatch(selected.Version,
                "^[A-Za-z0-9][A-Za-z0-9.+_-]{0,79}$"))
                throw new ArgumentException("官方目录没有此游戏版本的加载器。");

            var sourceUrl = InstallerUrl(instance.Version, kind, selected.Version);
            // 安装器、临时库和日志也跟随共享游戏目录；THL 自己的账户配置仍留在 data。
            var stageRoot = Path.Combine(paths.Root, "THL", "loader-staging");
            var stage = Path.Combine(stageRoot, Guid.NewGuid().ToString("N"));
            paths.EnsureWritableParent(Path.Combine(stage, "installer.jar"));
            Directory.CreateDirectory(stage);
            try
            {
                var jarPath = Path.Combine(stage, "installer.jar");
                await DownloadInstallerAsync(sourceUrl, jarPath, ct);
                var profileId = ReadInstallerVersion(jarPath, instance.Version, kind,
                    selected.Version);
                var sourceVanilla = paths.VersionRoot(instance.Version);
                var stageVanilla = Path.Combine(stage, "versions", instance.Version);
                Directory.CreateDirectory(stageVanilla);
                // 官方安装器要求目标目录存在 Minecraft Launcher 的 profile 文件。
                // 空字典只用于让它在隔离目录运行；绝不读取或修改用户真实 profile。
                await File.WriteAllTextAsync(Path.Combine(stage, "launcher_profiles.json"),
                    "{\"profiles\":{}}", ct);
                foreach (var extension in new[] { ".json", ".jar" })
                {
                    var name = instance.Version + extension;
                    var source = Path.Combine(sourceVanilla, name);
                    if (!File.Exists(source))
                        throw new FileNotFoundException("原版文件缺失，请先修复游戏。", source);
                    File.Copy(source, Path.Combine(stageVanilla, name));
                }

                var javaExe = JavaForVersion(instance.Version);
                await SeedSharedLibrariesAsync(jarPath, stage, instance.Version, ct);
                await RunInstallerAsync(javaExe, jarPath, stage, ct);
                var profilePath = Path.Combine(stage, "versions", profileId,
                    profileId + ".json");
                if (!File.Exists(profilePath))
                    throw new InvalidDataException("官方安装器未产出预期的客户端 profile。");
                var json = await File.ReadAllTextAsync(profilePath, ct);
                using var profile = JsonDocument.Parse(json);
                var root = profile.RootElement;
                if (root.GetProperty("id").GetString() != profileId ||
                    root.GetProperty("inheritsFrom").GetString() != instance.Version ||
                    !root.TryGetProperty("mainClass", out var main) ||
                    string.IsNullOrWhiteSpace(main.GetString()) ||
                    !root.TryGetProperty("arguments", out var arguments) ||
                    !arguments.TryGetProperty("game", out _) ||
                    !arguments.TryGetProperty("jvm", out _))
                    throw new InvalidDataException("官方安装器 profile 与原版实例不匹配。");

                // Select 也是 LaunchService 的库路径解释器；安装时先逐库验证。
                var staged = await CollectInstalledLibrariesAsync(jarPath, root, stage, ct);
                if (staged.Count == 0)
                    throw new InvalidDataException("加载器 profile 没有客户端依赖。");
                foreach (var item in staged)
                {
                    if (!File.Exists(item.Target) ||
                        item.Size > 0 && new FileInfo(item.Target).Length != item.Size ||
                        !await MatchesSha1Async(item.Target, item.Sha1, ct))
                        throw new InvalidDataException("官方安装器产出的依赖校验失败：" +
                            Path.GetFileName(item.Target));
                }

                var sharedProfile = Path.Combine(paths.VersionRoot(profileId),
                    profileId + ".json");
                var privateProfile = Path.Combine(paths.InstanceRoot(instanceId),
                    kind + "-profile.json");
                await CheckProfileConflictAsync(sharedProfile, json, ct);
                await CheckProfileConflictAsync(privateProfile, json, ct);
                foreach (var item in staged)
                {
                    var relative = Path.GetRelativePath(Path.Combine(stage, "libraries"),
                        item.Target);
                    var target = MinecraftLibraryResolver.SafeTarget(paths.LibrariesRoot,
                        relative);
                    if (File.Exists(target) && !await MatchesSha1Async(target, item.Sha1, ct))
                        throw new InvalidDataException("共享游戏目录已有不同的同名依赖库：" + target);
                }

                foreach (var item in staged)
                {
                    var relative = Path.GetRelativePath(Path.Combine(stage, "libraries"),
                        item.Target);
                    var target = MinecraftLibraryResolver.SafeTarget(paths.LibrariesRoot,
                        relative);
                    await CopyVerifiedAsync(item.Target, target, item.Sha1, ct);
                }
                await SaveProfileAsync(sharedProfile, json, ct);
                await SaveProfileAsync(privateProfile, json, ct);
                var manifestPath = ManifestPath(paths, instanceId, kind);
                paths.EnsureWritableParent(manifestPath);
                Directory.CreateDirectory(Path.GetDirectoryName(manifestPath)!);
                var manifest = new ForgeInstalledManifest(kind, selected.Version, instance.Version,
                    staged.Select(item => new ForgeInstalledFile(Path.GetRelativePath(stage,
                        item.Target), item.Sha1, new FileInfo(item.Target).Length)).ToArray());
                await File.WriteAllTextAsync(manifestPath + ".tmp", JsonSerializer.Serialize(manifest), ct);
                File.Move(manifestPath + ".tmp", manifestPath, overwrite: true);
                // 所有文件就绪后才更新实例；安装中断时原版实例仍可启动。
                store.UpdateInstanceLoader(instanceId, kind, selected.Version);
                return new(instanceId, instance.Version, kind, selected.Version,
                    profileId, staged.Count);
            }
            finally
            {
                // 仅清理本服务刚创建、位于固定 staging 根目录下的随机子目录。
                var fullRoot = Path.GetFullPath(stageRoot) + Path.DirectorySeparatorChar;
                var fullStage = Path.GetFullPath(stage);
                if (fullStage.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase) &&
                    Directory.Exists(fullStage))
                {
                    try { Directory.Delete(fullStage, recursive: true); }
                    catch (IOException) { /* 防止清理失败掩盖真正的安装错误。 */ }
                    catch (UnauthorizedAccessException) { /* 下一次可手动清理私有 staging。 */ }
                }
            }
        }
        finally { _gate.Release(); }
    }

    private static string InstallerUrl(string game, string kind, string loader)
    {
        if (kind == "forge")
        {
            var version = game + "-" + loader;
            return $"https://maven.minecraftforge.net/net/minecraftforge/forge/{version}/forge-{version}-installer.jar";
        }
        if (game == "1.20.1")
        {
            var version = game + "-" + loader;
            return $"https://maven.neoforged.net/releases/net/neoforged/forge/{version}/forge-{version}-installer.jar";
        }
        return $"https://maven.neoforged.net/releases/net/neoforged/neoforge/{loader}/neoforge-{loader}-installer.jar";
    }

    private async Task DownloadInstallerAsync(string url, string target, CancellationToken ct)
    {
        using var hashResponse = await clients.CreateClient("upstream").GetAsync(url + ".sha1", ct);
        hashResponse.EnsureSuccessStatusCode();
        var expected = (await hashResponse.Content.ReadAsStringAsync(ct)).Trim()
            .Split(' ', '\t', '\r', '\n')[0];
        if (expected.Length != 40 || !expected.All(Uri.IsHexDigit))
            throw new InvalidDataException("官方安装器 SHA1 无效。");
        // 安装器经常有数 MB。已通过官方 SHA1 的副本可复用，失败重试不必再次下载。
        // 缓存用 SHA1 命名，不能把不同版本的同名 installer.jar 混在一起。
        var cache = Path.Combine(paths.Root, "THL", "installers", expected.ToLowerInvariant() + ".jar");
        paths.EnsureWritableParent(cache);
        if (File.Exists(cache) && await MatchesSha1Async(cache, expected, ct))
        {
            File.Copy(cache, target, overwrite: false);
            return;
        }
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var response = await clients.CreateClient("upstream").GetAsync(url,
                    HttpCompletionOption.ResponseHeadersRead, ct);
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength is > 100_000_000)
                    throw new InvalidDataException("官方安装器大小超出预期。");
                await using var source = await response.Content.ReadAsStreamAsync(ct);
                await using var file = File.Create(target);
                var buffer = new byte[65536];
                long total = 0;
                while (true)
                {
                    // ResponseHeadersRead 的 HttpClient.Timeout 只覆盖响应头；正文每次
                    // 读取另设“无进度”超时，避免已收到 200 后一直卡在零字节下载。
                    using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    idle.CancelAfter(TimeSpan.FromSeconds(total == 0 ? 120 : 60));
                    int read;
                    try { read = await source.ReadAsync(buffer, idle.Token); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    { throw new HttpRequestException("官方安装器下载长时间没有收到数据，请重试。"); }
                    if (read == 0) break;
                    total += read;
                    if (total > 100_000_000) throw new InvalidDataException("官方安装器大小超出预期。");
                    await file.WriteAsync(buffer.AsMemory(0, read), ct);
                }
                break;
            }
            catch (HttpRequestException) when (attempt < 2 && !ct.IsCancellationRequested)
            { await Task.Delay(500 * (attempt + 1), ct); }
        }
        if (new FileInfo(target).Length > 100_000_000 ||
            !await MatchesSha1Async(target, expected, ct))
            throw new InvalidDataException("官方安装器 SHA1 校验失败。");
        Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
        if (!File.Exists(cache)) File.Copy(target, cache);
    }

    public static string ManifestPath(GamePaths paths, Guid instanceId, string kind) =>
        Path.Combine(paths.Root, "THL", "loader-manifests", instanceId.ToString("N") + "-" + kind + ".json");

    /// <summary>
    /// NeoForge 会把 PATCHED、MC_EXTRA 等运行时文件交给加载器按 libraryDirectory
    /// 查找，这些文件并不全部列在最终 profile 的 libraries 中。保留安装器实际生成
    /// 的库才能启动；官方清单中的文件仍核对官方 SHA1，补丁输出则在安装器成功退出后
    /// 计算复制校验值，并记录到本机 manifest，不能把后者称作官方发布哈希。
    /// </summary>
    private static async Task<List<MinecraftDownload>> CollectInstalledLibrariesAsync(string jar,
        JsonElement profile, string stage, CancellationToken ct)
    {
        var known = new Dictionary<string, MinecraftDownload>(StringComparer.OrdinalIgnoreCase);
        // 部分官方 Forge profile 会重复列出完全相同的库，按路径合并即可；同一路径
        // 却给出不同发布哈希才应报错，不能直接 ToDictionary 导致合法 profile 安装失败。
        foreach (var file in MinecraftLibraryResolver.Select(profile, stage).Downloads)
        {
            if (known.TryGetValue(file.Target, out var previous) &&
                !previous.Sha1.Equals(file.Sha1, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("官方 profile 对同一个库声明了不同 SHA1：" + file.Target);
            known.TryAdd(file.Target, file);
        }
        using var zip = ZipFile.OpenRead(jar);
        await using (var stream = zip.GetEntry("install_profile.json")!.Open())
        {
            using var installer = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            foreach (var file in MinecraftLibraryResolver.Select(installer.RootElement, stage).Downloads)
                known.TryAdd(file.Target, file);
        }
        // 最终 profile 的所有依赖必须存在；安装器清单可能另含仅服务端使用的库，
        // 因此后者只校验本次客户端安装实际产出的文件。
        foreach (var item in MinecraftLibraryResolver.Select(profile, stage).Downloads)
            if (!File.Exists(item.Target)) throw new InvalidDataException("加载器客户端依赖缺失：" + item.Target);
        var result = new List<MinecraftDownload>();
        foreach (var path in Directory.EnumerateFiles(Path.Combine(stage, "libraries"), "*",
            new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
        {
            if (path.EndsWith(".cache", StringComparison.OrdinalIgnoreCase)) continue;
            if (known.TryGetValue(path, out var published))
            {
                if (!await MatchesSha1Async(path, published.Sha1, ct) || published.Size > 0 &&
                    new FileInfo(path).Length != published.Size)
                    throw new InvalidDataException("官方安装器依赖与发布哈希不一致：" + path);
                result.Add(published);
            }
            else
            {
                await using var input = File.OpenRead(path);
                var hash = Convert.ToHexString(await SHA1.HashDataAsync(input, ct));
                result.Add(new("", path, hash, input.Length));
            }
        }
        return result;
    }

    private static string ReadInstallerVersion(string jarPath, string game, string kind,
        string loader)
    {
        using var zip = ZipFile.OpenRead(jarPath);
        var entry = zip.GetEntry("install_profile.json") ??
            throw new InvalidDataException("安装器缺少 install_profile.json。");
        using var stream = entry.Open();
        using var document = JsonDocument.Parse(stream);
        var root = document.RootElement;
        var id = root.GetProperty("version").GetString() ?? "";
        if (root.GetProperty("minecraft").GetString() != game ||
            id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            id.Contains('/') || id.Contains('\\') || id is "" or "." or ".." ||
            (kind == "forge" && id != $"{game}-forge-{loader}") ||
            (kind == "neoforge" && game != "1.20.1" && id != $"neoforge-{loader}"))
            throw new InvalidDataException("安装器声明的游戏或加载器版本不匹配。");
        return id;
    }

    /// <summary>
    /// 官方安装器也会检查目标目录中已有的库。按嵌入清单的 SHA1 复制共享目录中
    /// 已下载的库，可避免对原版和其他加载器共有的依赖重复联网；任何不同哈希都
    /// 不复用，仍由官方安装器自行下载和校验。学习重点：集合去重、流与异步校验。
    /// </summary>
    private async Task SeedSharedLibrariesAsync(string jar, string stage, string game, CancellationToken ct)
    {
        using var archive = ZipFile.OpenRead(jar);
        foreach (var name in new[] { "version.json", "install_profile.json" })
        {
            var entry = archive.GetEntry(name);
            if (entry is null) continue;
            await using var stream = entry.Open();
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            foreach (var file in MinecraftLibraryResolver.Select(document.RootElement, stage).Downloads)
            {
                if (File.Exists(file.Target) || file.Sha1.Length != 40) continue;
                var relative = Path.GetRelativePath(Path.Combine(stage, "libraries"), file.Target);
                var shared = MinecraftLibraryResolver.SafeTarget(paths.LibrariesRoot, relative);
                if (!File.Exists(shared) || !await MatchesSha1Async(shared, file.Sha1, ct)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(file.Target)!);
                File.Copy(shared, file.Target);
            }
            if (name != "install_profile.json" ||
                !document.RootElement.TryGetProperty("data", out var data)) continue;
            // 处理器的 Mojang 映射等输入在 data 而非 libraries 清单里。只复用
            // 官方给出哈希的 data 项；NeoForge 的 MOJMAPS 则使用原版 JSON 的映射哈希。
            using var vanilla = JsonDocument.Parse(await File.ReadAllTextAsync(
                Path.Combine(paths.VersionRoot(game), game + ".json"), ct));
            foreach (var property in data.EnumerateObject())
            {
                if (!property.Value.TryGetProperty("client", out var client) ||
                    client.GetString() is not { } value || !value.StartsWith('[') || !value.EndsWith(']')) continue;
                string? hash = null;
                if (data.TryGetProperty(property.Name + "_SHA", out var sha) &&
                    sha.TryGetProperty("client", out var clientSha)) hash = clientSha.GetString()?.Trim('\'');
                else if (property.Name == "MOJMAPS" &&
                    vanilla.RootElement.GetProperty("downloads").TryGetProperty("client_mappings", out var mappings))
                    hash = mappings.GetProperty("sha1").GetString();
                if (hash?.Length != 40) continue;
                var target = MavenDataPath(stage, value[1..^1]);
                var shared = MinecraftLibraryResolver.SafeTarget(paths.Root, Path.GetRelativePath(stage, target));
                if (File.Exists(target) || !File.Exists(shared) || !await MatchesSha1Async(shared, hash, ct)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(shared, target);
            }
        }
    }

    private static string MavenDataPath(string root, string coordinate)
    {
        var extensionParts = coordinate.Split('@');
        var parts = extensionParts[0].Split(':');
        if (parts.Length is < 3 or > 4 || extensionParts.Length > 2 ||
            parts.Any(part => string.IsNullOrEmpty(part) || part.Contains('/') || part.Contains('\\')))
            throw new InvalidDataException("安装器 data Maven 坐标无效。");
        var extension = extensionParts.Length == 2 ? extensionParts[1] : "jar";
        var relative = parts[0].Replace('.', '/') + "/" + parts[1] + "/" + parts[2] + "/" +
            parts[1] + "-" + parts[2] + (parts.Length == 4 ? "-" + parts[3] : "") + "." + extension;
        return MinecraftLibraryResolver.SafeTarget(Path.Combine(root, "libraries"), relative);
    }

    private string JavaForVersion(string game)
    {
        var json = Path.Combine(paths.VersionRoot(game), game + ".json");
        using var document = JsonDocument.Parse(File.ReadAllText(json));
        var root = document.RootElement;
        var component = root.TryGetProperty("javaVersion", out var java) &&
            java.TryGetProperty("component", out var name)
            ? name.GetString() : "jre-legacy";
        var javaExe = Path.Combine(paths.RuntimeRoot, component ?? "jre-legacy", "bin", "java.exe");
        if (!File.Exists(javaExe))
            throw new FileNotFoundException("需要的 Java 运行环境尚未安装。", javaExe);
        return javaExe;
    }

    private static async Task RunInstallerAsync(string java, string installer, string stage,
        CancellationToken ct)
    {
        var info = new ProcessStartInfo(java)
        {
            WorkingDirectory = stage, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        info.ArgumentList.Add("-jar");
        info.ArgumentList.Add(installer);
        info.ArgumentList.Add("--installClient");
        info.ArgumentList.Add(stage);
        using var process = Process.Start(info) ??
            throw new InvalidOperationException("无法启动官方加载器安装器。");
        var tail = new ConcurrentQueue<string>();
        async Task CaptureAsync(StreamReader reader)
        {
            while (await reader.ReadLineAsync() is { } line)
            {
                tail.Enqueue(line);
                while (tail.Count > 20) tail.TryDequeue(out _);
            }
        }
        var stdout = CaptureAsync(process.StandardOutput);
        var stderr = CaptureAsync(process.StandardError);
        // Java 安装器内部也会联网；它的网络超时不受 HttpClient 控制，因此整个
        // 子进程另设上限。取消后杀死整个进程树，防止补丁处理器留在后台继续写入。
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(20));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            if (!ct.IsCancellationRequested)
                throw new InvalidOperationException("官方加载器安装器超过 20 分钟未完成，请检查网络后重试。");
            throw;
        }
        await Task.WhenAll(stdout, stderr);
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"官方安装器退出码 {process.ExitCode}：" +
                string.Join(" | ", tail.TakeLast(8)));
    }

    private static async Task<bool> MatchesSha1Async(string path, string expected,
        CancellationToken ct)
    {
        if (expected.Length != 40 || !expected.All(Uri.IsHexDigit)) return false;
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA1.HashDataAsync(stream, ct))
            .Equals(expected, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task CheckProfileConflictAsync(string path, string json,
        CancellationToken ct)
    {
        if (!File.Exists(path)) return;
        using var existing = JsonDocument.Parse(await File.ReadAllTextAsync(path, ct));
        using var incoming = JsonDocument.Parse(json);
        if (JsonSerializer.Serialize(existing.RootElement) !=
            JsonSerializer.Serialize(incoming.RootElement))
            throw new InvalidDataException("共享目录已有不同的同名加载器 profile：" + path);
    }

    private async Task CopyVerifiedAsync(string source, string target, string hash,
        CancellationToken ct)
    {
        if (File.Exists(target)) return; // 前面的预检已逐个比较官方 SHA1。
        paths.EnsureWritableParent(target);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temp = target + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            File.Copy(source, temp);
            if (!await MatchesSha1Async(temp, hash, ct))
                throw new InvalidDataException("复制后的加载器依赖 SHA1 不匹配：" + target);
            try { File.Move(temp, target, overwrite: false); }
            catch (IOException) when (File.Exists(target) &&
                MatchesSha1Async(target, hash, ct).GetAwaiter().GetResult()) { }
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private async Task SaveProfileAsync(string path, string json, CancellationToken ct)
    {
        if (File.Exists(path)) return;
        paths.EnsureWritableParent(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            await File.WriteAllTextAsync(temp, json, ct);
            try { File.Move(temp, path, overwrite: false); }
            catch (IOException) when (File.Exists(path))
            {
                await CheckProfileConflictAsync(path, json, ct);
            }
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
