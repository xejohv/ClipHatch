using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace ClipHatch;

/// <summary>
/// Tailscale 菜单组：状态、登录、断开。
/// Windows 版 tailscaled 在没有任何 IPN 客户端时，会在 CLI 断开后自动停机，
/// 导致登录态写不进磁盘（日志表现为 profile not found）。因此这里始终保证
/// tailscale-ipn.exe 常驻——它是官方客户端的后台组件，不是第二个托盘程序。
/// </summary>
internal sealed class TsPeer
{
    public string Host = "";
    public string Ip = "";
    public bool Online;
    public bool ExitNodeOption;
    public string Os = "";
}

internal sealed class TsStatus
{
    public string Backend = "Unknown";
    public bool Online;
    public string Ips = "";
    public string Host = "";
    public string Login = "";
    public string ExitNode = "";
    public List<TsPeer> Peers = new();
}

internal sealed class TailscaleMenuController
{
    private static readonly Regex IpLineRegex =
        new(@"^100\.\d+\.\d+\.\d+", RegexOptions.Compiled);
    private static readonly Regex LoginUrlRegex =
        new(@"https://login\.tailscale\.com/a/[A-Za-z0-9]+", RegexOptions.Compiled);

    private readonly string tailscaleDir;
    private readonly ToolStripMenuItem rootItem = new(AppText.Text("menu.network"));
    private readonly ToolStripMenuItem stateItem = new(AppText.Text("net.selfReading")) { Enabled = false };
    private readonly ToolStripMenuItem selfItem = new(AppText.Text("net.selfReading")) { Enabled = false };
    private readonly ToolStripMenuItem devicesItem = new(AppText.Text("net.devicesLoading"));
    private readonly ToolStripMenuItem exitItem = new(AppText.Text("net.exit"));
    private readonly ToolStripMenuItem connectItem = new(AppText.Text("net.connect"));
    private readonly ToolStripMenuItem disconnectItem = new(AppText.Text("net.disconnect"));
    private readonly ToolStripMenuItem acceptRoutesItem = new(AppText.Text("menu.acceptRoutes"));
    private readonly bool hasBackend;

    private bool refreshing;
    private string backend = "Unknown";
    private bool selfOnline;
    private string selfIps = "";

    public string SelfIp => selfIps;
    private int onlinePeers;
    private string selfHost = "";
    private string loginName = "";
    private string exitNodeIp = "";
    private string deviceSignature = "";
    private string exitSignature = "";
    private TsStatus snapshot = new();

    /// <summary>把后台查询结果送回 UI 线程；由主程序在窗体创建后设置。</summary>
    public Control? Anchor { get; set; }

    /// <summary>状态变化后通知外层刷新面板。</summary>
    public event Action? StateChanged;

    public TailscaleMenuController()
    {
        tailscaleDir = ResolveTailscaleDir();
        hasBackend = File.Exists(Exe("tailscaled.exe"));

        // 安装时没勾「内置组网后端」：这台机器只有普通 TCP，网络由所在环境（路由器/系统）提供。
        if (!hasBackend)
        {
            rootItem.Text = AppText.Text("menu.externalNet");
            rootItem.DropDownItems.Add(new ToolStripMenuItem(AppText.Text("menu.externalNet")) { Enabled = false });
            ApplyLabels();
            return;
        }

        connectItem.Click += (_, _) => Connect();
        disconnectItem.Click += (_, _) => Disconnect();
        acceptRoutesItem.Click += (_, _) => ToggleAcceptRoutes();
        rootItem.DropDownItems.Add(stateItem);
        rootItem.DropDownItems.Add(selfItem);
        rootItem.DropDownItems.Add(devicesItem);
        rootItem.DropDownItems.Add(exitItem);
        rootItem.DropDownItems.Add(acceptRoutesItem);
        rootItem.DropDownItems.Add(new ToolStripSeparator());
        rootItem.DropDownItems.Add(connectItem);
        rootItem.DropDownItems.Add(disconnectItem);
        ApplyLabels();
    }

    public ToolStripMenuItem Menu => rootItem;

    public bool HasBackend => hasBackend;

    public event Action<bool>? AcceptRoutesChanged;

    public void SetAcceptRoutesState(bool on) => acceptRoutesItem.Checked = on;

    /// <summary>把「接受子网路由」写进 tailscaled 的 prefs；后端没起来时这条命令会失败，调用方负责时机。</summary>
    public void ApplyAcceptRoutes(bool on)
    {
        acceptRoutesItem.Checked = on;
        if (!hasBackend)
        {
            return;
        }

        _ = Task.Run(() => RunCli("set", on ? "--accept-routes=true" : "--accept-routes=false"));
    }

    private void ToggleAcceptRoutes()
    {
        var on = !acceptRoutesItem.Checked;
        acceptRoutesItem.Checked = on;
        if (hasBackend)
        {
            _ = Task.Run(() => RunCli("set", on ? "--accept-routes=true" : "--accept-routes=false"));
        }

        AcceptRoutesChanged?.Invoke(on);
    }

    private static string ResolveTailscaleDir()
    {
        var candidates = new List<string>();
        try
        {
            var parent = Directory.GetParent(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
            if (parent is not null)
            {
                candidates.Add(Path.Combine(parent.FullName, "Tailscale"));
            }
        }
        catch
        {
        }

        candidates.Add(Path.Combine(AppContext.BaseDirectory, "Tailscale"));
        candidates.Add(AppContext.BaseDirectory);
        foreach (var dir in candidates)
        {
            if (File.Exists(Path.Combine(dir, "tailscale.exe")))
            {
                return dir;
            }
        }

        return candidates[0];
    }

    private string Exe(string name) => Path.Combine(tailscaleDir, name);

    /// <summary>
    /// ClipHatch 就是 tailscaled 的启动宿主，不再依赖 tailscale-ipn.exe 这个 GUI 进程。
    /// 做法：把 Windows 的 unattended 模式（ForceDaemon）写进 prefs，后端没在跑时用 up 拉起来，
    /// tailscaled 之后就会自己保持 Running，退出界面也不影响隧道。
    /// </summary>
    private DateTime lastKick = DateTime.MinValue;

    public void EnsureBackend() => EnsureBackend(false);

    public void EnsureBackendNow() => EnsureBackend(true);

    private void EnsureBackend(bool force)
    {
        if (!hasBackend)
        {
            return;
        }

        if (!force && (DateTime.UtcNow - lastKick).TotalSeconds < 20)
        {
            return;
        }

        lastKick = DateTime.UtcNow;
        _ = Task.Run(() =>
        {
            // 服务被停掉时，先把它拉起来，否则 CLI 连不上本地接口。
            EnsureService();

            var status = QueryStatus();
            if (string.Equals(status.Backend, "Running", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (string.Equals(status.Backend, "NeedsLogin", StringComparison.OrdinalIgnoreCase))
            {
                // 未登录不去弹浏览器，交给面板上的「登录 Tailscale…」按钮。
                return;
            }

            RunCli("set", "--unattended=true");
            RunCli("up");
        });
    }

    private DateTime lastServiceKick = DateTime.MinValue;

    /// <summary>
    /// 退出程序时把隧道一起关掉。sc stop 在普通权限下会失败，所以走安装时注册的 SYSTEM 任务，
    /// 与启动那一侧对称：提权动作只发生在安装那一次。
    /// </summary>
    public static void RequestStopBackend()
    {
        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                Path.Combine(Environment.SystemDirectory, "schtasks.exe"),
                "/Run /TN \"ClipHatch-StopBackend\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden
            });
        }
        catch
        {
        }
    }

    private static string SystemExe(string name) => Path.Combine(Environment.SystemDirectory, name);

    private bool AreServicesRunning()
    {
        var output = RunCapture(SystemExe("sc.exe"), "query", "ClipHatchNet");
        return output.Contains("RUNNING", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 拉服务起来：先直接 sc start；没有权限（UAC 未提升）就交给安装时注册的计划任务，
    /// 它以 SYSTEM 身份跑，能绕开权限问题。
    /// </summary>
    private void EnsureService()
    {
        if (!hasBackend)
        {
            return;
        }

        if (AreServicesRunning())
        {
            return;
        }

        if ((DateTime.UtcNow - lastServiceKick).TotalSeconds < 20)
        {
            return;
        }

        lastServiceKick = DateTime.UtcNow;
        Trace("svc stopped, trying sc start");
        RunCapture(SystemExe("sc.exe"), "start", "ClipHatchNet");
        Thread.Sleep(1200);
        if (AreServicesRunning())
        {
            Trace("svc started by sc");
            return;
        }

        RunCapture(SystemExe("schtasks.exe"), "/run", "/tn", "ClipHatch-StartBackend");
        Thread.Sleep(1500);
        Trace(AreServicesRunning() ? "svc started by scheduled task" : "svc still down");
    }

    private string RunCapture(string exe, params string[] args)
    {
        try
        {
            var info = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var arg in args)
            {
                info.ArgumentList.Add(arg);
            }

            using var process = Process.Start(info);
            if (process is null)
            {
                return "";
            }

            var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
            process.WaitForExit(15000);
            return output;
        }
        catch (Exception ex)
        {
            Trace("run fail " + ex.Message);
            return "";
        }
    }

    private void RunCli(params string[] args)
    {
        try
        {
            var info = new ProcessStartInfo(Exe("tailscale.exe"))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = tailscaleDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var arg in args)
            {
                info.ArgumentList.Add(arg);
            }

            using var process = Process.Start(info);
            if (process is null)
            {
                return;
            }

            process.WaitForExit(20000);
            var output = (process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd()).Trim();
            Trace("cli " + string.Join(" ", args) + " rc=" + (process.HasExited ? process.ExitCode : -999) +
                  (output.Length > 0 ? " " + output.Replace(Environment.NewLine, " | ") : ""));
        }
        catch (Exception ex)
        {
            Trace("cli fail " + string.Join(" ", args) + " " + ex.Message);
        }
    }


    private void RunOnUi(Action action)
    {
        var anchor = Anchor;
        if (anchor is not null && anchor.IsHandleCreated)
        {
            try
            {
                anchor.BeginInvoke(action);
                return;
            }
            catch
            {
            }
        }

        action();
    }

    /// <summary>后台刷新状态；发现后端没起来就由 ClipHatch 拉起（不再启动 IPN）。</summary>
    public void Refresh()
    {
        if (!hasBackend)
        {
            return;
        }

        if (refreshing)
        {
            return;
        }

        refreshing = true;
        _ = Task.Run(() =>
        {
            if (!AreServicesRunning())
            {
                EnsureService();
            }

            var status = QueryStatus();
            if (!string.Equals(status.Backend, "Running", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(status.Backend, "NeedsLogin", StringComparison.OrdinalIgnoreCase))
            {
                EnsureBackend();
            }

            RunOnUi(() =>
            {
                snapshot = status;
                backend = status.Backend;
                selfOnline = status.Online;
                selfIps = status.Ips;
                onlinePeers = status.Peers.Count(p => p.Online);
                selfHost = status.Host;
                loginName = status.Login;
                exitNodeIp = status.ExitNode;
                refreshing = false;
                ApplyLabels();
            });
        });
    }

    private TsStatus QueryStatus()
    {
        var status = new TsStatus();
        var json = Run(Exe("tailscale.exe"), "status --json", 10);
        var start = json.IndexOf('{');
        if (start >= 0)
        {
            try
            {
                ParseJson(json[start..], status);
                if (status.Backend != "Unknown" || status.Peers.Count > 0 || !string.IsNullOrEmpty(status.Ips))
                {
                    Trace($"json ok backend={status.Backend} self={status.Ips} peers={status.Peers.Count}");
                    return status;
                }
            }
            catch (Exception ex)
            {
                Trace("json failed: " + ex.Message);
            }
        }

        var text = Run(Exe("tailscale.exe"), "status", 10);
        var fallback = ParseText(text);
        if (!string.IsNullOrEmpty(fallback.Ips))
        {
            Trace($"text ok self={fallback.Ips} peers={fallback.Peers.Count}");
            return fallback;
        }

        if (text.Contains("Logged out") || text.Contains("Log in at:") || text.Contains("not logged in"))
        {
            fallback.Backend = "NeedsLogin";
            return fallback;
        }

        if (text.Contains("stopped") || text.Contains("NoState"))
        {
            fallback.Backend = "Stopped";
            return fallback;
        }

        var ifaceIp = ReadTailscaleInterfaceIp();
        if (!string.IsNullOrEmpty(ifaceIp))
        {
            fallback.Backend = "Running";
            fallback.Online = true;
            fallback.Ips = ifaceIp;
            return fallback;
        }

        fallback.Backend = "Unknown";
        return fallback;
    }

    private static void ParseJson(string json, TsStatus status)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.TryGetProperty("BackendState", out var b) && b.ValueKind == JsonValueKind.String)
        {
            status.Backend = b.GetString() ?? "Unknown";
        }

        if (root.TryGetProperty("Self", out var self) && self.ValueKind == JsonValueKind.Object)
        {
            status.Ips = FirstIp(ExtractIPv4(self));
            status.Online = self.TryGetProperty("Online", out var on) && on.ValueKind == JsonValueKind.True;
            status.Host = self.TryGetProperty("HostName", out var hn) ? hn.GetString() ?? "" : "";
        }

        if (root.TryGetProperty("User", out var users) && users.ValueKind == JsonValueKind.Object)
        {
            foreach (var user in users.EnumerateObject())
            {
                if (user.Value.TryGetProperty("LoginName", out var ln) && ln.ValueKind == JsonValueKind.String)
                {
                    status.Login = ln.GetString() ?? "";
                    break;
                }
            }
        }

        if (root.TryGetProperty("Peer", out var peers) && peers.ValueKind == JsonValueKind.Object)
        {
            foreach (var peer in peers.EnumerateObject())
            {
                var v = peer.Value;
                var info = new TsPeer
                {
                    Host = v.TryGetProperty("HostName", out var pn) ? pn.GetString() ?? "" : "",
                    Ip = FirstIp(ExtractIPv4(v)),
                    Online = v.TryGetProperty("Online", out var po) && po.ValueKind == JsonValueKind.True,
                    ExitNodeOption = v.TryGetProperty("ExitNodeOption", out var eo) && eo.ValueKind == JsonValueKind.True,
                    Os = v.TryGetProperty("OS", out var os) ? os.GetString() ?? "" : ""
                };

                if (v.TryGetProperty("ExitNode", out var en) && en.ValueKind == JsonValueKind.True)
                {
                    status.ExitNode = info.Ip;
                }

                if (info.Host.Length > 0 || info.Ip.Length > 0)
                {
                    status.Peers.Add(info);
                }
            }
        }
    }

    private static TsStatus ParseText(string text)
    {
        var status = new TsStatus { Online = true, Backend = "Running" };
        var sawSelf = false;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("Warning:"))
            {
                continue;
            }

            var match = IpLineRegex.Match(line);
            if (!match.Success)
            {
                continue;
            }

            var parts = Regex.Split(line, @"\s{2,}");
            var host = parts.Length > 1 ? parts[1] : "";
            if (!sawSelf)
            {
                sawSelf = true;
                status.Ips = match.Value;
                status.Host = host;
                status.Online = true;
                if (parts.Length > 2)
                {
                    status.Login = parts[2];
                }

                continue;
            }

            status.Peers.Add(new TsPeer
            {
                Host = host,
                Ip = match.Value,
                Online = !line.Contains("offline")
            });
        }

        return status;
    }

    private static string FirstIp(string ips)
    {
        if (string.IsNullOrEmpty(ips))
        {
            return "";
        }

        var parts = ips.Split(" / ");
        return parts.Length > 0 ? parts[0] : ips;
    }

    private static int CountOnlinePeers(string output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return 0;
        }

        var online = 0;
        var seen = 0;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.TrimEnd('\r', ' ');
            if (line.Length == 0 || !line.StartsWith("100."))
            {
                continue;
            }

            seen++;
            if (!line.Contains("offline"))
            {
                online++;
            }
        }

        Trace($"status lines={seen} online={online}");
        return Math.Max(0, online - 1);
    }

    private static string ExtractIPv4(JsonElement self)
    {
        if (self.ValueKind != JsonValueKind.Object
            || !self.TryGetProperty("TailscaleIPs", out var arr)
            || arr.ValueKind != JsonValueKind.Array)
        {
            return "";
        }

        var list = new List<string>();
        foreach (var ip in arr.EnumerateArray())
        {
            var text = ip.GetString();
            if (!string.IsNullOrWhiteSpace(text) && !text.Contains(':'))
            {
                list.Add(text!);
            }
        }

        return string.Join(" / ", list);
    }

    private static string ReadTailscaleInterfaceIp()
    {
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                var desc = (nic.Description + " " + nic.Name).ToLowerInvariant();
                if (!desc.Contains("tailscale"))
                {
                    continue;
                }

                foreach (var addr in nic.GetIPProperties().UnicastAddresses)
                {
                    var ip = addr.Address.ToString();
                    if (addr.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
                        && ip.StartsWith("100."))
                    {
                        return ip;
                    }
                }
            }
        }
        catch
        {
        }

        return "";
    }

    private static void Trace(string message)
    {
        try
        {
            var path = Path.Combine(Path.GetTempPath(), "cliphatch-tailscale.log");
            File.AppendAllText(path, DateTime.Now.ToString("s") + " " + message + Environment.NewLine);
        }
        catch
        {
        }
    }

    private static string Run(string fileName, string arguments, int timeoutSeconds)
    {
        if (!File.Exists(fileName))
        {
            Trace("missing exe: " + fileName);
            return "";
        }

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(fileName, arguments)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        try
        {
            process.Start();
            var stdout = process.StandardOutput.ReadToEnd();
            var stderr = process.StandardError.ReadToEnd();
            process.WaitForExit(timeoutSeconds * 1000);
            if (stderr.Trim().Length > 0)
            {
                Trace("stderr: " + stderr.Trim()[..Math.Min(160, stderr.Trim().Length)]);
            }

            return stdout;
        }
        catch (Exception ex)
        {
            Trace("run failed: " + ex.Message);
            return "";
        }
    }

    private void ApplyLabels()
    {
        if (!hasBackend)
        {
            rootItem.Text = AppText.Text("menu.externalNet");
            StateChanged?.Invoke();
            return;
        }

        var stateText = backend switch
        {
            "Running" => selfOnline ? AppText.Text("net.connected") : AppText.Text("net.connecting"),
            "Starting" => AppText.Text("net.starting"),
            "NeedsLogin" => AppText.Text("net.needsLogin"),
            "NoState" => AppText.Text("net.notStarted"),
            "Stopped" => AppText.Text("net.stopped"),
            _ => backend
        };

        rootItem.Text = AppText.Format("net.rootFormat", stateText);
        stateItem.Text = string.IsNullOrEmpty(selfIps)
            ? AppText.Format("net.stateFormat", stateText)
            : AppText.Format("net.stateFormatIp", stateText, selfIps);

        var selfLine = string.IsNullOrEmpty(selfHost)
            ? AppText.Text("net.selfReading")
            : AppText.Format("net.selfFormat", selfHost);
        if (!string.IsNullOrEmpty(loginName))
        {
            selfLine += $"　{loginName}";
        }

        selfItem.Text = selfLine;
        devicesItem.Text = snapshot.Peers.Count == 0
            ? AppText.Text("net.devicesNone")
            : AppText.Format("net.devicesFormat", onlinePeers, snapshot.Peers.Count);
        exitItem.Text = string.IsNullOrEmpty(exitNodeIp)
            ? AppText.Text("net.exitNone")
            : AppText.Format("net.exitFormat", HostOf(exitNodeIp));

        RebuildDeviceList();
        RebuildExitList();

        var active = backend is "Running" or "Starting";
        connectItem.Text = AppText.Text(active ? "net.reconnect" : "net.connect");
        disconnectItem.Enabled = active;
        StateChanged?.Invoke();
    }

    private string HostOf(string ip)
    {
        foreach (var peer in snapshot.Peers)
        {
            if (peer.Ip == ip)
            {
                return peer.Host;
            }
        }

        return ip;
    }

    private void RebuildDeviceList()
    {
        var signature = string.Join("|", snapshot.Peers.Select(p => $"{p.Host}:{p.Ip}:{p.Online}"));
        if (signature == deviceSignature && devicesItem.DropDownItems.Count > 0)
        {
            return;
        }

        deviceSignature = signature;
        devicesItem.DropDownItems.Clear();
        if (snapshot.Peers.Count == 0)
        {
            devicesItem.DropDownItems.Add(new ToolStripMenuItem(AppText.Text("net.noOtherDevices")) { Enabled = false });
            return;
        }

        var online = snapshot.Peers.Where(p => p.Online).OrderBy(p => p.Host).ToList();
        var offline = snapshot.Peers.Count(p => !p.Online);
        if (online.Count == 0)
        {
            devicesItem.DropDownItems.Add(new ToolStripMenuItem(AppText.Text("net.noneOnline")) { Enabled = false });
        }

        foreach (var peer in online)
        {
            devicesItem.DropDownItems.Add(new ToolStripMenuItem(AppText.Format("net.peerOnline", peer.Host, peer.Ip))
                {
                    Enabled = false
                });
        }

        if (offline > 0)
        {
            devicesItem.DropDownItems.Add(new ToolStripMenuItem(AppText.Format("net.offlineCount", offline))
                {
                    Enabled = false
                });
        }
    }

    private void RebuildExitList()
    {
        var signature = exitNodeIp + "|" + string.Join("|", snapshot.Peers.Where(p => p.ExitNodeOption).Select(p => p.Ip));
        if (signature == exitSignature && exitItem.DropDownItems.Count > 0)
        {
            return;
        }

        exitSignature = signature;
        exitItem.DropDownItems.Clear();

        var none = new ToolStripMenuItem(AppText.Text("net.exitNoUse"))
        {
            Checked = string.IsNullOrEmpty(exitNodeIp)
        };
        none.Click += (_, _) => SetExitNode("");
        exitItem.DropDownItems.Add(none);

        foreach (var peer in snapshot.Peers.Where(p => p.ExitNodeOption))
        {
            var ip = peer.Ip;
            var item = new ToolStripMenuItem($"{peer.Host}　{ip}") { Checked = exitNodeIp == ip };
            item.Click += (_, _) => SetExitNode(ip);
            exitItem.DropDownItems.Add(item);
        }
    }

    private void Connect()
    {
        if (!hasBackend)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            RunCli("set", "--unattended=true");
            var info = new ProcessStartInfo(Exe("tailscale.exe"), "up")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = tailscaleDir
            };

            try
            {
                using var process = Process.Start(info);
                if (process is null)
                {
                    return;
                }

                var buffer = "";
                var deadline = DateTime.UtcNow.AddSeconds(20);
                while (DateTime.UtcNow < deadline && !process.HasExited)
                {
                    var line = process.StandardError.ReadLine();
                    if (line is not null)
                    {
                        buffer += line + "\n";
                    }

                    var match = LoginUrlRegex.Match(buffer);
                    if (match.Success)
                    {
                        OpenUrl(match.Value);
                        return;
                    }
                }

                var tailMatch = LoginUrlRegex.Match(buffer + process.StandardOutput.ReadToEnd());
                if (tailMatch.Success)
                {
                    OpenUrl(tailMatch.Value);
                    return;
                }

                Refresh();
            }
            catch (Exception ex)
            {
                Trace("up failed: " + ex.Message);
                try
                {
                    Process.Start(new ProcessStartInfo(Exe("tailscale.exe"), "up")
                    {
                        UseShellExecute = true,
                        Verb = "runas",
                        WorkingDirectory = tailscaleDir,
                        WindowStyle = ProcessWindowStyle.Normal
                    });
                }
                catch
                {
                }
            }
        });
    }

    private void Disconnect()
    {
        if (!hasBackend)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            Run(Exe("tailscale.exe"), "down", 10);
            Refresh();
        });
    }

    /// <summary>切换出口节点；传空字符串表示不使用。</summary>
    private void SetExitNode(string ip)
    {
        _ = Task.Run(() =>
        {
            var argument = string.IsNullOrEmpty(ip) ? "set --exit-node=" : $"set --exit-node={ip}";
            Run(Exe("tailscale.exe"), argument, 20);
            Refresh();
        });
    }

    private static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
        }
    }
}