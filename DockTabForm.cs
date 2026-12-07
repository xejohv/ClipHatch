using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows.Forms;
using Microsoft.Win32;

namespace TailClip;

/// <summary>
/// 屏幕右边缘的小悬浮条：常驻、不进任务栏、不进 Alt+Tab，点一下开/关面板，按住可上下拖动。
/// </summary>
internal sealed class DockTabForm : Form
{
    private const int TabWidth = 46;
    private const int TabHeight = 46;
    private static readonly Color TabBack = Color.FromArgb(13, 27, 42);
    private static readonly Color TabBackDeep = Color.FromArgb(7, 16, 27);
    private static readonly Color TabHover = Color.FromArgb(24, 50, 78);
    private static readonly Color TabHoverDeep = Color.FromArgb(14, 34, 56);
    private static readonly Color TabBorder = Color.FromArgb(52, 82, 116);
    private static readonly Color TabBorderHover = Color.FromArgb(84, 140, 196);

    private readonly PictureBox glyph = new()
    {
        Size = new Size(30, 30),
        Location = new Point(8, 8),
        SizeMode = PictureBoxSizeMode.StretchImage,
        BackColor = Color.Transparent
    };

    private bool hovered;
    private bool panelOpen;
    // 折叠态只露 SliverWidth 像素的一条边，鼠标扫到就整块平移滑出来，离开再缩回去。
    private int expandedLeft;
    private int collapsedLeft;
    private readonly System.Windows.Forms.Timer glideTimer = new() { Interval = 15 };
    // 滑出后窗口会离开指针原来的位置，MouseLeave 不一定来；用低频巡检兜住，
    // 否则会一直停在展开状态。
    private readonly System.Windows.Forms.Timer hoverWatch = new() { Interval = 100 };
    private const int SliverWidth = 5;
    // 设计尺寸（96 DPI）与运行尺寸：高 DPI 下 ClientSize、图标、折叠宽度都要按比例放大，
    // 否则 PerMonitorV2 声明之后窗口仍然是 46 像素，图标却按 1.25 倍字体放大，显得挤。
    private float scale = 1f;
    private int tabWidth = TabWidth;
    private int tabHeight = TabHeight;
    private int sliverWidth = SliverWidth;
    private const int GlideMs = 220;
    private long glideStartedAt;
    private int glideFromX;
    private int glideToX;
    private bool glideReturning;
    private Color statusColor = Color.FromArgb(200, 145, 20);
    private bool pressed;
    private bool moved;
    // 菜单弹着的时候不能按指针位置判定“离开”，否则一弹菜单悬浮条就缩回去。
    private bool menuOpen;
    private Point pressCursor;
    private int pressTop;

    /// <summary>点击（非拖动）时触发。</summary>
    /// 左键单击：领取。没有待领取时上层直接忽略，悬浮条自己不做第二件事。
    public event Action? Claim;
    /// 文件或文件夹被拖到这条边上：交上层弹设备列表，选定后投送。
    public event Action<string[]>? Dropped;

    public enum Signal
    {
        /// 没有待领取，也不在传：灯固定亮度。
        Silent,
        /// 有待领取：呼吸。
        Pending,
        /// 正在落盘：亮区从下往上长，并急促快闪。
        Landing
    }

    private Signal signal = Signal.Silent;
    private float progress;
    private double phase;
    private int flashLeft;
    private readonly System.Windows.Forms.Timer signalTimer = new() { Interval = 30 };

    /// <summary>右键时触发，参数是屏幕坐标；由外面决定弹什么菜单。</summary>
    public event Action<Point>? ContextMenuRequested;

    public DockTabForm()
    {
        Text = "TailClip 悬浮条";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        _ = Handle; // 先建句柄，DeviceDpi 才是这台显示器真实的 DPI
        scale = Dpi.Factor(this);
        tabWidth = Dpi.Px(scale, TabWidth);
        tabHeight = Dpi.Px(scale, TabHeight);
        sliverWidth = Dpi.Px(scale, SliverWidth);
        ClientSize = new Size(tabWidth, tabHeight);
        BackColor = TabBack;
        DoubleBuffered = true;
        Cursor = Cursors.Hand;

        glyph.Size = new Size(Dpi.Px(scale, 30), Dpi.Px(scale, 30));
        glyph.Location = new Point(Dpi.Px(scale, 8), Dpi.Px(scale, 8));
        glyph.Image = LoadGlyph();
        Controls.Add(glyph);

        // 拖入即落点：FileDrop 认文件和文件夹，能不能传由上层判断。
        AllowDrop = true;
        DragEnter += (_, e) => BeginDrop(e);
        DragOver += (_, e) => BeginDrop(e);
        DragLeave += (_, _) => VerifyHover();
        DragDrop += (_, e) =>
        {
            if (e.Data?.GetData(DataFormats.FileDrop) is string[] paths && paths.Length > 0)
            {
                Dropped?.Invoke(paths);
            }
        };

        var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1024, 768);
        Top = Math.Max(area.Top + Dpi.Px(scale, 8), LoadSavedTop(area));
        ApplyGeometry(false);
        ApplyRegion();
        glideTimer.Tick += (_, _) => StepGlide();
        signalTimer.Tick += (_, _) => StepSignal();
        hoverWatch.Tick += (_, _) => VerifyHover();
        hoverWatch.Start();

        // 改分辨率 / 改缩放 / 拔插显示器：屏幕右缘变了，贴边坐标得跟着重算。
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        FormClosed += (_, _) =>
        {
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            glideTimer.Stop();
            hoverWatch.Stop();
            signalTimer.Stop();
        };

        foreach (Control control in new Control[] { this, glyph })
        {
            control.MouseEnter += (_, _) => SetHover(true);
            // 不接 MouseLeave：窗口自己往左滑时会从指针底下溜走，触发假的离开事件，
            // 展开动画刚走两帧就被打断。收缩统一交给 VerifyHover 按指针实际位置判。
            control.MouseDown += OnDown;
            control.MouseMove += OnMove;
            control.MouseUp += OnUp;
        }
    }

    private Image LoadGlyph()
    {
        try
        {
            var assembly = Assembly.GetExecutingAssembly();
            using var stream = assembly.GetManifestResourceStream("TailClip.Assets.dock.ico");
            if (stream is not null)
            {
                using var icon = new Icon(stream, 64, 64);
                return icon.ToBitmap();
            }
        }
        catch
        {
            // 图标加载失败不致命：悬浮条仍可点。
        }
        return new Bitmap(Dpi.Px(scale, 28), Dpi.Px(scale, 28));
    }

    public void SetStatus(bool? online)
    {
        statusColor = online switch
        {
            true => Color.FromArgb(52, 199, 123),
            false => Color.FromArgb(214, 84, 70),
            null => Color.FromArgb(222, 168, 50)
        };
        Invalidate();
    }

    /// 灯的状态：待领取呼吸、落盘快闪带进度；只有这两种情况才开动画定时器，静止时不占 CPU。
    public void SetSignal(Signal value, float percent = 0f)
    {
        var next = value == Signal.Landing ? Math.Clamp(percent, 0f, 1f) : 0f;
        if (signal == value && Math.Abs(progress - next) < 0.004f)
        {
            return;
        }
        signal = value;
        progress = next;
        PumpSignal();
        Invalidate();
    }

    /// 落地失败：红闪三下再回静默，具体原因由上层弹一次气泡说明。
    public void FlashFailure()
    {
        flashLeft = 6;
        PumpSignal();
        Invalidate();
    }

    private void PumpSignal()
    {
        var run = signal != Signal.Silent || flashLeft > 0;
        if (run && !signalTimer.Enabled)
        {
            signalTimer.Start();
        }
        else if (!run && signalTimer.Enabled)
        {
            signalTimer.Stop();
            phase = 0;
        }
    }

    private void StepSignal()
    {
        phase += 0.035;
        if (flashLeft > 0)
        {
            flashLeft--;
            if (flashLeft == 0)
            {
                PumpSignal();
            }
        }
        Invalidate();
    }

    private void BeginDrop(DragEventArgs e)
    {
        if (e.Data?.GetDataPresent(DataFormats.FileDrop) == true)
        {
            // 拖着东西靠近右缘就先把边滑出来，否则 5px 的落点根本瞄不准。
            SetHover(true);
            e.Effect = DragDropEffects.Copy;
        }
        else
        {
            e.Effect = DragDropEffects.None;
        }
    }

    public void SetPanelOpen(bool open)
    {
        panelOpen = open;
        Invalidate();
    }

    private void SetHover(bool hover)
    {
        if (hovered == hover)
        {
            return;
        }
        hovered = hover;
        GlideTo(hover ? expandedLeft : collapsedLeft, expanding: hover);
        Invalidate();
    }

    private void VerifyHover()
    {
        if (!IsHandleCreated || !Visible || menuOpen)
        {
            return;
        }
        SyncDpi();
        var pointer = Cursor.Position;
        if (!hovered)
        {
            // 折叠时窗口只有 5px，指针擦边而过未必触发 MouseEnter，这里放宽几像素。
            var strip = new Rectangle(collapsedLeft - Dpi.Px(scale, 6), Top,
                sliverWidth + Dpi.Px(scale, 8), Height);
            if (strip.Contains(pointer))
            {
                SetHover(true);
            }
            return;
        }
        var keep = Bounds;
        keep.Inflate(Dpi.Px(scale, 6), Dpi.Px(scale, 6));
        if (!keep.Contains(pointer))
        {
            SetHover(false);
        }
    }

    /// <summary>菜单弹着的时候钉在展开态；收起来再按指针位置决定收不收。</summary>
    public void SetMenuOpen(bool open)
    {
        menuOpen = open;
        if (open)
        {
            SetHover(true);
            return;
        }
        VerifyHover();
    }

    /// <summary>
    /// 按当前所在显示器重算贴边坐标。改分辨率之后屏幕右缘挪了位置，而 expandedLeft /
    /// collapsedLeft 还停在旧边缘上，窗口就会卡在半空中，这就是"调完分辨率贴不住边"的来源。
    /// </summary>
    private void ApplyGeometry(bool clampTop)
    {
        var area = CurrentWorkingArea();
        expandedLeft = area.Right - tabWidth - Dpi.Px(scale, 2);
        collapsedLeft = area.Right - sliverWidth;
        if (clampTop)
        {
            var minTop = area.Top + Dpi.Px(scale, 8);
            var maxTop = area.Bottom - tabHeight - Dpi.Px(scale, 8);
            Top = maxTop >= minTop ? Math.Clamp(Top, minTop, maxTop) : minTop;
        }
        Left = hovered ? expandedLeft : collapsedLeft;
    }

    /// <summary>取窗口现在主要压在哪块屏上；一块都不沾（分辨率改小后落到屏外）就回主屏。</summary>
    private Rectangle CurrentWorkingArea()
    {
        var bounds = Bounds;
        var picked = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1024, 768);
        var bestArea = 0;
        foreach (var screen in Screen.AllScreens)
        {
            var overlap = Rectangle.Intersect(screen.Bounds, bounds);
            var size = overlap.Width * overlap.Height;
            if (size > bestArea)
            {
                bestArea = size;
                picked = screen.WorkingArea;
            }
        }
        return picked;
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        if (!IsHandleCreated || IsDisposed)
        {
            return;
        }
        // 事件可能来自系统线程，几何操作必须回到 UI 线程。
        BeginInvoke(() =>
        {
            ApplyGeometry(true);
            Invalidate();
        });
    }

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        // WM_DISPLAYCHANGE：有些改分辨率的方式不发 SystemEvents，兜一层。
        if (m.Msg == 0x007E && IsHandleCreated && Visible)
        {
            ApplyGeometry(true);
            Invalidate();
        }
    }

    /// <summary>屏幕 DPI 变了（换屏、改缩放）就按新比例重排；平时什么都不做。</summary>
    private void SyncDpi()
    {
        var factor = Dpi.Factor(this);
        if (Math.Abs(factor - scale) < 0.01f)
        {
            return;
        }
        scale = factor;
        tabWidth = Dpi.Px(scale, TabWidth);
        tabHeight = Dpi.Px(scale, TabHeight);
        sliverWidth = Dpi.Px(scale, SliverWidth);
        ClientSize = new Size(tabWidth, tabHeight);
        glyph.Size = new Size(Dpi.Px(scale, 30), Dpi.Px(scale, 30));
        glyph.Location = new Point(Dpi.Px(scale, 8), Dpi.Px(scale, 8));
        ApplyGeometry(true);
        ApplyRegion();
        Invalidate();
    }

    private void GlideTo(int x, bool expanding)
    {
        glideFromX = Left;
        glideToX = x;
        glideReturning = expanding;
        if (glideFromX == glideToX)
        {
            return;
        }
        glideStartedAt = Environment.TickCount64;
        glideTimer.Stop();
        glideTimer.Start();
    }

    private void StepGlide()
    {
        var t = (Environment.TickCount64 - glideStartedAt) / (double)GlideMs;
        if (t >= 1)
        {
            glideTimer.Stop();
            Left = glideToX;
            // 折叠态在最左边画的那道亮线是画在客户区里的，滑出后不重绘就会跟着露出来。
            Invalidate();
            return;
        }
        // 滑出来时略微冲过目标几像素再吸住；缩回去一路缓出。
        var eased = glideReturning ? EaseOutBack(t) : EaseOutCubic(t);
        Left = glideFromX + (int)Math.Round((glideToX - glideFromX) * eased);
    }

    private static double EaseOutCubic(double t) => 1 - Math.Pow(1 - t, 3);

    private static double EaseOutBack(double t)
    {
        const double c1 = 2.2;
        var p = t - 1;
        return 1 + (c1 + 1) * p * p * p + c1 * p * p;
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        // 面板关掉、悬浮条重新出现时一律回到折叠态，别把上次展开的位置带出来。
        if (Visible)
        {
            hovered = false;
            glideTimer.Stop();
            Left = collapsedLeft;
            Invalidate();
        }
    }

    private void OnDown(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left)
        {
            return;
        }
        pressed = true;
        moved = false;
        pressCursor = Cursor.Position;
        pressTop = Top;
    }

    private void OnMove(object? sender, MouseEventArgs e)
    {
        if (!pressed)
        {
            return;
        }
        var delta = Cursor.Position.Y - pressCursor.Y;
        if (Math.Abs(delta) > Dpi.Px(scale, 3))
        {
            moved = true;
        }
        var area = Screen.FromPoint(Cursor.Position).WorkingArea;
        var target = Math.Clamp(pressTop + delta, area.Top + Dpi.Px(scale, 8),
            area.Bottom - Height - Dpi.Px(scale, 8));
        Top = target;
    }

    private void OnUp(object? sender, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Right)
        {
            // 右键先摆成展开态：折叠时只有 5px，菜单贴着一条边弹出来会很奇怪。
            SetHover(true);
            ContextMenuRequested?.Invoke(Cursor.Position);
            return;
        }
        if (!pressed)
        {
            return;
        }
        pressed = false;
        if (moved)
        {
            SaveTop();
        }
        else if (signal != Signal.Landing)
        {
            // 落盘期间单击直接忽略：还没落地，领了也没东西可粘。
            Claim?.Invoke();
        }
    }

    private static string StatePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TailClip", "dock.json");

    private int LoadSavedTop(Rectangle area)
    {
        try
        {
            if (File.Exists(StatePath))
            {
                var json = File.ReadAllText(StatePath);
                using var document = JsonDocument.Parse(json);
                if (document.RootElement.TryGetProperty("top", out var top))
                {
                    return Math.Clamp(top.GetInt32(), area.Top + Dpi.Px(scale, 8),
                        area.Bottom - tabHeight - Dpi.Px(scale, 8));
                }
            }
        }
        catch
        {
            // 配置损坏就回到默认位置。
        }
        return area.Top + (int)(area.Height * 0.18);
    }

    private void SaveTop()
    {
        try
        {
            var directory = Path.GetDirectoryName(StatePath)!;
            Directory.CreateDirectory(directory);
            File.WriteAllText(StatePath, JsonSerializer.Serialize(new { top = Top }));
        }
        catch
        {
            // 位置记不住不影响使用。
        }
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        scale = Dpi.Factor(this);
        tabWidth = Dpi.Px(scale, TabWidth);
        tabHeight = Dpi.Px(scale, TabHeight);
        sliverWidth = Dpi.Px(scale, SliverWidth);
        ClientSize = new Size(tabWidth, tabHeight);
        glyph.Size = new Size(Dpi.Px(scale, 30), Dpi.Px(scale, 30));
        glyph.Location = new Point(Dpi.Px(scale, 8), Dpi.Px(scale, 8));
        ApplyGeometry(true);
        ApplyRegion();
        Invalidate();
    }

    private void ApplyRegion()
    {
        using var path = new GraphicsPath();
        var radius = Dpi.Px(scale, 10);
        var rect = new Rectangle(0, 0, Width, Height);
        path.AddArc(rect.Left, rect.Top, radius, radius, 180, 90);
        path.AddArc(rect.Right - radius, rect.Top, radius, radius, 270, 90);
        path.AddArc(rect.Right - radius, rect.Bottom - radius, radius, radius, 0, 90);
        path.AddArc(rect.Left, rect.Bottom - radius, radius, radius, 90, 90);
        path.CloseFigure();
        Region = new Region(path);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var rect = new Rectangle(0, 0, Width - 1, Height - 1);
        using var path = new GraphicsPath();
        var radius = Dpi.Px(scale, 11);
        path.AddArc(rect.Left, rect.Top, radius, radius, 180, 90);
        path.AddArc(rect.Right - radius, rect.Top, radius, radius, 270, 90);
        path.AddArc(rect.Right - radius, rect.Bottom - radius, radius, radius, 0, 90);
        path.AddArc(rect.Left, rect.Bottom - radius, radius, radius, 90, 90);
        path.CloseFigure();

        using (var fill = new LinearGradientBrush(rect,
                   hovered ? TabHover : TabBack,
                   hovered ? TabHoverDeep : TabBackDeep,
                   LinearGradientMode.Vertical))
        {
            g.FillPath(fill, path);
        }

        // 顶部一道极淡的高光，让深色底看起来有厚度。
        var glossHeight = Dpi.Px(scale, 18);
        using (var gloss = new LinearGradientBrush(new Rectangle(0, 0, Width, glossHeight),
                   Color.FromArgb(28, 255, 255, 255), Color.FromArgb(0, 255, 255, 255),
                   LinearGradientMode.Vertical))
        {
            var clip = g.Clip;
            g.SetClip(path, CombineMode.Intersect);
            g.FillRectangle(gloss, 0, 0, Width, glossHeight);
            g.Clip = clip;
        }

        using (var pen = new Pen(hovered ? TabBorderHover : TabBorder, 1f))
        {
            g.DrawPath(pen, path);
        }

        if (panelOpen)
        {
            using var accent = new SolidBrush(Color.FromArgb(54, 210, 190));
            g.FillRectangle(accent, 0, Dpi.Px(scale, 15), Dpi.Px(scale, 3),
                Height - Dpi.Px(scale, 30));
        }

        // 灯：折叠时就是露出的那条边，滑出时仍在同一位置，两种形态下都能看见。
        // 颜色只表示连接状态，明暗与长度表示投送状态，两者不抢同一层语义。
        var barTop = Dpi.Px(scale, 14);
        var barHeight = Height - Dpi.Px(scale, 28);
        var barWidth = Dpi.Px(scale, 2);
        var barColor = Color.FromArgb(96, 210, 190);
        var alpha = 96;
        var litHeight = barHeight;
        switch (signal)
        {
            case Signal.Pending:
                // 呼吸：约两秒一个来回，最暗到三分之一，最亮到满。
                alpha = (int)(90 + 145 * (0.5 + 0.5 * Math.Sin(phase * 0.95)));
                break;
            case Signal.Landing:
                // 落盘：亮区从下往上长，同时急促快闪，像网线口在传数据。
                litHeight = Math.Max(barWidth, (int)(barHeight * progress));
                alpha = (int)(phase * 8) % 2 == 0 ? 235 : 105;
                using (var rest = new SolidBrush(Color.FromArgb(34, 96, 210, 190)))
                {
                    g.FillRectangle(rest, 0, barTop, barWidth, barHeight);
                }
                break;
        }
        if (flashLeft > 0)
        {
            barColor = flashLeft % 2 == 0 ? Color.FromArgb(214, 84, 70) : Color.FromArgb(120, 34, 18);
            alpha = 220;
            litHeight = barHeight;
        }
        using (var bar = new SolidBrush(Color.FromArgb(alpha, barColor)))
        {
            g.FillRectangle(bar, 0, barTop + (barHeight - litHeight), barWidth, litHeight);
        }

        // 右下角状态点：绿=在线 / 黄=重试 / 红=断开。
        using (var dot = new SolidBrush(statusColor))
        {
            var dotSize = Dpi.Px(scale, 7);
            g.FillEllipse(dot, Width - dotSize - Dpi.Px(scale, 8),
                Height - dotSize - Dpi.Px(scale, 8), dotSize, dotSize);
        }
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            parameters.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW：不进 Alt+Tab
            parameters.ExStyle |= 0x02000000; // WS_EX_COMPOSITED：减少重绘闪烁
            return parameters;
        }
    }
}
