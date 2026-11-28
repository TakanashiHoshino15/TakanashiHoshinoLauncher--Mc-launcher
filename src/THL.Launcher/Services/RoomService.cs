using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace THL.Launcher.Services;

public record RoomStatus(string Phase, string? RoomCode, string? InviteKey,
    string? LocalAddress, string Message, bool RelayConfigured, string? RelayUrl);
public record RoomConfiguration(string? RelayUrl, string? CreateKey);
public record CreateRoomRequest(Guid InstanceId, int Port);
public record JoinRoomRequest(string Code, string InviteKey, Guid InstanceId);

/// <summary>
/// Java 版单人世界的本机 TCP 代理。房间号只负责定位；独立随机邀请密钥授权访客。
/// 代理通过 WSS 向公开中继建立出站连接，无需用户配置路由器端口映射。
/// 学习重点：DI、async/await、TCP、WebSocket、取消令牌及 SHA-256。
/// </summary>
public sealed class RoomService(IHttpClientFactory clients, AppStore store, GamePaths paths,
    IWebHostEnvironment environment, LaunchService launches) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _configurationPath = Path.Combine(environment.ContentRootPath, "data", "relay.json");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly Regex LanPort = new(
        @"(?:Local game hosted on port|Started on port|Started serving on)\s+(\d{1,5})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private RoomConfiguration? _configuration;
    private Session? _session;

    private RoomConfiguration Configuration
    {
        get
        {
            if (_configuration is not null) return _configuration;
            RoomConfiguration saved;
            try
            {
                saved = File.Exists(_configurationPath)
                    ? System.Text.Json.JsonSerializer.Deserialize<RoomConfiguration>(
                        File.ReadAllText(_configurationPath), Json) ?? new(null, null)
                    : new(null, null);
            }
            catch (JsonException) { saved = new(null, null); }
            _configuration = saved with
            {
                RelayUrl = Environment.GetEnvironmentVariable("THL_RELAY_URL") ?? saved.RelayUrl,
                CreateKey = Environment.GetEnvironmentVariable("THL_RELAY_CREATE_KEY") ?? saved.CreateKey
            };
            return _configuration;
        }
    }

    public RoomStatus Status
    {
        get
        {
            var session = _session;
            var url = Configuration.RelayUrl;
            var configured = !string.IsNullOrWhiteSpace(url);
            if (session is null) return new(configured ? "空闲" : "未配置", null, null, null,
                configured ? "请先在游戏中对局域网开放，再创建房间。" : "请配置可访问的 THL 中继服务。",
                configured, url);
            return new(session.IsHost ? "房主" : "访客", session.Code,
                session.IsHost ? session.InviteKey : null, session.LocalAddress,
                session.IsHost ? "房间已创建；将房间号和独立邀请密钥交给好友。"
                    : $"本机代理已开启；在 Minecraft 多人游戏中连接 {session.LocalAddress}。",
                configured, url);
        }
    }

    public RoomStatus Configure(RoomConfiguration input)
    {
        if (_session is not null) throw new InvalidOperationException("请先关闭当前联机房间。");
        var url = input.RelayUrl?.Trim();
        if (!string.IsNullOrEmpty(url)) ValidateUrl(url);
        _configuration = new(url, input.CreateKey is null ? Configuration.CreateKey : input.CreateKey.Trim());
        Directory.CreateDirectory(Path.GetDirectoryName(_configurationPath)!);
        var temp = _configurationPath + ".tmp";
        File.WriteAllText(temp, System.Text.Json.JsonSerializer.Serialize(_configuration, Json));
        File.Move(temp, _configurationPath, overwrite: true);
        return Status;
    }

    public async Task<RoomStatus> CreateAsync(CreateRoomRequest input, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_session is not null) throw new InvalidOperationException("已有联机会话，请先关闭。");
            var relay = RelayUrl();
            if (string.IsNullOrWhiteSpace(Configuration.CreateKey))
                throw new InvalidOperationException("请配置中继创建密钥。");
            // 界面留空时传入 0。先从该实例的近期日志取最近一次 LAN 端口，
            // 随后仍用 ConfirmPort 核对监听进程与 THL 的启动记录，避免转发任意本机服务。
            var instance = Instance(input.InstanceId);
            var gamePort = ResolveVerifiedLanPort(input.InstanceId, input.Port);
            using (var probe = new TcpClient())
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(3));
                await probe.ConnectAsync(IPAddress.Loopback, gamePort, timeout.Token);
            }
            var fingerprint = Fingerprint(instance);
            using var request = new HttpRequestMessage(HttpMethod.Post, Api(relay, "v1/rooms"));
            request.Headers.Authorization = new("Bearer", Configuration.CreateKey);
            request.Content = System.Net.Http.Json.JsonContent.Create(new
                { fingerprint = fingerprint.Hash, versionLabel = fingerprint.Label });
            using var reply = await clients.CreateClient("relay").SendAsync(request, ct);
            await EnsureSuccess(reply, ct);
            var room = await reply.Content.ReadFromJsonAsync<CreatedRoom>(Json, ct)
                ?? throw new InvalidDataException("中继未返回房间。");
            if (string.IsNullOrWhiteSpace(room.Code) || string.IsNullOrWhiteSpace(room.InviteKey) ||
                string.IsNullOrWhiteSpace(room.HostToken))
                throw new InvalidDataException("中继返回的房间资料不完整。");
            var session = new Session(relay, room.Code, room.InviteKey, room.HostToken,
                fingerprint.Hash, true, gamePort, null);
            _session = session;
            // 每位访客使用独立的待命 WebSocket；四位同时加入也无需在房主路由器开放端口。
            for (var i = 0; i < 4; i++) _ = HostWorker(session);
            try
            {
                // 首条待命通道已被中继确认后才报告“房间已创建”。
                for (var i = 0; i < 40; i++)
                {
                    await Task.Delay(150, ct);
                    try
                    {
                        using var ready = await clients.CreateClient("relay").GetAsync(
                            Api(relay, $"v1/rooms/{Uri.EscapeDataString(room.Code)}"), ct);
                        if (ready.IsSuccessStatusCode &&
                            (await ready.Content.ReadFromJsonAsync<RoomInfo>(Json, ct))?.HostOnline == true)
                            return Status;
                    }
                    catch (HttpRequestException) { }
                }
                throw new InvalidOperationException("房间已创建，但房主代理未能连上中继；请检查 WSS 与防火墙。");
            }
            catch
            {
                session.Cancel.Cancel();
                _session = null;
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                using var remove = new HttpRequestMessage(HttpMethod.Delete,
                    Api(relay, $"v1/rooms/{Uri.EscapeDataString(room.Code)}"));
                remove.Headers.Authorization = new("Bearer", room.HostToken);
                try { using var ignored = await clients.CreateClient("relay").SendAsync(remove, cleanup.Token); }
                catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { }
                throw;
            }
        }
        finally { _gate.Release(); }
    }

    public async Task<RoomStatus> JoinAsync(JoinRoomRequest input, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_session is not null) throw new InvalidOperationException("已有联机会话，请先关闭。");
            var relay = RelayUrl();
            if (string.IsNullOrWhiteSpace(input.Code) || string.IsNullOrWhiteSpace(input.InviteKey))
                throw new ArgumentException("请输入房间号和独立邀请密钥。");
            var code = input.Code.Trim().ToUpperInvariant();
            var fingerprint = Fingerprint(Instance(input.InstanceId));
            using (var reply = await clients.CreateClient("relay")
                .GetAsync(Api(relay, $"v1/rooms/{Uri.EscapeDataString(code)}"), ct))
            {
                await EnsureSuccess(reply, ct);
                var room = await reply.Content.ReadFromJsonAsync<RoomInfo>(Json, ct)
                    ?? throw new InvalidDataException("中继未返回房间。");
                if (!string.Equals(room.Fingerprint, fingerprint.Hash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"游戏版本、加载器或模组不匹配。房主：{room.VersionLabel}；本机：{fingerprint.Label}。" +
                        "请对照双方实例 mods 中的 JAR 文件。");
                if (!room.HostOnline) throw new InvalidOperationException("房主尚未连接中继。");
            }
            using (var request = new HttpRequestMessage(HttpMethod.Post,
                Api(relay, $"v1/rooms/{Uri.EscapeDataString(code)}/admit")))
            {
                request.Headers.Authorization = new("Bearer", input.InviteKey.Trim());
                request.Content = System.Net.Http.Json.JsonContent.Create(new { fingerprint = fingerprint.Hash });
                using var reply = await clients.CreateClient("relay").SendAsync(request, ct);
                await EnsureSuccess(reply, ct);
            }
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var session = new Session(relay, code, input.InviteKey.Trim(), null,
                fingerprint.Hash, false, 0, listener)
            { LocalAddress = $"127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}" };
            _session = session;
            _ = GuestLoop(session);
            return Status;
        }
        finally { _gate.Release(); }
    }

    public async Task<RoomStatus> CloseAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var session = _session;
            if (session is null) return Status;
            _session = null;
            session.Cancel.Cancel();
            session.Listener?.Stop();
            if (session.IsHost)
            {
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Delete,
                        Api(session.Relay, $"v1/rooms/{Uri.EscapeDataString(session.Code)}"));
                    request.Headers.Authorization = new("Bearer", session.HostToken);
                    using var reply = await clients.CreateClient("relay").SendAsync(request, ct);
                    reply.EnsureSuccessStatusCode();
                }
                catch (HttpRequestException) { /* 离线中继上的房间仍会按到期时间自动失效。 */ }
            }
            return Status;
        }
        finally { _gate.Release(); }
    }

    private async Task HostWorker(Session session)
    {
        while (!session.Cancel.IsCancellationRequested)
        {
            try
            {
                using var socket = new ClientWebSocket();
                socket.Options.SetRequestHeader("Authorization", "Bearer " + session.HostToken);
                using var connect = CancellationTokenSource.CreateLinkedTokenSource(session.Cancel.Token);
                connect.CancelAfter(TimeSpan.FromSeconds(12));
                await socket.ConnectAsync(SocketUrl(session.Relay, $"v1/rooms/{session.Code}/host"), connect.Token);
                var signal = new byte[64];
                var received = await socket.ReceiveAsync(signal.AsMemory(), session.Cancel.Token);
                if (received.MessageType != WebSocketMessageType.Text ||
                    Encoding.UTF8.GetString(signal, 0, received.Count) != "connect") continue;
                using var game = new TcpClient();
                await game.ConnectAsync(IPAddress.Loopback, session.GamePort, session.Cancel.Token);
                await Pipe(socket, game, session.Cancel.Token);
            }
            catch (OperationCanceledException) when (session.Cancel.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is WebSocketException or SocketException or IOException or OperationCanceledException)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(2), session.Cancel.Token); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private async Task GuestLoop(Session session)
    {
        try
        {
            while (!session.Cancel.IsCancellationRequested)
            {
                var game = await session.Listener!.AcceptTcpClientAsync(session.Cancel.Token);
                _ = GuestConnection(session, game);
            }
        }
        catch (OperationCanceledException) { }
        catch (SocketException) when (session.Cancel.IsCancellationRequested) { }
    }
    private async Task GuestConnection(Session session, TcpClient game)
    {
        using (game)
        {
            try
            {
                using var socket = new ClientWebSocket();
                socket.Options.SetRequestHeader("Authorization", "Bearer " + session.InviteKey);
                socket.Options.SetRequestHeader("X-THL-Fingerprint", session.Hash);
                using var connect = CancellationTokenSource.CreateLinkedTokenSource(session.Cancel.Token);
                connect.CancelAfter(TimeSpan.FromSeconds(12));
                await socket.ConnectAsync(SocketUrl(session.Relay, $"v1/rooms/{session.Code}/guest"), connect.Token);
                await Pipe(socket, game, session.Cancel.Token);
            }
            catch (Exception ex) when (ex is WebSocketException or SocketException or IOException or OperationCanceledException)
            { /* Minecraft 会收到连接关闭，并显示连接失败。 */ }
        }
    }

    private static async Task Pipe(ClientWebSocket socket, TcpClient game, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var stream = game.GetStream();
        var outbound = Task.Run(async () =>
        {
            var buffer = new byte[64 * 1024];
            while (!linked.IsCancellationRequested)
            {
                var length = await stream.ReadAsync(buffer, linked.Token);
                if (length == 0) break;
                await socket.SendAsync(buffer.AsMemory(0, length), WebSocketMessageType.Binary, true, linked.Token);
            }
        }, linked.Token);
        var inbound = Task.Run(async () =>
        {
            var buffer = new byte[64 * 1024];
            while (!linked.IsCancellationRequested)
            {
                var received = await socket.ReceiveAsync(buffer.AsMemory(), linked.Token);
                if (received.MessageType != WebSocketMessageType.Binary) break;
                await stream.WriteAsync(buffer.AsMemory(0, received.Count), linked.Token);
            }
        }, linked.Token);
        try { await Task.WhenAny(outbound, inbound); }
        finally
        {
            linked.Cancel();
            game.Close();
            socket.Abort();
            try { await Task.WhenAll(outbound, inbound); }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or
                                       WebSocketException or ObjectDisposedException) { }
        }
    }

    private GameInstance Instance(Guid id)
    {
        var instance = store.Read().Instances.FirstOrDefault(i => i.Id == id)
            ?? throw new ArgumentException("请选择已下载的游戏版本。");
        if (instance.State != "已安装") throw new ArgumentException("该版本尚未安装完成。");
        return instance;
    }
    /// <summary>
    /// 给其它联机传输方式复用同一套游戏端口核验。端口 0 从近期游戏日志自动识别，
    /// 然后将监听 PID 与 THL 启动的 Java 进程对照，避免向外共享任意本机程序。
    /// 学习重点：把一段需要共同遵守的校验抽成方法，不在多个模块复制安全规则。
    /// </summary>
    public int ResolveVerifiedLanPort(Guid instanceId, int requestedPort)
    {
        if (requestedPort is < 0 or > 65535) throw new ArgumentException("局域网端口无效。");
        var instance = Instance(instanceId);
        var port = requestedPort == 0 ? RecentLanPort(instance) : requestedPort;
        ConfirmPort(instance, port);
        return port;
    }
    private int RecentLanPort(GameInstance instance)
    {
        var path = Path.Combine(paths.InstanceRoot(instance.Id), "logs", "latest.log");
        if (!File.Exists(path) || DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > TimeSpan.FromHours(12))
            throw new InvalidOperationException("没有近期游戏日志。请先启动该实例并在单人世界开放局域网。");
        var found = File.ReadLines(path).Reverse().Take(3000)
            .Select(line => LanPort.Match(line)).FirstOrDefault(match => match.Success);
        if (found is null || !int.TryParse(found.Groups[1].Value, out var loggedPort) || loggedPort is < 1 or > 65535)
            throw new InvalidOperationException("未能从游戏日志识别局域网端口。请确认已在单人世界开放局域网，或手动填写端口。");
        return loggedPort;
    }
    private void ConfirmPort(GameInstance instance, int port)
    {
        if (RecentLanPort(instance) != port)
            throw new InvalidOperationException("端口与游戏最近开放的局域网端口不一致。");
        // 旧日志 + 碰巧复用同一端口的其他服务不能被转发给访客。Windows TCP 表给出监听
        // 端口所属 PID，再和 LaunchService 当前运行的那个实例 PID 对照。
        var pid = ListeningProcessId(port);
        if (pid is null || !launches.Jobs.Any(job => job.InstanceId == instance.Id &&
                job.State == "running" && job.Pid == pid))
            throw new InvalidOperationException("该端口不是由当前 THL 启动的游戏实例监听；请重新启动游戏并开放局域网。");
        try
        {
            using var process = Process.GetProcessById(pid.Value);
            if (process.HasExited || process.ProcessName is not ("java" or "javaw"))
                throw new InvalidOperationException("局域网端口所属进程不是仍在运行的 Java 游戏。");
        }
        catch (ArgumentException)
        { throw new InvalidOperationException("游戏进程已经退出，请重新开放局域网。"); }
    }

    private static int? ListeningProcessId(int port)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("当前版本只支持在 Windows 核实游戏端口所属进程。");
        return ListeningProcessIdFromTable(port, 2) ?? ListeningProcessIdFromTable(port, 23);
    }
    private static int? ListeningProcessIdFromTable(int port, int family)
    {
        const int tcpTableOwnerPidListener = 3;
        var size = 0;
        _ = GetExtendedTcpTable(IntPtr.Zero, ref size, false, family, tcpTableOwnerPidListener, 0);
        var memory = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedTcpTable(memory, ref size, false, family, tcpTableOwnerPidListener, 0) != 0)
                throw new InvalidOperationException("无法读取 Windows TCP 端口归属表。");
            var count = Marshal.ReadInt32(memory);
            var first = IntPtr.Add(memory, sizeof(int));
            var rowSize = family == 2 ? Marshal.SizeOf<TcpOwnerRow>() : Marshal.SizeOf<Tcp6OwnerRow>();
            for (var i = 0; i < count; i++)
            {
                var address = IntPtr.Add(first, i * rowSize);
                var localPort = family == 2
                    ? Marshal.PtrToStructure<TcpOwnerRow>(address).LocalPort
                    : Marshal.PtrToStructure<Tcp6OwnerRow>(address).LocalPort;
                var bytes = BitConverter.GetBytes(localPort);
                if (bytes[0] * 256 + bytes[1] == port)
                    return family == 2 ? (int)Marshal.PtrToStructure<TcpOwnerRow>(address).OwningPid
                        : (int)Marshal.PtrToStructure<Tcp6OwnerRow>(address).OwningPid;
            }
            return null;
        }
        finally { Marshal.FreeHGlobal(memory); }
    }
    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(IntPtr table, ref int size,
        [MarshalAs(UnmanagedType.Bool)] bool order, int addressFamily, int tableClass, uint reserved);
    [StructLayout(LayoutKind.Sequential)]
    private struct TcpOwnerRow
    {
        public uint State;
        public uint LocalAddr;
        public uint LocalPort;
        public uint RemoteAddr;
        public uint RemotePort;
        public uint OwningPid;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Tcp6OwnerRow
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)] public byte[] LocalAddr;
        public uint LocalScopeId;
        public uint LocalPort;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)] public byte[] RemoteAddr;
        public uint RemoteScopeId;
        public uint RemotePort;
        public uint State;
        public uint OwningPid;
    }
    private (string Hash, string Label) Fingerprint(GameInstance instance)
    {
        var kind = (instance.LoaderKind ?? "vanilla").ToLowerInvariant();
        var loader = instance.LoaderVersion ?? "";
        var mods = Path.Combine(paths.InstanceRoot(instance.Id), "mods");
        var files = Directory.Exists(mods)
            ? Directory.EnumerateFiles(mods, "*.jar", SearchOption.TopDirectoryOnly)
                .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase).ToArray()
            : [];
        var lines = new List<string> { instance.Version, kind, loader };
        foreach (var file in files)
        {
            using var input = File.OpenRead(file);
            lines.Add(Path.GetFileName(file) + ":" + Convert.ToHexString(SHA256.HashData(input)));
        }
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", lines))))
            .ToLowerInvariant();
        return (hash, $"{instance.Version} · {kind} {loader} · {files.Length} 个模组");
    }
    private Uri RelayUrl()
    {
        if (string.IsNullOrWhiteSpace(Configuration.RelayUrl))
            throw new InvalidOperationException("尚未配置中继服务，不能创建或加入真实房间。");
        ValidateUrl(Configuration.RelayUrl);
        return new Uri(Configuration.RelayUrl.TrimEnd('/') + "/");
    }
    private static void ValidateUrl(string raw)
    {
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var url) || !string.IsNullOrEmpty(url.Query) ||
            !string.IsNullOrEmpty(url.Fragment) || !string.IsNullOrEmpty(url.UserInfo) ||
            !(url.Scheme == "https" || url.Scheme == "http" &&
              (url.Host == "127.0.0.1" || url.Host == "localhost")))
            throw new ArgumentException("中继地址必须为 HTTPS；本机测试可用 HTTP 127.0.0.1。");
    }
    private static Uri Api(Uri relay, string path) => new(relay, path);
    private static Uri SocketUrl(Uri relay, string path)
    {
        var url = new UriBuilder(new Uri(relay, path))
        { Scheme = relay.Scheme == "https" ? "wss" : "ws" };
        return url.Uri;
    }
    private static async Task EnsureSuccess(HttpResponseMessage reply, CancellationToken ct)
    {
        if (reply.IsSuccessStatusCode) return;
        string? message = null;
        try
        {
            using var document = JsonDocument.Parse(await reply.Content.ReadAsStringAsync(ct));
            message = document.RootElement.GetProperty("error").GetString();
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException) { }
        throw new InvalidOperationException(message ?? $"中继请求失败：{(int)reply.StatusCode}");
    }
    public void Dispose()
    {
        _session?.Cancel.Cancel();
        _session?.Listener?.Stop();
        _gate.Dispose();
    }
    private record CreatedRoom(string Code, string InviteKey, string HostToken, DateTimeOffset ExpiresAt);
    private record RoomInfo(string Code, string Fingerprint, string VersionLabel, DateTimeOffset ExpiresAt, bool HostOnline);
    private sealed class Session(Uri relay, string code, string inviteKey, string? hostToken,
        string hash, bool isHost, int gamePort, TcpListener? listener)
    {
        public Uri Relay { get; } = relay;
        public string Code { get; } = code;
        public string InviteKey { get; } = inviteKey;
        public string? HostToken { get; } = hostToken;
        public string Hash { get; } = hash;
        public bool IsHost { get; } = isHost;
        public int GamePort { get; } = gamePort;
        public TcpListener? Listener { get; } = listener;
        public string? LocalAddress { get; set; }
        public CancellationTokenSource Cancel { get; } = new();
    }
}
