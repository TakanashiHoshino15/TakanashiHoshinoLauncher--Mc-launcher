using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace THL.Launcher.Services;

public record MicrosoftAccount(Guid Id, string Name, string Uuid, DateTimeOffset LastVerifiedAt);
public record MicrosoftAuthStatus(bool Configured, string Message);
public record SkinAccountUploadResult(string AccountName, string Model,
    DateTimeOffset SubmittedAt, string Message);
public record DeviceSignIn(Guid Id, string UserCode, string VerificationUri, DateTimeOffset ExpiresAt,
    string State, string? Error, MicrosoftAccount? Account);

internal sealed record SavedMicrosoftAccount(Guid Id, string Name, string Uuid,
    DateTimeOffset LastVerifiedAt, string ProtectedRefreshToken);

internal sealed class DeviceSession(string deviceCode, DeviceSignIn publicState)
{
    public string DeviceCode { get; } = deviceCode;
    public DeviceSignIn PublicState { get; set; } = publicState;
}

/// <summary>
/// 微软授权、Xbox 令牌交换、Minecraft 资格与档案验证都放在服务端。
/// 浏览器只收到设备码和安全的状态，不会拿到访问令牌、刷新令牌或微软密码。
/// 学习顺序：先看 async/await 和 HTTP，再看 OAuth 设备码轮询、JSON、数据保护。
/// </summary>
public sealed class MicrosoftAuthService
{
    private const string DeviceEndpoint = "https://login.microsoftonline.com/consumers/oauth2/v2.0/devicecode";
    private const string TokenEndpoint = "https://login.microsoftonline.com/consumers/oauth2/v2.0/token";
    private const string XboxEndpoint = "https://user.auth.xboxlive.com/user/authenticate";
    private const string XstsEndpoint = "https://xsts.auth.xboxlive.com/xsts/authorize";
    private const string MinecraftEndpoint = "https://api.minecraftservices.com";
    private readonly IHttpClientFactory _clients;
    private readonly IDataProtector _protector;
    private readonly string _accountsPath;
    private readonly string _clientIdPath;
    private readonly ConcurrentDictionary<Guid, DeviceSession> _sessions = new();
    private readonly object _fileGate = new();
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public MicrosoftAuthService(IHttpClientFactory clients, IDataProtectionProvider protection,
        IWebHostEnvironment environment)
    {
        _clients = clients;
        _protector = protection.CreateProtector("THL.MicrosoftRefreshTokens.v1");
        var directory = Path.Combine(environment.ContentRootPath, "data", "auth");
        Directory.CreateDirectory(directory);
        _accountsPath = Path.Combine(directory, "microsoft-accounts.json");
        _clientIdPath = Path.Combine(directory, "client-id.txt");
    }

    // 客户端 ID 是公开的应用标识，不是密码。必须属于 THL 自己注册的公共客户端应用。
    private string? ClientId => Environment.GetEnvironmentVariable("THL_MS_CLIENT_ID")?.Trim() is { Length: > 0 } env
        ? env : File.Exists(_clientIdPath) ? File.ReadAllText(_clientIdPath).Trim() : null;

    public MicrosoftAuthStatus Status => ClientId is null
        ? new(false, "尚未配置 THL 的 Microsoft Entra 应用客户端 ID；请先注册公共客户端应用。")
        : new(true, "已配置应用客户端 ID。登录仍需微软授权和 Minecraft Java 资格验证。");

    public MicrosoftAuthStatus ConfigureClientId(string clientId)
    {
        if (!Guid.TryParse(clientId, out var parsed) || parsed == Guid.Empty)
            throw new ArgumentException("客户端 ID 应为 Microsoft Entra 应用注册页中的 GUID。");
        File.WriteAllText(_clientIdPath, parsed.ToString("D"));
        return Status;
    }

    public IReadOnlyList<MicrosoftAccount> ListAccounts() => ReadAccounts()
        .Select(a => new MicrosoftAccount(a.Id, a.Name, a.Uuid, a.LastVerifiedAt)).ToArray();

    public bool RemoveAccount(Guid id)
    {
        lock (_fileGate)
        {
            var accounts = ReadAccounts();
            var removed = accounts.RemoveAll(a => a.Id == id) > 0;
            if (removed) SaveAccounts(accounts);
            return removed;
        }
    }

    public async Task<DeviceSignIn> StartDeviceSignInAsync(CancellationToken ct)
    {
        var clientId = ClientId ?? throw new InvalidOperationException("请先配置 THL 自己的 Microsoft 应用客户端 ID。");
        using var response = await _clients.CreateClient("upstream").PostAsync(DeviceEndpoint,
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = clientId,
                ["scope"] = "XboxLive.signin offline_access"
            }), ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"微软设备授权请求失败（HTTP {(int)response.StatusCode}）。请检查应用注册的公共客户端设置。");
        using var json = await ReadJsonAsync(response, ct);
        var root = json.RootElement;
        var id = Guid.NewGuid();
        var expires = DateTimeOffset.UtcNow.AddSeconds(root.GetProperty("expires_in").GetInt32());
        var state = new DeviceSignIn(id, root.GetProperty("user_code").GetString()!,
            root.GetProperty("verification_uri").GetString()!, expires, "pending", null, null);
        var session = new DeviceSession(root.GetProperty("device_code").GetString()!, state);
        _sessions[id] = session;
        var interval = root.TryGetProperty("interval", out var value) ? value.GetInt32() : 5;
        // 设备码流程在独立任务中轮询。请求结束不应取消授权；公开状态由前端定期查询。
        _ = Task.Run(() => PollDeviceAsync(session, clientId, interval));
        return state;
    }

    public DeviceSignIn? GetDeviceSignIn(Guid id) => _sessions.TryGetValue(id, out var session)
        ? session.PublicState : null;

    private async Task PollDeviceAsync(DeviceSession session, string clientId, int interval)
    {
        try
        {
            while (DateTimeOffset.UtcNow < session.PublicState.ExpiresAt)
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(interval, 5)));
                using var response = await _clients.CreateClient("upstream").PostAsync(TokenEndpoint,
                    new FormUrlEncodedContent(new Dictionary<string, string>
                    {
                        ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
                        ["client_id"] = clientId,
                        ["device_code"] = session.DeviceCode
                    }));
                using var json = await ReadJsonAsync(response, CancellationToken.None);
                var root = json.RootElement;
                if (!response.IsSuccessStatusCode)
                {
                    var error = root.TryGetProperty("error", out var e) ? e.GetString() : null;
                    if (error == "authorization_pending") continue;
                    if (error == "slow_down") { interval += 5; continue; }
                    throw new InvalidOperationException(error switch
                    {
                        "authorization_declined" => "用户未同意微软授权。",
                        "expired_token" => "设备码已过期，请重新开始登录。",
                        _ => $"微软授权未完成：{error ?? "未知错误"}。"
                    });
                }
                session.PublicState = session.PublicState with { State = "verifying" };
                var access = root.GetProperty("access_token").GetString()!;
                var refresh = root.GetProperty("refresh_token").GetString()!;
                var verified = await ExchangeAndVerifyAsync(access, CancellationToken.None);
                var account = SaveVerifiedAccount(verified.Name, verified.Uuid, refresh);
                session.PublicState = session.PublicState with { State = "completed", Account = account };
                return;
            }
            throw new InvalidOperationException("设备码已过期，请重新开始登录。");
        }
        catch (Exception ex)
        {
            // 不向网页泄漏令牌或上游响应体。错误只包含我们自己定义的安全描述。
            session.PublicState = session.PublicState with { State = "failed", Error = ex.Message };
        }
    }

    /// <summary>
    /// 每次启动前刷新凭据并重新核实 Minecraft Java 资格。
    /// 这使 AppStore 里的离线名称绝不会被误用作所有权凭据；LaunchService 只接收验证过的身份。
    /// </summary>
    public async Task<LaunchIdentity?> GetLaunchIdentityAsync(Guid accountId, CancellationToken ct)
    {
        var saved = ReadAccounts().FirstOrDefault(a => a.Id == accountId);
        if (saved is null) return null;
        var clientId = ClientId ?? throw new InvalidOperationException("微软应用客户端 ID 已移除，请重新配置。");
        string refresh;
        try { refresh = _protector.Unprotect(saved.ProtectedRefreshToken); }
        catch { throw new InvalidOperationException("账号凭据无法解密，请删除账号并重新登录。"); }
        using var response = await _clients.CreateClient("upstream").PostAsync(TokenEndpoint,
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = clientId,
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = refresh,
                ["scope"] = "XboxLive.signin offline_access"
            }), ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException("微软登录已过期或被撤销，请删除账号并重新授权。");
        using var json = await ReadJsonAsync(response, ct);
        var root = json.RootElement;
        var nextRefresh = root.TryGetProperty("refresh_token", out var next)
            ? next.GetString() ?? refresh : refresh;
        var verified = await ExchangeAndVerifyAsync(root.GetProperty("access_token").GetString()!, ct);
        SaveVerifiedAccount(verified.Name, verified.Uuid, nextRefresh, saved.Id);
        return new LaunchIdentity(verified.Name, verified.Uuid, verified.MinecraftToken,
            "msa", clientId, verified.Xuid);
    }

    /// <summary>
    /// 用刚刷新并验证资格的 Minecraft 令牌，把用户本机选择的 PNG 提交给官方皮肤服务。
    /// 此方法只由用户按下“应用到正版账号”的路由调用；页面永远拿不到令牌。
    /// 学习重点：multipart/form-data、Bearer 授权、using 释放 HTTP 对象。
    /// </summary>
    public async Task<SkinAccountUploadResult> UploadSkinAsync(Guid accountId,
        LocalSkinUpload skin, CancellationToken ct)
    {
        var identity = await GetLaunchIdentityAsync(accountId, ct)
            ?? throw new UnauthorizedAccessException("请选择已验证 Minecraft Java 资格的微软账号。");
        var variant = skin.Model switch
        {
            "steve" => "classic", "alex" => "slim",
            _ => throw new ArgumentException("皮肤模型必须是史蒂夫或艾利克斯。")
        };
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(variant), "variant");
        using var png = new ByteArrayContent(skin.Png);
        png.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(png, "file", "thl-skin.png");
        using var request = new HttpRequestMessage(HttpMethod.Post,
            MinecraftEndpoint + "/minecraft/profile/skins") { Content = form };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", identity.AccessToken);
        using var response = await _clients.CreateClient("upstream").SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Minecraft 皮肤服务未接受上传（HTTP {(int)response.StatusCode}）。请检查账号与图片后重试。");
        // 官方服务成功响应代表已受理；客户端实际显示可能需要重新进入游戏刷新缓存。
        return new(identity.Name, skin.Model, DateTimeOffset.UtcNow,
            "Minecraft 皮肤服务已接受上传；重新进入游戏后查看角色皮肤。");
    }

    private async Task<(string Name, string Uuid, string MinecraftToken, string Xuid)> ExchangeAndVerifyAsync(
        string microsoftToken, CancellationToken ct)
    {
        using var xbox = await PostJsonAsync(XboxEndpoint, new
        {
            Properties = new { AuthMethod = "RPS", SiteName = "user.auth.xboxlive.com", RpsTicket = "d=" + microsoftToken },
            RelyingParty = "http://auth.xboxlive.com", TokenType = "JWT"
        }, true, ct);
        if (!xbox.IsSuccessStatusCode) throw new InvalidOperationException("Xbox Live 授权失败，请确认账号可使用 Xbox 服务。");
        using var xboxJson = await ReadJsonAsync(xbox, ct);
        var xboxToken = xboxJson.RootElement.GetProperty("Token").GetString()!;
        using var xsts = await PostJsonAsync(XstsEndpoint, new
        {
            Properties = new { SandboxId = "RETAIL", UserTokens = new[] { xboxToken } },
            RelyingParty = "rp://api.minecraftservices.com/", TokenType = "JWT"
        }, true, ct);
        using var xstsJson = await ReadJsonAsync(xsts, ct);
        if (!xsts.IsSuccessStatusCode)
        {
            var code = xstsJson.RootElement.TryGetProperty("XErr", out var xerr) ? xerr.ToString() : "";
            throw new InvalidOperationException(code switch
            {
                "2148916233" => "此微软账号尚无 Xbox 档案，请先在 Xbox 创建档案。",
                "2148916235" => "此地区无法使用 Xbox Live。",
                "2148916238" => "儿童账号需完成 Xbox 家庭设置。",
                _ => "Xbox XSTS 授权失败（" + code + "）。"
            });
        }
        var xstsToken = xstsJson.RootElement.GetProperty("Token").GetString()!;
        var xui = xstsJson.RootElement.GetProperty("DisplayClaims").GetProperty("xui")[0];
        var uhs = xui.GetProperty("uhs").GetString()!;
        var xuid = xui.TryGetProperty("xid", out var xid) ? xid.GetString() ?? "" : "";
        using var mc = await PostJsonAsync(MinecraftEndpoint + "/authentication/login_with_xbox",
            new { identityToken = $"XBL3.0 x={uhs};{xstsToken}" }, false, ct);
        if (!mc.IsSuccessStatusCode)
            throw new InvalidOperationException($"Minecraft 授权失败（HTTP {(int)mc.StatusCode}）；应用可能尚未获得 Minecraft 服务许可。");
        using var mcJson = await ReadJsonAsync(mc, ct);
        var mcToken = mcJson.RootElement.GetProperty("access_token").GetString()!;
        using var entitlement = await GetMinecraftAsync("/entitlements/mcstore", mcToken, ct);
        if (!entitlement.IsSuccessStatusCode)
            throw new InvalidOperationException("无法验证 Minecraft Java 所有权，请稍后重试。");
        using var entJson = await ReadJsonAsync(entitlement, ct);
        var ownsJava = entJson.RootElement.GetProperty("items").EnumerateArray().Any(item =>
            item.TryGetProperty("name", out var name) &&
            (name.GetString() is "game_minecraft" or "product_minecraft"));
        if (!ownsJava) throw new InvalidOperationException("此账号没有 Minecraft Java 版资格。离线名称不能代替所有权。");
        using var profile = await GetMinecraftAsync("/minecraft/profile", mcToken, ct);
        if (profile.StatusCode == System.Net.HttpStatusCode.NotFound)
            throw new InvalidOperationException("账号有游戏资格，但尚未创建 Java 版玩家档案；请先在 Minecraft 官网创建。 ");
        if (!profile.IsSuccessStatusCode)
            throw new InvalidOperationException("无法读取 Minecraft Java 玩家档案。");
        using var profileJson = await ReadJsonAsync(profile, ct);
        return (profileJson.RootElement.GetProperty("name").GetString()!,
            profileJson.RootElement.GetProperty("id").GetString()!, mcToken, xuid);
    }

    private async Task<HttpResponseMessage> PostJsonAsync(string url, object payload, bool xbox, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        if (xbox) request.Headers.TryAddWithoutValidation("x-xbl-contract-version", "1");
        return await _clients.CreateClient("upstream").SendAsync(request, ct);
    }

    private async Task<HttpResponseMessage> GetMinecraftAsync(string path, string token, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, MinecraftEndpoint + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await _clients.CreateClient("upstream").SendAsync(request, ct);
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct) =>
        await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);

    private List<SavedMicrosoftAccount> ReadAccounts()
    {
        lock (_fileGate)
        {
            if (!File.Exists(_accountsPath)) return [];
            return JsonSerializer.Deserialize<List<SavedMicrosoftAccount>>(File.ReadAllText(_accountsPath)) ?? [];
        }
    }

    private MicrosoftAccount SaveVerifiedAccount(string name, string uuid, string refresh, Guid? knownId = null)
    {
        lock (_fileGate)
        {
            var accounts = ReadAccounts();
            var old = accounts.FirstOrDefault(a => a.Uuid.Equals(uuid, StringComparison.OrdinalIgnoreCase));
            var id = knownId ?? old?.Id ?? Guid.NewGuid();
            accounts.RemoveAll(a => a.Id == id || a.Uuid.Equals(uuid, StringComparison.OrdinalIgnoreCase));
            var current = new SavedMicrosoftAccount(id, name, uuid, DateTimeOffset.UtcNow,
                _protector.Protect(refresh));
            accounts.Add(current);
            SaveAccounts(accounts);
            return new MicrosoftAccount(current.Id, current.Name, current.Uuid, current.LastVerifiedAt);
        }
    }

    private void SaveAccounts(List<SavedMicrosoftAccount> accounts)
    {
        var temp = _accountsPath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(accounts, JsonOptions));
        File.Move(temp, _accountsPath, true);
    }
}
