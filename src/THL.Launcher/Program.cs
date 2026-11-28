using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using THL.Launcher.Services;

var builder = WebApplication.CreateBuilder(args);
// 资源安装会产生上千个正常 HTTP 请求；仅保留异常日志，避免淹没真正的错误。
builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);

// 学习提示：依赖注入（DI）把下载、账号、联机服务交给容器管理。
// 页面对应的 API 在下方调用这些服务；学习 ASP.NET Core 服务生命周期与接口分层。
builder.Services.AddHttpClient("upstream", client =>
{
    // 客户端 JAR 与 Java 运行时单个文件可达数十 MB；45 秒会误报下载失败。
    client.Timeout = TimeSpan.FromMinutes(10);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("THL-Launcher/0.6.7 (local desktop client)");
});
builder.Services.AddHttpClient("relay", client =>
{
    // 中继只交换小块协调 JSON；离线时应快速反馈，不沿用游戏下载的十分钟超时。
    client.Timeout = TimeSpan.FromSeconds(12);
});
builder.Services.AddSingleton<AppStore>();
builder.Services.AddSingleton<GamePaths>();
builder.Services.AddSingleton<GameDirectoryService>();
builder.Services.AddSingleton<LauncherSettingsService>();
builder.Services.AddSingleton<InstanceContentService>();
builder.Services.AddSingleton<LocalSkinService>();
builder.Services.AddSingleton<VersionService>();
builder.Services.AddSingleton<ResourceService>();
builder.Services.AddSingleton<DownloadService>();
builder.Services.AddSingleton<FabricService>();
builder.Services.AddSingleton<QuiltService>();
builder.Services.AddSingleton<ForgeFamilyService>();
builder.Services.AddSingleton<LoaderCatalogService>();
builder.Services.AddSingleton<RoomService>();
builder.Services.AddSingleton<NetherNodeService>();
builder.Services.AddDataProtection();
builder.Services.AddSingleton<MicrosoftAuthService>();
builder.Services.AddSingleton<LaunchService>();
builder.Services.AddSingleton<ModpackInstallCoordinator>();

// 仅绑定本机回环地址，网页界面不会被局域网里的其他设备直接访问。
builder.WebHost.UseUrls("http://127.0.0.1:32147");
var app = builder.Build();
app.UseDefaultFiles();
// 本地客户端页面持续迭代，禁止 WebView2 缓存旧 JS/CSS 导致版本列表显示过期按钮。
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = context => context.Context.Response.Headers.CacheControl = "no-store"
});
// 本地网页含账户授权与文件写入能力。限制 Host 和跨站写请求，防止其他网站
// 利用浏览器访问 127.0.0.1 的 API；学习 HTTP Origin、Host 与同源策略。
app.Use(async (context, next) =>
{
    var host = context.Request.Host.Host;
    if (host is not ("127.0.0.1" or "localhost"))
    {
        context.Response.StatusCode = 403;
        return;
    }
    if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method) &&
        context.Request.Headers.Origin is { Count: > 0 } origin &&
        origin.ToString() is not ("http://127.0.0.1:32147" or "http://localhost:32147"))
    {
        context.Response.StatusCode = 403;
        return;
    }
    await next(context);
});

// 桌面 EXE 用 serviceRoot/gameRoot 确认它连接的是同一份发布包，避免端口被
// 另一份 THL 占用时悄悄打开错误的实例列表。学习重点：HTTP 健康检查与进程边界。
app.MapGet("/api/status", (GamePaths paths, IWebHostEnvironment environment) =>
    Results.Ok(new { name = "THL", version = "0.6.7", phase = "development", online = true,
        serviceRoot = environment.ContentRootPath, gameRoot = paths.Root }));
app.MapGet("/api/settings", (LauncherSettingsService settings) => Results.Ok(settings.Read()));
app.MapPut("/api/settings", (UpdateLauncherSettings input, LauncherSettingsService settings) =>
{
    try { return Results.Ok(settings.Save(input)); }
    catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
    catch (InvalidDataException ex) { return Results.BadRequest(new { error = ex.Message }); }
});
// 游戏路径的更改写入 EXE 旁配置，下次重启才生效。下载任务保持使用当前 GamePaths，
// 避免运行中的任务跨越两个磁盘；页面会根据 restartRequired 提示重启。
app.MapGet("/api/game-directory", (GameDirectoryService directory) =>
    Results.Ok(directory.Read()));
app.MapPut("/api/game-directory", (UpdateGameDirectory input, GameDirectoryService directory) =>
{
    try { return Results.Ok(directory.Save(input)); }
    catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
    catch (InvalidDataException ex) { return Results.BadRequest(new { error = ex.Message }); }
    catch (DirectoryNotFoundException ex) { return Results.BadRequest(new { error = ex.Message }); }
    catch (UnauthorizedAccessException ex) { return Results.BadRequest(new { error = ex.Message }); }
});
app.MapGet("/api/skins/local", (LocalSkinService skins) =>
    skins.Read() is { } skin ? Results.Ok(skin) : Results.NotFound());
app.MapGet("/api/skins/local/image", (LocalSkinService skins, HttpContext context) =>
{
    if (skins.ExistingImagePath is not { } path) return Results.NotFound();
    context.Response.Headers.CacheControl = "no-store";
    return Results.File(path, "image/png");
});
app.MapPost("/api/skins/local", async (HttpRequest request, LocalSkinService skins,
    CancellationToken ct) =>
{
    if (!request.HasFormContentType)
        return Results.BadRequest(new { error = "请上传 PNG 文件并选择模型。" });
    // 先限定整个请求体，再读取 multipart。仅本地保存与预览，不上传到第三方。
    var sizeFeature = request.HttpContext.Features.Get<
        Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
    if (sizeFeature is { IsReadOnly: false }) sizeFeature.MaxRequestBodySize = 2 * 1024 * 1024;
    try
    {
        var form = await request.ReadFormAsync(ct);
        var file = form.Files.GetFile("file");
        if (file is null) return Results.BadRequest(new { error = "请先选择 PNG 皮肤文件。" });
        await using var stream = file.OpenReadStream();
        return Results.Ok(await skins.SaveAsync(stream, file.Length, form["model"].ToString(), ct));
    }
    catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
    catch (InvalidDataException ex) { return Results.BadRequest(new { error = ex.Message }); }
    catch (BadHttpRequestException ex) { return Results.BadRequest(new { error = ex.Message }); }
});
// 只有已验证的正版账号才能调用官方皮肤上传；本地离线名称不会产生访问令牌。
app.MapPost("/api/skins/microsoft/{accountId:guid}", async (Guid accountId,
    LocalSkinService skins, MicrosoftAuthService auth, CancellationToken ct) =>
{
    try
    {
        var skin = skins.ReadForAccountUpload();
        if (skin is null) return Results.BadRequest(new { error = "请先导入并保存 PNG 皮肤。" });
        return Results.Ok(await auth.UploadSkinAsync(accountId, skin, ct));
    }
    catch (UnauthorizedAccessException ex) { return Results.Json(new { error = ex.Message }, statusCode: 403); }
    catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
    catch (InvalidDataException ex) { return Results.BadRequest(new { error = ex.Message }); }
    catch (InvalidOperationException ex) { return Results.BadRequest(new { error = ex.Message }); }
    catch (HttpRequestException ex) { return Results.Problem(ex.Message, statusCode: 502); }
});
app.MapGet("/api/versions", async (VersionService service, CancellationToken ct) =>
    Results.Ok(await service.ListAsync(ct)));
app.MapGet("/api/loaders/{gameVersion}", async (string gameVersion,
    LoaderCatalogService service, CancellationToken ct) =>
{
    try { return Results.Ok(await service.ListAsync(gameVersion, ct)); }
    catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
});
app.MapGet("/api/resources", async (string? kind, string? query, string? version,
    string? loader,
    ResourceService service, CancellationToken ct) =>
{
    try { return Results.Ok(await service.SearchAsync(kind ?? "mod", query ?? "", version, ct, loader)); }
    catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
    catch (HttpRequestException ex) { return Results.Problem(ex.Message, statusCode: 502); }
});
app.MapGet("/api/resources/{projectId}/versions", async (string projectId, Guid? instanceId,
    ResourceService service, CancellationToken ct) =>
{
    try { return Results.Ok(instanceId is { } id
        ? await service.ListVersionsForInstanceAsync(id, projectId, ct)
        : await service.ListModpackVersionsAsync(projectId, ct)); }
    catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
    catch (InvalidDataException ex) { return Results.BadRequest(new { error = ex.Message }); }
    catch (HttpRequestException ex) { return Results.Problem(ex.Message, statusCode: 502); }
});
app.MapPost("/api/resources/install", async (InstallResource input, ResourceService service,
    CancellationToken ct) =>
{
    try { return Results.Ok(await service.InstallAsync(input.InstanceId, input.ProjectId, input.VersionId, ct)); }
    catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
    catch (InvalidDataException ex) { return Results.BadRequest(new { error = ex.Message }); }
    catch (InvalidOperationException ex) { return Results.BadRequest(new { error = ex.Message }); }
    catch (NotSupportedException ex) { return Results.Json(new { error = ex.Message }, statusCode: 501); }
    catch (HttpRequestException ex) { return Results.Problem(ex.Message, statusCode: 502); }
});
// 整合包按自身清单自动创建独立实例，界面轮询后台作业而非等待长 HTTP 请求。
app.MapGet("/api/modpacks/jobs", (ModpackInstallCoordinator service) => Results.Ok(service.Jobs));
app.MapPost("/api/modpacks/jobs", (CreateModpackInstall input, ModpackInstallCoordinator service) =>
{
    try { return Results.Ok(service.Start(input)); }
    catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
    catch (InvalidOperationException ex) { return Results.BadRequest(new { error = ex.Message }); }
});
app.MapGet("/api/accounts", (AppStore store) => Results.Ok(store.Read().Accounts));
app.MapPost("/api/accounts/offline", (CreateAccount input, AppStore store) =>
{
    // 学习提示：输入验证要放在服务端，不能只依赖网页的输入框。
    // 正版账号会走独立的微软登录服务；离线名称只代表此电脑上的本地身份。
    if (!System.Text.RegularExpressions.Regex.IsMatch(input.Name ?? "", "^[A-Za-z0-9_]{3,16}$"))
        return Results.BadRequest(new { error = "名称需为 3–16 位英文字母、数字或下划线。" });
    try { return Results.Ok(store.AddOfflineAccount(input.Name!)); }
    catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
});
app.MapDelete("/api/accounts/{id:guid}", (Guid id, AppStore store) =>
    store.RemoveAccount(id) ? Results.NoContent() : Results.NotFound());
app.MapGet("/api/instances", (AppStore store, ModpackInstallCoordinator packs) =>
{
    var busy = packs.Jobs.Where(job => job.State is "queued" or "running")
        .Select(job => job.InstanceId).ToHashSet();
    return Results.Ok(store.Read().Instances.Select(instance => busy.Contains(instance.Id)
        ? instance with { State = "整合包安装中" } : instance));
});
// 管理页只能按已存在的实例 ID 读取文件清单；实际资源路径在服务端计算。
// 学习重点：路由约束 :guid、依赖注入与“只读服务和下载服务分开”。
app.MapGet("/api/instances/{id:guid}/contents", (Guid id, InstanceContentService service) =>
{
    try { return Results.Ok(service.Read(id)); }
    catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
    catch (InvalidDataException ex) { return Results.BadRequest(new { error = ex.Message }); }
    catch (IOException ex) { return Results.Problem("读取实例文件失败：" + ex.Message, statusCode: 500); }
    catch (UnauthorizedAccessException ex) { return Results.Problem("没有权限读取实例文件：" + ex.Message, statusCode: 500); }
});
app.MapPost("/api/instances", async (CreateInstance input, DownloadService service, CancellationToken ct) =>
{
    // 安装在后台继续；HTTP 返回 job ID，页面轮询 /api/downloads 显示真实进度。
    // 不能使用本次 HTTP 的取消令牌控制整个下载，否则浏览器切页会取消安装。
    try { return Results.Ok(await service.StartInstallAsync(input, ct)); }
    catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
});
app.MapPost("/api/instances/{id:guid}/retry", async (Guid id, DownloadService service,
    ModpackInstallCoordinator packs,
    CancellationToken ct) =>
{
    if (packs.Jobs.Any(job => job.InstanceId == id && job.State != "completed"))
        return Results.Conflict(new { error = "此整合包尚未完整安装。请到资源页查看进度或重新创建安装。" });
    try { return Results.Ok(await service.RetryAsync(id, ct)); }
    catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
    catch (InvalidOperationException ex) { return Results.BadRequest(new { error = ex.Message }); }
});
app.MapGet("/api/instances/{id:guid}/fabric/versions", async (Guid id,
    FabricService service, CancellationToken ct) =>
{
    try { return Results.Ok(await service.ListAsync(id, ct)); }
    catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
    catch (HttpRequestException ex) { return Results.Problem(ex.Message, statusCode: 502); }
});
app.MapPost("/api/instances/{id:guid}/fabric", async (Guid id, InstallFabric input,
    FabricService service, CancellationToken ct) =>
{
    try { return Results.Ok(await service.InstallAsync(id, input.Version, ct)); }
    catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
    catch (InvalidOperationException ex) { return Results.BadRequest(new { error = ex.Message }); }
    catch (InvalidDataException ex) { return Results.BadRequest(new { error = ex.Message }); }
    catch (NotSupportedException ex) { return Results.Json(new { error = ex.Message }, statusCode: 501); }
    catch (HttpRequestException ex) { return Results.Problem(ex.Message, statusCode: 502); }
});
app.MapPost("/api/instances/{id:guid}/quilt", async (Guid id, InstallLoader input,
    QuiltService service, CancellationToken ct) =>
{
    try { return Results.Ok(await service.InstallAsync(id, input.Version, ct)); }
    catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
    catch (InvalidOperationException ex) { return Results.BadRequest(new { error = ex.Message }); }
    catch (InvalidDataException ex) { return Results.BadRequest(new { error = ex.Message }); }
    catch (NotSupportedException ex) { return Results.Json(new { error = ex.Message }, statusCode: 501); }
    catch (HttpRequestException ex) { return Results.Problem(ex.Message, statusCode: 502); }
});
app.MapPost("/api/instances/{id:guid}/forge", async (Guid id, InstallLoader input,
    ForgeFamilyService service, CancellationToken ct) =>
{
    try { return Results.Ok(await service.InstallAsync(id, "forge", input.Version, ct)); }
    catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
    catch (InvalidOperationException ex) { return Results.BadRequest(new { error = ex.Message }); }
    catch (InvalidDataException ex) { return Results.BadRequest(new { error = ex.Message }); }
    catch (NotSupportedException ex) { return Results.Json(new { error = ex.Message }, statusCode: 501); }
    catch (HttpRequestException ex) { return Results.Problem(ex.Message, statusCode: 502); }
});
app.MapPost("/api/instances/{id:guid}/neoforge", async (Guid id, InstallLoader input,
    ForgeFamilyService service, CancellationToken ct) =>
{
    try { return Results.Ok(await service.InstallAsync(id, "neoforge", input.Version, ct)); }
    catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
    catch (InvalidOperationException ex) { return Results.BadRequest(new { error = ex.Message }); }
    catch (InvalidDataException ex) { return Results.BadRequest(new { error = ex.Message }); }
    catch (NotSupportedException ex) { return Results.Json(new { error = ex.Message }, statusCode: 501); }
    catch (HttpRequestException ex) { return Results.Problem(ex.Message, statusCode: 502); }
});
app.MapGet("/api/downloads", (DownloadService service) => Results.Ok(service.Jobs));
app.MapGet("/api/launches", (LaunchService service) => Results.Ok(service.Jobs));
app.MapGet("/api/launches/{id:guid}/log", (Guid id, LaunchService service) =>
    service.ReadLog(id) is { } log ? Results.Ok(log) : Results.NotFound());
app.MapGet("/api/rooms", (RoomService service) => Results.Ok(service.Status));
// netherNode 使用独立进程和 GitHub 官方发布包。状态来自真实 CLI 输出；
// Host 与 Join 并不依赖 THL 自建中继，但默认仍需房主逐位批准访客。
app.MapGet("/api/nethernode", (NetherNodeService service) => Results.Ok(service.Status));
app.MapPost("/api/nethernode/install", async (NetherNodeService service, CancellationToken ct) =>
{
    try { return Results.Ok(await service.InstallAsync(ct)); }
    catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
    catch (HttpRequestException ex) { return Results.Problem("下载联机组件失败：" + ex.Message, statusCode: 502); }
    catch (InvalidDataException ex) { return Results.Problem(ex.Message, statusCode: 502); }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
    { return Results.Problem(ex.Message, statusCode: 500); }
});
// GitHub 在本机网络不可达时，允许用户从官网手动下载同一 ZIP 再导入；
// 文件只在本地服务中读写，摘要必须与固定官方发布包一致。
app.MapPost("/api/nethernode/install-file", async (HttpRequest request,
    NetherNodeService service, CancellationToken ct) =>
{
    if (!request.HasFormContentType)
        return Results.BadRequest(new { error = "请选择 netherNode 官方 Windows x64 ZIP。" });
    var sizeFeature = request.HttpContext.Features.Get<
        Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
    if (sizeFeature is { IsReadOnly: false }) sizeFeature.MaxRequestBodySize = 65L * 1024 * 1024;
    try
    {
        var form = await request.ReadFormAsync(ct);
        var file = form.Files.GetFile("file");
        if (file is null) return Results.BadRequest(new { error = "请先选择 ZIP 文件。" });
        await using var source = file.OpenReadStream();
        return Results.Ok(await service.InstallFromArchiveAsync(source, file.Length, ct));
    }
    catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
    catch (InvalidDataException ex) { return Results.BadRequest(new { error = ex.Message }); }
    catch (BadHttpRequestException ex) { return Results.BadRequest(new { error = ex.Message }); }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
    { return Results.Problem(ex.Message, statusCode: 500); }
}).DisableAntiforgery();
app.MapPost("/api/nethernode/host", async (NetherNodeHostRequest input,
    NetherNodeService service, CancellationToken ct) =>
{
    try { return Results.Ok(await service.HostAsync(input, ct)); }
    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or InvalidDataException or
                               SocketException or OperationCanceledException)
    { return Results.BadRequest(new { error = ex.Message }); }
});
app.MapPost("/api/nethernode/join", async (NetherNodeJoinRequest input,
    NetherNodeService service, CancellationToken ct) =>
{
    try { return Results.Ok(await service.JoinAsync(input, ct)); }
    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or InvalidDataException or
                               System.ComponentModel.Win32Exception)
    { return Results.BadRequest(new { error = ex.Message }); }
});
app.MapPost("/api/nethernode/approve", async (NetherNodeApproval input,
    NetherNodeService service, CancellationToken ct) =>
{
    try { return Results.Ok(await service.ApproveAsync(input, ct)); }
    catch (Exception ex) when (ex is InvalidOperationException or IOException)
    { return Results.BadRequest(new { error = ex.Message }); }
});
app.MapDelete("/api/nethernode", async (NetherNodeService service, CancellationToken ct) =>
    Results.Ok(await service.CloseAsync(ct)));
app.MapPut("/api/rooms/config", (RoomConfiguration input, RoomService service) =>
{
    try { return Results.Ok(service.Configure(input)); }
    catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
    catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
});
app.MapPost("/api/rooms", async (CreateRoomRequest input, RoomService service,
    NetherNodeService netherNode, CancellationToken ct) =>
{
    if (netherNode.Status.Mode is not null)
        return Results.Conflict(new { error = "netherNode 联机正在使用，请先关闭。" });
    try { return Results.Ok(await service.CreateAsync(input, ct)); }
    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or InvalidDataException or
                               SocketException or HttpRequestException or OperationCanceledException)
    { return Results.BadRequest(new { error = ex.Message }); }
});
app.MapPost("/api/rooms/join", async (JoinRoomRequest input, RoomService service,
    NetherNodeService netherNode, CancellationToken ct) =>
{
    if (netherNode.Status.Mode is not null)
        return Results.Conflict(new { error = "netherNode 联机正在使用，请先关闭。" });
    try { return Results.Ok(await service.JoinAsync(input, ct)); }
    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or InvalidDataException or
                               SocketException or HttpRequestException or OperationCanceledException)
    { return Results.BadRequest(new { error = ex.Message }); }
});
app.MapDelete("/api/rooms", async (RoomService service, CancellationToken ct) =>
    Results.Ok(await service.CloseAsync(ct)));
app.MapPost("/api/launch", async (LaunchRequest input, MicrosoftAuthService auth,
    LaunchService service, ModpackInstallCoordinator packs, CancellationToken ct) =>
{
    try
    {
        if (packs.Jobs.Any(job => job.InstanceId == input.InstanceId && job.State != "completed"))
            return Results.Conflict(new { error = "整合包尚未完整安装，请先完成安装。" });
        // 未勾选正版启动时，账户 ID 只能在本地离线名称列表中查找；
        // 离线名称不具备正版服务器的登录资格。学习重点：分支只选择身份来源，
        // 两条路径随后都由 LaunchService 进行相同的游戏文件校验与进程启动。
        if (input.OfficialLaunch == false)
            return Results.Ok(await service.LaunchOfflineAsync(input.InstanceId, input.AccountId, ct));
        // 正版模式仍由服务端刷新授权并验证 Java 版资格。浏览器不传 access token。
        var identity = await auth.GetLaunchIdentityAsync(input.AccountId, ct);
        if (identity is null) return Results.Json(new { error = "请选择已验证的微软正版账号。" }, statusCode: 403);
        return Results.Ok(await service.LaunchAsync(input.InstanceId, identity, ct));
    }
    catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
    catch (InvalidOperationException ex) { return Results.BadRequest(new { error = ex.Message }); }
    catch (FileNotFoundException ex) { return Results.BadRequest(new { error = ex.Message }); }
    catch (InvalidDataException ex) { return Results.BadRequest(new { error = ex.Message }); }
    catch (HttpRequestException ex) { return Results.Problem("账号验证暂时失败：" + ex.Message, statusCode: 502); }
});
app.MapGet("/api/account/microsoft/status", (MicrosoftAuthService auth) => Results.Ok(auth.Status));
app.MapPost("/api/account/microsoft/config", (MicrosoftClientId input, MicrosoftAuthService auth) =>
{
    try { return Results.Ok(auth.ConfigureClientId(input.ClientId)); }
    catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
});
app.MapGet("/api/accounts/microsoft", (MicrosoftAuthService auth) => Results.Ok(auth.ListAccounts()));
app.MapDelete("/api/accounts/microsoft/{id:guid}", (Guid id, MicrosoftAuthService auth) =>
    auth.RemoveAccount(id) ? Results.NoContent() : Results.NotFound());
app.MapPost("/api/account/microsoft/device", async (MicrosoftAuthService auth, CancellationToken ct) =>
{
    try { return Results.Ok(await auth.StartDeviceSignInAsync(ct)); }
    catch (InvalidOperationException ex) { return Results.BadRequest(new { error = ex.Message }); }
    catch (HttpRequestException ex) { return Results.Problem(ex.Message, statusCode: 502); }
});
app.MapGet("/api/account/microsoft/device/{id:guid}", (Guid id, MicrosoftAuthService auth) =>
    auth.GetDeviceSignIn(id) is { } state ? Results.Ok(state) : Results.NotFound());

app.Lifetime.ApplicationStarted.Register(() =>
{
    // 学习提示：Process.Start 启动浏览器；本地 HTTP 服务为 C# 与界面之间的桥梁。
    // 与上面的 UseUrls 相连。学习进程、HTTP 请求及浏览器安全边界。
    if (Environment.GetEnvironmentVariable("THL_NO_BROWSER") == "1") return;
    try { Process.Start(new ProcessStartInfo("http://127.0.0.1:32147") { UseShellExecute = true }); }
    catch { /* 用户仍可手动打开地址。 */ }
});
app.Run();

record CreateAccount(string Name);
// OfficialLaunch 可空是为了兼容旧客户端：未传此字段时仍按原来的正版流程处理。
record LaunchRequest(Guid InstanceId, Guid AccountId, bool? OfficialLaunch);
record MicrosoftClientId(string ClientId);
record InstallResource(Guid InstanceId, string ProjectId, string? VersionId);
record InstallFabric(string? Version);
record InstallLoader(string? Version);
