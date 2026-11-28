# 可选联机组件：netherNode v1.2.3

THL 保留自己的房间号、独立邀请密钥与自建中继。作为另一个可选入口，THL 可调用 [netherNode](https://github.com/TechPsychotic/netherNode) 的独立命令行程序，建立直连或经其公共中继的联机通道。两种方式不能同时运行。netherNode 是 TechPsychotic 等人开发的第三方程序，采用 GPL-3.0；THL 没有复制其源码，也不随发行包预装它的 EXE。用户点击“安装联机组件”后，THL 才从官方 GitHub Release 下载未经修改的 Windows x64 版本，附带 `LICENSE.txt` 与 `README.txt`。

## 如何使用

1. 房主和访客各自在“联机”页选择 netherNode 方式并安装组件。需要能访问 GitHub 和 netherNode 使用的公共发现／中继服务。
2. 房主用 THL 启动已安装的 Minecraft Java 实例，在单人世界中选择“对局域网开放”，然后在 THL 点击“创建房间”。THL 从该实例近期游戏日志获取 LAN 端口，并核对它属于 THL 启动的当前 Java 进程。手填端口时也执行相同核对。
3. netherNode 返回四词加入代码后，房主把代码交给好友。代码生成不等于访客已可连接；网络可达性仍要实际测试。陌生访客申请加入时，房主必须在 THL 中点击“允许”或“拒绝”。THL 不向 netherNode 传 `--yes`。
4. 访客选好自己的已安装实例并输入代码。等 THL 显示 `127.0.0.1:端口` 后，在 Minecraft 多人游戏中连接该地址，或查看游戏的 LAN 世界列表。访客要自行确认游戏版本、加载器和必要模组与房主一致；当前 netherNode 模式没有 THL 自建中继的自动指纹比对。
5. 离开时点击“关闭联机”。房主关闭世界后，访客连接会断开。

## 版本固定与安全边界

- 官方发布包：`https://github.com/TechPsychotic/netherNode/releases/download/v1.2.3/netherNode-v1.2.3-windows-x64.zip`
- 发布包 SHA-256：`88931e08294448c9d2728304dab6f13c52ac881ead6bbace038495068816146e`
- 解出的 `nethernode.exe` SHA-256：`5c7ec387b2ab38d04d0561243c4ba9b2afb1a6c417c309620ab38307bc3aeb28`
- 下载后存放于发布版 `service/data/tools/nethernode-1.2.3`；第三方程序自己的运行数据存放于 `service/data/nethernode`。安装与每次启动前核验程序摘要。THL 不把本机服务端口或账户令牌交给第三方程序。
- netherNode 的四词码能解析出包含随机密钥的完整邀请码，但 `share host` 默认还要求房主逐位批准。房主不要选择自动批准模式。THL 的这一路径没有与微软账号绑定的邀请或自动模组兼容校验，不能把它描述成与 THL 自建中继具有同等安全检查。
- THL 与 netherNode 只通过标准输入/输出交互。该 CLI 不是稳定的正式 API；未来更新其版本时，需重新检查输出格式、批准提示、下载摘要与许可证。

## 2026-11-28 本机验证

独立 CLI 对本机 TCP 回声服务执行 `share host`，实际输出四词代码和完整代码。访客分别使用两种代码执行 `share join`，进入 `connecting…` 后都返回 `couldn't reach your friend: No addressing information available`。这表明本机网络未能通过第三方公共发现服务获得房主地址；尚未触发房主批准，也没有完成游戏数据往返。因此不能声称该模式在此网络已经跨网可用。仍需两台不同网络的电脑做端到端验收。

THL 的组件安装服务另以已核对的官方 ZIP 实测：摘要正确、EXE 和许可证成功解压，重复安装调用幂等。客户端实际发布后的 API 与窗口检查结果记在主项目 README 中。
