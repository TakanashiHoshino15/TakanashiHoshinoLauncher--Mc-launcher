using System.Text.Json;

namespace THL.Launcher.Services;

public sealed record LauncherSettings(int MemoryMb, string Theme, int WindowWidth,
    int WindowHeight, string GameRoot);
public sealed record UpdateLauncherSettings(int MemoryMb, string Theme, int WindowWidth,
    int WindowHeight);

/// <summary>
/// 保存启动器的本机偏好。页面只负责输入；内存值由 LaunchService 读取后传给 Java。
/// 游戏根目录来自 GamePaths，不接受网页任意指定路径，避免误写其他目录。
/// 学习重点：record 数据模型、lock、JSON 序列化与服务端输入验证。
/// </summary>
public sealed class LauncherSettingsService(GamePaths paths)
{
    private readonly object _gate = new();
    private readonly string _file = Path.Combine(paths.StateRoot, "settings.json");
    private static readonly HashSet<string> Themes = new(StringComparer.Ordinal)
    { "glass", "blue", "pink", "yellow", "green", "purple", "orange", "hoshino" };
    private static readonly JsonSerializerOptions Json = new()
    { PropertyNameCaseInsensitive = true, WriteIndented = true };

    public LauncherSettings Read()
    {
        lock (_gate)
        {
            if (!File.Exists(_file)) return Default();
            try
            {
                var raw = File.ReadAllText(_file);
                var saved = JsonSerializer.Deserialize<UpdateLauncherSettings>(raw, Json)
                    ?? throw new InvalidDataException("设置文件为空。");
                Validate(saved);
                // 0.6 及更早的初始设置会在首次启动时落盘为玻璃色。只有整份文件仍是
                // 那组出厂值且没有新格式标记，才把它迁移到新的牛奶蓝默认色。
                // 用户以后主动选回玻璃色时，Save 会写入 SchemaVersion=2，不会再次迁移。
                // 学习重点：JSON 文档版本判断、record 的 with 表达式和幂等迁移。
                using var document = JsonDocument.Parse(raw);
                if (!document.RootElement.TryGetProperty("SchemaVersion", out _) &&
                    saved is { MemoryMb: 2048, Theme: "glass", WindowWidth: 1280, WindowHeight: 720 })
                {
                    saved = saved with { Theme = "blue" };
                    WriteSettings(saved);
                }
                return new(saved.MemoryMb, saved.Theme, saved.WindowWidth, saved.WindowHeight, paths.Root);
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException("启动器设置文件无法读取。", ex);
            }
        }
    }

    public LauncherSettings Save(UpdateLauncherSettings input)
    {
        Validate(input);
        lock (_gate)
        {
            WriteSettings(input);
            return new(input.MemoryMb, input.Theme, input.WindowWidth, input.WindowHeight, paths.Root);
        }
    }

    private LauncherSettings Default() => new(2048, "blue", 1280, 720, paths.Root);

    private void WriteSettings(UpdateLauncherSettings input)
    {
        // 先写临时文件再改名，避免中途退出时留下半份 JSON。调用方持有 _gate。
        Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
        var temporary = _file + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(new
        {
            input.MemoryMb, input.Theme, input.WindowWidth, input.WindowHeight,
            SchemaVersion = 2
        }, Json));
        File.Move(temporary, _file, overwrite: true);
    }

    private static void Validate(UpdateLauncherSettings value)
    {
        if (value.MemoryMb is < 512 or > 32768)
            throw new ArgumentException("游戏内存需为 512–32768 MB。");
        if (!Themes.Contains(value.Theme ?? ""))
            throw new ArgumentException("未知的启动器主题。");
        if (value.WindowWidth is < 640 or > 3840 || value.WindowHeight is < 480 or > 2160)
            throw new ArgumentException("游戏窗口宽高超出支持范围。");
    }
}
