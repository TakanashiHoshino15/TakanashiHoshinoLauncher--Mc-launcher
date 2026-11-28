namespace THL.Launcher.Services;

// 这里只描述磁盘上实际存在的文件。材质包和光影包仍需在游戏内启用，
// 因此界面应称它们为“已安装”，不要误写成“当前已启用”。
public sealed record InstanceContentEntry(string Name, string RelativePath,
    bool IsDirectory, long? SizeBytes, DateTimeOffset ModifiedAt);

public sealed record InstanceContents(Guid InstanceId, string Name, string Version,
    string? LoaderKind, string? LoaderVersion, string GameDirectory, bool HasModpack,
    InstanceContentEntry[] Mods, InstanceContentEntry[] Shaderpacks,
    InstanceContentEntry[] Resourcepacks);

/// <summary>
/// 为“管理版本”页面列出某一个实例的资源，不修改任何游戏文件。
/// 实例 ID 先从 AppStore 核对，目录再由 GamePaths 计算；网页不能传入任意路径。
/// 学习重点：依赖注入、record 返回值、目录枚举和重解析点检查。
/// ResourceService 安装到的目录与这里读取的目录完全相同。
/// </summary>
public sealed class InstanceContentService(AppStore store, GamePaths paths)
{
    public InstanceContents Read(Guid instanceId)
    {
        var instance = store.Read().Instances.FirstOrDefault(item => item.Id == instanceId)
            ?? throw new ArgumentException("找不到游戏实例。");
        var gameDirectory = Path.GetFullPath(paths.InstanceRoot(instance.Id));
        var gameRoot = Path.GetFullPath(paths.Root).TrimEnd(Path.DirectorySeparatorChar) +
            Path.DirectorySeparatorChar;
        if (!gameDirectory.StartsWith(gameRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("实例目录超出了游戏目录。");

        // 不跟随实例目录中的 junction / 符号链接，以免本地网页读取到实例外的文件。
        foreach (var directory in new[]
                 {
                     Path.Combine(paths.Root, "THL"), paths.InstancesRoot, gameDirectory
                 })
            if (Directory.Exists(directory) &&
                (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("实例目录包含链接，不能安全列出文件。");

        var hasModpack = File.Exists(Path.Combine(gameDirectory, "thl-modpack.json"));
        return new InstanceContents(instance.Id, instance.Name, instance.Version,
            instance.LoaderKind, instance.LoaderVersion, gameDirectory, hasModpack,
            List(gameDirectory, "mods"), List(gameDirectory, "shaderpacks"),
            List(gameDirectory, "resourcepacks"));
    }

    private static InstanceContentEntry[] List(string gameDirectory, string folderName)
    {
        var directory = Path.Combine(gameDirectory, folderName);
        if (!Directory.Exists(directory)) return [];
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException($"{folderName} 目录是链接，不能安全列出文件。");

        var result = new List<InstanceContentEntry>();
        // 只枚举顶层：游戏从 mods/shaderpacks/resourcepacks 的顶层发现资源，
        // 也避免递归进入用户放在其中的目录链接。临时 .part 文件不算已安装资源。
        foreach (var path in Directory.EnumerateFileSystemEntries(directory))
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0 ||
                path.EndsWith(".part", StringComparison.OrdinalIgnoreCase)) continue;
            var isDirectory = (attributes & FileAttributes.Directory) != 0;
            FileSystemInfo info = isDirectory ? new DirectoryInfo(path) : new FileInfo(path);
            result.Add(new InstanceContentEntry(info.Name,
                Path.GetRelativePath(gameDirectory, path), isDirectory,
                isDirectory ? null : ((FileInfo)info).Length, info.LastWriteTimeUtc));
        }
        return result.OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
