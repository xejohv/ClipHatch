# TailClip

把 Tailscale 与跨机剪贴板/文件同步做成一个 Windows 客户端的尝试。装好即用：登录一次 tailnet，
两台机器之间就能同步剪贴板，并把文件传给对方。

> 与 Tailscale Inc. 无任何关联，不是官方客户端。仓库内不含 Tailscale 的二进制，需要自备。

## 它做什么

- **文本自动同步**：在任意一台设备复制文字，对端剪贴板直接变成这段文字，不需要确认。
- **图片与文件手动接收**：发送端只发一份“待接收”条目，对端面板上出现文件名与大小，
  点一下文件名才开始真正传输，传输中行内显示进度条，可点暂停、点叉叉取消。
- **两种角色**：一台设为服务端，其余作为客户端指向它的地址与端口；同一 tailnet 内也可直连。
- **常驻形态**：任务栏不常驻，屏幕右缘一条细悬浮条，点一下展开面板，鼠标离开自动收起；
  在悬浮条上右键直接就地在同一个托盘菜单里操作，改分辨率或换屏后自动重新贴边。
- **落盘提示**：文件接收完成后弹一条通知，点通知才打开所在文件夹并选中该文件。
- **暂停同步**：托盘图标右键「暂停同步」分三档——「全部」「文本」「文件与图片」，按通道各闸各的；
  被闸住的那一路既不外发（本机复制的文字/图片/文件），也不内收（不写剪贴板、不弹通知、
  不新增待接收入口）。隧道与连接保持不动，取消勾选即刻接上，不用重连。
- **一键清空**：面板右上角「清空」同时清掉系统剪贴板、面板记录，并撤销所有未接收与进行中的传输；
  撤销会通知对端，对面那一行同步消失。

数据目录 `%APPDATA%\TailClip`（`config.json`、`log\tailclip.log`、`Received\`）。
从早期版本升级时会自动把 `%APPDATA%\ClipboardSync` 整体迁移过来并改写接收路径。

## 源码结构

| 路径 | 内容 |
|---|---|
| `Program.cs` | 入口：单实例互斥、数据目录迁移、启动主窗体 |
| `TrayAppContext.cs` | 托盘图标、右键菜单、通知、面板唤起、接收完成后的定位 |
| `ShellForm.cs` / `DockTabForm.cs` | 左键面板与右侧悬浮条（含右键菜单、贴边重算） |
| `MenuRenderers.cs` / `Dpi.cs` | 菜单里设备行的浅绿选中底色、DPI 换算 |
| `ClipboardMonitor.cs` | 剪贴板监听与去重（含文件签名与图片签名判定） |
| `FileTransferCoordinator.cs` | 文件 offer / 接受 / 分块传输 / 暂停 / 取消 / 进度 |
| `Transport.cs`、`CryptoBox.cs`、`BulkFrame.cs` | 连接、加密封装、分块帧 |
| `TailscaleMenuController.cs` | 调用 `tailscale.exe`：状态、登录、退出 |
| `WinUpdateController.cs` | 应用自更新（NetSparkle） |
| `Protocol/SecureInputProtocol.cs` | 从上游仓库携带的协议文件，来源见 `Protocol/PROVENANCE.md` |
| `installer/tailclip.nsi` | NSIS 安装脚本 |

## 构建

需要 .NET 8 SDK（Windows 上构建，或 Linux 上带 `-p:EnableWindowsTargeting=true`）：

```
dotnet publish -c Release -r win-x64 --self-contained true ^
  -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true ^
  -p:IncludeNativeLibrariesForSelfExtract=true -o out\publish
```

产物是单文件 `TailClip.exe`，图标与 `Assets\dock.ico` 已内嵌或随包。

`Protocol/SecureInputProtocol.cs` 是仓库内副本，构建不依赖任何外部仓库；要跟随上游更新时：

```
pwsh tools/sync-protocol.ps1 -Check     # 只看差异
pwsh tools/sync-protocol.ps1            # 拉到本地并打印 diff
```

## 打包安装器

安装器按“主程序 + Tailscale 二进制”一起装来设计，因此 `stage\` 目录不随仓库分发，需自备：

```
stage\TailClip\TailClip.exe        ← 上一步的 publish 产物
stage\TailClip\Assets\tailclip.ico
stage\Tailscale\                   ← 官方 Tailscale Windows 包解出的 tailscaled.exe、tailscale.exe、wintun.dll
stage\icon.ico                     ← 安装器图标
installer\使用说明.txt              ← 装完后随程序放在安装目录
```

然后 `makensis installer\tailclip.nsi`，输出到 `out\`。

`stage\Tailscale\` 里的组件来自 Tailscale 官方发行包，遵循其自身许可证（BSD-3-Clause 等）；
`wintun.dll` 来自 Wintun，不得改名，随附其原始许可证。

## 已知限制

- 只支持 Windows。剪贴板监听、悬浮条、安装器都是 Win32/WinForms 实现。
- 自研的 AEAD 封装（`CryptoBox.cs`）没有经过第三方审计。关闭加密时仅靠共享口令做认证，
  只应在可信网络里使用。
- 一次传输对应一个 offer，多文件会逐个排队，不做并行。
- 大于 10 MB 的文件在接收端只显示信息、不占磁盘，点文件名才开始下载。

## 许可证

仓库尚未附带 LICENSE 文件。已发布的安装包元数据里写的是 `GPL-3.0 / MIT`，两者需要统一，
在确定之前请勿假定本仓库的授权条款。
