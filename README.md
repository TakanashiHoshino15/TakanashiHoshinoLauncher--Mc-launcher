# Takanashi Hoshino Launcher · Minecraft Java 启动器（开发版 0.6.7）

THL 延续“基础开发版”的 C#/.NET 10 本地服务与 HTML/CSS/JavaScript 界面。界面只访问本机 127.0.0.1:32147；下载、文件校验、账号验证和启动参数都在 C# 服务中执行。参考图仅用于信息层级，布局与玻璃视觉为本项目实现。

GitHub 仓库保存 `src/` 源码、`scripts/` 发布脚本和 `docs/` 说明；`启动器发行版/`、游戏文件及本机账户状态只保存在本机。新克隆仓库没有预编译 EXE：先安装 .NET 10 SDK 与 WebView2 Runtime，再按下文从源码运行；需要桌面发行版时运行 `scripts/发布启动器.ps1`。默认游戏目录是启动器所在磁盘根目录的 `.minecraft`，可用 `-GameRoot` 指定已有目录、用 `-Destination` 指定发行位置。

## 下载 Windows 发行版

[下载 THL 0.6.7 Windows x64 完整压缩包](https://github.com/TakanashiHoshino15/TakanashiHoshinoLauncher--Mc-launcher/releases/download/v0.6.7/THL-0.6.7-win-x64.zip)。这是可运行程序及其依赖文件夹，和 GitHub 自动生成的“Source code”压缩包不同。请完整解压后阅读包内的 `使用说明.txt`；仓库目前为私有时，仅有访问权限的人可以下载，改为公开后访客即可下载。

压缩包 SHA256：`9F4016FCBC1DACA9B5C025E958981B07F731262AF61F0D38D0163CDEDAE167F8`。今后从源码制作不带本机账号数据的压缩包，可运行 `pwsh -File .\scripts\打包公开发行版.ps1 -Version 0.6.7`，并在发布新版本时修改版本号。

## 运行

在 `E:\THL` 双击 `启动THL.bat`，会打开 `启动器发行版` 中的 Windows 桌面窗口。`启动THL网页预览.bat` 供开发时检查网页界面。也可以在源码目录运行本地服务：

```powershell
dotnet run --project .\src\THL.Launcher\THL.Launcher.csproj
```

从源码编译需要 .NET 10 SDK；桌面窗口需要 WebView2 Runtime。`E:\THL\启动器发行版\THL.Desktop.exe` 是当前发布版入口，旁边的 `service` 文件夹是必需的本地服务，不能只复制单个 EXE。默认在 EXE 所在磁盘根目录创建 `.minecraft`；设置页可导入已有的 `.minecraft`，保存后重启才会切换。账户、实例列表和设置在发布版的 `service\data`，游戏客户端、依赖、资源、运行时在所选游戏目录。源码版仍使用 `src\THL.Launcher\data` 保存 THL 自身状态。两个入口不要同时运行，以免使用了另一套实例列表。

首次安装游戏需下载数百 MB，页面可查看每阶段进度；关闭桌面窗口不会中断仍在运行的本地服务下载，关闭服务会中断任务，重启后可点“重试安装”恢复并重新校验。

## 功能与边界

| 功能 | 当前状态 |
|---|---|
| 桌面窗口与界面 | WinForms + WebView2 客户端；默认进入简洁启动页，提供账户、启动、联机、版本下载、资源、个性化、设置七栏。启动页保留皮肤头像、启动、已下载版本和正版启动选择。默认牛奶蓝，可选深色玻璃、其余五种牛奶色及小鸟游星野主题。星野主题使用用户提供的七图与 15% 透明度人物背景；右下角有随主题着色的关闭按钮。EXE、标题栏与界面使用用户提供的粉色苦力怕图标。窗口标题为 Takanashi Hoshino Launcher。 |
| 官方版本目录 | 从 Mojang 官方动态读取；可搜索、按正式版/快照版/愚人节版/历史版本筛选，再按 1.19、1.20、1.21 等大版本或快照年份缩小范围，并逐页浏览全部结果。2026-11-28 查询得到 927 项。 |
| 原版安装 | 下载安装并校验版本 JSON、客户端、库、原生库、资源索引/对象及对应的官方 Windows x64 Java 运行时；旧版资源映射、失败重试与修复已接入。已完整实装 1.13、1.21.1、b1.7.3、rd-132211；其余版本未逐一实装。 |
| 游戏启动 | 已实现官方元数据参数解析、classpath、原生库与 Java 路径、四种加载器 profile 参数叠加、进程状态和错误反馈。继承库按 Maven 坐标合并。启动页在文件校验与进程准备期间显示等待进度，Java 进程创建后才显示完成；这不代表游戏已进入主菜单。启动失败会弹出错误，保留 Java 输出、最近的 Minecraft 日志和崩溃报告，可在界面查看、复制。勾选“正版启动”需通过微软 Minecraft Java 资格验证；取消勾选可用本地离线名称启动，离线身份不能通过正版服务器验证。 |
| 微软正版账号 | 设备码流程、Xbox/Minecraft 令牌交换、Java 版资格及档案检查、刷新令牌保护已编写。需配置 THL 自己的 Microsoft Entra 公共客户端应用 ID 后才能使用；本机未进行真实账号端到端授权。绝不在 THL 输入微软密码。 |
| 本地离线名称 | 可创建/删除并本机保存；可用于单人世界和允许离线身份的服务器，不具备正版资格。 |
| 社区资源 | 可按实例版本搜索 Modrinth 模组、光影、材质包和整合包。材质包与光影 ZIP 可按发布版下载、校验大小和 SHA512/SHA1，处理必需依赖与冲突；光影仍需对应游戏内加载器才能启用。 |
| 已下载版本管理 | 每个已安装实例的“管理”页可查看 `mods`、`shaderpacks`、`resourcepacks` 的实际文件。点击“添加模组”会带着该实例跳到模组资源页，按游戏版本及加载器筛选；下载与校验完成后写入 `E:\.minecraft\THL\instances\<实例ID>\mods`。原版实例需先安装加载器；整合包实例不允许通过普通模组入口修改其锁定的依赖。 |
| 加载器与模组 | 版本弹窗按对应游戏查询 Fabric、Forge、NeoForge、Quilt 官方目录。Fabric/Quilt 使用官方 Meta；Forge/NeoForge 校验官方安装器后在隔离目录运行补丁处理，逐库校验后才提交到共享目录。旧式 Forge 安装格式明确禁用。四种加载器的 Modrinth 模组均检查游戏版本、加载器标记、JAR 结构、必需依赖与冲突；游戏内加载待用户验收。 |
| 皮肤与设置 | 64×64 PNG 可选史蒂夫/艾利克斯；64×32 旧版 PNG 只支持史蒂夫。验证 8 位 RGB、RGBA 与索引色 PNG 结构和 CRC，并预览头像。默认头像使用原版 Steve 皮肤纹理。导入保存只影响本机；另行选择已验证正版账号可提交官方皮肤上传，真实账号上传待验收。最大内存与现代版游戏窗口尺寸可保存并用于启动参数。 |
| 整合包 | 可搜索热门项目和全部发布版；点击“创建并安装”会新建独立实例，按 .mrpack 清单精确安装原版、加载器、客户端文件与 overrides/client-overrides。校验大小和 SHA1/SHA512；跳过 server-only 与 optional 文件。拒绝越界路径、未知下载域名和已有游戏资料覆盖。任务持久保存，失败显示原因，重启后可重新创建。 |
| 跨网络联机 | “快速联机”可按需从 netherNode 官方 GitHub 下载并校验独立程序；房主开放 LAN 后，THL 核对游戏日志、端口和 THL 启动的 Java 进程，再启动分享。加入代码用于查找房主，访客还须由房主逐次批准。此模式的直连或中继由 netherNode 处理，但 THL 尚未在不同网络完成 Minecraft 实测，也未自动比对双方版本和模组。“THL 自建中继”仍保留：房间号与独立邀请密钥分开，访客会对比游戏版本、加载器及模组 JAR 指纹；使用前须自行部署 HTTPS/WSS 中继。两种方式均不验证 Minecraft 正版资格，也不使离线身份变成正版账号。见 [联机使用说明](docs/联机使用说明.txt) 与 [联机设计与验证计划](docs/联机设计与验证计划.md)。 |

## 已执行的测试（2026-11-25）

- `dotnet build`：0 警告、0 错误；`node --check wwwroot/app.js` 通过。本地 HTTP 页面、版本目录、账户状态、实例/任务接口和资源接口均做请求检查。
- 官方 1.13 完整安装完成，实例为“已安装”。客户端 JAR 的 SHA1 与官方元数据一致；独立复核 1,638 条资源索引记录对应文件和 192 个 Java 文件，缺失/大小/哈希错误均为 0。随附 Java 返回 `1.8.0_51`。
- 人为损坏一个测试资源对象后调用“校验／修复”，任务完成且 SHA1 恢复为官方值。
- 对 1.13 兼容的 Modrinth 材质包完成真实安装；目标文件位于该实例 `resourcepacks`，大小 49,978 字节、SHA512 与发布版一致，ZIP 根目录包含 `pack.mcmeta`。
- 1.21.1 完整安装完成：客户端 JAR SHA1 与官方值一致；3,913 条资源索引记录无缺失/大小错误，抽查 25 条 SHA1 正确；402 个 Java 运行时文件逐一复核 SHA1 无误，随附 Java 返回 21.0.7。
- b1.7.3 完整安装完成：客户端 JAR SHA1 与官方值一致，解出 9 个原生库文件，旧版虚拟资源目录有 749 个文件。最早期 rd-132211 也完整安装，客户端 JAR SHA1 与官方值一致、9 个原生库文件。a1.2.6 只检查了官方元数据的库清单解析，尚未实装。
- 1.21.1 的 Fabric 0.20.1 从官方 Meta 安装 8 个库；Modrinth Iris `YL57xq9U` 的必需依赖 Sodium `AANobbMI` 自动安装。两个 JAR 均在该实例 `mods` 目录，大小、SHA1、SHA512 与 Modrinth 发布版一致。错误游戏版本和 NeoForge 发布版均返回 400，文件与资源清单未变。
- 未配置应用 ID 时，微软授权请求返回明确的 400；未验证账号的正版启动请求返回 403；模组安装在原版实例上返回 501；创建跨网络房间返回 501。浏览器检查了 Fabric 版本选择和模组发布版的下载按钮。
- Windows 桌面客户端实际打开并检查启动、版本下载、个性化、设置页；小窗口下启动页完整显示，长版本列表滚动时导航保持可用。0.5 的旧发布包曾独立于源码启动，读取 `E:\.minecraft` 和已有的 5 个实例。
- 1.21.1 的 Quilt 0.30.2 从官方 Meta 安装，11 个库均存在，标准 `versions/quilt-loader-0.30.2-1.21.1` profile 已写入，共享目录未覆盖旧数据。尚无游戏内 Quilt 启动测试。
- 对旧 1.21.1 官方元数据的 SHA1 与资源索引差异建立私有版本 pin，失败实例重试成功；原有共享 JSON 与资源索引哈希保持不变。对 rd-132211 完成正常 pin 保存和修复重试。
- 本地皮肤 API 用测试 PNG 完成 64×64、Alex 模型上传、读取和图片下载（均 200）；伪装成 PNG 的文本返回 400。测试图已删除。

这些测试不等于完成了有正版账号的游戏进程启动或模组在游戏内加载，也不代表官方目录的每个版本均已实际安装。后续需要有资格的微软账号、THL 应用 ID，以及不同网络的两台机器做相应验收。

## 0.5 收尾验证（2026-11-26）

此版补齐 Forge/NeoForge、Quilt/Forge/NeoForge 模组资源、.mrpack 独立实例安装流程和图标打包。Forge 1.21.1 52.1.21 的 61 个文件、NeoForge 1.21.1 21.1.267 的 77 个文件通过 SHA1 和静态启动参数检查；Modrinth Forge/NeoForge 模组完成真实下载与哈希复核。.mrpack 的原版/Fabric 阶段通过，但一份 8 文件整合包因 CDN 下载超时未完成最终游戏内验收。原版完整安装的历史结果保留在上方。

重新发布可运行 `scripts/发布启动器.ps1`。它编译 Windows x64 自包含程序到 `E:\THL\启动器发行版`，保留发布目录已有的账户/实例/设置；首次发布只从源码导入实例、设置与元数据 pin。发布前关闭该目录中的 THL 窗口和服务。微软账号应在目标程序自行授权。

## 0.6 验证（2026-11-27）

- UI：侧栏选中项不再有弧形边线；原生下拉层换成随七种主题着色的列表，保留原始表单值、键盘选择和校验。Edge 中检查了资源实例切换、动态加载器弹窗下拉、玻璃/紫色/蓝色主题。
- 皮肤：用户提供的 `6cd127b7eac72b49.png` 是 64×64、8 位索引色 PNG。原代码误拒绝 color type 3；修复后用原文件完成保存和读取。默认头像直接显示从已有 Minecraft 1.21.1 官方客户端 JAR 提取的 Steve 纹理前脸及帽子层。
- 联机：`buildcheck/room-harness` 以两个独立 RoomService、真实 Java TCP 回声进程和本地 THL.Relay 验证创建房间、错误邀请拒绝、版本不符拒绝、访客本地端口字节往返、房主关闭后活跃隧道断开及中继房间删除。公网/不同网络的 Minecraft 游戏验收未执行。
- `THL.Launcher`、`THL.Desktop`、`THL.Relay` Release 编译均 0 警告、0 错误；`app.js` 与 `rooms.js` 通过 `node --check`。
- 发布到 `E:\THL\启动器` 后，桌面 EXE 实际打开；标题、原版 Steve 默认头像、联机页、资源主题下拉均在 WebView2 窗口查看。小窗口资源卡片横向溢出已修复并重新发布。发布版 `/api/status` 报告 0.6.0、正确的 serviceRoot 与 `E:\.minecraft`；联机未配置时 GET 明示“未配置”，POST 建房返回 400，未生成假房间。

## 0.6.1 界面验证（2026-11-27）

- 移除外层窗口和页面内容的最大宽度；发布版在 2560 像素宽的 Windows 桌面最大化后，左右内容铺满窗口。左侧菜单仍可操作，菜单和正文的滚动条空闲时透明，版本长列表滚动时右侧滑块出现，停止滚动后隐藏。
- 新安装默认使用牛奶蓝。旧发布设置若仍是 2048 MB、1280×720、深色玻璃的完整出厂组合，会迁移到牛奶蓝并写入设置版本；用户之后主动选择的主题不会再次被迁移。发布版 `/api/settings` 返回 `blue`，`settings.json` 已写入 `SchemaVersion: 2`。
- 在发布版桌面窗口实际导入用户提供的 `6cd127b7eac72b49.png`，选择史蒂夫模型；个性化页与启动页都显示从原图前脸和透明帽层截取的 8×8 像素头像，不套默认圆角底框。这里只更新本机预览，不会自动修改游戏内皮肤。
- `THL.Launcher` 与 `THL.Desktop` Release 编译均 0 警告、0 错误；`app.js` 通过 `node --check`。自包含 EXE 已重新发布到 `E:\THL\启动器\THL.Desktop.exe`，文件版本 0.6.1.0；发布服务 `/api/status` 返回 0.6.1、游戏目录 `E:\.minecraft`。

## 0.6.2 发行版验证（2026-11-27）

- 新建 `E:\THL\启动器发行版`，从现有源码发布 Windows x64 桌面窗口、本地服务和中继。根目录 `启动THL.bat` 现在指向这个发行版；旧 `E:\TLH\启动器` 与 `E:\THL\启动器` 不再是当前发布入口。将原发布目录中已导入的本机皮肤复制到新目录，PNG 的 SHA256 与原件一致。
- 新增“小鸟游星野主题”：七个侧栏图标和右侧人物背景直接使用用户提供的 PNG，复制后 SHA256 与原件一致；人物图仅在主题主区域以 15% 透明度显示。桌面窗口实际切换主题、关闭并重新打开后，主题仍为 `hoshino`。右下角“关闭启动器”按钮在桌面窗口实测可关闭窗口；网页预览不显示该按钮。
- 联机页已改为默认自动识别游戏 LAN 端口；手填端口与中继设置收在折叠区域。创建/加入房间仍分别检查独立邀请密钥、实例兼容性与房主 Java 进程。`buildcheck/room-harness` 的本地 Java TCP 与中继回归测试通过；自动识别端口的完整游戏进程流程和公网双机仍待实测。评估了 [Terracotta](https://github.com/burningtnt/Terracotta)，其现有联机方式与 THL 的独立邀请验证要求不符，故当前没有捆绑或接入。
- `THL.Launcher` 与 `THL.Desktop` Release 编译均为 0 警告、0 错误，`app.js` 与 `rooms.js` 通过 `node --check`。发行版桌面窗口、星野主题、联机页和关闭按钮已实际检查；`/api/status` 返回 0.6.2，`serviceRoot` 为新目录，`gameRoot` 为 `E:\.minecraft`。微软正版启动及异地 Minecraft 联机仍由用户之后验收。

## 0.6.3 图标更新（2026-11-27）

- 星野主题侧栏按账户、启动、联机、版本下载、资源、个性化、设置的顺序，分别使用用户提供的七张独立透明 PNG。样式改为每张图片等比缩放，不再从七图合图定位裁切；其他主题的导航图标不变。
- `app.js` 和 `rooms.js` 通过语法检查；Windows x64 发行脚本成功发布。实际在发行版桌面窗口的小窗口和最大化状态查看七个导航图标；服务和界面版本均为 0.6.3。未重新测试游戏启动或异地联机。

## 0.6.4 离线启动验证（2026-11-28）

- 取消勾选“正版启动”后，启动页对已安装实例启用“启动游戏”；本地离线名称可以在首次点击时创建，也可以从已有名称中选择。正版分支仍独立要求微软账号和 Java 版资格。
- `THL.Launcher` 与 `THL.Desktop` 的 Release 编译均为 0 警告、0 错误；`app.js`、`rooms.js` 语法检查通过。Windows x64 自包含包已重新发布到 `E:\THL\启动器发行版`，桌面 EXE 文件版本与本地服务 `/api/status` 均为 0.6.4，游戏目录仍为 `E:\.minecraft`。
- 用发布版、本地离线名称 Hoshino 和已安装的 1.21.1 Fabric 无模组实例调用启动接口，Java 进程启动并持续运行，窗口标题显示 `Minecraft* 1.21.1`。随后在发行版桌面窗口直接点击未勾选“正版启动”的“启动游戏”，实际看到 Minecraft Java 版主菜单；通过游戏内“退出游戏”正常关闭。未验证账号的正版请求仍返回 403，伪造的离线账户 ID 返回 400。
- 另一个旧 Fabric 测试实例启动后被已有模组冲突阻挡：Iris 1.8.8 与 Sodium 0.8.13 不兼容。该实例文件未修改；此问题与离线身份无关，需更换相互兼容的模组版本后再启动。

## 0.6.5 版本分类与实例管理（2026-11-28）

- 发行版从官方清单读取 927 个版本：正式版 103、普通快照版 754、愚人节版 9、历史版本 61。愚人节版在 Mojang 清单中仍标为 `snapshot`，本项目按已核实的版本 ID 单独归类；以后若官方新增愚人节版本，需更新 `app.js` 的 ID 列表。正式版可按 1.19、1.20、1.21 等系列筛选；旧快照按年份分组，以免错误地猜测所属正式版。页面实测 1.21 正式版分组显示 12 项，愚人节分组显示 9 项。
- 已下载实例新增“管理”入口。管理页读取实例自己的 `mods`、`shaderpacks`、`resourcepacks`，列出文件名和大小；不把游戏目录中的所有资源混成一个列表。光影和材质包是否启用仍要在游戏中查看。启动页的“管理版本”也打开当前选中实例的管理页。
- 在 Fabric 1.21.1 测试实例中点“添加模组”，资源页自动选择该实例并展示适配 1.21.1 / Fabric 的发布版。实际下载并校验 Fabric API 0.116.18+1.21.1 后，管理页由 2 个模组变为 3 个，新增 JAR 位于 `E:\.minecraft\THL\instances\f05e6db9ba0e47efacc033cf0c0ebd56\mods`。此实例原有 Iris 与 Sodium 版本冲突，未借此声称它能进入游戏。
- `THL.Launcher` 与 `THL.Desktop` Release 编译均为 0 警告、0 错误，`app.js` 和 `rooms.js` 通过语法检查；发布版桌面窗口报告客户端 0.6.5，下载页分类、管理弹窗与模组跳转已在运行中的发布版检查。当前发行目录为 `E:\THL\启动器发行版`，不能只复制 EXE，须保留旁边的 `service` 文件夹。

## 0.6.6 启动反馈与可选快速联机（2026-11-28）

- 启动页新增等待进度：文件校验和进程准备期间显示活动状态，服务端确认 Java 进程已创建后才显示完成。这条进度不能测量 Minecraft 加载到主菜单的百分比。
- Java 进程失败后，服务端收集该进程最近输出、对应实例近期的 `logs/latest.log` 与崩溃报告，并将错误保存到 `service/data/logs/launches/<任务ID>.log`。Fabric 发现明确的模组冲突时，即使它自己的错误窗口还开着，THL 也会提前保存日志并弹出错误；进程退出后补全日志。启动前检查失败也会弹出明确原因，但没有尚未创建的 Java 进程日志。日志中的微软访问令牌会遮盖。
- “联机”新增可选的 netherNode 快速模式。首次使用由用户点击下载，THL 从该项目 [官方 GitHub 发布页](https://github.com/TechPsychotic/netherNode/releases)获取 v1.2.3 Windows x64 包，验证发布包与程序的 SHA256，将原程序作为独立进程运行；发布包不包含该 GPL-3.0 程序。若 GitHub 下载超时，可从页面提供的官方链接手动下载相同 ZIP，再在页面导入，仍须通过同样的 SHA256 校验。房主仍须用 THL 启动实例并开放 LAN，THL 核对日志端口和 Java 进程后才分享；好友凭加入代码请求，房主逐次允许或拒绝。该模式尚未自动比对双方版本与模组，也未在不同网络完成 Minecraft 实机验收。“THL 自建中继”原有房间号、独立邀请密钥和兼容性检查继续保留。
- 本阶段 `THL.Launcher`、`THL.Desktop`、`THL.Relay` Release 编译均为 0 警告、0 错误，`app.js`、`rooms.js` 语法检查通过。发行版桌面窗口已实际打开并显示 0.6.6 启动页；Fabric 1.21.1 的 Iris 1.8.8 与 Sodium 0.8.13 冲突实例实测出现启动进度、自动错误弹窗、可复制的中文日志，且 Java 错误窗口尚未关闭时任务已标记失败。在线下载 netherNode 在当前网络超时；固定 SHA-256 的官方 ZIP 经本地导入成功，错误文件被拒绝，未开放局域网时建房被拒绝，无效加入代码未生成虚假地址。第三方真实跨网络 Minecraft 联机仍待两台设备验收；测试安装的第三方程序已从发行目录清理，发行包保留可按需安装入口。

## 0.6.7 游戏目录选择（2026-11-28）

- 设置页新增“自动创建（默认）”和“使用已有目录”。自动模式把 `.minecraft` 放在启动器所在磁盘根目录，例如 EXE 在 E 盘就使用 `E:\.minecraft`；导入模式要求选择已经存在、名称为 `.minecraft` 的文件夹。桌面版提供 Windows 原生文件夹选择器，网页预览可输入绝对路径。选择保存在 EXE 旁的 `launcher-config.json`，重启后才生效，避免正在运行的下载任务跨目录写入。
- 各游戏目录的实例列表分开保存；切回旧目录仍能看到原有实例。导入已有目录时只识别客户端 JAR 与元数据 SHA1 一致的原版版本，先标记“待校验”，点击“重试安装”补齐并校验官方依赖后才可启动。其他启动器已有的 Fabric/Forge/Quilt/NeoForge 继承型 profile 暂不自动导入，需在 THL 中重新安装对应加载器。目录文件不会被移动或删除。
- 目录丢失时，桌面版会询问是否恢复自动目录。切换目录若旧服务仍有安装任务，重新打开启动器会等待任务完成；手动点击“立即重启启动器”时会先提示中断风险。旧版仅含 `gameRoot` 的配置仍可读取。
- 后端和桌面端 Release 编译 0 警告、0 错误，`app.js` 语法检查通过。隔离测试覆盖自动路径、旧配置、手动路径校验、实例隔离、原版发现与继承型 profile 跳过；本机发布版 HTTP 接口返回 0.6.7、`automatic` 和 `E:\.minecraft`。桌面窗口实际显示了新游戏目录设置页；原生文件夹选择器的点击验收在本轮桌面交互中止后未继续。Windows ZIP 检查了 37 个条目，未发现账号数据、调试文件和写死路径配置，三个 EXE 与说明文件的压缩内容哈希均与构建输出相同。

## 微软登录配置

1. 在 [Microsoft Entra 应用注册](https://learn.microsoft.com/en-us/entra/identity-platform/quickstart-register-app)为 THL 注册个人微软账号可用的公共客户端应用，并启用设备码所需的公共客户端流程。
2. 将公开的“应用程序（客户端）ID”填到 THL“账户”页。不要填写客户端密钥，也不要把微软密码交给 THL。
3. 点击“开始微软授权”，到微软显示的官方网址输入设备码。THL 随后交换 Xbox/Minecraft 令牌、检查 Java 版资格和玩家档案。若 Minecraft 服务拒绝该应用，需要按其应用准入要求处理，不能借用其他启动器的客户端 ID。

设备码协议见 [Microsoft 官方文档](https://learn.microsoft.com/en-us/entra/identity-platform/v2-oauth2-device-code)，Xbox 用户令牌交换见 [Microsoft GDK 文档](https://learn.microsoft.com/en-us/gaming/gdk/docs/services/fundamentals/s2s-auth-calls/service-authentication/live-website-authentication)。账号刷新令牌由 ASP.NET Data Protection 保护；Windows 会用当前用户的 DPAPI 保护密钥。项目复制到另一台电脑后应重新登录。

## 代码地图与学习顺序

1. `src/THL.Desktop/Program.cs`：桌面窗口、WebView2 与发布包服务进程。学习 WinForms、ProcessStartInfo 和 async/await。
2. `src/THL.Launcher/wwwroot/index.html`、`styles.css`、`app.js`：导航、页面、进度、表单和 HTTP 请求。学习 DOM、CSS 动画、Promise 与 fetch。
3. `src/THL.Launcher/Program.cs`：本机路由、依赖注入和跨站请求保护。学习 ASP.NET Core Minimal API、HTTP 状态码与中间件。
4. `Services/GamePaths.cs`、`GameDirectoryService.cs`、`VersionService.cs`、`DownloadService.cs`、`MetadataPinStore.cs`、`MinecraftLibraryResolver.cs`：游戏目录选择、官方清单、异步下载、SHA1、原生库和 Java。学习 JSON、文件流、并发控制与异常处理。
5. `Services/FabricService.cs`、`QuiltService.cs`、`ForgeFamilyService.cs`、`LoaderCatalogService.cs`：官方目录、profile、Maven 坐标、库校验、安装器进程和实例状态。学习 HTTP/JSON、SHA1、Process 与原子写入。
6. `Services/MicrosoftAuthService.cs`、`LaunchService.cs`、`LauncherSettingsService.cs`：设备码、资格验证、令牌保护、启动参数、内存和进程监控。学习 OAuth、数据保护、ProcessStartInfo 和记录类型。
7. `Services/LocalSkinService.cs`、`InstanceContentService.cs`、`ResourceService.cs`、`ResourceInstaller.cs`、`ModpackInstaller.cs`、`ModpackInstallCoordinator.cs`：PNG、实例资源清单、Modrinth 搜索、依赖图、ZIP 与整合包后台流程。学习二进制格式、目录枚举、递归、集合、哈希、任务状态和失败恢复。
8. `Services/AppStore.cs`、`RoomService.cs`、`NetherNodeService.cs`、`src/THL.Relay/Program.cs`、`wwwroot/rooms.js`：本地状态、两种房间模式、第三方程序校验与进程控制、邀请密钥、版本指纹和 TCP/WebSocket 中继。学习 socket、任务取消、异步流、子进程和服务端部署；自建中继的房间号本身不是鉴权凭据。

## 下一阶段

按用户安排，正版授权启动、正版皮肤上传与不同网络的联机游戏留待后续验收。离线启动已在 1.21.1 Fabric 无模组实例验证进入 Minecraft 窗口；尚未逐一测试其他实例和所有游戏版本。快速联机依赖第三方 netherNode 网络，THL 自建中继则需要用户自有的公网 HTTPS/WSS 服务；两者都尚未完成不同网络的 Minecraft 游戏验收。微软账号绑定邀请、可选客户端模组区分或手机基岩版与电脑 Java 版互通仍未实现。更多历史版本、加载器组合和大型整合包仍需逐步扩大实测范围。
