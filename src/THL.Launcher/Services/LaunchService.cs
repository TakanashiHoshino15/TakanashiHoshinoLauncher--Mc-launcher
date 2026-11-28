using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace THL.Launcher.Services;

// 正版身份只由 MicrosoftAuthService 在完成 Minecraft Java 所有权验证后构造；
// 离线身份只由本服务根据 AppStore 中已创建的本地名称构造。
// 网页仅传账户 ID，绝不能把 access token 从浏览器送进启动接口。
public sealed record LaunchIdentity(string Name, string Uuid, string AccessToken,
    string UserType, string ClientId, string Xuid);

public sealed record LaunchJob(Guid Id, Guid InstanceId, string Version, string State,
    DateTimeOffset StartedAt, int? Pid, int? ExitCode, string? Error,
    string? LogFile = null);

public sealed record LaunchLog(Guid JobId, string Path, string Text);

/// <summary>
/// 把已安装的官方版本 JSON 翻译成 Java 进程参数，并观察进程退出。
/// 它只负责启动，不负责下载或登录：文件由 DownloadService 安装；正版身份由
/// MicrosoftAuthService 验证，离线身份从 AppStore 读取。学习重点：JsonDocument、集合、进程与异步任务。
/// </summary>
public sealed class LaunchService(AppStore store, FabricService fabric, QuiltService quilt,
    LauncherSettingsService settings, GamePaths paths, ModpackInstallCoordinator modpacks)
{
    private readonly ConcurrentDictionary<Guid, LaunchJob> _jobs = new();
    private readonly ConcurrentDictionary<Guid, byte> _runningInstances = new();
    private readonly string _dataRoot = paths.Root;
    private readonly string _logRoot = Path.Combine(paths.StateRoot, "logs", "launches");

    public IEnumerable<LaunchJob> Jobs => _jobs.Values.OrderByDescending(x => x.StartedAt);

    // 网页只传启动任务 GUID，不能自行指定日志文件路径。日志由服务端保存并按任务读取。
    public LaunchLog? ReadLog(Guid jobId)
    {
        if (!_jobs.TryGetValue(jobId, out var job) || job.LogFile is null) return null;
        var path = Path.Combine(_logRoot, jobId.ToString("N") + ".log");
        return File.Exists(path) ? new LaunchLog(jobId, path, File.ReadAllText(path)) : null;
    }

    public async Task<LaunchJob> LaunchAsync(Guid instanceId, LaunchIdentity identity, CancellationToken ct)
    {
        // 此入口专供正版启动；调用者还必须在 MicrosoftAuthService 中验证所有权。
        if (string.IsNullOrWhiteSpace(identity.AccessToken) || identity.UserType != "msa" ||
            !Regex.IsMatch(identity.Name, "^[A-Za-z0-9_]{3,16}$") ||
            !Regex.IsMatch(identity.Uuid, "^[0-9a-fA-F-]{32,36}$"))
            throw new ArgumentException("需要已验证的 Minecraft Java 正版账号。");
        return await LaunchProcessAsync(instanceId, identity, ct);
    }

    /// <summary>
    /// 用本地离线名称启动已安装的游戏。这里按账户 ID 从 AppStore 取名称，
    /// 而不是信任浏览器传来的名称或令牌；离线身份不能用于正版服务器鉴权。
    /// UUID 使用 Java 版常见的 OfflinePlayer 名称算法，保证同名每次启动一致。
    /// </summary>
    public Task<LaunchJob> LaunchOfflineAsync(Guid instanceId, Guid accountId, CancellationToken ct)
    {
        var account = store.Read().Accounts.FirstOrDefault(x => x.Id == accountId)
            ?? throw new ArgumentException("找不到本地离线名称，请先到账户页创建。");
        if (!Regex.IsMatch(account.Name, "^[A-Za-z0-9_]{3,16}$"))
            throw new InvalidDataException("本地离线名称无效，请重新创建账户。");
        var identity = new LaunchIdentity(account.Name, OfflineUuid(account.Name), "0",
            "legacy", "", "0");
        return LaunchProcessAsync(instanceId, identity, ct);
    }

    // 两种身份共用同一份文件校验与 Java 启动计划，避免离线模式漏掉依赖检查。
    private async Task<LaunchJob> LaunchProcessAsync(Guid instanceId, LaunchIdentity identity,
        CancellationToken ct)
    {
        if (!_runningInstances.TryAdd(instanceId, 0))
            throw new InvalidOperationException("此游戏实例已在运行。");

        try
        {
            var instance = store.Read().Instances.FirstOrDefault(x => x.Id == instanceId)
                ?? throw new ArgumentException("找不到游戏实例。");
            if (modpacks.Jobs.Any(job => job.InstanceId == instanceId &&
                job.State is "queued" or "running"))
                throw new InvalidOperationException("整合包仍在安装，请等待文件校验全部完成。");
            if (instance.State != "已安装")
                throw new InvalidOperationException("游戏尚未完整安装。请完成安装或重试修复。");

            var plan = await PrepareAsync(instance, identity, ct);
            var start = new ProcessStartInfo(plan.JavaExecutable)
            {
                WorkingDirectory = plan.GameDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                // Java/Fabric 的本地化错误可能含中文；按 UTF-8 读取，避免保存为乱码。
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            // ArgumentList 逐个传入参数，Windows 路径里有空格时无需自己拼接引号。
            foreach (var arg in plan.Arguments) start.ArgumentList.Add(arg);
            var startedAt = DateTimeOffset.UtcNow;
            var process = Process.Start(start) ?? throw new InvalidOperationException("Java 进程未能启动。");
            var job = new LaunchJob(Guid.NewGuid(), instanceId, instance.Version, "running",
                startedAt, process.Id, null, null);
            _jobs[job.Id] = job;
            // 离线占位值是单个字符 0，不能按令牌处理，否则会把日志中的所有 0 都替换掉。
            _ = ObserveProcessAsync(process, job, plan.GameDirectory,
                identity.UserType == "msa" ? identity.AccessToken : null);
            return job;
        }
        catch
        {
            _runningInstances.TryRemove(instanceId, out _);
            throw;
        }
    }

    private static string OfflineUuid(string name)
    {
        // Java UUID.nameUUIDFromBytes 先做 MD5，再设置版本 3 和 RFC 4122 variant。
        // 直接使用字节转十六进制，避免 .NET Guid 的混合端序改变 Minecraft UUID。
        var bytes = MD5.HashData(Encoding.UTF8.GetBytes("OfflinePlayer:" + name));
        bytes[6] = (byte)((bytes[6] & 0x0f) | 0x30);
        bytes[8] = (byte)((bytes[8] & 0x3f) | 0x80);
        return Convert.ToHexStringLower(bytes);
    }

    private async Task<LaunchPlan> PrepareAsync(GameInstance instance, LaunchIdentity identity,
        CancellationToken ct)
    {
        var versionDir = paths.VersionRoot(instance.Version);
        var metadataPath = Path.Combine(versionDir, instance.Version + ".json");
        var clientJar = Path.Combine(versionDir, instance.Version + ".jar");
        RequireFile(metadataPath, "版本元数据");
        RequireFile(clientJar, "游戏客户端");
        await using var stream = File.OpenRead(metadataPath);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var version = document.RootElement;
        if (GetString(version, "id") != instance.Version)
            throw new InvalidDataException("版本元数据与实例不一致，请重新安装。");

        // 加载器 profile 只描述在原版之上的差异。先读原版 JSON，再把加载器的
        // 库、JVM 参数和入口类叠加进启动计划；学习 JsonDocument 与可空引用。
        if (instance.LoaderKind is not (null or "fabric" or "quilt" or "forge" or "neoforge"))
            throw new NotSupportedException("此实例的模组加载器尚未支持启动。");
        var profilePath = instance.LoaderKind switch
        {
            "fabric" => paths.FabricProfilePath(instance.Id),
            "quilt" => Path.Combine(paths.InstanceRoot(instance.Id), "quilt-profile.json"),
            "forge" => Path.Combine(paths.InstanceRoot(instance.Id), "forge-profile.json"),
            "neoforge" => Path.Combine(paths.InstanceRoot(instance.Id), "neoforge-profile.json"),
            _ => null
        };
        using var loaderDocument = profilePath is not null
            ? JsonDocument.Parse(File.ReadAllText(profilePath)) : null;
        var loaderProfile = loaderDocument?.RootElement;
        var expectedIds = instance.LoaderKind switch
        {
            "forge" => new[] { $"{instance.Version}-forge-{instance.LoaderVersion}" },
            "neoforge" => new[] { $"neoforge-{instance.LoaderVersion}",
                $"{instance.Version}-forge-{instance.LoaderVersion}" },
            null => Array.Empty<string>(),
            _ => new[] { $"{instance.LoaderKind}-loader-{instance.LoaderVersion}-{instance.Version}" }
        };
        if (loaderProfile is { } profile &&
            (GetString(profile, "inheritsFrom") != instance.Version ||
             !expectedIds.Contains(GetString(profile, "id"), StringComparer.Ordinal)))
            throw new InvalidDataException("加载器 profile 与游戏实例不一致，请重新安装加载器。");
        if (instance.LoaderKind is "forge" or "neoforge")
        {
            // NeoForge 的补丁客户端等文件由加载器按路径读取，未全部列入 classpath。
            // 安装服务记录本次产物的复制哈希，启动前核对，避免“已安装”却缺少隐藏依赖。
            var manifestFile = ForgeFamilyService.ManifestPath(paths, instance.Id, instance.LoaderKind);
            RequireFile(manifestFile, "加载器安装记录");
            var manifest = JsonSerializer.Deserialize<ForgeInstalledManifest>(
                await File.ReadAllTextAsync(manifestFile, ct))
                ?? throw new InvalidDataException("加载器安装记录为空，请重装加载器。");
            if (manifest.LoaderKind != instance.LoaderKind || manifest.GameVersion != instance.Version ||
                manifest.LoaderVersion != instance.LoaderVersion || manifest.Files.Length == 0)
                throw new InvalidDataException("加载器安装记录与实例不一致，请重装加载器。");
            foreach (var file in manifest.Files)
            {
                var path = MinecraftLibraryResolver.SafeTarget(paths.Root, file.Path);
                RequireFile(path, "加载器运行时依赖");
                await using var input = File.OpenRead(path);
                if (input.Length != file.Size || !Convert.ToHexString(
                    await System.Security.Cryptography.SHA1.HashDataAsync(input, ct))
                    .Equals(file.Sha1, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("加载器运行时依赖已损坏，请重装加载器：" + path);
            }
        }

        // 安装与启动共用同一套官方 rules 解释器，避免出现“下载了 A，启动要 B”。
        var libraries = MinecraftLibraryResolver.Select(version, _dataRoot);
        var loaderLibraries = loaderProfile is { } overlay
            ? instance.LoaderKind switch
            {
                "quilt" => overlay.GetProperty("libraries").EnumerateArray()
                    .Select(quilt.LibraryPath).ToArray(),
                "fabric" => overlay.GetProperty("libraries").EnumerateArray()
                    .Select(fabric.LibraryPath).ToArray(),
                // Forge 家族的 profile 带明确的 downloads.artifact.path；复用
                // 原版解析器，以便带 classifier 的库也按官方路径解析。
                "forge" or "neoforge" => MinecraftLibraryResolver.Select(overlay,
                    _dataRoot).Classpath.ToArray(),
                _ => Array.Empty<string>()
            }
            : Enumerable.Empty<string>();
        // 旧式 classifier 原生 JAR 也放进 classpath；新版原生 JAR 常已在普通
        // artifact 中，Distinct 去重后只传一次。两类文件都由安装器校验并解压。
        // inheritsFrom 允许加载器替换同一 Maven artifact 的版本。只按完整路径去重
        // 会同时留下 guava/ASM 等两个版本；这里先放加载器，再按 group/artifact/
        // classifier 去重，保留它明确指定的版本。原生 classifier 与普通 JAR 仍分开。
        var classpathFiles = loaderLibraries.Concat(libraries.Classpath).Concat(libraries.NativeArchives)
            .GroupBy(MavenArtifactKey, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First()).Append(clientJar).ToArray();
        foreach (var path in classpathFiles) RequireFile(path, "游戏依赖库");
        var classpath = string.Join(Path.PathSeparator, classpathFiles);
        var nativesDir = paths.NativeRoot(instance.Version);
        if (!Directory.Exists(nativesDir))
            throw new FileNotFoundException("原生库目录缺失，请重试安装。", nativesDir);

        var assetId = version.TryGetProperty("assetIndex", out var assetIndex)
            ? GetString(assetIndex, "id") : GetString(version, "assets");
        if (string.IsNullOrWhiteSpace(assetId))
            throw new InvalidDataException("官方版本元数据没有资源索引 ID。");
        RequireFile(Path.Combine(_dataRoot, "assets", "indexes", assetId + ".json"), "资源索引");

        var component = version.TryGetProperty("javaVersion", out var javaVersion)
            ? GetString(javaVersion, "component") : "jre-legacy";
        if (string.IsNullOrWhiteSpace(component)) component = "jre-legacy";
        var javaExe = Path.Combine(_dataRoot, "runtime", component, "bin", "java.exe");
        RequireFile(javaExe, "Java 运行环境");

        // 每个实例单独保存存档、配置与未来的模组；共享只读版本、库和资源缓存。
        var gameDir = paths.InstanceRoot(instance.Id);
        Directory.CreateDirectory(gameDir);
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["natives_directory"] = nativesDir,
            ["launcher_name"] = "THL",
            ["launcher_version"] = "0.5",
            ["classpath"] = classpath,
            ["classpath_separator"] = Path.PathSeparator.ToString(),
            ["library_directory"] = Path.Combine(_dataRoot, "libraries"),
            ["auth_player_name"] = identity.Name,
            ["version_name"] = loaderProfile is { } profileVersion
                ? GetString(profileVersion, "id")! : instance.Version,
            ["game_directory"] = gameDir,
            ["assets_root"] = Path.Combine(_dataRoot, "assets"),
            ["assets_index_name"] = assetId,
            ["auth_uuid"] = identity.Uuid.Replace("-", ""),
            ["auth_access_token"] = identity.AccessToken,
            ["auth_session"] = identity.AccessToken,
            ["user_type"] = identity.UserType,
            ["version_type"] = GetString(version, "type") ?? "release",
            ["user_properties"] = "{}",
            ["game_assets"] = Path.Combine(_dataRoot, "assets", "virtual", "legacy"),
            ["clientid"] = identity.ClientId,
            ["auth_xuid"] = identity.Xuid
        };

        // -Xmx 控制 Java 堆上限。值来自已验证的本机设置，而不是启动请求里的任意字符串。
        var preferences = settings.Read();
        var args = new List<string> { "-Xms512M", $"-Xmx{preferences.MemoryMb}M" };
        if (version.TryGetProperty("arguments", out var modern))
        {
            if (modern.TryGetProperty("jvm", out var jvm)) AddArguments(args, jvm, values);
            else AddLegacyJvm(args, nativesDir, classpath);
        }
        else AddLegacyJvm(args, nativesDir, classpath);

        if (loaderProfile is { } profileJvm &&
            profileJvm.TryGetProperty("arguments", out var loaderArguments) &&
            loaderArguments.TryGetProperty("jvm", out var loaderJvm))
            AddArguments(args, loaderJvm, values);

        if (version.TryGetProperty("logging", out var logging) &&
            logging.TryGetProperty("client", out var clientLogging) &&
            clientLogging.TryGetProperty("file", out var logFile))
        {
            var logId = GetString(logFile, "id") ?? throw new InvalidDataException("日志配置缺少 ID。");
            var logPath = Path.Combine(_dataRoot, "assets", "log_configs", logId);
            RequireFile(logPath, "日志配置");
            var logArgument = GetString(clientLogging, "argument");
            if (!string.IsNullOrWhiteSpace(logArgument))
                args.Add(logArgument.Replace("${path}", logPath, StringComparison.Ordinal));
        }

        var mainClass = loaderProfile is { } profileMain
            ? GetString(profileMain, "mainClass") : GetString(version, "mainClass");
        mainClass = mainClass
            ?? throw new InvalidDataException("官方版本元数据没有入口类。");
        args.Add(mainClass);
        if (version.TryGetProperty("arguments", out modern) &&
            modern.TryGetProperty("game", out var gameArgs))
        {
            AddArguments(args, gameArgs, values);
            // 现代官方版本认识 --width/--height；旧式 minecraftArguments 未必认识，
            // 因此不向 Beta/Alpha 等旧版强加窗口参数。
            if (!args.Contains("--width", StringComparer.Ordinal))
            {
                args.Add("--width");
                args.Add(preferences.WindowWidth.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            if (!args.Contains("--height", StringComparer.Ordinal))
            {
                args.Add("--height");
                args.Add(preferences.WindowHeight.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
        }
        else if (version.TryGetProperty("minecraftArguments", out var legacy))
        {
            // 老版本把所有游戏参数放在一个字符串里。先按空格分词，再替换路径；
            // 替换后路径中的空格不会被再次切开。
            foreach (var token in legacy.GetString()!.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                args.Add(Replace(token, values));
        }
        else throw new InvalidDataException("版本元数据没有可识别的游戏启动参数。");
        if (loaderProfile is { } profileGame &&
            profileGame.TryGetProperty("arguments", out var loaderGameArguments) &&
            loaderGameArguments.TryGetProperty("game", out var loaderGame))
            AddArguments(args, loaderGame, values);
        return new LaunchPlan(javaExe, gameDir, args);
    }

    private static void AddLegacyJvm(List<string> args, string nativesDir, string classpath)
    {
        args.Add("-Djava.library.path=" + nativesDir);
        args.Add("-cp");
        args.Add(classpath);
    }

    private static string MavenArtifactKey(string path)
    {
        var versionDirectory = Directory.GetParent(path);
        var artifactDirectory = versionDirectory?.Parent;
        if (versionDirectory is null || artifactDirectory is null) return path;
        var prefix = artifactDirectory.Name + "-" + versionDirectory.Name;
        var file = Path.GetFileName(path);
        if (!file.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return path;
        // 后缀包含 classifier 与扩展名，例如 -natives-windows.jar，不能丢弃。
        return artifactDirectory.FullName + "|" + file[prefix.Length..];
    }

    private static void AddArguments(List<string> target, JsonElement entries,
        IReadOnlyDictionary<string, string> values)
    {
        foreach (var entry in entries.EnumerateArray())
        {
            if (entry.ValueKind == JsonValueKind.String)
            {
                target.Add(Replace(entry.GetString()!, values));
                continue;
            }
            if (!MinecraftLibraryResolver.IsAllowed(entry)) continue;
            var value = entry.GetProperty("value");
            if (value.ValueKind == JsonValueKind.String)
                target.Add(Replace(value.GetString()!, values));
            else if (value.ValueKind == JsonValueKind.Array)
                foreach (var item in value.EnumerateArray()) target.Add(Replace(item.GetString()!, values));
        }
    }

    private static string Replace(string argument, IReadOnlyDictionary<string, string> values)
    {
        foreach (var (key, value) in values)
            argument = argument.Replace("${" + key + "}", value, StringComparison.Ordinal);
        // 如果官方 JSON 新增了 THL 不认识的必填参数，明确报错比悄悄启动失败好。
        if (Regex.IsMatch(argument, @"\$\{[^}]+\}"))
            throw new InvalidDataException("当前启动器不认识版本元数据中的参数：" +
                Regex.Match(argument, @"\$\{[^}]+\}").Value);
        return argument;
    }

    private static string? GetString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static void RequireFile(string path, string purpose)
    {
        if (!File.Exists(path)) throw new FileNotFoundException(purpose + "缺失，请重试安装。", path);
    }

    private async Task ObserveProcessAsync(Process process, LaunchJob job,
        string gameDirectory, string? token)
    {
        var tail = new ConcurrentQueue<string>();
        var droppedLines = 0;
        var modConflictSeen = 0;
        // 早报错任务与最终进程退出会写同一个日志文件，用锁保证两次状态/文件更新不交叉。
        var reportLock = new object();
        async Task ReportModConflictEarlyAsync()
        {
            // Fabric 经常先写出“模组不兼容”，再停留在它自己的错误窗口。
            // 略等后收集完整依赖说明；即使用户尚未关闭该窗口，THL 也能给出日志。
            await Task.Delay(800);
            var lines = tail.ToList();
            if (Volatile.Read(ref droppedLines) > 0)
                lines.Insert(0, $"[THL] 较早的 {Volatile.Read(ref droppedLines)} 行因日志长度限制已省略。");
            if (ReadFreshGameLog(gameDirectory, job.StartedAt, token) is { } gameLog)
                lines.AddRange(gameLog);
            lock (reportLock)
            {
                if (!_jobs.TryGetValue(job.Id, out var current) || current.State != "running") return;
                string? logPath = null;
                string? logFailure = null;
                try { logPath = SaveLog(job, null, lines); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { logFailure = "错误日志保存失败：" + ex.Message; }
                _jobs[job.Id] = current with { State = "failed", LogFile = logPath,
                    Error = "检测到模组或加载器兼容性错误，请查看错误日志中的具体模组与版本。" + logFailure };
            }
        }
        async Task CaptureAsync(StreamReader reader, string channel)
        {
            while (await reader.ReadLineAsync() is { } line)
            {
                // 游戏和模组日志可能包含命令行；任何反馈给 UI 的文本先抹掉令牌。
                if (!string.IsNullOrEmpty(token))
                    line = line.Replace(token, "[已隐藏令牌]", StringComparison.Ordinal);
                // 不把整个进程的无限输出留在内存；最近 1000 行足够覆盖常见的模组依赖报错。
                line = line.Length <= 4000 ? line : line[..4000] + "…[本行已截断]";
                tail.Enqueue($"[{channel}] {line}");
                while (tail.Count > 1000)
                {
                    if (!tail.TryDequeue(out _)) break;
                    // stdout/stderr 两个异步读取任务会同时丢弃旧行，Interlocked 保证计数不会相互覆盖。
                    Interlocked.Increment(ref droppedLines);
                }
                if (IsModConflictLine(line) && Interlocked.Exchange(ref modConflictSeen, 1) == 0)
                    _ = ReportModConflictEarlyAsync();
            }
        }
        try
        {
            var output = CaptureAsync(process.StandardOutput, "stdout");
            var error = CaptureAsync(process.StandardError, "stderr");
            await process.WaitForExitAsync();
            await Task.WhenAll(output, error);
            var code = process.ExitCode;
            var lines = tail.ToList();
            if (droppedLines > 0)
                lines.Insert(0, $"[THL] 较早的 {droppedLines} 行因日志长度限制已省略。");
            // Minecraft 可能把详细堆栈写进 crash-reports 而不是标准输出。
            // 只读取本次启动后生成的普通文件，避免把旧崩溃或目录链接算成本次错误。
            var crashReport = ReadFreshCrashReport(gameDirectory, job.StartedAt, token);
            if (crashReport is not null) lines.AddRange(crashReport);
            // 有些加载器的错误窗口被关闭后甚至可能返回 0；已确认的依赖冲突仍是失败。
            var failed = code != 0 || crashReport is not null || Volatile.Read(ref modConflictSeen) != 0;
            if (failed && ReadFreshGameLog(gameDirectory, job.StartedAt, token) is { } gameLog)
                lines.AddRange(gameLog);
            var incompatible = Volatile.Read(ref modConflictSeen) != 0 || lines.Any(IsModConflictLine);
            var description = failed ? incompatible
                ? "检测到模组或加载器兼容性错误，请查看错误日志中的具体模组与版本。"
                : crashReport is not null
                    ? "游戏生成了本次启动的崩溃报告，请查看错误日志。"
                    : $"Java 进程以退出码 {code} 结束，请查看错误日志。" : null;
            lock (reportLock)
            {
                string? logPath = null;
                string? logFailure = null;
                if (failed)
                {
                    try { logPath = SaveLog(job, code, lines); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    { logFailure = "错误日志保存失败：" + ex.Message; }
                }
                if (logFailure is not null) description = (description ?? "") + logFailure;
                _jobs[job.Id] = job with { State = failed ? "failed" : "completed",
                    ExitCode = code, Error = description, LogFile = logPath };
            }
        }
        catch (Exception ex)
        {
            var message = string.IsNullOrEmpty(token) ? ex.Message :
                ex.Message.Replace(token, "[已隐藏令牌]", StringComparison.Ordinal);
            lock (reportLock)
                _jobs[job.Id] = job with { State = "failed", Error = message };
        }
        finally
        {
            process.Dispose();
            _runningInstances.TryRemove(job.InstanceId, out _);
        }
    }

    private static bool IsModConflictLine(string line) =>
        line.Contains("Mod resolution failed", StringComparison.OrdinalIgnoreCase) ||
        line.Contains("Incompatible mod set", StringComparison.OrdinalIgnoreCase) ||
        line.Contains("ModResolutionException", StringComparison.OrdinalIgnoreCase) ||
        line.Contains("missing required mods", StringComparison.OrdinalIgnoreCase) ||
        line.Contains("incompatible mods", StringComparison.OrdinalIgnoreCase);

    private string SaveLog(LaunchJob job, int? exitCode, IReadOnlyList<string> lines)
    {
        Directory.CreateDirectory(_logRoot);
        var path = Path.Combine(_logRoot, job.Id.ToString("N") + ".log");
        // 文件名只由服务器生成的 GUID 构成；写入为 UTF-8，VS Code/记事本都可直接打开。
        var header = $"THL 启动任务 {job.Id}\nMinecraft {job.Version}\n" +
            $"启动时间（UTC）：{job.StartedAt:O}\nJava 退出码：{(exitCode?.ToString() ?? "进程尚未退出")}\n\n";
        File.WriteAllText(path, header + string.Join(Environment.NewLine, lines),
            new UTF8Encoding(false));
        return path;
    }

    private static string[]? ReadFreshCrashReport(string gameDirectory,
        DateTimeOffset startedAt, string? token)
    {
        try
        {
            var directory = Path.Combine(gameDirectory, "crash-reports");
            if (!Directory.Exists(directory) ||
                (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return null;
            FileInfo? newest = null;
            foreach (var path in Directory.EnumerateFiles(directory, "*.txt", SearchOption.TopDirectoryOnly))
            {
                var info = new FileInfo(path);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0 ||
                    info.LastWriteTimeUtc < startedAt.UtcDateTime ||
                    info.Length > 2_000_000) continue;
                if (newest is null || info.LastWriteTimeUtc > newest.LastWriteTimeUtc) newest = info;
            }
            if (newest is null) return null;
            var content = File.ReadAllLines(newest.FullName)
                .TakeLast(1000).Select(line => line.Length <= 4000 ? line : line[..4000] + "…[本行已截断]")
                .Select(line => string.IsNullOrEmpty(token) ? line :
                    line.Replace(token, "[已隐藏令牌]", StringComparison.Ordinal)).ToArray();
            return [$"\n===== Minecraft 崩溃报告：{newest.Name} =====", .. content];
        }
        // 用户可能把 crash-reports 设为不可读目录；此时仍保留标准输出日志和退出码。
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string[]? ReadFreshGameLog(string gameDirectory,
        DateTimeOffset startedAt, string? token)
    {
        // 某些加载器只把完整错误写进 Minecraft 自己的 logs/latest.log。
        // 此文件必须在本次启动后更新，且不能是目录链接或过大的外部文件。
        try
        {
            var directory = Path.Combine(gameDirectory, "logs");
            if (!Directory.Exists(directory) ||
                (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return null;
            var path = Path.Combine(directory, "latest.log");
            if (!File.Exists(path)) return null;
            var info = new FileInfo(path);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0 ||
                info.LastWriteTimeUtc < startedAt.UtcDateTime ||
                info.Length > 5_000_000) return null;
            var lines = File.ReadAllLines(path).TakeLast(1000)
                .Select(line => line.Length <= 4000 ? line : line[..4000] + "…[本行已截断]")
                .Select(line => string.IsNullOrEmpty(token) ? line :
                    line.Replace(token, "[已隐藏令牌]", StringComparison.Ordinal)).ToArray();
            return ["\n===== Minecraft logs/latest.log（最近 1000 行）=====", .. lines];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private sealed record LaunchPlan(string JavaExecutable, string GameDirectory,
        IReadOnlyList<string> Arguments);
}
