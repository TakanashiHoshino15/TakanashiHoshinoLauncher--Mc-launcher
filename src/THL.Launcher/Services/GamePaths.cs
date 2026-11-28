using System.Security.Cryptography;
using System.Text.Json;

namespace THL.Launcher.Services;

/// <summary>
/// 将 THL 自己的配置与 Minecraft 通用游戏文件分开。
/// AppStore/微软令牌仍保存在 THL/data；客户端、依赖、资源、运行时和实例资料
/// 则位于所选 .minecraft（默认在启动器所在磁盘根目录）。其他启动器可直接发现
/// 标准 versions/libraries/assets。
/// 学习重点：Path、目录遍历、文件哈希、lock 和“先复制校验再提交”的迁移方法。
/// </summary>
public sealed class GamePaths
{
    private readonly object _migrationGate = new();
    private bool _migrated;

    public string Root { get; }
    public string StateRoot { get; }
    public string InstallDirectory { get; }
    public string AutomaticRoot { get; }
    public string ConfigurationPath => Path.Combine(InstallDirectory, "launcher-config.json");
    public string InstancesRoot => Path.Combine(Root, "THL", "instances");
    public string RuntimeRoot => Path.Combine(Root, "runtime");
    public string AssetsRoot => Path.Combine(Root, "assets");
    public string LibrariesRoot => Path.Combine(Root, "libraries");

    public GamePaths(IWebHostEnvironment environment) : this(environment.ContentRootPath) { }

    // 字符串重载只接受内容根目录，便于迁移工具在不启动网页服务时复核路径。
    public GamePaths(string contentRoot)
    {
        StateRoot = Path.Combine(contentRoot, "data");
        // 默认目录位于启动器所在磁盘根目录，而非源码目录或 EXE 旁边。
        // 例如 EXE 在 E:\THL\启动器发行版，自动模式就是 E:\.minecraft。
        // 用户手动导入已有 .minecraft 时，桌面壳传入 THL_GAME_ROOT；直接运行
        // 本地服务时则读取同一份 launcher-config.json。学习重点：路径根、环境变量。
        InstallDirectory = FindInstallDirectory(contentRoot);
        var driveRoot = Path.GetPathRoot(InstallDirectory)
            ?? throw new InvalidOperationException("无法确定启动器所在磁盘。");
        AutomaticRoot = Path.GetFullPath(Path.Combine(driveRoot, ".minecraft"));
        var fromDesktop = Environment.GetEnvironmentVariable("THL_GAME_ROOT");
        var selected = fromDesktop is null
            ? GameDirectoryService.ReadConfiguredRoot(ConfigurationPath, AutomaticRoot)
            : fromDesktop;
        if (string.IsNullOrWhiteSpace(selected) || !Path.IsPathFullyQualified(selected))
            throw new InvalidDataException("游戏目录必须是绝对路径。");
        Root = Path.GetFullPath(selected);
        if (SamePath(Root, AutomaticRoot)) Directory.CreateDirectory(Root);
        else if (!Directory.Exists(Root))
            throw new DirectoryNotFoundException("导入的游戏目录不存在：" + Root);
        // 旧 THL/data 的一次性迁移只作用于原来的自动目录；选择外部已有目录时
        // 不把旧文件悄悄复制进去，也不因同名文件冲突阻止用户导入。
        if (SamePath(Root, AutomaticRoot)) EnsureLegacyMigrated();
        EnsureStandardFabricProfiles();
    }

    public string VersionRoot(string version) =>
        Path.Combine(Root, "versions", SafeFileName(version));

    public string InstanceRoot(Guid id) => Path.Combine(InstancesRoot, id.ToString("N"));

    public string FabricProfilePath(Guid id) => Path.Combine(InstanceRoot(id), "fabric-profile.json");

    // 原生 DLL 会在每次修复时重建，放在 THL 私有目录，避免清空其他启动器的 natives。
    public string NativeRoot(string version) =>
        Path.Combine(Root, "THL", "natives", SafeFileName(version));

    /// <summary>
    /// 官方元数据虽经路径校验，磁盘上的符号链接仍可能把写入引到共享目录外。
    /// 下载前检查父目录链；不存在的目录由调用者随后创建。
    /// </summary>
    public void EnsureWritableParent(string target)
    {
        var full = Path.GetFullPath(target);
        var root = Path.GetFullPath(Root);
        if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("下载目标超出共享游戏目录：" + full);
        EnsureNoReparsePoints(Path.GetDirectoryName(full)!);
    }

    /// <summary>
    /// 旧版 THL 把所有文件放在 src/THL.Launcher/data。这里逐文件复制到 .minecraft：
    /// 目标已存在时比较 SHA256；不同就明确报错并保留原文件。新文件先写临时文件、
    /// 校验后再改名。旧目录暂留备份，不在自动迁移时删除用户数据。
    /// </summary>
    public void EnsureLegacyMigrated()
    {
        lock (_migrationGate)
        {
            if (_migrated) return;
            var marker = Path.Combine(Root, "THL", "migration-v1.json");
            if (File.Exists(marker)) { _migrated = true; return; }
            var count = 0;
            foreach (var name in new[] { "versions", "libraries", "assets", "runtime", "instances" })
            {
                var sourceRoot = Path.Combine(StateRoot, name);
                if (!Directory.Exists(sourceRoot)) continue;
                var options = new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = false,
                    AttributesToSkip = FileAttributes.ReparsePoint
                };
                foreach (var source in Directory.EnumerateFiles(sourceRoot, "*", options))
                {
                    var relative = Path.GetRelativePath(sourceRoot, source);
                    var destination = MigrationTarget(name, relative);
                    CopyVerified(source, destination);
                    count++;
                }
            }
            Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
            var temp = marker + ".part";
            File.WriteAllText(temp, JsonSerializer.Serialize(new
            {
                version = 1, importedFiles = count, importedAt = DateTimeOffset.UtcNow,
                source = StateRoot, destination = Root,
                note = "旧 THL/data 保留为备份；新游戏下载写入 .minecraft。"
            }));
            File.Move(temp, marker, overwrite: false);
            _migrated = true;
        }
    }

    private void EnsureStandardFabricProfiles()
    {
        if (!Directory.Exists(InstancesRoot)) return;
        // 旧 THL Fabric profile 只在实例私有目录。将其另存到标准 versions 目录，
        // 让能够读取 inheritsFrom 的其他启动器发现加载器；原来的实例文件仍保留。
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = false,
            AttributesToSkip = FileAttributes.ReparsePoint
        };
        foreach (var source in Directory.EnumerateFiles(InstancesRoot, "fabric-profile.json", options))
        {
            using var profile = JsonDocument.Parse(File.ReadAllText(source));
            var root = profile.RootElement;
            var id = root.GetProperty("id").GetString() ?? "";
            var parent = root.GetProperty("inheritsFrom").GetString();
            var main = root.GetProperty("mainClass").GetString();
            if (!id.StartsWith("fabric-loader-", StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(parent) ||
                main is not ("net.fabricmc.loader.impl.launch.knot.KnotClient" or
                    "net.fabricmc.loader.launch.knot.KnotClient"))
                throw new InvalidDataException("THL 旧 Fabric profile 格式异常：" + source);
            var target = Path.Combine(VersionRoot(id), id + ".json");
            if (File.Exists(target))
            {
                using var existing = JsonDocument.Parse(File.ReadAllText(target));
                if (existing.RootElement.GetProperty("id").GetString() != id ||
                    existing.RootElement.GetProperty("inheritsFrom").GetString() != parent ||
                    existing.RootElement.GetProperty("mainClass").GetString() != main)
                    throw new InvalidDataException("共享目录已有不同的同名 Fabric profile，未覆盖：" + target);
            }
            else CopyVerified(source, target);
        }
    }

    private string MigrationTarget(string name, string relative)
    {
        if (name == "instances") return MinecraftLibraryResolver.SafeTarget(InstancesRoot, relative);
        if (name == "versions")
        {
            var parts = relative.Split(Path.DirectorySeparatorChar);
            if (parts.Length >= 3 && parts[1].Equals("natives", StringComparison.OrdinalIgnoreCase))
                return MinecraftLibraryResolver.SafeTarget(NativeRoot(parts[0]),
                    Path.Combine(parts.Skip(2).ToArray()));
        }
        return MinecraftLibraryResolver.SafeTarget(Path.Combine(Root, name), relative);
    }

    private void CopyVerified(string source, string destination)
    {
        if (File.Exists(destination))
        {
            if (!SameContent(source, destination))
                throw new InvalidDataException("游戏目录中已有不同内容的文件，迁移已停止且未覆盖：" +
                    destination);
            return;
        }
        var folder = Path.GetDirectoryName(destination)!;
        EnsureWritableParent(destination);
        Directory.CreateDirectory(folder);
        var temp = destination + ".thl-import-" + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            File.Copy(source, temp);
            if (!SameContent(source, temp))
                throw new InvalidDataException("THL 旧文件迁移后的 SHA256 不匹配：" + destination);
            try { File.Move(temp, destination, overwrite: false); }
            catch (IOException) when (File.Exists(destination) && SameContent(source, destination)) { }
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private void EnsureNoReparsePoints(string directory)
    {
        var current = new DirectoryInfo(directory);
        var root = Path.GetFullPath(Root);
        while (current is not null &&
               current.FullName.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            if (current.Exists && (current.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("共享游戏目录包含链接，THL 不会沿链接写入：" + current.FullName);
            current = current.Parent;
        }
    }

    private static bool SameContent(string first, string second)
    {
        if (new FileInfo(first).Length != new FileInfo(second).Length) return false;
        using var a = File.OpenRead(first);
        using var b = File.OpenRead(second);
        return SHA256.HashData(a).SequenceEqual(SHA256.HashData(b));
    }

    private static string SafeFileName(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value is "." or ".." ||
            value.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            value.Contains('/') || value.Contains('\\'))
            throw new InvalidDataException("游戏版本目录名不安全。");
        return value;
    }

    private static string FindProjectRoot(string contentRoot)
    {
        for (var directory = new DirectoryInfo(contentRoot); directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "启动THL.bat")) &&
                Directory.Exists(Path.Combine(directory.FullName, "src", "THL.Launcher")))
                return directory.FullName;
        }
        throw new InvalidOperationException("无法定位 THL 项目根目录。");
    }

    private static string FindInstallDirectory(string contentRoot)
    {
        var directory = new DirectoryInfo(Path.GetFullPath(contentRoot));
        if (directory.Name.Equals("service", StringComparison.OrdinalIgnoreCase) &&
            directory.Parent is { } parent &&
            File.Exists(Path.Combine(parent.FullName, "THL.Desktop.exe")))
            return parent.FullName;
        return FindProjectRoot(contentRoot);
    }

    internal static bool SamePath(string first, string second) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(first)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(second)),
            StringComparison.OrdinalIgnoreCase);
}
