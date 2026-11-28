using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls(Environment.GetEnvironmentVariable("THL_RELAY_LISTEN") ?? "http://127.0.0.1:32148");
builder.Services.AddSingleton<RoomRegistry>();
var app = builder.Build();
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });

app.MapGet("/health", () => Results.Ok(new { service = "THL relay", protocol = 1 }));
app.MapPost("/v1/rooms", (CreateRoom input, RoomRegistry rooms, HttpRequest request) =>
{
    // 公网部署必须设置创建密钥，防止陌生人无限建立房间占用内存/带宽。
    var createKey = Environment.GetEnvironmentVariable("THL_RELAY_CREATE_KEY");
    if (string.IsNullOrEmpty(createKey) || !FixedEquals(Bearer(request), createKey))
        return Results.Json(new { error = "中继未配置创建密钥，或请求没有正确的创建密钥。" }, statusCode: 403);
    if (input.Fingerprint is null || input.Fingerprint.Length != 64 ||
        !input.Fingerprint.All(Uri.IsHexDigit))
        return Results.BadRequest(new { error = "版本指纹无效。" });
    RelayRoom room;
    try { room = rooms.Create(input.Fingerprint.ToLowerInvariant(), input.VersionLabel ?? ""); }
    catch (InvalidOperationException ex)
    { return Results.Json(new { error = ex.Message }, statusCode: 503); }
    return Results.Ok(new { code = room.Code, inviteKey = room.InviteKey,
        hostToken = room.HostToken, expiresAt = room.ExpiresAt });
});
app.MapGet("/v1/rooms/{code}", (string code, RoomRegistry rooms) =>
    rooms.Find(code) is { } room
        ? Results.Ok(new { code = room.Code, fingerprint = room.Fingerprint,
            versionLabel = room.VersionLabel, expiresAt = room.ExpiresAt,
            hostOnline = room.HostCount > 0 })
        : Results.NotFound(new { error = "房间不存在或已过期。" }));
app.MapDelete("/v1/rooms/{code}", (string code, RoomRegistry rooms, HttpRequest request) =>
{
    var room = rooms.Find(code);
    if (room is null) return Results.NotFound();
    if (!FixedEquals(Bearer(request), room.HostToken)) return Results.StatusCode(403);
    rooms.Remove(code);
    return Results.NoContent();
});
app.MapPost("/v1/rooms/{code}/admit", (string code, JoinCheck input,
    RoomRegistry rooms, HttpRequest request) =>
{
    var room = rooms.Find(code);
    if (room is null) return Results.NotFound(new { error = "房间不存在或已过期。" });
    if (!FixedEquals(Bearer(request), room.InviteKey))
        return Results.Json(new { error = "邀请密钥无效。房间号不能单独用于加入。" }, statusCode: 403);
    if (!FixedEquals(input.Fingerprint, room.Fingerprint))
        return Results.Conflict(new { error = "游戏版本、加载器或模组文件与房主不一致。" });
    return Results.Ok(new { ready = room.HostCount > 0 });
});
app.Map("/v1/rooms/{code}/host", async (HttpContext context, string code, RoomRegistry rooms) =>
{
    var room = rooms.Find(code);
    if (room is null) { context.Response.StatusCode = 404; return; }
    if (!FixedEquals(Bearer(context.Request), room.HostToken))
    { context.Response.StatusCode = 403; return; }
    if (!context.WebSockets.IsWebSocketRequest)
    { context.Response.StatusCode = 400; return; }
    using var socket = await context.WebSockets.AcceptWebSocketAsync();
    var bridge = new HostBridge(socket);
    if (!room.AddHost(bridge))
    {
        await socket.CloseAsync(WebSocketCloseStatus.PolicyViolation, "房主待命连接过多", CancellationToken.None);
        return;
    }
    try { await bridge.Completion.Task.WaitAsync(context.RequestAborted); }
    catch (OperationCanceledException) { }
    finally
    {
        bridge.Completion.TrySetResult();
        room.RemoveHost(bridge);
        if (socket.State == WebSocketState.Open)
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "结束", CancellationToken.None);
    }
});
app.Map("/v1/rooms/{code}/guest", async (HttpContext context, string code, RoomRegistry rooms) =>
{
    var room = rooms.Find(code);
    if (room is null) { context.Response.StatusCode = 404; return; }
    if (!FixedEquals(Bearer(context.Request), room.InviteKey))
    { context.Response.StatusCode = 403; return; }
    if (!FixedEquals(context.Request.Headers["X-THL-Fingerprint"].ToString(), room.Fingerprint))
    { context.Response.StatusCode = 409; return; }
    if (!context.WebSockets.IsWebSocketRequest)
    { context.Response.StatusCode = 400; return; }
    // 等待房主的出站 WebSocket。访客只持有邀请密钥，不知道房主的令牌和局域网端口。
    HostBridge? bridge = null;
    using var wait = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
    wait.CancelAfter(TimeSpan.FromSeconds(12));
    try { bridge = await room.TakeHostAsync(wait.Token); }
    catch (OperationCanceledException) { context.Response.StatusCode = 503; return; }
    try
    {
        using var guest = await context.WebSockets.AcceptWebSocketAsync();
        await bridge.Socket.SendAsync(Encoding.UTF8.GetBytes("connect"),
            WebSocketMessageType.Text, true, context.RequestAborted);
        using var transfer = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        var guestToHost = Pump(guest, bridge.Socket, transfer.Token);
        var hostToGuest = Pump(bridge.Socket, guest, transfer.Token);
        await Task.WhenAny(guestToHost, hostToGuest);
        transfer.Cancel();
        guest.Abort();
        bridge.Socket.Abort();
        try { await Task.WhenAll(guestToHost, hostToGuest); }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException) { }
    }
    catch (WebSocketException) { }
    finally { bridge.Completion.TrySetResult(); }
});

app.Run();

static string? Bearer(HttpRequest request)
{
    var value = request.Headers.Authorization.ToString();
    return value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? value[7..] : null;
}
static bool FixedEquals(string? a, string? b) => a is not null && b is not null &&
    CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
static async Task Pump(WebSocket source, WebSocket destination, CancellationToken ct)
{
    var bytes = new byte[64 * 1024];
    while (!ct.IsCancellationRequested && source.State == WebSocketState.Open &&
           destination.State == WebSocketState.Open)
    {
        var received = await source.ReceiveAsync(bytes, ct);
        if (received.MessageType == WebSocketMessageType.Close) break;
        if (received.MessageType != WebSocketMessageType.Binary) break;
        await destination.SendAsync(bytes.AsMemory(0, received.Count),
            WebSocketMessageType.Binary, received.EndOfMessage, ct);
    }
}

record CreateRoom(string? Fingerprint, string? VersionLabel);
record JoinCheck(string? Fingerprint);

sealed class HostBridge(WebSocket socket)
{
    public WebSocket Socket { get; } = socket;
    public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

sealed class RelayRoom(string code, string fingerprint, string versionLabel)
{
    // LinkedList 可在房主断线时移除待命项，避免 Channel 累计失效 WebSocket。
    private readonly LinkedList<HostBridge> _available = new();
    private readonly object _gate = new();
    private TaskCompletionSource _availableSignal = NewSignal();
    private readonly ConcurrentDictionary<HostBridge, byte> _hosts = new();
    private bool _closed;
    public string Code { get; } = code;
    public string Fingerprint { get; } = fingerprint;
    public string VersionLabel { get; } = versionLabel;
    public string InviteKey { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
    public string HostToken { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
    public DateTimeOffset ExpiresAt { get; } = DateTimeOffset.UtcNow.AddHours(4);
    public int HostCount => _hosts.Count;
    public bool AddHost(HostBridge bridge)
    {
        lock (_gate)
        {
            if (_closed || _hosts.Count >= 8) return false;
            _hosts.TryAdd(bridge, 0);
            _available.AddLast(bridge);
            _availableSignal.TrySetResult();
            return true;
        }
    }
    public void RemoveHost(HostBridge bridge)
    {
        lock (_gate)
        {
            _hosts.TryRemove(bridge, out _);
            _available.Remove(bridge);
            if (_available.Count == 0) _availableSignal = NewSignal();
        }
    }
    public async Task<HostBridge> TakeHostAsync(CancellationToken ct)
    {
        while (true)
        {
            Task? wait = null;
            lock (_gate)
            {
                if (_closed) throw new OperationCanceledException("房间已关闭。");
                while (_available.First is { } first)
                {
                    _available.RemoveFirst();
                    if (_available.Count == 0) _availableSignal = NewSignal();
                    var bridge = first.Value;
                    if (!bridge.Completion.Task.IsCompleted && bridge.Socket.State == WebSocketState.Open)
                        return bridge;
                }
                wait = _availableSignal.Task;
            }
            await wait.WaitAsync(ct);
        }
    }
    public void Close()
    {
        lock (_gate)
        {
            _closed = true;
            _available.Clear();
            _availableSignal.TrySetResult();
        }
        foreach (var host in _hosts.Keys)
        {
            host.Socket.Abort();
            host.Completion.TrySetResult();
        }
    }
    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);
}

sealed class RoomRegistry
{
    private readonly ConcurrentDictionary<string, RelayRoom> _rooms = new(StringComparer.OrdinalIgnoreCase);
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    public RelayRoom Create(string fingerprint, string versionLabel)
    {
        foreach (var old in _rooms.Where(item => item.Value.ExpiresAt <= DateTimeOffset.UtcNow))
            Remove(old.Key);
        if (_rooms.Count >= 512) throw new InvalidOperationException("中继房间数已达上限，请稍后再试。");
        while (true)
        {
            var random = RandomNumberGenerator.GetBytes(8);
            var code = new string(random.Select(b => Alphabet[b % Alphabet.Length]).ToArray());
            var room = new RelayRoom(code, fingerprint, versionLabel);
            if (_rooms.TryAdd(code, room)) return room;
        }
    }
    public RelayRoom? Find(string code)
    {
        if (!_rooms.TryGetValue(code.Trim(), out var room)) return null;
        if (room.ExpiresAt > DateTimeOffset.UtcNow) return room;
        Remove(code);
        return null;
    }
    public void Remove(string code)
    {
        if (_rooms.TryRemove(code, out var room)) room.Close();
    }
}
