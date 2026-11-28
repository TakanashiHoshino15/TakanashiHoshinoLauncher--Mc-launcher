using System.Diagnostics;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace THL.Desktop;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        try { Application.Run(new LauncherWindow()); }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Takanashi Hoshino Launcher 启动失败", MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }
    }
}

/// <summary>
/// THL 的 Windows 桌面窗口。WebView2 显示现有 HTML 界面，C# 本地服务继续负责
/// 下载、账号和启动；复用现有代码，而不是把业务逻辑重新写在窗口中。
/// 学习重点：WinForms 事件、ProcessStartInfo、async/await 和 WebView2 导航。
/// </summary>
internal sealed class LauncherWindow : Form
{
    private const string LocalAddress = "http://127.0.0.1:32147/";
    // 桌面窗口和本地服务一起发布。旧进程即使来自同一目录，也不能继续提供旧页面。
    // 每次修改发布版本时同步更新这里和服务的 /api/status 版本号。
    private const string ExpectedBackendVersion = "0.6.6";
    private readonly WebView2 _view = new() { Dock = DockStyle.Fill };
    private readonly HttpClient _probe = new() { Timeout = TimeSpan.FromSeconds(2) };
    private readonly LauncherLayout _layout;
    private Process? _backend;

    public LauncherWindow()
    {
        // 发布版从 EXE 旁的 service 目录启动；源码版仍可直接运行调试。
        // 两种布局共用同一套页面和本地服务，无须把项目源码复制到发布包。
        _layout = ResolveLayout();
        Text = "Takanashi Hoshino Launcher";
        // 从 EXE 内嵌资源取用户提供的图标，让标题栏、任务栏与文件图标一致。
        // ApplicationIcon 由项目文件配置；学习 WinForms 的 Icon 属性与资源打包。
        if (Environment.ProcessPath is { } executable)
            Icon = System.Drawing.Icon.ExtractAssociatedIcon(executable);
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(900, 620);
        Size = new Size(1180, 760);
        BackColor = Color.FromArgb(225, 231, 243);
        Controls.Add(_view);
        Shown += async (_, _) => await InitializeAsync();
    }

    private async Task InitializeAsync()
    {
        try
        {
            await EnsureBackendAsync();
            // WebView2 的缓存跟随配置的游戏目录，不因为 EXE 从 E:\THL 移到发布包而丢失。
            var profile = Path.Combine(_layout.GameRoot, "THL", "webview2");
            Directory.CreateDirectory(profile);
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: profile);
            await _view.EnsureCoreWebView2Async(environment);
            _view.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            _view.CoreWebView2.Settings.AreBrowserAcceleratorKeysEnabled = false;
            _view.CoreWebView2.NewWindowRequested += (_, args) =>
            {
                args.Handled = true;
                OpenExternal(args.Uri);
            };
            _view.CoreWebView2.NavigationStarting += (_, args) =>
            {
                if (args.Uri.StartsWith(LocalAddress, StringComparison.OrdinalIgnoreCase)) return;
                args.Cancel = true;
                OpenExternal(args.Uri);
            };
            // 网页界面的“关闭启动器”按钮通过 WebView2 消息通知桌面窗口。
            // 只接收本机 THL 页面发出的指定消息，普通浏览器预览不会拥有这个接口。
            // 学习重点：事件订阅、JSON 解析，以及 WebView2 与 WinForms 的消息边界。
            _view.CoreWebView2.WebMessageReceived += (_, args) =>
            {
                if (!Uri.TryCreate(args.Source, UriKind.Absolute, out var source) ||
                    source.Scheme != "http" || source.Host != "127.0.0.1" || source.Port != 32147)
                    return;
                try
                {
                    using var message = JsonDocument.Parse(args.WebMessageAsJson);
                    if (message.RootElement.ValueKind == JsonValueKind.Object &&
                        message.RootElement.TryGetProperty("type", out var type) &&
                        type.GetString() == "thl.close")
                        BeginInvoke(new Action(Close));
                }
                catch (JsonException) { /* 忽略其他网页消息，不影响启动器运行。 */ }
            };
            // 带版本号使旧 WebView2 缓存不会继续显示前一阶段的 JS/CSS。
            _view.Source = new Uri(LocalAddress + "?client=0.6.6");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Takanashi Hoshino Launcher 启动失败", MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            Close();
        }
    }

    private async Task EnsureBackendAsync()
    {
        if (await IsThlRunningAsync()) return;
        if (!File.Exists(_layout.ServiceExe))
            throw new FileNotFoundException("找不到 THL 本地服务，请确认发布包中的 service 目录完整。",
                _layout.ServiceExe);
        var start = new ProcessStartInfo(_layout.ServiceExe)
        {
            WorkingDirectory = _layout.ServiceDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.Environment["THL_NO_BROWSER"] = "1";
        // GamePaths 读取此变量，确保发布版继续复用已校验的 E:\.minecraft，
        // 而不会因 EXE 的安装位置变更重新下载数 GB 游戏文件。
        start.Environment["THL_GAME_ROOT"] = _layout.GameRoot;
        _backend = Process.Start(start) ?? throw new InvalidOperationException("无法启动 THL 本地服务。");
        // 异步读取输出，避免后台服务日志填满管道而卡住。
        _backend.OutputDataReceived += (_, _) => { };
        _backend.ErrorDataReceived += (_, _) => { };
        _backend.BeginOutputReadLine();
        _backend.BeginErrorReadLine();
        for (var attempt = 0; attempt < 80; attempt++)
        {
            if (await IsThlRunningAsync()) return;
            if (_backend.HasExited)
                throw new InvalidOperationException($"THL 本地服务提前退出（代码 {_backend.ExitCode}）。");
            await Task.Delay(250);
        }
        throw new TimeoutException("等待 THL 本地服务超时，请检查端口 32147 是否被其他程序占用。");
    }

    private async Task<bool> IsThlRunningAsync()
    {
        try
        {
            using var response = await _probe.GetAsync(LocalAddress + "api/status");
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException("端口 32147 已被其他程序使用。");
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var root = json.RootElement;
            if (root.TryGetProperty("name", out var name) && name.GetString() == "THL" &&
                root.TryGetProperty("serviceRoot", out var service) &&
                root.TryGetProperty("gameRoot", out var game) &&
                Path.GetFullPath(service.GetString() ?? "")
                    .Equals(Path.GetFullPath(_layout.ServiceDirectory), StringComparison.OrdinalIgnoreCase) &&
                Path.GetFullPath(game.GetString() ?? "")
                    .Equals(Path.GetFullPath(_layout.GameRoot), StringComparison.OrdinalIgnoreCase))
            {
                // 路径相同仍可能是未退出的旧进程。只凭目录判断会让新桌面壳
                // 继续显示旧网页，用户会误以为新 EXE 没有更新。
                // 学习重点：HTTP 健康检查中的版本握手和 fail-fast 错误处理。
                var actualVersion = root.TryGetProperty("version", out var version)
                    ? version.GetString() : null;
                if (actualVersion == ExpectedBackendVersion) return true;
                throw new InvalidOperationException(
                    $"此目录的 THL {actualVersion ?? "未知版本"} 本地服务仍在运行。请关闭旧启动器和 THL.Launcher 进程，再打开 {ExpectedBackendVersion} 版。");
            }
            throw new InvalidOperationException("端口 32147 已由另一份 THL 或其他程序占用。请先关闭它再打开此启动器。");
        }
        catch (HttpRequestException) { return false; }
        catch (TaskCanceledException) { return false; }
    }

    private static void OpenExternal(string? address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != "https") return;
        Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
    }

    private static LauncherLayout ResolveLayout()
    {
        var installDirectory = AppContext.BaseDirectory;
        var publishedService = Path.Combine(installDirectory, "service");
        var publishedExe = Path.Combine(publishedService, "THL.Launcher.exe");
        if (File.Exists(publishedExe))
        {
            var fallback = Path.Combine(Directory.GetParent(installDirectory.TrimEnd(
                Path.DirectorySeparatorChar))?.FullName ?? installDirectory, ".minecraft");
            var gameRoot = ReadGameRoot(Path.Combine(installDirectory, "launcher-config.json"), fallback);
            return new(publishedService, publishedExe, gameRoot);
        }

        // 开发时从 bin/Release/net10.0-windows 向上寻找源码根目录。
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "src", "THL.Launcher",
                    "THL.Launcher.csproj")))
            {
                var serviceDirectory = Path.Combine(directory.FullName, "src", "THL.Launcher");
                var serviceExe = Path.Combine(serviceDirectory, "bin", "Release", "net10.0",
                    "THL.Launcher.exe");
                var fallback = Path.Combine(directory.Parent?.FullName ?? directory.FullName,
                    ".minecraft");
                var gameRoot = ReadGameRoot(Path.Combine(directory.FullName, "launcher-config.json"),
                    fallback);
                return new(serviceDirectory, serviceExe, gameRoot);
            }
        }
        throw new DirectoryNotFoundException("找不到 THL 本地服务。请从完整的启动器发布包运行 EXE。");
    }

    private static string ReadGameRoot(string configurationPath, string fallback)
    {
        if (!File.Exists(configurationPath)) return Path.GetFullPath(fallback);
        using var json = JsonDocument.Parse(File.ReadAllText(configurationPath));
        if (!json.RootElement.TryGetProperty("gameRoot", out var value) ||
            value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
            throw new InvalidDataException("launcher-config.json 缺少 gameRoot 绝对目录。");
        var path = value.GetString()!;
        if (!Path.IsPathFullyQualified(path))
            throw new InvalidDataException("launcher-config.json 的 gameRoot 必须是绝对目录。");
        return Path.GetFullPath(path);
    }

    private sealed record LauncherLayout(string ServiceDirectory, string ServiceExe, string GameRoot);
}
