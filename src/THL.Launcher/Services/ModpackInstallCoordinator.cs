using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace THL.Launcher.Services;

public sealed record CreateModpackInstall(string ProjectId, string VersionId, string? Name);
public sealed record ModpackInstallJob(Guid Id, string ProjectId, string VersionId,
    string Name, string State, string Stage, Guid? InstanceId, string? Error,
    DateTimeOffset StartedAt, DateTimeOffset? CompletedAt);

/// <summary>
/// 把整合包需要的“原版 → 精确加载器 → 客户端文件”串成一个后台任务。
/// 各安装器仍负责自己的文件校验；本类只安排顺序和记录真实状态，UI 轮询 Jobs。
/// 学习重点：依赖注入、后台异步任务、SemaphoreSlim、record 的 with 与状态持久化。
/// </summary>
public sealed class ModpackInstallCoordinator
{
    private readonly ResourceService _resources;
    private readonly DownloadService _downloads;
    private readonly FabricService _fabric;
    private readonly QuiltService _quilt;
    private readonly ForgeFamilyService _forge;
    private readonly AppStore _store;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ConcurrentDictionary<Guid, ModpackInstallJob> _jobs = new();
    private readonly SemaphoreSlim _installGate = new(1, 1);
    private readonly object _stateGate = new();
    private readonly string _file;
    private static readonly JsonSerializerOptions JsonOptions = new()
    { WriteIndented = true, PropertyNameCaseInsensitive = true };

    public ModpackInstallCoordinator(ResourceService resources, DownloadService downloads,
        FabricService fabric, QuiltService quilt, ForgeFamilyService forge, AppStore store,
        GamePaths paths, IHostApplicationLifetime lifetime)
    {
        _resources = resources;
        _downloads = downloads;
        _fabric = fabric;
        _quilt = quilt;
        _forge = forge;
        _store = store;
        _lifetime = lifetime;
        _file = Path.Combine(paths.StateRoot, "modpack-jobs.json");
        Restore();
    }

    public IEnumerable<ModpackInstallJob> Jobs =>
        _jobs.Values.OrderByDescending(item => item.StartedAt).ToArray();

    public ModpackInstallJob Start(CreateModpackInstall input)
    {
        // API 接受 Modrinth ID/slug，拒绝 URL 和路径；实际项目归属仍由资源服务复核。
        if (!IsIdentifier(input.ProjectId) || !IsIdentifier(input.VersionId))
            throw new ArgumentException("整合包项目和发布版 ID 无效。");
        var name = input.Name?.Trim();
        if (name is { Length: > 60 }) throw new ArgumentException("游戏名称最多 60 个字符。");
        lock (_stateGate)
        {
            var duplicate = _jobs.Values.FirstOrDefault(item =>
                item.ProjectId.Equals(input.ProjectId, StringComparison.OrdinalIgnoreCase) &&
                item.VersionId.Equals(input.VersionId, StringComparison.OrdinalIgnoreCase) &&
                item.State is "queued" or "running");
            if (duplicate is not null) return duplicate;
            if (_jobs.Values.Count(item => item.State is "queued" or "running") >= 8)
                throw new InvalidOperationException("已有 8 个整合包等待安装，请等待当前任务完成。");
            var job = new ModpackInstallJob(Guid.NewGuid(), input.ProjectId, input.VersionId,
                string.IsNullOrWhiteSpace(name) ? "整合包" : name, "queued", "等待安装",
                null, null, DateTimeOffset.UtcNow, null);
            _jobs[job.Id] = job;
            Save();
            // HTTP 请求返回后继续下载，切换页面不会取消；关闭服务会明确记录中断。
            _ = Task.Run(() => RunAsync(job.Id, string.IsNullOrWhiteSpace(name),
                _lifetime.ApplicationStopping));
            return job;
        }
    }

    private async Task RunAsync(Guid jobId, bool usePackName, CancellationToken ct)
    {
        var entered = false;
        try
        {
            await _installGate.WaitAsync(ct);
            entered = true;
            Change(jobId, item => item with { State = "running", Stage = "读取并校验整合包清单" });
            var job = _jobs[jobId];
            var requirements = await _resources.ReadModpackRequirementsAsync(
                job.ProjectId, job.VersionId, ct);
            var name = usePackName ? requirements.Name : job.Name;
            // Modrinth 项目名可能超过实例名称长度，保留可辨识的前缀。
            if (name.Length > 60) name = name[..60];
            Change(jobId, item => item with { Name = name, Stage = "安装原版 " + requirements.GameVersion });
            var vanilla = await _downloads.StartInstallAsync(new(name, requirements.GameVersion), ct);
            Change(jobId, item => item with { InstanceId = vanilla.InstanceId });
            await WaitForVanillaAsync(jobId, vanilla.Id, ct);

            if (requirements.LoaderKind is { } kind)
            {
                Change(jobId, item => item with { Stage = "安装 " + kind + " " + requirements.LoaderVersion });
                switch (kind)
                {
                    case "fabric":
                        await _fabric.InstallAsync(vanilla.InstanceId, requirements.LoaderVersion, ct);
                        break;
                    case "quilt":
                        await _quilt.InstallAsync(vanilla.InstanceId, requirements.LoaderVersion, ct);
                        break;
                    case "forge":
                    case "neoforge":
                        await _forge.InstallAsync(vanilla.InstanceId, kind, requirements.LoaderVersion, ct);
                        break;
                    default:
                        throw new NotSupportedException("整合包要求未支持的加载器：" + kind);
                }
            }

            Change(jobId, item => item with { Stage = "下载整合包文件并校验哈希" });
            await _resources.InstallAsync(vanilla.InstanceId, requirements.ProjectId,
                requirements.VersionId, ct);
            _store.UpdateInstanceState(vanilla.InstanceId, "已安装");
            Change(jobId, item => item with { State = "completed", Stage = "整合包安装完成",
                Error = null, CompletedAt = DateTimeOffset.UtcNow });
        }
        catch (Exception ex)
        {
            // 原版/加载器文件保留以便检查，失败的整合包实例不进入可启动列表。
            var job = _jobs[jobId];
            if (job.InstanceId is { } instanceId)
            {
                try { _store.UpdateInstanceState(instanceId, "整合包安装失败"); }
                catch (KeyNotFoundException) { }
            }
            var message = ex is OperationCanceledException
                ? "安装被服务关闭中断，请重新创建整合包实例。" : ex.Message;
            Change(jobId, item => item with { State = "failed", Stage = "整合包安装失败",
                Error = message, CompletedAt = DateTimeOffset.UtcNow });
        }
        finally { if (entered) _installGate.Release(); }
    }

    private async Task WaitForVanillaAsync(Guid jobId, Guid downloadId, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var download = _downloads.Jobs.FirstOrDefault(item => item.Id == downloadId)
                ?? throw new InvalidOperationException("原版安装任务丢失。");
            if (download.State == "failed")
                throw new InvalidOperationException("原版安装失败：" + download.Error);
            if (download.State == "completed") return;
            // 原版服务提供真实的文件计数。只在阶段变化时落盘，避免每秒重写配置。
            var stage = "原版：" + download.Stage;
            if (_jobs[jobId].Stage != stage)
                Change(jobId, item => item with { Stage = stage });
            await Task.Delay(1000, ct);
        }
    }

    private void Change(Guid id, Func<ModpackInstallJob, ModpackInstallJob> update)
    {
        lock (_stateGate)
        {
            _jobs[id] = update(_jobs[id]);
            Save();
        }
    }

    private void Restore()
    {
        if (!File.Exists(_file)) return;
        try
        {
            var saved = JsonSerializer.Deserialize<ModpackInstallJob[]>(File.ReadAllText(_file), JsonOptions) ?? [];
            foreach (var item in saved.TakeLast(50))
            {
                var job = item;
                if (job.State is "queued" or "running")
                {
                    job = job with { State = "failed", Stage = "安装已中断",
                        Error = "上次服务在安装完成前退出，请重新创建整合包实例。",
                        CompletedAt = DateTimeOffset.UtcNow };
                    if (job.InstanceId is { } id)
                    {
                        try { _store.UpdateInstanceState(id, "整合包安装失败"); }
                        catch (KeyNotFoundException) { }
                    }
                }
                _jobs[job.Id] = job;
            }
            Save();
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("整合包任务记录已损坏，请保留此文件并检查：" + _file, ex);
        }
    }

    private void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
        var saved = _jobs.Values.OrderBy(item => item.StartedAt).TakeLast(50).ToArray();
        var temp = _file + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(saved, JsonOptions));
        File.Move(temp, _file, overwrite: true);
    }

    private static bool IsIdentifier(string? value) => value is not null &&
        Regex.IsMatch(value, "\\A[A-Za-z0-9][A-Za-z0-9_-]{0,99}\\z");
}
