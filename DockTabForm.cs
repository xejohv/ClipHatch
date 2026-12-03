using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows.Forms;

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
    private Point pressCursor;
    private int pressTop;

    /// <summary>点击（非拖动）时触发。</summary>
    public event Action? Toggle;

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

        var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1024, 768);
        expandedLeft = area.Right - tabWidth - Dpi.Px(scale, 2);
        collapsedLeft = area.Right - sliverWidth;
        Left = collapsedLeft;
        Top = Math.Max(area.Top + Dpi.Px(scale, 8), LoadSavedTop(area));
        ApplyRegion();
        glideTimer.Tick += (_, _) => StepGlide();
        hoverWatch.Tick += (_, _) => VerifyHover();
        hoverWatch.Start();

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
        if (!IsHandleCreated || !Visible)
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
        var area = Screen.FromControl(this).WorkingArea;
        expandedLeft = area.Right - tabWidth - Dpi.Px(scale, 2);
        collapsedLeft = area.Right - sliverWidth;
        Left = hovered ? expandedLeft : collapsedLeft;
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
        if (!pressed)
        {
            return;
        }
        pressed = false;
        if (moved)
        {
            SaveTop();
        }
        else
        {
            Toggle?.Invoke();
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
        var area = Screen.FromControl(this).WorkingArea;
        expandedLeft = area.Right - tabWidth - Dpi.Px(scale, 2);
        collapsedLeft = area.Right - sliverWidth;
        Left = hovered ? expandedLeft : collapsedLeft;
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

        // 折叠态只露一条边：给它一道细亮线，让人知道这儿能拉出来。
        if (Left >= collapsedLeft - 1)
        {
            using var sliverAccent = new SolidBrush(Color.FromArgb(96, 210, 190));
            // 折叠时露出的是窗口最左边那一列，亮线必须画在 0 处；画在最右侧会被屏幕裁掉。
            g.FillRectangle(sliverAccent, 0, Dpi.Px(scale, 14), Dpi.Px(scale, 2),
                Height - Dpi.Px(scale, 28));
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
