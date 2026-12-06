using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal static class Program
{
    [STAThread]
    static void Main()
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
    }
}

public sealed class MainForm : Form
{
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint vk);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    private const uint MOUSE_DOWN = 0x0002, MOUSE_UP = 0x0004;
    private const int WM_HOTKEY = 0x0312, HOTKEY_F8 = 1, HOTKEY_F9 = 2;
    private const uint VK_F8 = 0x77, VK_F9 = 0x78;

    private readonly PictureBox preview = new()
    {
        Width = 340, Height = 205, SizeMode = PictureBoxSizeMode.Zoom,
        BorderStyle = BorderStyle.FixedSingle, BackColor = Color.White,
        Margin = new Padding(3, 5, 3, 8)
    };
    private readonly Label fileLabel = new()
    {
        AutoSize = true, Text = "尚未选择图片",
        MaximumSize = new Size(420, 0)
    };
    private readonly Label status = new()
    {
        AutoSize = true, Text = "状态：等待操作",
        MaximumSize = new Size(440, 0), Margin = new Padding(3, 8, 3, 12)
    };
    private readonly TrackBar detail = new()
    {
        Minimum = 20, Maximum = 95, Value = 55,
        TickFrequency = 15, Width = 240
    };
    private readonly ComboBox speed = new()
    {
        DropDownStyle = ComboBoxStyle.DropDownList, Width = 110
    };
    private readonly System.Windows.Forms.Timer captureTimer = new() { Interval = 3500 };
    private readonly ManualResetEventSlim pauseGate = new(true);

    private Bitmap? source;
    private List<List<Point>> strokes = new();
    private Point? topLeft, bottomRight;
    private bool captureTop, paused, hotkeysRegistered;
    private CancellationTokenSource? cts;

    public MainForm()
    {
        Text = "Draw & Guess 自动绘画器";
        StartPosition = FormStartPosition.CenterScreen;
        Width = 570;
        Height = 650;
        MinimumSize = new Size(430, 420);
        AutoScaleMode = AutoScaleMode.Font;

        // Panel 自带纵向滚动条；内容超出窗口时可以滚动到底部。
        var scrollPanel = new Panel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true,
            Padding = new Padding(12)
        };
        Controls.Add(scrollPanel);

        var content = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Location = new Point(0, 0),
            Margin = Padding.Empty,
            Padding = new Padding(2)
        };
        scrollPanel.Controls.Add(content);

        content.Controls.Add(new Label
        {
            Text = "Draw & Guess 自动绘画器",
            Font = new Font("Microsoft YaHei UI", 15, FontStyle.Bold),
            AutoSize = true,
            Margin = new Padding(3, 3, 3, 5)
        });
        content.Controls.Add(new Label
        {
            Text = "上传图片 → 提取轮廓 → 校准画布 → 模拟鼠标绘画",
            AutoSize = true,
            Margin = new Padding(3, 0, 3, 8)
        });

        var row1 = NewRow();
        var openButton = new Button { Text = "选择图片", AutoSize = true };
        openButton.Click += (_, _) => LoadImage();
        row1.Controls.Add(openButton);
        row1.Controls.Add(fileLabel);
        content.Controls.Add(row1);

        content.Controls.Add(preview);

        var row2 = NewRow();
        row2.Controls.Add(new Label { Text = "细节程度：", AutoSize = true, Padding = new Padding(0, 8, 0, 0) });
        row2.Controls.Add(detail);
        detail.ValueChanged += (_, _) => Generate();
        content.Controls.Add(row2);

        var row3 = NewRow();
        row3.Controls.Add(new Label { Text = "速度：", AutoSize = true, Padding = new Padding(0, 7, 0, 0) });
        speed.Items.AddRange(new object[] { "慢速", "正常", "快速" });
        speed.SelectedIndex = 1;
        row3.Controls.Add(speed);
        content.Controls.Add(row3);

        var row4 = NewRow();
        var captureTopButton = new Button { Text = "记录画布左上角", AutoSize = true };
        var captureBottomButton = new Button { Text = "记录画布右下角", AutoSize = true };
        captureTopButton.Click += (_, _) => BeginCapture(true);
        captureBottomButton.Click += (_, _) => BeginCapture(false);
        row4.Controls.Add(captureTopButton);
        row4.Controls.Add(captureBottomButton);
        content.Controls.Add(row4);

        var row5 = NewRow();
        var startButton = new Button { Text = "开始绘制", AutoSize = true };
        var stopButton = new Button { Text = "停止", AutoSize = true };
        startButton.Click += async (_, _) => await StartDrawing();
        stopButton.Click += (_, _) => StopDrawing();
        row5.Controls.Add(startButton);
        row5.Controls.Add(stopButton);
        content.Controls.Add(row5);

        content.Controls.Add(new Label
        {
            Text = "校准时只框选白色画纸，不要包含左侧工具栏。",
            AutoSize = true, Margin = new Padding(3, 8, 3, 3)
        });
        content.Controls.Add(new Label
        {
            Text = "开始后有 4 秒切回游戏。绘画期间：F8 暂停/继续，F9 紧急停止。",
            AutoSize = true, MaximumSize = new Size(440, 0),
            Margin = new Padding(3)
        });
        content.Controls.Add(status);

        captureTimer.Tick += (_, _) => FinishCapture();
        Shown += (_, _) => RegisterHotkeys();
        FormClosed += (_, _) =>
        {
            captureTimer.Stop();
            StopDrawing();
            UnregisterHotkeys();
            source?.Dispose();
            preview.Image?.Dispose();
            pauseGate.Dispose();
        };
    }

    private static FlowLayoutPanel NewRow() => new()
    {
        AutoSize = true,
        WrapContents = true,
        FlowDirection = FlowDirection.LeftToRight,
        Margin = new Padding(0, 3, 0, 3),
        MaximumSize = new Size(440, 0)
    };

    private void RegisterHotkeys()
    {
        bool f8 = RegisterHotKey(Handle, HOTKEY_F8, 0, VK_F8);
        bool f9 = RegisterHotKey(Handle, HOTKEY_F9, 0, VK_F9);
        hotkeysRegistered = f8 || f9;
        if (!f8 || !f9)
            status.Text = "状态：F8/F9 注册不完整，可能被其他软件占用。";
    }

    private void UnregisterHotkeys()
    {
        if (!IsHandleCreated) return;
        UnregisterHotKey(Handle, HOTKEY_F8);
        UnregisterHotKey(Handle, HOTKEY_F9);
        hotkeysRegistered = false;
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_HOTKEY)
        {
            int id = m.WParam.ToInt32();
            if (id == HOTKEY_F8 && cts != null)
            {
                paused = !paused;
                if (paused) pauseGate.Reset();
                else pauseGate.Set();
                status.Text = paused ? "状态：已暂停（按 F8 继续）" : "状态：继续绘制";
            }
            else if (id == HOTKEY_F9)
            {
                StopDrawing();
            }
        }
        base.WndProc(ref m);
    }

    private void LoadImage()
    {
        using var dlg = new OpenFileDialog { Filter = "图片|*.png;*.jpg;*.jpeg;*.bmp" };
        if (dlg.ShowDialog() != DialogResult.OK) return;

        source?.Dispose();
        using (var temp = new Bitmap(dlg.FileName))
            source = new Bitmap(temp);

        preview.Image?.Dispose();
        preview.Image = new Bitmap(source);
        fileLabel.Text = Path.GetFileName(dlg.FileName);
        Generate();
    }

    private void Generate()
    {
        if (source == null) return;
        strokes.Clear();

        double factor = Math.Min(1.0, 900.0 / Math.Max(source.Width, source.Height));
        int w = Math.Max(3, (int)(source.Width * factor));
        int h = Math.Max(3, (int)(source.Height * factor));
        using var bmp = new Bitmap(source, new Size(w, h));
        byte[] gray = new byte[w * h];

        var rect = new Rectangle(0, 0, w, h);
        var data = bmp.LockBits(rect, System.Drawing.Imaging.ImageLockMode.ReadOnly,
            System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            int stride = data.Stride;
            byte[] pixels = new byte[stride * h];
            Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int p = y * stride + x * 4;
                gray[y * w + x] = (byte)(0.299 * pixels[p + 2] + 0.587 * pixels[p + 1] + 0.114 * pixels[p]);
            }
        }
        finally { bmp.UnlockBits(data); }

        bool[] edge = new bool[w * h];
        int threshold = 230 - detail.Value * 2;
        for (int y = 1; y < h - 1; y++)
        for (int x = 1; x < w - 1; x++)
        {
            int i = y * w + x;
            int gx = -gray[i - w - 1] + gray[i - w + 1] - 2 * gray[i - 1] + 2 * gray[i + 1] - gray[i + w - 1] + gray[i + w + 1];
            int gy = -gray[i - w - 1] - 2 * gray[i - w] - gray[i - w + 1] + gray[i + w - 1] + 2 * gray[i + w] + gray[i + w + 1];
            edge[i] = gx * gx + gy * gy > threshold * threshold;
        }

        // 当前版本仍以水平边缘段绘制；后续可继续升级为连续轮廓追踪。
        for (int y = 1; y < h - 1; y++)
        {
            int x = 1;
            while (x < w - 1)
            {
                while (x < w - 1 && !edge[y * w + x]) x++;
                int begin = x;
                while (x < w - 1 && edge[y * w + x]) x++;
                if (x - begin >= 2)
                    strokes.Add(new List<Point> { new(begin, y), new(x - 1, y) });
            }
        }

        status.Text = $"状态：提取到 {strokes.Count} 段线条";
    }

    private void BeginCapture(bool top)
    {
        if (cts != null)
        {
            MessageBox.Show("请先停止当前绘画，再校准画布。");
            return;
        }
        captureTop = top;
        status.Text = "请切换到游戏，把鼠标放到画布" + (top ? "左上角" : "右下角") + "，3.5 秒后记录。";
        WindowState = FormWindowState.Minimized;
        captureTimer.Start();
    }

    private void FinishCapture()
    {
        captureTimer.Stop();
        GetCursorPos(out POINT p);
        if (captureTop) topLeft = new Point(p.X, p.Y);
        else bottomRight = new Point(p.X, p.Y);
        WindowState = FormWindowState.Normal;
        Activate();
        status.Text = $"已记录 {(captureTop ? "左上角" : "右下角")}：{p.X},{p.Y}";
    }

    private async Task StartDrawing()
    {
        if (cts != null) return;
        if (source == null || strokes.Count == 0)
        {
            MessageBox.Show("请先选择图片。");
            return;
        }
        if (topLeft == null || bottomRight == null ||
            bottomRight.Value.X <= topLeft.Value.X || bottomRight.Value.Y <= topLeft.Value.Y)
        {
            MessageBox.Show("请先正确校准画布。");
            return;
        }

        // 先复制数据，后台绘画不直接读取界面控件。
        var paths = strokes.Select(s => s.ToArray()).ToArray();
        var tl = topLeft.Value;
        var br = bottomRight.Value;
        int imageWidth = source.Width, imageHeight = source.Height;
        int cw = br.X - tl.X - 20, ch = br.Y - tl.Y - 20;
        double scale = Math.Min(cw / (double)imageWidth, ch / (double)imageHeight);
        double ox = tl.X + 10 + (cw - imageWidth * scale) / 2;
        double oy = tl.Y + 10 + (ch - imageHeight * scale) / 2;
        int delay = speed.SelectedIndex switch { 0 => 12, 2 => 2, _ => 5 };

        cts = new CancellationTokenSource();
        CancellationToken token = cts.Token;
        paused = false;
        pauseGate.Set();
        Hide();

        try
        {
            await Task.Run(async () =>
            {
                await Task.Delay(4000, token);
                foreach (var path in paths)
                {
                    token.ThrowIfCancellationRequested();
                    pauseGate.Wait(token);
                    for (int i = 0; i < path.Length; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        pauseGate.Wait(token);
                        int x = (int)(ox + path[i].X * scale);
                        int y = (int)(oy + path[i].Y * scale);
                        SetCursorPos(x, y);
                        if (i == 0) mouse_event(MOUSE_DOWN, 0, 0, 0, UIntPtr.Zero);
                        await Task.Delay(delay, token);
                    }
                    mouse_event(MOUSE_UP, 0, 0, 0, UIntPtr.Zero);
                }
            }, token);
            status.Text = "状态：绘制完成";
        }
        catch (OperationCanceledException)
        {
            status.Text = "状态：已停止";
        }
        catch (Exception ex)
        {
            status.Text = "状态：绘画出错：" + ex.Message;
        }
        finally
        {
            mouse_event(MOUSE_UP, 0, 0, 0, UIntPtr.Zero);
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
            cts?.Dispose();
            cts = null;
            paused = false;
            pauseGate.Set();
        }
    }

    private void StopDrawing()
    {
        try { cts?.Cancel(); }
        catch (ObjectDisposedException) { }
        pauseGate.Set();
        mouse_event(MOUSE_UP, 0, 0, 0, UIntPtr.Zero);
    }
}
