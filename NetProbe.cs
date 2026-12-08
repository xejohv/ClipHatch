using System;
using System.Diagnostics;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace ClipHatch;

/// <summary>
/// 外部组网形态下的连通性自检：本机不跑 tailscaled，能不能连上对端完全取决于环境
/// （路由器通告的子网路由、本机是否接受该路由、对端防火墙）。客户端能自己确认的只有
/// 最后一公里——目标端口到底通不通，所以这里用一次 TCP 连接作判据，需要修就直接调
/// 安装时留下的一次性 SYSTEM 任务（改 accept-routes、补防火墙），全程不需要 UAC。
/// </summary>
internal static class NetProbe
{
    public const string RepairTaskName = "ClipHatch-NetRepair";
    public const string AdminUrl = "https://login.tailscale.com/admin/machines";

    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(3);

    public static async Task<bool> ProbeAsync(string host, int port)
    {
        if (string.IsNullOrWhiteSpace(host) || port <= 0)
        {
            return false;
        }

        try
        {
            using var client = new TcpClient();
            using var timeout = new System.Threading.CancellationTokenSource(AttemptTimeout);
            await client.ConnectAsync(host, port, timeout.Token).ConfigureAwait(false);
            return client.Connected;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<bool> ProbeWithRetryAsync(string host, int port, int attempts, TimeSpan gap)
    {
        for (var i = 0; i < attempts; i++)
        {
            if (await ProbeAsync(host, port).ConfigureAwait(false))
            {
                return true;
            }

            if (i + 1 < attempts)
            {
                await Task.Delay(gap).ConfigureAwait(false);
            }
        }

        return false;
    }

    /// <summary>
    /// 安装器以管理员身份建好的任务；这里只是"运行"，所以普通权限也能跑，
    /// 不会像直接调 tailscale/netsh 那样弹 UAC。
    /// </summary>
    public static bool RepairTaskExists()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("schtasks.exe", $"/Query /TN \"{RepairTaskName}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (process == null)
            {
                return false;
            }

            process.WaitForExit(5000);
            return process.HasExited && process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public static void RunRepairTask()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("schtasks.exe", $"/Run /TN \"{RepairTaskName}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden
            });
        }
        catch
        {
        }
    }

    public static void OpenAdminPage()
    {
        try
        {
            Process.Start(new ProcessStartInfo(AdminUrl) { UseShellExecute = true });
        }
        catch
        {
        }
    }
}
