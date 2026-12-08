# TailClip

Windows 上把 Tailscale 组网与跨机剪贴板/文件投送合成一个客户端的尝试。装好登录一次 tailnet，
同一 tailnet 里的机器之间就能同步文字、互相传文件。

> 非 Tailscale Inc. 官方产品，与其无关联。仓库不含 Tailscale 的二进制，安装包内随附（见「打包安装器」）。

## 它做什么

- **文本：复制即同步。** 在任意一台复制文字，对端剪贴板直接变成这段文字，不需要确认，也没有历史面板。
- **文件与图片：拖一下、点一台。** 把文件拖到右侧悬浮条，弹出在线设备列表，点哪台就发哪台。
  对端自动接收入内部缓存（`%LOCALAPPDATA%\TailClip\cache`，只留最近一条，新的顶掉旧的），
  悬浮条随即亮起呼吸灯。
- **领取只需单击。** 在接收端单击悬浮条（或左键点托盘图标），刚收到的文件就进了剪贴板文件列表，
  到任意文件夹 Ctrl+V 即可，灯随之熄灭；接收完成的那条气泡点开，就是缓存里文件所在的文件夹。
- **两种角色。** 一台设为服务端（默认监听 8787），其余作为客户端指向它的地址与端口；
  同一 tailnet 内也可直连。
- **常驻形态。** 托盘常驻一个图标，屏幕右缘一条 46px 悬浮条：闲置时折叠成 5px 细边，鼠标扫过整块滑出；
  上下拖动可以换高度并记住；右键就地弹出托盘菜单，不用跑去通知区域。
- **外观与进度。** 黄便签配深蓝玻璃底，便签上的九点呼应 Tailscale，顶部夹子表示连接状态
  （绿=在线、红=断开、橙=重试）。投送开始时整块先变成下载色，水位随字节自下而上还原成便签本来的颜色，
  100% 直接回到常态；折叠成细条时这条进度仍然可见。

数据分两处：

- `%APPDATA%\TailClip`：`config.json`、`log\tailclip.log`、`dock.json`（悬浮条位置）、
  `Received`（文本通道里的图片落盘处，可在设置里改到别的盘）。
- `%LOCALAPPDATA%\TailClip\cache`：投送的文件先落这里，领走后清空。

从早期版本升级时会把 `%APPDATA%\ClipboardSync` 整体迁移过来并改写接收路径。

## 源码结构

| 路径 | 内容 |
|---|---|
| `Program.cs` | 入口：单实例互斥、数据目录迁移、启动主窗体 |
| `TrayAppContext.cs` | 托盘图标、右键菜单、气泡、投送目标选择、领取后写入剪贴板 |
| `DockTabForm.cs` | 右侧悬浮条：折叠/滑出、拖放投送、领取、右键菜单、贴边重算、洗净式进度 |
| `ShellForm.cs` / `MenuRenderers.cs` / `Dpi.cs` | 面板实现（1.2 起没有任何入口，代码留着）、菜单里设备行的浅绿底色、DPI 换算 |
| `ClipboardMonitor.cs` | 剪贴板监听与去重（含文字、图片、文件签名判定） |
| `FileTransferCoordinator.cs` | 文件 offer / 接受 / 分块传输 / 暂停 / 取消 / 进度 |
| `Transport.cs`、`CryptoBox.cs`、`BulkFrame.cs` | 连接、加密封装、分块帧 |
| `TailscaleMenuController.cs` | 调用 `tailscale.exe`：状态、登录、退出 |
| `WinUpdateController.cs` | 应用自更新（NetSparkle） |
| `Assets/tailclip.ico` | 应用与安装器图标，随包发布 |
| `Assets/dock.ico` | 悬浮条字形（便签 + 夹子）的位图来源，编译进程序 |
| `Protocol/SecureInputProtocol.cs` | 从上游仓库携带的协议文件，来源见 `Protocol/PROVENANCE.md` |
| `installer/tailclip.nsi` | NSIS 安装脚本 |

## 构建

需要 .NET 8 SDK。Windows 上直接构建，Linux 上要带 `-p:EnableWindowsTargeting=true`：

```
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:EnableWindowsTargeting=true -o out/publish
```

产物是单文件 `TailClip.exe`。`Assets\tailclip.ico` 以 `ExcludeFromSingleFile` 随包释放，
`Assets\dock.ico` 是 `EmbeddedResource`，编进程序里读。

`Protocol/SecureInputProtocol.cs` 是仓库内副本，构建不依赖任何外部仓库；要跟随上游更新时：

```
pwsh tools/sync-protocol.ps1 -Check     # 只看差异
pwsh tools/sync-protocol.ps1            # 拉到本地并打印 diff
```

## 打包安装器

安装器按「主程序 + Tailscale 二进制」一起装来设计，`stage/` 不随仓库分发，需自备：

```
stage/TailClip/TailClip.exe        ← 上一步的 publish 产物
stage/TailClip/Assets/tailclip.ico
stage/Tailscale/                   ← 官方 Tailscale Windows 包解出的 tailscaled.exe、tailscale.exe、wintun.dll
stage/icon.ico                     ← 安装器图标（用 Assets/tailclip.ico）
installer/使用说明.txt              ← 装完后随程序放在安装目录
```

然后 `makensis installer/tailclip.nsi`，输出到 `out/`。

`stage/Tailscale/` 里的组件来自 Tailscale 官方发行包，遵循其自身许可证；
`wintun.dll` 来自 Wintun，不得改名，随附其原始许可证。

## 已知限制

- 只支持 Windows。剪贴板监听、悬浮条、安装器都是 Win32/WinForms 实现。
- 自研的 AEAD 封装（`CryptoBox.cs`）没有经过第三方审计。关闭加密时仅靠共享口令做认证，
  只应在可信网络里使用。
- 投送是单槽位：上一条没被领走，新的一条会把它顶掉，没有队列，也没有时限提示。
- 目标设备离线就直接失败，不排队。
- 一次文件夹投送最多 5000 项，超出部分由发送端拒收。
- 一次传输对应一个 offer，多文件在同一个 offer 里打包传输，不做并行。

## 许可证

仓库尚未附带 LICENSE 文件。在补充之前，请勿假定本仓库的授权条款。
