# ClipHatch

Windows 上把 Tailscale 组网与跨机剪贴板/文件投送合成一个客户端的尝试。装好登录一次 tailnet，
同一 tailnet 里的机器之间就能同步文字、互相传文件。

> 非 Tailscale Inc. 官方产品，与其无关联。仓库不含 Tailscale 的二进制，安装包内随附（见「打包安装器」）。
>
> 1.3.0 起由 `TailClip` 更名为 `ClipHatch`：旧数据目录会自动迁移，旧分享码 `tailclip://` 仍能识别。

## 两种部署形态

安装器里有一项「内置组网后端（Tailscale）」，默认勾选：

- **勾选**：本机自带 `tailscaled` 与 `ClipHatchNet` 服务，自己加入 tailnet。大多数机器用这种。
- **取消勾选**：本机不跑任何 `tailscaled`，程序退化成普通 TCP 应用（文本同步、设备发现、投送都照旧，
  因为它们都建立在连接之上，不依赖 `tailscale status`）。适用于网络已由别处提供的情况——
  例如家里路由器已经部署 Tailscale 并通告 `192.168.x.0/24`，家里电脑就不必再装第二份 daemon。

取消勾选的那种机器当服务端（监听 8787），对端当客户端，服务端地址填它的内网 IP 而不是 100.x。
代价是地址必须稳定（路由器上做 DHCP 保留），且那条通告一旦失效，连接没有任何备用路径。

1.3.3 起客户端装完会自己查一次：通了直接连；不通就先自动开启本机「接受子网路由」并补放行规则
（动作写在安装时创建的 SYSTEM 任务里，不额外弹 UAC），八秒后复查；仍然不通才提示一次，
点开就是 Tailscale 管理后台的子网路由批准页。托盘右键「网络自检」可随时手动重查。

## 它做什么

- **文本：复制即同步。** 在任意一台复制文字，对端剪贴板直接变成这段文字，不需要确认。
  托盘菜单「最近文本」里留最近五条，点一下就能重新放回剪贴板。
- **文件与图片：拖一下、点一台。** 把文件拖到右侧悬浮条，弹出在线设备列表，点哪台就发哪台。
  对端自动接收入内部缓存（`%LOCALAPPDATA%\ClipHatch\cache`，只留最近一条，新的顶掉旧的），
  悬浮条随即亮起呼吸灯。
- **领取只需单击。** 在接收端单击悬浮条（或左键点托盘图标），刚收到的文件就进了剪贴板文件列表，
  到任意文件夹 Ctrl+V 即可，灯随之熄灭；接收完成的那条气泡点开，就是缓存里文件所在的文件夹。
- **两种角色。** 一台设为服务端（默认监听 8787），其余作为客户端指向它的地址与端口；
  同一 tailnet 内也可直连。
- **常驻形态。** 托盘常驻一个图标，屏幕右缘一条 46px 悬浮条：闲置时折叠成 5px 细边，鼠标扫过整块滑出；
  上下拖动可以换高度并记住；右键就地弹出托盘菜单，不用跑去通知区域。
- **右键菜单按「现状 → 网络 → 交换 → 本机 → 界面」分组。** 最上面是状态与在线设备；「网络」里是
  tailnet 状态、网络设备、出口节点、接受子网路由与手动自检；接着是分享／导入连接串；
  待接收、最近文本、清空只在有内容时出现；本机组是输入共享（含控制设备、按键浮层）、
  防止系统睡眠（关／永久／1–8 小时／时间计划／低电量保护）与开机自启；最后是悬浮条、设置、
  关于、检查更新与退出。
- **退出一个入口两种退法。** 「隐藏悬浮条」只收起界面，进程与隧道照常在后台跑，点「显示悬浮条」立刻回来；
  「完全退出」才会取消进行中的投送、断开连接、停掉后台服务。界面偶发异常时走后者再重开。
- **外观与进度。** 黄便签配深蓝玻璃底，便签上的九点呼应 Tailscale，顶部夹子表示连接状态
  （绿=在线、红=断开、橙=重试）。投送开始时整块先变成下载色，水位随字节自下而上还原成便签本来的颜色，
  100% 直接回到常态；折叠成细条时这条进度仍然可见。

数据分两处：

- `%APPDATA%\ClipHatch`：`config.json`、`log\cliphatch.log`、`dock.json`（悬浮条位置）、
  `Received`（文本通道里的图片落盘处，可在设置里改到别的盘）。
- `%LOCALAPPDATA%\ClipHatch\cache`：投送的文件先落这里，领走后清空。

从早期版本升级时，`%APPDATA%\TailClip`（1.2 及更早）或 `%APPDATA%\ClipboardSync`（上游遗留）
会整体迁移到 `%APPDATA%\ClipHatch`，接收路径一并改写。

## 源码结构

| 路径 | 内容 |
|---|---|
| `Program.cs` | 入口：单实例互斥、数据目录迁移、启动主窗体 |
| `TrayAppContext.cs` | 托盘图标、右键菜单、气泡、投送目标选择、领取后写入剪贴板 |
| `DockTabForm.cs` | 右侧悬浮条：折叠/滑出、拖放投送、领取、右键菜单、贴边重算、洗净式进度 |
| `MenuRenderers.cs` / `Dpi.cs` | 菜单里设备行的浅绿底色、DPI 换算 |
| `ClipboardMonitor.cs` | 剪贴板监听与去重（含文字、图片、文件签名判定） |
| `FileTransferCoordinator.cs` | 文件 offer / 接受 / 分块传输 / 暂停 / 取消 / 进度 |
| `Transport.cs`、`CryptoBox.cs`、`BulkFrame.cs` | 连接、加密封装、分块帧 |
| `TailscaleMenuController.cs` | 调用 `tailscale.exe`：状态、登录、退出 |
| `WinUpdateController.cs` | 应用自更新（NetSparkle） |
| `Assets/cliphatch.ico` | 应用与安装器图标，随包发布 |
| `Assets/dock.ico` | 悬浮条字形（便签 + 夹子）的位图来源，编译进程序 |
| `Protocol/SecureInputProtocol.cs` | 从上游仓库携带的协议文件，来源见 `Protocol/PROVENANCE.md` |
| `installer/cliphatch.nsi` | NSIS 安装脚本 |
| `tools/build-installer.sh` / `.ps1` | 一条命令出安装包（含依赖校验） |
| `docs/SIGNING.md` | 代码签名的取舍（决定：不买证书，只申请免费的 SignPath） |
| `docs/signpath-application.md` | 申请时可直接复制的文案 |

## 构建与打包

一条命令，从源码到安装包。需要 .NET 8 SDK 与 NSIS（Debian/Ubuntu `apt-get install nsis`）：

```
./tools/build-installer.sh          # Linux / macOS / CI
pwsh -File tools\build-installer.ps1   # Windows 本机
```

脚本做四件事：publish 单文件主程序、按固定哈希取回 Tailscale 1.104.7 的 Windows 二进制、
装上图标、`makensis` 打包。产物 `out/ClipHatch-<版本>-win-x64-setup.exe`。
CI 模板在 `docs/ci-build.yml`，复制到 `.github/workflows/build.yml` 即生效（需要带 `workflow` 权限的令牌），跑的是同一条命令。

Tailscale 二进制不随仓库分发（`stage/` 被忽略），构建时从
`releases/download/deps-1.104.7/tailscale-1.104.7-win-x64.zip` 拉取并逐个文件校验 SHA256，
取回的必须是同一份。它们的许可证随包附带：Tailscale 为 BSD-3-Clause，`wintun.dll` 为 Wintun 原许可。

只做主程序、不打包时仍可直接：

```
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:EnableWindowsTargeting=true -o out/publish
```

`Assets\cliphatch.ico` 以 `ExcludeFromSingleFile` 随包释放，`Assets\dock.ico` 是 `EmbeddedResource`，编进程序里读。

`Protocol/SecureInputProtocol.cs` 是仓库内副本，构建不依赖任何外部仓库；要跟随上游更新时：

```
pwsh tools/sync-protocol.ps1 -Check     # 只看差异
pwsh tools/sync-protocol.ps1            # 拉到本地并打印 diff
```

## 安装包内容

`installer/cliphatch.nsi` 把主程序、`assets/cliphatch.ico`、Tailscale 二进制、`LICENSE` 与
`installer/使用说明.txt` 装进 `C:\Program Files\ClipHatch`，并创建 `ClipHatchNet` 服务与
`ClipHatch-StartBackend` 计划任务。服务名不叫 `Tailscale`，因此不会顶掉官方客户端注册的服务。卸载会停掉并删除服务与计划任务，保留
`%APPDATA%\ClipHatch` 与 `%LOCALAPPDATA%\ClipHatch\cache`。

安装包目前**没有 Authenticode 签名**：首次运行时 SmartScreen 会拦一次「未知发布者」，
点「更多信息 → 仍要运行」即可。没有签名就没有发布者信誉，所以从 Releases 下载后请先核对
同目录的 `SHA256SUMS.txt`：

```
certutil -hashfile ClipHatch-1.3.0-win-x64-setup.exe SHA256
```

签名方案与取舍见 `docs/SIGNING.md`。

## 已知限制

- 只支持 Windows。剪贴板监听、悬浮条、安装器都是 Win32/WinForms 实现。
- 自研的 AEAD 封装（`CryptoBox.cs`）没有经过第三方审计。关闭加密时仅靠共享口令做认证，
  只应在可信网络里使用。
- 投送是单槽位：上一条没被领走，新的一条会把它顶掉，没有队列，也没有时限提示。
- 目标设备离线就直接失败，不排队。
- 一次文件夹投送最多 5000 项，超出部分由发送端拒收。
- 一次传输对应一个 offer，多文件在同一个 offer 里打包传输，不做并行。
- 与官方 Tailscale 客户端装在同一台机器上时，两者各自跑一份 `tailscaled`、各有一份状态文件。
  服务不会互相删除，但若都登录同一 tailnet，管理台里会出现两个节点，建议只留一个在跑。

## 许可证

MIT，见 `LICENSE`。安装包内也放了一份。

随包分发的 Tailscale 二进制遵循其自身许可证（BSD-3-Clause），`wintun.dll` 遵循 Wintun 许可，
两者原文都在安装目录的 `Tailscale\` 下。
