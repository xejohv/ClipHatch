ClipHatch 1.3.0（原 TailClip）

更名
- 由 TailClip 更名为 ClipHatch。原名在同类项目里已有 4 个同名仓库，且直接带着 Tailscale 的商标，
  装到别人机器上容易被当成官方组件；ClipHatch 取「船舷装货口」，对应右缘那条 5px 缝递货的动作。
- 程序名、安装目录（`C:\Program Files\ClipHatch`）、注册表项、快捷方式、日志与数据目录全部随之更换。
- 分享码前缀改为 `cliphatch://`；旧版导出的 `tailclip://` 仍能识别，粘贴即连。

服务名解耦
- 旧安装器把 Windows 服务建成 `Tailscale`，装机会先停掉、删掉同名服务——机器上若装了官方客户端，
  等于把官方服务拆了。1.3.0 改用自有服务名 `ClipHatchNet`，状态文件放在 `C:\ProgramData\ClipHatch`，
  不再强杀 `tailscale-ipn.exe`，也不再删别人的启动项。现在两者可以并存。
- 代价是同一台机器上两份 `tailscaled` 各持一份状态：若都登录同一 tailnet，管理台会看到两个节点，
  建议只保留一个在跑。

升级
- 从 1.2.x 升上来：首次启动把 `%APPDATA%\TailClip` 整体迁移到 `%APPDATA%\ClipHatch`
  （`Move` 而非复制），设备 ID、角色、接收目录一起搬，接收路径里的旧前缀同步改写；`%LOCALAPPDATA%\TailClip` 的缓存同样迁移。
- 旧版留在系统里的 `Tailscale` 服务与旧安装目录不会自动清，卸载旧版即可。

新增
- 「关于」对话框：程序版本、内置 Tailscale 版本、许可证、仓库地址，一键复制版本信息。
  此前菜单里的「关于」是上游残留，点了没有任何反应。
- 安装器多一页 MIT 许可证。

修正
- 版权字段从上游残留的 `qiudaomao` 改为 `xejohv`；托盘菜单与设置标题里残留的 `Clipboard Sync` 字样清掉。
- 主程序单实例互斥、悬浮条资源名随程序名一并更换，不再与旧版抢同一个互斥体。

安装
- 版本号 1.3.0.0。安装包未签名，首次运行 SmartScreen 会拦一次；校验值见同目录 `SHA256SUMS.txt`。

历史版本
- 1.2.1　去掉测试期到期限制；补 MIT 与可重建的构建脚本
- 1.2　外观换代：黄便签 + 深蓝玻璃底，顶夹子表状态；投送进度改水位；去掉「暂停同步」整组
- 1.1　文件改成「投送」：拖一次、选一台、对端领一次
- 1.0　首个公开版：文本自动同步 + 图片/文件 offer + 右缘悬浮条
完整说明见 https://github.com/xejohv/cliphatch/releases
