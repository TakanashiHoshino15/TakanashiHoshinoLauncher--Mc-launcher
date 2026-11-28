using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace THL.Launcher.Services;

public sealed record ModpackRequirements(string ProjectId, string VersionId, string Name,
    string GameVersion, string? LoaderKind, string? LoaderVersion);

/// <summary>
/// Modrinth .mrpack 是 ZIP + 清单，不是一个可直接放进 mods 的文件。
/// 本类先核对游戏/加载器、逐项下载并校验哈希，再把 overrides 和客户端文件
/// 复制到指定实例。它复用 ResourceService 的项目 API 与下载锁，不修改其他实例。
/// 学习重点：partial class、ZipArchive、流式 SHA、路径验证和失败回滚。
/// </summary>
public sealed partial class ResourceService
{
    private static readonly HashSet<string> PackDownloadHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "cdn.modrinth.com", "github.com", "raw.githubusercontent.com", "gitlab.com",
        // GitHub 官方 release 下载常从 github.com 重定向到下面的资产域名。
        "release-assets.githubusercontent.com", "objects.githubusercontent.com"
    };
    private const long MaxPackFile = 2L * 1024 * 1024 * 1024;
    private const long MaxOverrideFile = 512L * 1024 * 1024;
    private const long MaxTotalFiles = 16L * 1024 * 1024 * 1024;

    /// <summary>
    /// 创建整合包独立实例之前，读取已经过 Modrinth 文件哈希校验的包清单。
    /// 返回明确的游戏/加载器版本，让协调模块先调用原版与加载器安装服务；
    /// 不从包里的任意地址下载 Java 或加载器。学习重点：公开 DTO、异步流与职责分层。
    /// </summary>
    public async Task<ModpackRequirements> ReadModpackRequirementsAsync(string projectId,
        string versionId, CancellationToken ct)
    {
        var project = await GetProjectAsync(projectId, ct);
        if (project.Kind != "modpack") throw new ArgumentException("此项目不是整合包。");
        var release = await GetReleaseByIdAsync(versionId, ct);
        if (release.ProjectId != project.Id) throw new InvalidDataException("发布版不属于所选项目。");
        var file = release.Files.FirstOrDefault(item => item.Primary &&
            item.Name.EndsWith(".mrpack", StringComparison.OrdinalIgnoreCase))
            ?? release.Files.FirstOrDefault(item =>
                item.Name.EndsWith(".mrpack", StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException("整合包发布版没有 .mrpack 文件。");
        var staging = CreatePackStagingDirectory();
        try
        {
            var target = Path.Combine(staging, "requirements.mrpack");
            await DownloadVerifiedAsync(file, "modpack", target, ct);
            using var archive = ZipFile.OpenRead(target);
            if (archive.Entries.Count is < 1 or > 5000)
                throw new InvalidDataException("整合包 ZIP 条目数量无效。");
            var indexEntry = archive.GetEntry("modrinth.index.json")
                ?? throw new InvalidDataException("整合包缺少 modrinth.index.json。");
            if (indexEntry.Length is < 2 or > 2 * 1024 * 1024)
                throw new InvalidDataException("整合包清单大小无效。");
            using var index = await ReadIndexAsync(indexEntry, ct);
            var dependencies = ReadPackDependencies(index.RootElement);
            if (!release.GameVersions.Contains(dependencies.GameVersion, StringComparer.Ordinal) ||
                dependencies.LoaderKind is not null &&
                !release.Loaders.Contains(dependencies.LoaderKind, StringComparer.OrdinalIgnoreCase))
                throw new InvalidDataException("整合包清单与发布版声明的游戏版本或加载器不一致。");
            return new(project.Id, release.Id, project.Title, dependencies.GameVersion,
                dependencies.LoaderKind, dependencies.LoaderVersion);
        }
        catch (JsonException ex) { throw new InvalidDataException("整合包清单格式错误。", ex); }
        finally
        {
            CleanupPackStaging(staging);
        }
    }

    private async Task<ResourceInstallResult> InstallModpackAsync(GameInstance instance, Project project,
        Release release, CancellationToken ct)
    {
        if (!release.GameVersions.Contains(instance.Version, StringComparer.Ordinal))
            throw new InvalidDataException("整合包发布版与此 Minecraft 版本不兼容。");
        if (instance.LoaderKind is not null &&
            !release.Loaders.Contains(instance.LoaderKind, StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException("整合包发布版与此实例的加载器不兼容。");
        var file = release.Files.FirstOrDefault(item => item.Primary &&
            item.Name.EndsWith(".mrpack", StringComparison.OrdinalIgnoreCase))
            ?? release.Files.FirstOrDefault(item =>
                item.Name.EndsWith(".mrpack", StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException("整合包发布版没有 .mrpack 文件。");

        var game = paths.InstanceRoot(instance.Id);
        var recordPath = Path.Combine(game, "thl-modpack.json");
        paths.EnsureWritableParent(recordPath);
        if (File.Exists(recordPath))
            throw new InvalidOperationException("此实例已安装整合包。请创建新实例以免混合两个整合包。");
        // 整合包需要可复现的独立实例；拒绝覆盖用户已有的 mod、世界或配置。
        // 只查看实例根级条目：根级加载器 profile 是安装加载器产生的已知文件。
        // 目录、链接或藏在子目录里的同名文件都视为用户数据，不递归跟随链接。
        if (Directory.Exists(game) && Directory.EnumerateFileSystemEntries(game)
            .Any(path => !File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 ||
                !IsLoaderProfileName(Path.GetFileName(path))))
            throw new InvalidOperationException("此实例已有游戏资料。请创建干净实例后安装整合包。");

        var staging = CreatePackStagingDirectory();
        var packFile = Path.Combine(staging, "pack.mrpack");
        var planned = new Dictionary<string, PackStagedFile>(StringComparer.OrdinalIgnoreCase);
        var skippedOptional = 0;
        try
        {
            await DownloadVerifiedAsync(file, "modpack", packFile, ct);
            using var archive = ZipFile.OpenRead(packFile);
            if (archive.Entries.Count is < 1 or > 5000)
                throw new InvalidDataException("整合包 ZIP 条目数量无效。");
            var indexEntry = archive.GetEntry("modrinth.index.json")
                ?? throw new InvalidDataException("整合包缺少 modrinth.index.json。");
            if (indexEntry.Length is < 2 or > 2 * 1024 * 1024)
                throw new InvalidDataException("整合包清单大小无效。");
            using var index = await ReadIndexAsync(indexEntry, ct);
            CheckPackCompatibility(index.RootElement, instance);

            var files = index.RootElement.GetProperty("files").EnumerateArray().ToArray();
            if (files.Length > 4000) throw new InvalidDataException("整合包引用文件过多。");
            long totalSize = 0;
            for (var i = 0; i < files.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                var entry = files[i];
                var clientSide = entry.TryGetProperty("env", out var env) &&
                    env.TryGetProperty("client", out var client) ? client.GetString() : "required";
                if (clientSide is "unsupported" or "optional")
                {
                    if (clientSide == "optional") skippedOptional++;
                    continue;
                }
                if (clientSide != "required")
                    throw new InvalidDataException("整合包文件的客户端环境标记无效。");
                var relative = entry.GetProperty("path").GetString() ?? "";
                var target = SafePackTarget(game, relative);
                if (planned.ContainsKey(target))
                    throw new InvalidDataException("整合包存在重复目标路径：" + relative);
                var size = entry.GetProperty("fileSize").GetInt64();
                if (size is < 1 or > MaxPackFile || totalSize > MaxTotalFiles - size)
                    throw new InvalidDataException("整合包引用文件大小超出限制。");
                totalSize += size;
                var hashes = entry.GetProperty("hashes");
                var sha1 = RequiredHash(hashes, "sha1", 40);
                var sha512 = RequiredHash(hashes, "sha512", 128);
                var urls = entry.GetProperty("downloads").EnumerateArray()
                    .Select(value => value.GetString() ?? "").ToArray();
                if (urls.Length is < 1 or > 10)
                    throw new InvalidDataException("整合包文件没有合法的下载地址。");
                var stagePath = Path.Combine(staging, "remote-" + i);
                await DownloadPackFileAsync(urls, size, sha1, sha512, stagePath, ct);
                planned.Add(target, new(relative, stagePath, target));
            }

            // 规范中的 overrides 适用于客户端与服务端；client-overrides 随后覆盖
            // 同名的普通覆盖文件。server-overrides 只给专用服务器，客户端不读取。
            var overrideNumber = 0;
            foreach (var prefix in new[] { "overrides/", "client-overrides/" })
            foreach (var zipEntry in archive.Entries.Where(item =>
                item.FullName.StartsWith(prefix, StringComparison.Ordinal)))
            {
                if (zipEntry.FullName.EndsWith('/')) continue;
                var relative = zipEntry.FullName[prefix.Length..];
                var target = SafePackTarget(game, relative);
                if (zipEntry.Length > MaxOverrideFile || totalSize > MaxTotalFiles - zipEntry.Length)
                    throw new InvalidDataException("整合包覆盖文件大小超出限制。");
                totalSize += zipEntry.Length;
                if (planned.TryGetValue(target, out var existing) &&
                    !existing.StagePath.Contains("override-", StringComparison.Ordinal))
                    throw new InvalidDataException("覆盖文件与远程文件使用相同目标：" + relative);
                // planned.Count 在同名 client-overrides 替换时不会增加，不能当作文件序号。
                var stagePath = Path.Combine(staging, "override-" + overrideNumber++);
                await using (var source = zipEntry.Open())
                await using (var output = new FileStream(stagePath, FileMode.CreateNew,
                    FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous))
                {
                    // ZIP 元数据的 Length 也来自下载文件；逐块限流，避免长度作假的压缩包耗尽磁盘。
                    var buffer = new byte[65536];
                    long copied = 0;
                    int read;
                    while ((read = await source.ReadAsync(buffer, ct)) != 0)
                    {
                        copied += read;
                        if (copied > zipEntry.Length || copied > MaxOverrideFile)
                            throw new InvalidDataException("整合包覆盖文件超过声明大小：" + relative);
                        await output.WriteAsync(buffer.AsMemory(0, read), ct);
                    }
                    if (copied != zipEntry.Length)
                        throw new InvalidDataException("整合包覆盖文件长度不符：" + relative);
                }
                planned[target] = new(relative, stagePath, target);
            }
            if (planned.Count == 0)
                throw new InvalidDataException("此整合包没有需要安装的客户端文件。");

            // 全部下载和校验完成后才提交。任一目标已存在就拒绝，不覆盖存档。
            foreach (var item in planned.Values)
            {
                paths.EnsureWritableParent(item.Target);
                if (File.Exists(item.Target) || Directory.Exists(item.Target))
                    throw new InvalidOperationException("实例已有同名文件，未覆盖：" + item.RelativePath);
            }
            var moved = new List<string>();
            try
            {
                foreach (var item in planned.Values)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(item.Target)!);
                    File.Move(item.StagePath, item.Target, overwrite: false);
                    moved.Add(item.Target);
                }
                var summary = new
                {
                    projectId = project.Id, versionId = release.Id, name = project.Title,
                    gameVersion = instance.Version, loader = instance.LoaderKind,
                    loaderVersion = instance.LoaderVersion,
                    files = planned.Values.Select(item => item.RelativePath).ToArray(),
                    installedAt = DateTimeOffset.UtcNow
                };
                File.WriteAllText(recordPath + ".tmp", JsonSerializer.Serialize(summary, JsonOptions));
                File.Move(recordPath + ".tmp", recordPath, overwrite: false);
            }
            catch
            {
                foreach (var path in moved) if (File.Exists(path)) File.Delete(path);
                if (File.Exists(recordPath + ".tmp")) File.Delete(recordPath + ".tmp");
                throw;
            }
            return new(instance.Id, project.Id, release.Id, "modpack",
                planned.Values.Select(item => item.Target).ToArray(), [],
                $"整合包已安装到独立实例，包含 {planned.Count} 个客户端文件。" +
                (skippedOptional > 0 ? $" 已跳过 {skippedOptional} 个可选文件。" : ""));
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("整合包清单格式错误。", ex);
        }
        finally
        {
            CleanupPackStaging(staging);
        }
    }

    private static async Task<JsonDocument> ReadIndexAsync(ZipArchiveEntry entry, CancellationToken ct)
    {
        await using var stream = entry.Open();
        await using var bounded = new MemoryStream();
        var buffer = new byte[65536];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) != 0)
        {
            if (bounded.Length + read > 2 * 1024 * 1024)
                throw new InvalidDataException("整合包清单超过 2 MiB 限制。");
            await bounded.WriteAsync(buffer.AsMemory(0, read), ct);
        }
        bounded.Position = 0;
        var document = await JsonDocument.ParseAsync(bounded, cancellationToken: ct);
        try
        {
            ValidatePackFileEntries(document.RootElement);
            return document;
        }
        catch { document.Dispose(); throw; }
    }

    private static void ValidatePackFileEntries(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("files", out var files) ||
            files.ValueKind != JsonValueKind.Array || files.GetArrayLength() > 4000)
            throw new InvalidDataException("整合包文件清单缺失、格式无效或条目过多。");
        foreach (var file in files.EnumerateArray())
        {
            if (file.ValueKind != JsonValueKind.Object ||
                !file.TryGetProperty("path", out var path) || path.ValueKind != JsonValueKind.String ||
                !file.TryGetProperty("fileSize", out var size) || size.ValueKind != JsonValueKind.Number ||
                !size.TryGetInt64(out var bytes) || bytes is < 1 or > MaxPackFile ||
                !file.TryGetProperty("hashes", out var hashes) || hashes.ValueKind != JsonValueKind.Object ||
                !file.TryGetProperty("downloads", out var downloads) || downloads.ValueKind != JsonValueKind.Array ||
                downloads.GetArrayLength() is < 1 or > 10 ||
                downloads.EnumerateArray().Any(value => value.ValueKind != JsonValueKind.String))
                throw new InvalidDataException("整合包文件条目缺少有效路径、大小、哈希或下载地址。");
            RequiredHash(hashes, "sha1", 40);
            RequiredHash(hashes, "sha512", 128);
            if (file.TryGetProperty("env", out var env) &&
                (env.ValueKind != JsonValueKind.Object || env.TryGetProperty("client", out var client) &&
                    (client.ValueKind != JsonValueKind.String ||
                     client.GetString() is not ("required" or "optional" or "unsupported"))))
                throw new InvalidDataException("整合包文件的客户端环境标记无效。");
        }
    }

    private string CreatePackStagingDirectory()
    {
        // 包体和临时下载也留在 .minecraft；StateRoot 只保存 THL 的账户与设置。
        var staging = Path.Combine(paths.Root, "THL", "modpack-staging", Guid.NewGuid().ToString("N"));
        paths.EnsureWritableParent(Path.Combine(staging, ".thl-stage-check"));
        Directory.CreateDirectory(staging);
        return staging;
    }

    private void CleanupPackStaging(string staging)
    {
        var parent = Path.GetFullPath(Path.Combine(paths.Root, "THL", "modpack-staging")) +
            Path.DirectorySeparatorChar;
        var target = Path.GetFullPath(staging);
        if (!target.StartsWith(parent, StringComparison.OrdinalIgnoreCase) ||
            Path.GetRelativePath(parent, target).Contains(Path.DirectorySeparatorChar)) return;
        try
        {
            // 删除前重新检查父目录链，拒绝通过链接走出刚创建的随机临时目录。
            paths.EnsureWritableParent(Path.Combine(target, ".thl-stage-check"));
            if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (InvalidDataException) { }
    }

    private static bool IsLoaderProfileName(string name) => name is
        "fabric-profile.json" or "quilt-profile.json" or "forge-profile.json" or "neoforge-profile.json";

    private static void CheckPackCompatibility(JsonElement index, GameInstance instance)
    {
        var requirements = ReadPackDependencies(index);
        if (requirements.GameVersion != instance.Version)
            throw new InvalidDataException("整合包指定的 Minecraft 版本与实例不一致。");
        if (requirements.LoaderKind != instance.LoaderKind || requirements.LoaderVersion != instance.LoaderVersion)
            throw new InvalidOperationException("整合包指定的加载器及版本与实例不一致。请先创建匹配的干净实例。");
    }

    private static PackDependencies ReadPackDependencies(JsonElement index)
    {
        if (index.ValueKind != JsonValueKind.Object ||
            !index.TryGetProperty("formatVersion", out var format) || format.ValueKind != JsonValueKind.Number ||
            !format.TryGetInt32(out var number) ||
            number != 1 || !index.TryGetProperty("game", out var game) ||
            game.ValueKind != JsonValueKind.String || game.GetString() != "minecraft")
            throw new InvalidDataException("只支持 Minecraft .mrpack 格式版本 1。");
        if (!index.TryGetProperty("dependencies", out var dependencies) ||
            dependencies.ValueKind != JsonValueKind.Object ||
            !dependencies.TryGetProperty("minecraft", out var minecraft) ||
            minecraft.ValueKind != JsonValueKind.String || !IsVersionValue(minecraft.GetString()))
            throw new InvalidDataException("整合包缺少有效的 Minecraft 版本。");
        var requiredLoader = new[] { (Key: "fabric-loader", Kind: "fabric"),
            (Key: "quilt-loader", Kind: "quilt"), (Key: "forge", Kind: "forge"),
            (Key: "neoforge", Kind: "neoforge") }
            .Where(item => dependencies.TryGetProperty(item.Key, out _)).ToArray();
        if (requiredLoader.Length > 1)
            throw new InvalidDataException("整合包同时要求多个加载器，无法安全安装。");
        foreach (var property in dependencies.EnumerateObject())
            if (property.Name is not ("minecraft" or "fabric-loader" or "quilt-loader" or
                "forge" or "neoforge"))
                throw new NotSupportedException("整合包需要尚未支持的依赖：" + property.Name);
        string? loaderVersion = null;
        if (requiredLoader.Length == 1)
        {
            var loader = dependencies.GetProperty(requiredLoader[0].Key);
            if (loader.ValueKind != JsonValueKind.String || !IsVersionValue(loader.GetString()))
                throw new InvalidDataException("整合包缺少有效的加载器精确版本。");
            loaderVersion = loader.GetString();
        }
        return new(minecraft.GetString()!, requiredLoader.Length == 1 ? requiredLoader[0].Kind : null,
            loaderVersion);
    }

    private static bool IsVersionValue(string? value) => value is { Length: > 0 and <= 100 } &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-' or '+');

    private static string RequiredHash(JsonElement hashes, string name, int length)
    {
        var hash = hashes.TryGetProperty(name, out var property) &&
            property.ValueKind == JsonValueKind.String ? property.GetString() ?? "" : "";
        if (hash.Length != length || !hash.All(Uri.IsHexDigit))
            throw new InvalidDataException("整合包文件缺少有效 " + name.ToUpperInvariant() + " 哈希。");
        return hash;
    }

    private static string SafePackTarget(string game, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || relative.Length > 250 ||
            relative.Contains('\\') || relative.StartsWith('/') || relative.Contains(':'))
            throw new InvalidDataException("整合包文件路径无效。");
        var parts = relative.Split('/');
        if (parts.Any(part => part is "" or "." or ".." || part.EndsWith(' ') ||
            part.EndsWith('.') || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            IsWindowsReservedName(part)))
            throw new InvalidDataException("整合包文件路径不安全：" + relative);
        if (new[] { "THL", "versions", "assets", "libraries", "runtime", "saves" }
                .Contains(parts[0], StringComparer.OrdinalIgnoreCase) ||
            new[] { "thl-resources.json", "thl-modpack.json" }
                .Contains(parts[^1], StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException("整合包不能写入游戏核心文件或已有存档：" + relative);
        return MinecraftLibraryResolver.SafeTarget(game, relative);
    }

    // Windows 会把 CON.txt 也当作设备名；逐段检查才能避免下载时意外打开系统设备。
    private static bool IsWindowsReservedName(string part)
    {
        var stem = part.Split('.')[0].ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
                stem.StartsWith("LPT", StringComparison.Ordinal)) && stem[3] is >= '1' and <= '9';
    }

    private async Task DownloadPackFileAsync(string[] urls, long size, string sha1,
        string sha512, string target, CancellationToken ct)
    {
        Exception? last = null;
        // CDN 偶尔接受请求但正文断流；同一上游地址最多重试三次，依然逐次校验哈希。
        foreach (var address in urls.SelectMany(address => Enumerable.Repeat(address, 3)))
        {
            if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
                uri.Scheme != "https" || !PackDownloadHosts.Contains(uri.Host))
                continue;
            try
            {
                using var response = await GetPackResponseAsync(uri, ct);
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength is long declared && declared != size)
                    throw new InvalidDataException("整合包引用文件的响应长度不符。");
                await using (var source = await response.Content.ReadAsStreamAsync(ct))
                await using (var output = new FileStream(target, FileMode.CreateNew,
                    FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous))
                {
                    var buffer = new byte[65536];
                    long total = 0;
                    int read;
                    while ((read = await ReadDownloadChunkAsync(source, buffer, ct, total == 0)) != 0)
                    {
                        total += read;
                        if (total > size) throw new InvalidDataException("整合包引用文件超过声明大小。");
                        await output.WriteAsync(buffer.AsMemory(0, read), ct);
                    }
                    if (total != size) throw new InvalidDataException("整合包引用文件大小不符。");
                }
                await using (var input = File.OpenRead(target))
                    if (!Convert.ToHexString(await SHA512.HashDataAsync(input, ct))
                        .Equals(sha512, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("整合包引用文件 SHA512 校验失败。");
                await using (var input = File.OpenRead(target))
                    if (!Convert.ToHexString(await SHA1.HashDataAsync(input, ct))
                        .Equals(sha1, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("整合包引用文件 SHA1 校验失败。");
                return;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException)
            {
                last = ex;
                if (File.Exists(target)) File.Delete(target);
            }
        }
        throw new InvalidDataException("整合包引用文件没有可用的受信下载地址，或下载校验失败。", last);
    }

    private async Task<HttpResponseMessage> GetPackResponseAsync(Uri uri, CancellationToken ct)
    {
        for (var hop = 0; hop < 6; hop++)
        {
            if (uri.Scheme != "https" || !PackDownloadHosts.Contains(uri.Host))
                throw new InvalidDataException("整合包下载重定向到未允许的域名。");
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd("THL-Launcher/0.5 (local desktop client)");
            var response = await (_testCdnClient ?? CdnClient).SendAsync(request,
                HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
            {
                var location = response.Headers.Location
                    ?? throw new InvalidDataException("整合包下载重定向缺少地址。");
                uri = location.IsAbsoluteUri ? location : new Uri(uri, location);
                response.Dispose();
                continue;
            }
            return response;
        }
        throw new InvalidDataException("整合包下载重定向次数过多。");
    }

    private sealed record PackStagedFile(string RelativePath, string StagePath, string Target);
    private sealed record PackDependencies(string GameVersion, string? LoaderKind, string? LoaderVersion);
}
