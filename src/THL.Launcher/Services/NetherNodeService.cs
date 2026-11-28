using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace THL.Launcher.Services;

public sealed record NetherNodeStatus(bool Installed, string Phase, string? Mode,
    string? Code, string? LocalAddress, string? PendingFriend, string Message,
    string Version, string Attribution);
public sealed record NetherNodeHostRequest(Guid InstanceId, int Port);
public sealed record NetherNodeJoinRequest(Guid InstanceId, string Code);
public sealed record NetherNodeApproval(bool Allow);

/// <summary>
/// netherNode 是可选的第三方跨网传输程序，不修改 Minecraft 文件，也不替换 THL 自建中继。
/// 首次使用时才从官方 GitHub 发布页下载未经修改的 CLI，固定版本并核对 SHA-256。
/// 学习重点：ProcessStartInfo 的重定向标准输入/输出、进程事件、SemaphoreSlim 和哈希校验。
/// 本服务只把实际 CLI 输出映射为状态；CLI 没给出本机端口前绝不显示“已连接”。
/// </summary>
public sealed class NetherNodeService(IHttpClientFactory clients, IWebHostEnvironment environment,
    RoomService rooms, AppStore store) : IDisposable
{
    private const string VersionNumber = "1.2.3";
    private const string PackageUrl =
        "https://github.com/TechPsychotic/netherNode/releases/download/v1.2.3/netherNode-v1.2.3-windows-x64.zip";
    private const string PackageSha256 =
        "88931e08294448c9d2728304dab6f13c52ac881ead6bbace038495068816146e";
    private const string ExecutableSha256 =
        "5c7ec387b2ab38d04d0561243c4ba9b2afb1a6c417c309620ab38307bc3aeb28";
    private const long MaxPackageBytes = 64L * 1024 * 1024;
    private const string AttributionText =
        "netherNode v1.2.3 · TechPsychotic 等贡献者 · GPL-3.0 · github.com/TechPsychotic/netherNode";
    private static readonly Regex ApprovalLine = new(
        @"^(?<friend>.+?) wants to join\. Allow\? \[y/N\]$", RegexOptions.Compiled);
    private static readonly Regex ShortCodeLine = new(
        @"^[a-z]{2,32}(?:-[a-z]{2,32}){3}$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex FullCodeLine = new(
        @"^[a-z0-9]{52}-[a-f0-9]{16}$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex LocalAddressLine = new(
        @"Direct Connect to (?<address>127\.0\.0\.1:\d{1,5})", RegexOptions.Compiled);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _stateLock = new();
    private readonly Queue<string> _pending = new();
    private readonly List<Process> _retired = new();
    private readonly string _toolDirectory = Path.Combine(environment.ContentRootPath,
        "data", "tools", "nethernode-" + VersionNumber);
    private readonly string _dataDirectory = Path.Combine(environment.ContentRootPath,
        "data", "nethernode");
    private Process? _process;
    private bool _expectHostCode;
    private string? _lastOutput;
    private string? _lastError;
    private NetherNodeStatus _status = new(false, "未安装", null, null, null, null,
        "首次使用需要从 netherNode 官方 GitHub 下载联机组件。", VersionNumber, AttributionText);

    private string ExecutablePath => Path.Combine(_toolDirectory, "nethernode.exe");
    public NetherNodeStatus Status
    {
        get
        {
            lock (_stateLock)
            {
                var installed = File.Exists(ExecutablePath) &&
                    File.Exists(Path.Combine(_toolDirectory, "LICENSE.txt"));
                var phase = installed && _status.Phase == "未安装" ? "空闲" : _status.Phase;
                var message = phase == "空闲" && _status.Phase == "未安装"
                    ? "可创建房间或输入好友代码加入。" : _status.Message;
                return _status with { Installed = installed, Phase = phase, Message = message };
            }
        }
    }

    public async Task<NetherNodeStatus> InstallAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (ExistingInstallation() is { } installed) return installed;
            EnsureSupportedPlatform();
            var parent = Path.GetDirectoryName(_toolDirectory)!;
            Directory.CreateDirectory(parent);
            var zipPath = Path.Combine(parent, $"nethernode-{Guid.NewGuid():N}.zip.part");
            EnsureTargetWithinTools(zipPath);
            try
            {
                // 24 MB 发布包来自固定官方地址，限制下载体积并验证 GitHub 发布页给出的摘要。
                using var response = await clients.CreateClient("upstream").GetAsync(
                    PackageUrl, HttpCompletionOption.ResponseHeadersRead, ct);
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength is > MaxPackageBytes)
                    throw new InvalidDataException("联机组件下载文件超出预期大小。");
                await using (var source = await response.Content.ReadAsStreamAsync(ct))
                await using (var target = File.Create(zipPath))
                    await CopyBoundedAsync(source, target, ct);
                return await InstallVerifiedZipAsync(zipPath, ct);
            }
            finally
            {
                if (File.Exists(zipPath)) File.Delete(zipPath);
            }
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// 官方 GitHub 在部分网络中可能超时；用户可自行下载同一个官方 ZIP 并从界面导入。
    /// 此路径与在线下载共用摘要与可执行文件校验，绝不执行用户指定的任意 ZIP。
    /// 学习重点：Stream 流复制、大小上限，以及把多种输入汇聚到一个验证入口。
    /// </summary>
    public async Task<NetherNodeStatus> InstallFromArchiveAsync(Stream source, long length,
        CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (ExistingInstallation() is { } installed) return installed;
            EnsureSupportedPlatform();
            if (length is < 1 or > MaxPackageBytes)
                throw new InvalidDataException("联机组件 ZIP 大小无效或超过 64 MB。");
            var parent = Path.GetDirectoryName(_toolDirectory)!;
            Directory.CreateDirectory(parent);
            var zipPath = Path.Combine(parent, $"nethernode-{Guid.NewGuid():N}.zip.part");
            EnsureTargetWithinTools(zipPath);
            try
            {
                await using (var target = File.Create(zipPath))
                    await CopyBoundedAsync(source, target, ct);
                return await InstallVerifiedZipAsync(zipPath, ct);
            }
            finally { if (File.Exists(zipPath)) File.Delete(zipPath); }
        }
        finally { _gate.Release(); }
    }

    private NetherNodeStatus? ExistingInstallation()
    {
        if (File.Exists(ExecutablePath) && File.Exists(Path.Combine(_toolDirectory, "LICENSE.txt")))
        {
            try { VerifyExecutable(); return Status; }
            catch (InvalidDataException) { /* 程序损坏时允许从完整发布包修复。 */ }
        }
        lock (_stateLock)
            if (_process is { HasExited: false })
                throw new InvalidOperationException("请先关闭联机，再修复组件。");
        return null;
    }

    private static void EnsureSupportedPlatform()
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitOperatingSystem)
            throw new PlatformNotSupportedException("当前仅提供 netherNode Windows x64 组件。");
    }

    private static async Task CopyBoundedAsync(Stream source, Stream target, CancellationToken ct)
    {
        var buffer = new byte[1024 * 128];
        long count = 0;
        int length;
        while ((length = await source.ReadAsync(buffer, ct)) != 0)
        {
            count += length;
            if (count > MaxPackageBytes)
                throw new InvalidDataException("联机组件 ZIP 超过 64 MB，已拒绝安装。");
            await target.WriteAsync(buffer.AsMemory(0, length), ct);
        }
    }

    private void EnsureTargetWithinTools(string target)
    {
        var parent = Path.GetFullPath(Path.GetDirectoryName(_toolDirectory)!)
            .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!Path.GetFullPath(target).StartsWith(parent, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("联机组件目标路径超出 tools 目录。");
    }

    private async Task<NetherNodeStatus> InstallVerifiedZipAsync(string zipPath, CancellationToken ct)
    {
        var hash = await HashAsync(zipPath, ct);
        if (!hash.Equals(PackageSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("netherNode 发布包 SHA-256 不匹配，已拒绝安装。");
        var parent = Path.GetDirectoryName(_toolDirectory)!;
        var stage = Path.Combine(parent, $"nethernode-{Guid.NewGuid():N}.tmp");
        var backup = Path.Combine(parent, $"nethernode-{Guid.NewGuid():N}.backup");
        // Windows 递归删除/移动前先确认解析后的目标仍位于 data/tools 内。
        foreach (var target in new[] { stage, backup, _toolDirectory })
            EnsureTargetWithinTools(target);
        try
        {
            Directory.CreateDirectory(stage);
            using (var archive = ZipFile.OpenRead(zipPath))
            {
                foreach (var name in new[] { "nethernode.exe", "LICENSE.txt", "README.txt" })
                {
                    var entry = archive.Entries.SingleOrDefault(item =>
                        item.FullName.Replace('\\', '/').Equals("netherNode/" + name,
                            StringComparison.OrdinalIgnoreCase))
                        ?? throw new InvalidDataException($"联机组件缺少 {name}。");
                    if (entry.Length > 50 * 1024 * 1024)
                        throw new InvalidDataException($"联机组件的 {name} 大小异常。");
                    entry.ExtractToFile(Path.Combine(stage, name));
                }
            }
            var oldExists = Directory.Exists(_toolDirectory);
            if (oldExists)
            {
                if ((File.GetAttributes(_toolDirectory) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("联机组件目录是链接，拒绝替换。");
                Directory.Move(_toolDirectory, backup);
            }
            try
            {
                Directory.Move(stage, _toolDirectory);
                VerifyExecutable();
            }
            catch
            {
                if (Directory.Exists(_toolDirectory)) Directory.Delete(_toolDirectory, recursive: true);
                if (oldExists && Directory.Exists(backup)) Directory.Move(backup, _toolDirectory);
                throw;
            }
            if (oldExists && Directory.Exists(backup))
            {
                try { Directory.Delete(backup, recursive: true); }
                catch (IOException) { /* 新版本已验证；旧备份可下次人工清理。 */ }
            }
            lock (_stateLock)
                _status = _status with { Installed = true, Phase = "空闲",
                    Message = "联机组件已通过 SHA-256 校验，可创建或加入房间。" };
            return Status;
        }
        finally { if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true); }
    }

    public async Task<NetherNodeStatus> HostAsync(NetherNodeHostRequest input, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            EnsureCanStart(input.InstanceId);
            // RoomService 仍检查近期日志、监听 PID 和 THL 启动的 Java 进程；第三方传输
            // 不能把任意 localhost 服务通过公开网络分享出去。
            var port = rooms.ResolveVerifiedLanPort(input.InstanceId, input.Port);
            using (var probe = new System.Net.Sockets.TcpClient())
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(3));
                await probe.ConnectAsync(IPAddress.Loopback, port, timeout.Token);
            }
            return Start("host", ["host", port.ToString()],
                "正在建立联机通道；等待 netherNode 返回房间代码。");
        }
        finally { _gate.Release(); }
    }

    public async Task<NetherNodeStatus> JoinAsync(NetherNodeJoinRequest input, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            EnsureCanStart(input.InstanceId);
            var code = input.Code?.Trim() ?? "";
            if (code.Length is < 4 or > 512 || code.Any(char.IsControl))
                throw new ArgumentException("好友代码格式无效。");
            var words = code.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (words.Length is < 1 or > 12)
                throw new ArgumentException("好友代码格式无效。");
            return Start("join", ["join", .. words],
                "正在连接好友并等待房主批准。");
        }
        finally { _gate.Release(); }
    }

    public async Task<NetherNodeStatus> ApproveAsync(NetherNodeApproval input, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            Process process;
            lock (_stateLock)
            {
                process = _process ?? throw new InvalidOperationException("没有活动联机房间。");
                if (_status.Mode != "host" || _pending.Count == 0 || process.HasExited)
                    throw new InvalidOperationException("没有等待批准的访客。");
            }
            // v1.2.3 CLI 的 HostEvent::Request 默认阻塞在 stdin 读取；绝不传 --yes。
            await process.StandardInput.WriteLineAsync(input.Allow ? "y" : "n");
            await process.StandardInput.FlushAsync(ct);
            lock (_stateLock)
            {
                _pending.Dequeue();
                _status = _status with { PendingFriend = _pending.TryPeek(out var next) ? next : null,
                    Message = input.Allow ? "已允许访客加入，等待连接。" : "已拒绝访客加入。" };
            }
            return Status;
        }
        finally { _gate.Release(); }
    }

    public async Task<NetherNodeStatus> CloseAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            Process? process;
            Process[] retired;
            lock (_stateLock)
            {
                process = _process;
                _process = null;
                retired = _retired.ToArray();
                _retired.Clear();
                _pending.Clear();
                _expectHostCode = false;
                _status = _status with { Phase = File.Exists(ExecutablePath) ? "空闲" : "未安装",
                    Mode = null, Code = null, LocalAddress = null, PendingFriend = null,
                    Message = "联机已关闭。" };
            }
            if (process is not null)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                try { await process.WaitForExitAsync(ct); }
                catch (InvalidOperationException) { }
                process.Dispose();
            }
            foreach (var old in retired) old.Dispose();
            return Status;
        }
        finally { _gate.Release(); }
    }

    private void EnsureCanStart(Guid instanceId)
    {
        VerifyExecutable();
        lock (_stateLock)
            if (_process is { HasExited: false })
                throw new InvalidOperationException("已有 netherNode 联机会话，请先关闭。");
        if (rooms.Status.Phase is "房主" or "访客")
            throw new InvalidOperationException("THL 自建中继房间正在使用，请先关闭该房间。");
        if (!store.Read().Instances.Any(item => item.Id == instanceId && item.State == "已安装"))
            throw new ArgumentException("请选择已安装的游戏版本。");
    }

    private NetherNodeStatus Start(string mode, IReadOnlyList<string> args, string message)
    {
        Directory.CreateDirectory(_dataDirectory);
        var info = new ProcessStartInfo(ExecutablePath)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = _toolDirectory
        };
        info.ArgumentList.Add("--data-dir");
        info.ArgumentList.Add(_dataDirectory);
        info.ArgumentList.Add("share");
        foreach (var arg in args) info.ArgumentList.Add(arg);
        var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        lock (_stateLock)
        {
            // Exited 事件可能早于异步标准输出读取结束；等到下一次启动才释放旧
            // Process 句柄，避免进程刚退出时把最后一行错误日志截断。
            foreach (var old in _retired) old.Dispose();
            _retired.Clear();
            _pending.Clear();
            _expectHostCode = false;
            _lastOutput = null;
            _lastError = null;
            _status = _status with { Installed = true, Phase = "连接中", Mode = mode,
                Code = null, LocalAddress = null, PendingFriend = null, Message = message };
            _process = process;
        }
        process.OutputDataReceived += (_, e) => OnOutput(process, e.Data, false);
        process.ErrorDataReceived += (_, e) => OnOutput(process, e.Data, true);
        process.Exited += (_, _) => OnExited(process);
        try
        {
            if (!process.Start()) throw new InvalidOperationException("netherNode 进程未能启动。");
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            return Status;
        }
        catch
        {
            lock (_stateLock)
            {
                if (ReferenceEquals(_process, process)) _process = null;
                _status = _status with { Phase = "失败", Mode = null,
                    Message = "netherNode 进程启动失败。" };
            }
            process.Dispose();
            throw;
        }
    }

    private void OnOutput(Process process, string? raw, bool error)
    {
        if (raw is null) return;
        var line = raw.Trim();
        if (line.Length == 0) return;
        lock (_stateLock)
        {
            if (!ReferenceEquals(_process, process)) return;
            _lastOutput = line;
            if (error) _lastError = line;
            if (_status.Mode == "host")
            {
                if (line.StartsWith("Sharing localhost:", StringComparison.Ordinal))
                {
                    _expectHostCode = true;
                    return;
                }
                if (_expectHostCode && (ShortCodeLine.IsMatch(line) || FullCodeLine.IsMatch(line)))
                {
                    _expectHostCode = false;
                    _status = _status with { Phase = "房主", Code = line,
                        Message = "已生成加入代码；请让好友连接测试，收到申请后仍需批准。" };
                    return;
                }
                var approval = ApprovalLine.Match(line);
                if (approval.Success)
                {
                    _pending.Enqueue(approval.Groups["friend"].Value);
                    _status = _status with { PendingFriend = _pending.Peek(),
                        Message = "有访客申请加入，请选择允许或拒绝。" };
                    return;
                }
                if (line.EndsWith(" joined", StringComparison.Ordinal))
                {
                    _status = _status with { Message = line };
                    return;
                }
            }
            else if (_status.Mode == "join")
            {
                var connected = LocalAddressLine.Match(line);
                if (connected.Success)
                {
                    _status = _status with { Phase = "访客",
                        LocalAddress = connected.Groups["address"].Value,
                        Message = "本机连接入口已就绪，可在 Minecraft 多人游戏中连接此地址。" };
                    return;
                }
                if (line.Contains("waiting for your friend to allow", StringComparison.OrdinalIgnoreCase))
                    _status = _status with { Message = "等待房主批准加入。" };
            }
            if (error && (line.StartsWith("Error:", StringComparison.OrdinalIgnoreCase) ||
                          line.Contains("failed", StringComparison.OrdinalIgnoreCase)))
                _status = _status with { Message = line };
        }
    }

    private void OnExited(Process process)
    {
        _ = Task.Run(() =>
        {
            // 等待读取 stdout/stderr 的异步事件结束，才能保存最后一行真正的错误。
            try { process.WaitForExit(); }
            catch (InvalidOperationException) { return; }
            lock (_stateLock)
            {
                if (!ReferenceEquals(_process, process)) return;
                _process = null;
                _retired.Add(process);
                _pending.Clear();
                _expectHostCode = false;
                var error = _lastError ?? _lastOutput;
                _status = _status with { Phase = process.ExitCode == 0 ? "空闲" : "失败",
                    Mode = null, Code = null, LocalAddress = null, PendingFriend = null,
                    Message = process.ExitCode == 0 ? "联机进程已结束。" :
                        $"联机进程退出（代码 {process.ExitCode}）：{error ?? "请检查网络与好友代码。"}" };
            }
        });
    }

    private void VerifyExecutable()
    {
        if (!File.Exists(ExecutablePath) || !File.Exists(Path.Combine(_toolDirectory, "LICENSE.txt")))
            throw new InvalidOperationException("尚未安装 netherNode 联机组件。请先点击安装。");
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(ExecutablePath)));
        if (!hash.Equals(ExecutableSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("netherNode 程序文件 SHA-256 不匹配，已拒绝运行。");
    }

    private static async Task<string> HashAsync(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
    }

    public void Dispose()
    {
        lock (_stateLock)
        {
            try { if (_process is { HasExited: false } process) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            _process?.Dispose();
            foreach (var old in _retired) old.Dispose();
            _retired.Clear();
        }
        _gate.Dispose();
    }
}
