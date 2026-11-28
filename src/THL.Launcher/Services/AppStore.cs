using System.Security.Cryptography;
using System.Text.Json;

namespace THL.Launcher.Services;

public record OfflineAccount(Guid Id, string Name, DateTimeOffset CreatedAt);
// 可选参数让旧版 launcher.json（只有前五个字段）仍能反序列化。
// LoaderKind/LoaderVersion 属于实例而非游戏版本：同一原版可创建原版与 Fabric 两个实例。
public record GameInstance(Guid Id, string Name, string Version, string State, DateTimeOffset CreatedAt,
    string? LoaderKind = null, string? LoaderVersion = null, string? GameRoot = null);
public record CreateInstance(string Name, string Version);
public sealed record AppData(List<OfflineAccount> Accounts, List<GameInstance> Instances);

public sealed class AppStore
{
    private readonly object _gate = new();
    private readonly string _path;
    private readonly string _gameRoot;
    private bool _discoveryDone;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public AppStore(IWebHostEnvironment environment, GamePaths paths)
    {
        // 学习提示：数据放在项目目录的 data 中，复制整个 THL 文件夹即可迁移。
        // _gate 用 lock 防止多个请求同时写坏 JSON；学习文件 IO、序列化和线程同步。
        var directory = Path.Combine(environment.ContentRootPath, "data");
        Directory.CreateDirectory(directory);
        _path = Path.Combine(directory, "launcher.json");
        _gameRoot = paths.Root;
    }

    public AppData Read()
    {
        lock (_gate)
        {
            var data = ReadAll();
            // 账户是启动器级身份，实例则属于具体的 .minecraft。切换游戏目录时只
            // 展示该目录对应的实例；旧目录的数据保留，切回后仍可见。
            return new(data.Accounts,
                data.Instances.Where(instance => BelongsToCurrentRoot(instance)).ToList());
        }
    }

    public OfflineAccount AddOfflineAccount(string name)
    {
        lock (_gate)
        {
            var data = ReadAll();
            if (data.Accounts.Any(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("此名称已存在。", nameof(name));
            var account = new OfflineAccount(Guid.NewGuid(), name, DateTimeOffset.UtcNow);
            data.Accounts.Add(account);
            Save(data);
            return account;
        }
    }

    public bool RemoveAccount(Guid id)
    {
        lock (_gate)
        {
            var data = ReadAll();
            var removed = data.Accounts.RemoveAll(a => a.Id == id) != 0;
            if (removed) Save(data);
            return removed;
        }
    }

    public GameInstance AddInstance(string name, string version, string state)
    {
        lock (_gate)
        {
            var data = ReadAll();
            var instance = new GameInstance(Guid.NewGuid(), name, version, state,
                DateTimeOffset.UtcNow, GameRoot: _gameRoot);
            data.Instances.Add(instance);
            Save(data);
            return instance;
        }
    }

    /// <summary>
    /// 下载在后台进行，HTTP 请求返回后仍要把实例状态写入磁盘。
    /// DownloadService 用它记录“正在安装/已安装/安装失败”，界面和 LaunchService 读取同一状态。
    /// 学习重点：lock 保护读改写，以及用 record 的 with 表达式保留其他属性。
    /// </summary>
    public GameInstance UpdateInstanceState(Guid id, string state)
    {
        lock (_gate)
        {
            var data = ReadAll();
            var index = data.Instances.FindIndex(i => i.Id == id && BelongsToCurrentRoot(i));
            if (index < 0) throw new KeyNotFoundException("未找到游戏实例。");
            var updated = data.Instances[index] with { State = state };
            data.Instances[index] = updated;
            Save(data);
            return updated;
        }
    }

    /// <summary>
    /// Fabric 的文件全部校验落盘后才设置加载器字段；失败时实例仍可作为原版启动。
    /// record 的 with 表达式只替换这两个字段，保留用户名称、版本和创建时间。
    /// </summary>
    public GameInstance UpdateInstanceLoader(Guid id, string kind, string version)
    {
        lock (_gate)
        {
            var data = ReadAll();
            var index = data.Instances.FindIndex(i => i.Id == id && BelongsToCurrentRoot(i));
            if (index < 0) throw new KeyNotFoundException("未找到游戏实例。");
            var updated = data.Instances[index] with { LoaderKind = kind, LoaderVersion = version };
            data.Instances[index] = updated;
            Save(data);
            return updated;
        }
    }

    private void Save(AppData data)
    {
        // 写临时文件后替换，减少程序中断造成配置文件损坏的概率。
        var temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(data, JsonOptions));
        File.Move(temp, _path, overwrite: true);
    }

    private AppData ReadAll()
    {
        // 只由持有 _gate 的方法调用。旧 JSON 没有 GameRoot 字段；首次读取时把
        // 这些实例归到当前游戏目录，再写回磁盘，随后换盘不会把旧实例认成新目录的。
        var data = File.Exists(_path)
            ? JsonSerializer.Deserialize<AppData>(File.ReadAllText(_path), JsonOptions) ?? new([], [])
            : new AppData([], []);
        var migrated = false;
        for (var index = 0; index < data.Instances.Count; index++)
        {
            if (!string.IsNullOrWhiteSpace(data.Instances[index].GameRoot)) continue;
            data.Instances[index] = data.Instances[index] with { GameRoot = _gameRoot };
            migrated = true;
        }
        if (migrated) Save(data);
        if (!_discoveryDone)
        {
            // 导入已有 .minecraft 只登记可辨认的原版客户端，状态为“待校验”。
            // 下载服务的重试/修复会根据 Mojang 官方清单补齐依赖、资源与 Java，
            // 只有全部校验成功后才改为“已安装”，因此这里不会假称可直接启动。
            // 继承型 Fabric/Forge/Quilt profile 需要各自的完整依赖验证，此处跳过。
            _discoveryDone = true;
            if (DiscoverVanillaVersions(data) > 0) Save(data);
        }
        return data;
    }

    private bool BelongsToCurrentRoot(GameInstance instance) =>
        instance.GameRoot is { } root && GamePaths.SamePath(root, _gameRoot);

    private int DiscoverVanillaVersions(AppData data)
    {
        var versions = Path.Combine(_gameRoot, "versions");
        if (!Directory.Exists(versions)) return 0;
        string[] folders;
        try { folders = Directory.GetDirectories(versions); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
        var count = 0;
        foreach (var folder in folders)
        {
            try
            {
                var directory = new DirectoryInfo(folder);
                if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                var id = directory.Name;
                if (id.Length is < 1 or > 100 ||
                    data.Instances.Any(item => BelongsToCurrentRoot(item) &&
                        item.LoaderKind is null && item.Version == id)) continue;
                var jsonPath = Path.Combine(folder, id + ".json");
                var jarPath = Path.Combine(folder, id + ".jar");
                if (!File.Exists(jsonPath) || !File.Exists(jarPath) ||
                    (File.GetAttributes(jsonPath) & FileAttributes.ReparsePoint) != 0 ||
                    (File.GetAttributes(jarPath) & FileAttributes.ReparsePoint) != 0 ||
                    new FileInfo(jsonPath).Length is < 1 or > 2_000_000) continue;

                using var document = JsonDocument.Parse(File.ReadAllText(jsonPath));
                var metadata = document.RootElement;
                if (metadata.ValueKind != JsonValueKind.Object ||
                    !metadata.TryGetProperty("id", out var idValue) ||
                    idValue.GetString() != id ||
                    metadata.TryGetProperty("inheritsFrom", out _) ||
                    !metadata.TryGetProperty("mainClass", out var mainValue) ||
                    mainValue.GetString() is not ("net.minecraft.client.main.Main" or
                        "net.minecraft.client.Minecraft") ||
                    !metadata.TryGetProperty("downloads", out var downloads) ||
                    !downloads.TryGetProperty("client", out var client) ||
                    !client.TryGetProperty("sha1", out var shaValue) ||
                    shaValue.GetString() is not { Length: 40 } expectedSha1) continue;

                var jarInfo = new FileInfo(jarPath);
                if (jarInfo.Length is < 1 or > 1_000_000_000) continue;
                if (client.TryGetProperty("size", out var sizeValue) &&
                    sizeValue.ValueKind == JsonValueKind.Number &&
                    sizeValue.GetInt64() != jarInfo.Length) continue;
                using var jar = File.OpenRead(jarPath);
                if (!Convert.ToHexString(SHA1.HashData(jar))
                        .Equals(expectedSha1, StringComparison.OrdinalIgnoreCase)) continue;

                data.Instances.Add(new GameInstance(Guid.NewGuid(), id, id, "待校验",
                    DateTimeOffset.UtcNow, GameRoot: _gameRoot));
                count++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                JsonException or InvalidOperationException or FormatException)
            {
                // 其他启动器可能留下不完整或自定义的版本目录。跳过这一项，不修改其文件。
            }
        }
        return count;
    }
}
