using System.Text.Json;

namespace THL.Launcher.Services;

public record OfflineAccount(Guid Id, string Name, DateTimeOffset CreatedAt);
// 可选参数让旧版 launcher.json（只有前五个字段）仍能反序列化。
// LoaderKind/LoaderVersion 属于实例而非游戏版本：同一原版可创建原版与 Fabric 两个实例。
public record GameInstance(Guid Id, string Name, string Version, string State, DateTimeOffset CreatedAt,
    string? LoaderKind = null, string? LoaderVersion = null);
public record CreateInstance(string Name, string Version);
public sealed record AppData(List<OfflineAccount> Accounts, List<GameInstance> Instances);

public sealed class AppStore
{
    private readonly object _gate = new();
    private readonly string _path;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public AppStore(IWebHostEnvironment environment)
    {
        // 学习提示：数据放在项目目录的 data 中，复制整个 THL 文件夹即可迁移。
        // _gate 用 lock 防止多个请求同时写坏 JSON；学习文件 IO、序列化和线程同步。
        var directory = Path.Combine(environment.ContentRootPath, "data");
        Directory.CreateDirectory(directory);
        _path = Path.Combine(directory, "launcher.json");
    }

    public AppData Read()
    {
        lock (_gate)
        {
            if (!File.Exists(_path)) return new([], []);
            return JsonSerializer.Deserialize<AppData>(File.ReadAllText(_path), JsonOptions) ?? new([], []);
        }
    }

    public OfflineAccount AddOfflineAccount(string name)
    {
        lock (_gate)
        {
            var data = Read();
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
            var data = Read();
            var removed = data.Accounts.RemoveAll(a => a.Id == id) != 0;
            if (removed) Save(data);
            return removed;
        }
    }

    public GameInstance AddInstance(string name, string version, string state)
    {
        lock (_gate)
        {
            var data = Read();
            var instance = new GameInstance(Guid.NewGuid(), name, version, state, DateTimeOffset.UtcNow);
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
            var data = Read();
            var index = data.Instances.FindIndex(i => i.Id == id);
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
            var data = Read();
            var index = data.Instances.FindIndex(i => i.Id == id);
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
}
