ClipHatch 1.3.2

修正两处，都是 1.3.1 验证时暴露的真问题。

后端状态目录
- 之前把 `--state=C:\ProgramData\ClipHatch\server-state.conf` 写进服务命令行，实际没有生效：
  Windows 服务模式下 tailscaled 仍然读写默认位置 `C:\ProgramData\Tailscale\server-state.conf`，
  于是登录态既不跟着 `--state` 走，旧目录一清就掉登录。1.3.2 去掉这个参数，明确使用默认目录，
  不再宣称一份独立的状态文件。
- 代价说清楚：服务名 `ClipHatchNet` 与官方客户端不冲突，但**状态目录是共用的**，
  同一台机器同时跑两个 daemon 会抢同一个 state 文件，实际不能并存。要么用官方客户端，要么用它。
- `%APPDATA%\ClipHatch` 与 `%LOCALAPPDATA%\ClipHatch` 这些应用数据与 tailscaled 无关，照旧独立。
- 从 1.3.0/1.3.1 升级时，如果默认目录里没有可用状态，安装器会把 ClipHatch 目录下的旧登录态
  搬过去，装完通常不需要重新登录。

静默安装
- 可选段在 `/S` 静默模式下默认不执行，1.3.1 的 `/S` 会把后端整个漏掉（装完没有 tailscaled、
  没有服务，程序退化成外部组网）。现在 `.onInit` 显式选中后端，`/S` 装出来仍是完整形态；
  需要外部组网部署时用 `/S /NOBACKEND`。

不变
- 外部组网模式、接受子网路由开关、文本同步与投送行为均未改。

安装
- 版本号 1.3.2.0。未签名，首次运行 SmartScreen 拦一次；校验值见 `SHA256SUMS.txt`。

历史版本
- 1.3.1　后端可选安装 + 接受子网路由开关（静默安装漏装后端，见上）
- 1.3.0　更名 ClipHatch，服务名解耦为 ClipHatchNet，新增关于对话框
- 1.2.1　去掉测试期到期限制；补 MIT 与可重建的构建脚本
- 1.2　外观换代；投送进度改水位；去掉「暂停同步」整组
- 1.1　文件改成「投送」：拖一次、选一台、对端领一次
- 1.0　首个公开版
完整说明见 https://github.com/xejohv/cliphatch/releases
