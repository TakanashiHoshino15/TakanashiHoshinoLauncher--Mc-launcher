using System.Text.Json;

namespace THL.Launcher.Services;

public sealed record GameDirectoryChoice(string Mode, string GameRoot, string AutomaticRoot,
    string SelectedRoot, bool RestartRequired);
public sealed record UpdateGameDirectory(string Mode, string? GameRoot);

/// <summary>
/// 负责“自动目录 / 导入已有 .minecraft”的选择。GamePaths 在服务启动时固定根目录，
/// 下载与启动任务因此始终使用同一位置；修改配置只影响下次启动，避免进行中的下载
/// 一半写到旧目录、一半写到新目录。桌面壳也读取此配置，并把选择传给本地服务。
/// 学习重点：record 请求模型、JSON 兼容读取、路径校验与原子替换文件。
/// </summary>
public sealed class GameDirectoryService(GamePaths paths, AppStore store)
{
    private readonly object _gate = new();
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public GameDirectoryChoice Read()
    {
        lock (_gate)
        {
            var (mode, selected) = ReadConfig(paths.ConfigurationPath, paths.AutomaticRoot);
            return new(mode, paths.Root, paths.AutomaticRoot, selected,
                !GamePaths.SamePath(paths.Root, selected));
        }
    }

    public GameDirectoryChoice Save(UpdateGameDirectory input)
    {
        if (input is null) throw new ArgumentException("请选择游戏目录方式。");
        string mode;
        string selected;
        if (string.Equals(input.Mode, "automatic", StringComparison.OrdinalIgnoreCase))
        {
            mode = "automatic";
            selected = paths.AutomaticRoot;
            // 只有自动模式允许新建目录；导入模式必须选择已经存在的文件夹。
            Directory.CreateDirectory(selected);
        }
        else if (string.Equals(input.Mode, "manual", StringComparison.OrdinalIgnoreCase))
        {
            mode = "manual";
            selected = ValidateManualRoot(input.GameRoot);
        }
        else throw new ArgumentException("游戏目录方式只能是自动创建或手动导入。");

        lock (_gate)
        {
            // 旧实例 JSON 没有目录字段；先将它们归到当前活动目录，避免改完配置后
            // 下次启动才读取时误归入新目录。原有实例文件不会被移动或删除。
            _ = store.Read();
            var temporary = paths.ConfigurationPath + ".tmp";
            try
            {
                File.WriteAllText(temporary, JsonSerializer.Serialize(new
                {
                    mode,
                    gameRoot = mode == "manual" ? selected : null
                }, Json));
                File.Move(temporary, paths.ConfigurationPath, overwrite: true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
            return new(mode, paths.Root, paths.AutomaticRoot, selected,
                !GamePaths.SamePath(paths.Root, selected));
        }
    }

    internal static string ReadConfiguredRoot(string configurationPath, string automaticRoot) =>
        ReadConfig(configurationPath, automaticRoot).SelectedRoot;

    private static (string Mode, string SelectedRoot) ReadConfig(string file, string automaticRoot)
    {
        if (!File.Exists(file)) return ("automatic", automaticRoot);
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(file));
            var config = document.RootElement;
            if (config.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("游戏目录配置格式不正确。");

            if (config.TryGetProperty("mode", out var modeValue))
            {
                var mode = modeValue.ValueKind == JsonValueKind.String
                    ? modeValue.GetString() : null;
                if (mode == "automatic") return ("automatic", automaticRoot);
                if (mode != "manual") throw new InvalidDataException("未知的游戏目录方式。");
                return ("manual", ValidateManualRoot(ReadRoot(config)));
            }

            // 兼容 0.6.6 的 { "gameRoot": "E:\\.minecraft" } 旧配置。
            // 如果旧路径恰好就是本磁盘自动目录，将其显示为自动模式。
            var legacy = ReadRoot(config);
            if (string.IsNullOrWhiteSpace(legacy) || !Path.IsPathFullyQualified(legacy))
                throw new InvalidDataException("旧游戏目录配置不是绝对路径。");
            var full = Path.GetFullPath(legacy);
            return GamePaths.SamePath(full, automaticRoot)
                ? ("automatic", automaticRoot)
                // 旧版允许自定义名称的绝对目录。保留原路径，避免升级后打不开。
                : ("manual", full);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("游戏目录配置无法读取。", ex);
        }
    }

    private static string? ReadRoot(JsonElement config) =>
        config.TryGetProperty("gameRoot", out var root) && root.ValueKind == JsonValueKind.String
            ? root.GetString() : null;

    private static string ValidateManualRoot(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || !Path.IsPathFullyQualified(value))
            throw new ArgumentException("请选择已有的 .minecraft 绝对目录。");
        var full = Path.GetFullPath(value);
        if (!Path.GetFileName(Path.TrimEndingDirectorySeparator(full))
                .Equals(".minecraft", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("请选择名称为 .minecraft 的文件夹。");
        if (!Directory.Exists(full))
            throw new DirectoryNotFoundException("导入的 .minecraft 文件夹不存在：" + full);
        if ((new DirectoryInfo(full).Attributes & FileAttributes.ReparsePoint) != 0)
            throw new ArgumentException("暂不支持导入文件夹链接，请选择实际的 .minecraft 目录。");
        return full;
    }
}
