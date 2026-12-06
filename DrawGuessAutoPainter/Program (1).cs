using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
    }
}

public sealed class MainForm : Form
{
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int nIndex);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public uint dx, dy, mouseData, dwFlags, time;
        public UIntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct INPUTUNION
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public INPUTUNION U;
    }

    private const uint INPUT_MOUSE = 0;
    private const uint MOUSE_MOVE = 0x0001;
    private const uint MOUSE_LEFTDOWN = 0x0002;
    private const uint MOUSE_LEFTUP = 0x0004;
    private const uint MOUSE_MOVE_NOCOALESCE = 0x2000;
    private const uint MOUSE_VIRTUALDESK = 0x4000;
    private const uint MOUSE_ABSOLUTE = 0x8000;
    private const int SM_XVIRTUALSCREEN = 76, SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78, SM_CYVIRTUALSCREEN = 79;

    private static void SendMouseEvent(uint flags, int x = 0, int y = 0)
    {
        var input = new INPUT
        {
            type = INPUT_MOUSE,
            U = new INPUTUNION
            {
                mi = new MOUSEINPUT
                {
                    dx = (uint)x,
                    dy = (uint)y,
                    dwFlags = flags,
                    dwExtraInfo = UIntPtr.Zero
                }
            }
        };
        uint sent = SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
        if (sent != 1)
            throw new InvalidOperationException("Windows 未能发送鼠标输入事件，错误代码：" + Marshal.GetLastWin32Error());
    }

    private static void MoveMouse(Point point)
    {
        int left = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int top = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int width = Math.Max(1, GetSystemMetrics(SM_CXVIRTUALSCREEN));
        int height = Math.Max(1, GetSystemMetrics(SM_CYVIRTUALSCREEN));
        uint nx = (uint)Math.Clamp((long)Math.Round((point.X - left) * 65535.0 / Math.Max(1, width - 1)), 0, 65535);
        uint ny = (uint)Math.Clamp((long)Math.Round((point.Y - top) * 65535.0 / Math.Max(1, height - 1)), 0, 65535);
        SendMouseEvent(MOUSE_MOVE | MOUSE_MOVE_NOCOALESCE | MOUSE_ABSOLUTE | MOUSE_VIRTUALDESK,
            unchecked((int)nx), unchecked((int)ny));
    }

    private static void SendMouseButton(bool down)
    {
        SendMouseEvent(down ? MOUSE_LEFTDOWN : MOUSE_LEFTUP);
    }
    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint vk);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    private const uint MOUSE_DOWN = 0x0002, MOUSE_UP = 0x0004;
    private const int WM_HOTKEY = 0x0312, HOTKEY_F8 = 1, HOTKEY_F9 = 2;
    private const uint VK_F8 = 0x77, VK_F9 = 0x78;

    private readonly PictureBox sourcePreview = new()
    {
        Width = 340, Height = 190, SizeMode = PictureBoxSizeMode.Zoom,
        BorderStyle = BorderStyle.FixedSingle, BackColor = Color.White,
        Margin = new Padding(3, 5, 3, 5)
    };
    private readonly PictureBox linePreview = new()
    {
        Width = 340, Height = 190, SizeMode = PictureBoxSizeMode.Zoom,
        BorderStyle = BorderStyle.FixedSingle, BackColor = Color.White,
        Margin = new Padding(3, 5, 3, 8)
    };
    private readonly Label fileLabel = new()
    {
        AutoSize = true, Text = "尚未选择图片", MaximumSize = new Size(420, 0)
    };
    private readonly Label status = new()
    {
        AutoSize = true, Text = "状态：等待操作", MaximumSize = new Size(440, 0),
        Margin = new Padding(3, 8, 3, 12)
    };
    private readonly TrackBar detail = new()
    {
        Minimum = 20, Maximum = 95, Value = 55, TickFrequency = 15, Width = 240
    };
    private readonly ComboBox speed = new()
    {
        DropDownStyle = ComboBoxStyle.DropDownList, Width = 110
    };
    private readonly ComboBox modelMode = new()
    {
        DropDownStyle = ComboBoxStyle.DropDownList, Width = 220
    };
    private readonly ComboBox processingMode = new()
    {
        DropDownStyle = ComboBoxStyle.DropDownList, Width = 220
    };
    private readonly System.Windows.Forms.Timer captureTimer = new() { Interval = 3500 };
    private readonly System.Windows.Forms.Timer generateTimer = new() { Interval = 450 };
    private readonly ManualResetEventSlim pauseGate = new(true);
    private readonly object sessionLock = new();

    private Bitmap? source;
    private List<List<Point>> strokes = new();
    private int strokeWidth, strokeHeight;
    private Point? topLeft, bottomRight;
    private bool captureTop, paused, hotkeysRegistered;
    private CancellationTokenSource? cts;
    private InferenceSession? modelSession;
    private string? loadedModelPath;
    private int generationVersion;

    public MainForm()
    {
        Text = "Draw & Guess 自动绘画器（本地 AI 版）";
        StartPosition = FormStartPosition.CenterScreen;
        Width = 590;
        Height = 850;
        MinimumSize = new Size(455, 520);
        AutoScaleMode = AutoScaleMode.Font;

        var scrollPanel = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(12) };
        Controls.Add(scrollPanel);
        var content = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown, WrapContents = false,
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Location = new Point(0, 0), Margin = Padding.Empty, Padding = new Padding(2)
        };
        scrollPanel.Controls.Add(content);

        content.Controls.Add(new Label
        {
            Text = "Draw & Guess 自动绘画器", Font = new Font("Microsoft YaHei UI", 15, FontStyle.Bold),
            AutoSize = true, Margin = new Padding(3, 3, 3, 5)
        });
        content.Controls.Add(new Label
        {
            Text = "三种模式提取线条 → 统一笔画路径 → 预览 → 模拟鼠标绘画",
            AutoSize = true, Margin = new Padding(3, 0, 3, 8)
        });

        var row1 = NewRow();
        var openButton = new Button { Text = "选择图片", AutoSize = true };
        openButton.Click += async (_, _) => await LoadImageAsync();
        row1.Controls.Add(openButton);
        row1.Controls.Add(fileLabel);
        content.Controls.Add(row1);

        var modelRow = NewRow();
        modelRow.Controls.Add(new Label { Text = "识别模型：", AutoSize = true, Padding = new Padding(0, 7, 0, 0) });
        modelMode.Items.AddRange(new object[] { "照片 / 真人 / 动物（U²-Net）", "动漫 / 卡通（IS-Net Anime）" });
        modelMode.SelectedIndex = 0;
        modelMode.SelectedIndexChanged += (_, _) => ScheduleGenerate();
        modelRow.Controls.Add(modelMode);
        content.Controls.Add(modelRow);

        var processingRow = NewRow();
        processingRow.Controls.Add(new Label { Text = "线条提取：", AutoSize = true, Padding = new Padding(0, 7, 0, 0) });
        processingMode.Items.AddRange(new object[] { "描边模式（照片 / 真人 / 动物）", "单线模式（线稿 / 图标）", "智能融合（推荐：动漫 / 插画）" });
        processingMode.SelectedIndex = 0;
        processingMode.SelectedIndexChanged += (_, _) =>
        {
            modelMode.Enabled = processingMode.SelectedIndex != 1;
            ScheduleGenerate();
        };
        processingRow.Controls.Add(processingMode);
        content.Controls.Add(processingRow);

        content.Controls.Add(new Label { Text = "原图预览：", AutoSize = true, Margin = new Padding(3, 6, 3, 0) });
        content.Controls.Add(sourcePreview);
        content.Controls.Add(new Label { Text = "预期绘画效果（与实际绘制使用同一套路径）：", AutoSize = true, Margin = new Padding(3, 4, 3, 0) });
        content.Controls.Add(linePreview);

        var row2 = NewRow();
        row2.Controls.Add(new Label { Text = "细节程度：", AutoSize = true, Padding = new Padding(0, 8, 0, 0) });
        row2.Controls.Add(detail);
        detail.ValueChanged += (_, _) => ScheduleGenerate();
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
            Text = "开始后有 4 秒切回游戏。绘画期间：F8 暂停/继续，F9 紧急停止。模型在本机运行，不需要联网。",
            AutoSize = true, MaximumSize = new Size(450, 0), Margin = new Padding(3)
        });
        content.Controls.Add(status);

        captureTimer.Tick += (_, _) => FinishCapture();
        generateTimer.Tick += async (_, _) => { generateTimer.Stop(); await GenerateAsync(); };
        Shown += (_, _) => RegisterHotkeys();
        FormClosed += (_, _) =>
        {
            captureTimer.Stop();
            generateTimer.Stop();
            StopDrawing();
            UnregisterHotkeys();
            source?.Dispose();
            sourcePreview.Image?.Dispose();
            linePreview.Image?.Dispose();
            lock (sessionLock) { modelSession?.Dispose(); modelSession = null; }
            pauseGate.Dispose();
        };
    }

    private static FlowLayoutPanel NewRow() => new()
    {
        AutoSize = true, WrapContents = true, FlowDirection = FlowDirection.LeftToRight,
        Margin = new Padding(0, 3, 0, 3), MaximumSize = new Size(455, 0)
    };

    private void RegisterHotkeys()
    {
        bool f8 = RegisterHotKey(Handle, HOTKEY_F8, 0, VK_F8);
        bool f9 = RegisterHotKey(Handle, HOTKEY_F9, 0, VK_F9);
        hotkeysRegistered = f8 || f9;
        if (!f8 || !f9) status.Text = "状态：F8/F9 注册不完整，可能被其他软件占用。";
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
                if (paused) pauseGate.Reset(); else pauseGate.Set();
                status.Text = paused ? "状态：已暂停（按 F8 继续）" : "状态：继续绘制";
            }
            else if (id == HOTKEY_F9) StopDrawing();
        }
        base.WndProc(ref m);
    }

    private async Task LoadImageAsync()
    {
        using var dlg = new OpenFileDialog { Filter = "图片|*.png;*.jpg;*.jpeg;*.bmp" };
        if (dlg.ShowDialog() != DialogResult.OK) return;
        source?.Dispose();
        using (var temp = new Bitmap(dlg.FileName)) source = new Bitmap(temp);
        sourcePreview.Image?.Dispose();
        sourcePreview.Image = new Bitmap(source);
        fileLabel.Text = Path.GetFileName(dlg.FileName);
        await GenerateAsync();
    }

    private void ScheduleGenerate()
    {
        if (source == null) return;
        generateTimer.Stop();
        generateTimer.Start();
    }

    private async Task GenerateAsync()
    {
        if (source == null) return;
        int version = Interlocked.Increment(ref generationVersion);
        using var snapshot = new Bitmap(source);
        string modelFile = modelMode.SelectedIndex == 1 ? "anime.onnx" : "u2net.onnx";
        int detailValue = detail.Value;
        int mode = processingMode.SelectedIndex;
        status.Text = mode switch
        {
            0 => $"状态：描边模式，正在运行主体识别和 Canny 边缘提取（{modelFile}）…",
            1 => "状态：单线模式，正在执行 Otsu 二值化和骨架提取…",
            _ => $"状态：智能融合模式，正在提取主体轮廓与内部线稿（{modelFile}）…"
        };
        try
        {
            var result = await Task.Run(() => GenerateStrokes(snapshot, modelFile, detailValue, mode));
            if (version != Volatile.Read(ref generationVersion)) return;
            strokes = result.Strokes;
            strokeWidth = result.Width;
            strokeHeight = result.Height;
            UpdateLinePreview();
            status.Text = $"状态：线稿生成完成，生成 {strokes.Count} 条连续笔画（{strokeWidth}×{strokeHeight}）";
        }
        catch (Exception ex)
        {
            if (version == Volatile.Read(ref generationVersion))
                status.Text = "状态：AI 识别失败：" + ex.Message;
        }
    }

    private sealed class StrokeResult
    {
        public List<List<Point>> Strokes { get; init; } = new();
        public int Width { get; init; }
        public int Height { get; init; }
    }

    private StrokeResult GenerateStrokes(Bitmap original, string modelFile, int detailValue, int mode)
    {
        double downscale = Math.Min(1.0, 850.0 / Math.Max(original.Width, original.Height));
        int w = Math.Max(5, (int)Math.Round(original.Width * downscale));
        int h = Math.Max(5, (int)Math.Round(original.Height * downscale));
        using var work = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (Graphics workGraphics = Graphics.FromImage(work))
        {
            workGraphics.Clear(Color.White);
            workGraphics.InterpolationMode = InterpolationMode.HighQualityBilinear;
            workGraphics.DrawImage(original, new Rectangle(0, 0, w, h));
        }

        byte[] gray = ReadGray(work);
        List<List<Point>> paths;
        if (mode == 0 || mode == 2)
        {
            // 描边 / 智能融合：AI 主体掩膜限制照片边缘范围，Canny 保留主要结构边缘。
            float[] mask = RunSegmentation(work, modelFile);
            float[] softenedMask = SmoothMask(mask, w, h);
            bool[] foreground = new bool[w * h];
            float maskThreshold = 0.56f - (detailValue - 20) * (0.16f / 75f);
            for (int i = 0; i < foreground.Length; i++) foreground[i] = softenedMask[i] >= maskThreshold;
            RemoveTinyComponents(foreground, w, h, Math.Max(30, 85 - detailValue / 2));

            byte[] blurred = GaussianBlurGray(gray, w, h);
            bool[] edge = CannyEdges(blurred, w, h, detailValue);
            // 将主体外轮廓并入 Canny 结果，避免主体轮廓因为局部低对比而缺失。
            for (int y = 1; y < h - 1; y++)
            for (int x = 1; x < w - 1; x++)
            {
                int i = y * w + x;
                if (!foreground[i]) { edge[i] = false; continue; }
                bool boundary = false;
                for (int dy = -1; dy <= 1 && !boundary; dy++)
                for (int dx = -1; dx <= 1; dx++)
                    if (!foreground[(y + dy) * w + x + dx]) { boundary = true; break; }
                if (boundary) edge[i] = true;
            }
            RemoveTinyComponents(edge, w, h, Math.Max(5, 10 - detailValue / 20));
            paths = TraceGraphPaths(edge, w, h)
                .Where(p => p.Count >= 5 && PathLength(p) >= Math.Max(12, 17 - detailValue * 0.045))
                .Select(p => SimplifyPath(p, detailValue >= 75 ? 1.35 : 1.8))
                .Select(SmoothCurvePath)
                .Where(p => p.Count >= 2)
                .OrderByDescending(PathLength)
                .ToList();

            if (mode == 2)
            {
                // 智能融合：描边保留主体外轮廓，骨架线补充内部细节。
                int threshold = CalculateOtsuThreshold(gray);
                bool[] binary = new bool[w * h];
                for (int i = 0; i < binary.Length; i++)
                    binary[i] = gray[i] < threshold && foreground[i];
                RemoveTinyComponents(binary, w, h, Math.Max(3, 7 - detailValue / 25));
                RemoveSolidBlobs(binary, w, h, Math.Max(180, (w * h) / 90));
                ThinBinaryImage(binary, w, h);
                RemoveTinyComponents(binary, w, h, Math.Max(4, 7 - detailValue / 30));

                var innerPaths = TraceGraphPaths(binary, w, h)
                    .Where(p => p.Count >= 4 && PathLength(p) >= Math.Max(9, 11 - detailValue * 0.02))
                    .Select(p => SimplifyPath(p, 1.25))
                    .Select(SmoothCurvePath)
                    .Where(p => p.Count >= 2)
                    .OrderByDescending(PathLength)
                    .ToList();
                paths = MergeOutlineAndSkeleton(paths, innerPaths, w, h);
            }
        }
        else
        {
            // 单线模式：Otsu 二值化 + 连通域清理 + 连通域清理 + Zhang-Suen 骨架化。
            int threshold = CalculateOtsuThreshold(gray);
            bool[] binary = new bool[w * h];
            for (int i = 0; i < binary.Length; i++) binary[i] = gray[i] < threshold;
            RemoveTinyComponents(binary, w, h, Math.Max(3, 7 - detailValue / 25));
            // 实心大色块会产生冗长的内部骨架；先识别过大的实心区域并清除，
            // 让该模式主要处理线稿和轮廓，而不是把整片黑色区域画成蜘蛛网。
            RemoveSolidBlobs(binary, w, h, Math.Max(180, (w * h) / 90));
            ThinBinaryImage(binary, w, h);
            RemoveTinyComponents(binary, w, h, Math.Max(4, 7 - detailValue / 30));
            paths = TraceGraphPaths(binary, w, h)
                .Where(p => p.Count >= 4 && PathLength(p) >= Math.Max(8, 10 - detailValue * 0.02))
                .Select(p => SimplifyPath(p, 1.25))
                .Select(SmoothCurvePath)
                .Where(p => p.Count >= 2)
                .OrderByDescending(PathLength)
                .ToList();
        }

        return new StrokeResult { Strokes = paths, Width = w, Height = h };
    }

    private static List<List<Point>> MergeOutlineAndSkeleton(
        List<List<Point>> outlinePaths, List<List<Point>> skeletonPaths, int width, int height)
    {
        // 标记描边附近区域，过滤骨架中与外轮廓重复的线条。
        bool[] outlineZone = new bool[width * height];
        const int radius = 5;
        foreach (var path in outlinePaths)
        foreach (var point in path)
        {
            int minX = Math.Max(0, point.X - radius), maxX = Math.Min(width - 1, point.X + radius);
            int minY = Math.Max(0, point.Y - radius), maxY = Math.Min(height - 1, point.Y + radius);
            for (int y = minY; y <= maxY; y++)
            for (int x = minX; x <= maxX; x++)
            {
                int dx = x - point.X, dy = y - point.Y;
                if (dx * dx + dy * dy <= radius * radius) outlineZone[y * width + x] = true;
            }
        }

        var merged = new List<List<Point>>(outlinePaths);
        foreach (var path in skeletonPaths)
        {
            if (path.Count < 2) continue;
            int samples = 0, overlaps = 0;
            int step = Math.Max(1, path.Count / 24);
            for (int i = 0; i < path.Count; i += step)
            {
                Point point = path[i];
                if (point.X < 0 || point.X >= width || point.Y < 0 || point.Y >= height) continue;
                samples++;
                if (outlineZone[point.Y * width + point.X]) overlaps++;
            }
            if (samples == 0 || (double)overlaps / samples >= 0.38) continue;
            merged.Add(path);
        }
        return merged.OrderByDescending(PathLength).ToList();
    }

    private static byte[] GaussianBlurGray(byte[] gray, int width, int height)
    {
        int[] kernel = { 1, 4, 6, 4, 1 };
        byte[] temp = new byte[gray.Length];
        byte[] output = new byte[gray.Length];
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int sum = 0, weight = 0;
            for (int k = -2; k <= 2; k++)
            {
                int xx = Math.Clamp(x + k, 0, width - 1);
                sum += gray[y * width + xx] * kernel[k + 2]; weight += kernel[k + 2];
            }
            temp[y * width + x] = (byte)(sum / weight);
        }
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int sum = 0, weight = 0;
            for (int k = -2; k <= 2; k++)
            {
                int yy = Math.Clamp(y + k, 0, height - 1);
                sum += temp[yy * width + x] * kernel[k + 2]; weight += kernel[k + 2];
            }
            output[y * width + x] = (byte)(sum / weight);
        }
        return output;
    }

    private static bool[] CannyEdges(byte[] gray, int width, int height, int detailValue)
    {
        int count = width * height;
        float[] magnitude = new float[count];
        byte[] direction = new byte[count];
        for (int y = 1; y < height - 1; y++)
        for (int x = 1; x < width - 1; x++)
        {
            int i = y * width + x;
            int gx = -gray[i - width - 1] + gray[i - width + 1]
                   - 2 * gray[i - 1] + 2 * gray[i + 1]
                   - gray[i + width - 1] + gray[i + width + 1];
            int gy = -gray[i - width - 1] - 2 * gray[i - width] - gray[i - width + 1]
                   + gray[i + width - 1] + 2 * gray[i + width] + gray[i + width + 1];
            magnitude[i] = MathF.Sqrt(gx * gx + gy * gy);
            double angle = Math.Atan2(gy, gx) * 180.0 / Math.PI;
            if (angle < 0) angle += 180;
            direction[i] = angle < 22.5 || angle >= 157.5 ? (byte)0
                : angle < 67.5 ? (byte)1 : angle < 112.5 ? (byte)2 : (byte)3;
        }

        float[] thin = new float[count];
        for (int y = 1; y < height - 1; y++)
        for (int x = 1; x < width - 1; x++)
        {
            int i = y * width + x;
            float a, b;
            switch (direction[i])
            {
                case 0: a = magnitude[i - 1]; b = magnitude[i + 1]; break;
                case 1: a = magnitude[i - width + 1]; b = magnitude[i + width - 1]; break;
                case 2: a = magnitude[i - width]; b = magnitude[i + width]; break;
                default: a = magnitude[i - width - 1]; b = magnitude[i + width + 1]; break;
            }
            if (magnitude[i] >= a && magnitude[i] >= b) thin[i] = magnitude[i];
        }

        float high = 105f - detailValue * 0.48f;
        float low = high * 0.42f;
        bool[] result = new bool[count];
        bool[] weak = new bool[count];
        var queue = new Queue<int>();
        for (int i = 0; i < count; i++)
        {
            if (thin[i] >= high) { result[i] = true; queue.Enqueue(i); }
            else if (thin[i] >= low) weak[i] = true;
        }
        while (queue.Count > 0)
        {
            int p = queue.Dequeue();
            int x = p % width, y = p / width;
            for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
            {
                if (dx == 0 && dy == 0) continue;
                int nx = x + dx, ny = y + dy;
                if (nx < 1 || ny < 1 || nx >= width - 1 || ny >= height - 1) continue;
                int ni = ny * width + nx;
                if (weak[ni] && !result[ni]) { result[ni] = true; queue.Enqueue(ni); }
            }
        }
        return result;
    }

    private static int CalculateOtsuThreshold(byte[] gray)
    {
        int[] hist = new int[256];
        foreach (byte value in gray) hist[value]++;
        long totalSum = 0;
        for (int i = 0; i < 256; i++) totalSum += (long)i * hist[i];
        long backgroundSum = 0;
        int backgroundWeight = 0;
        double bestVariance = -1;
        int threshold = 127;
        int total = gray.Length;
        for (int t = 0; t < 256; t++)
        {
            backgroundWeight += hist[t];
            if (backgroundWeight == 0) continue;
            int foregroundWeight = total - backgroundWeight;
            if (foregroundWeight == 0) break;
            backgroundSum += (long)t * hist[t];
            double meanB = backgroundSum / (double)backgroundWeight;
            double meanF = (totalSum - backgroundSum) / (double)foregroundWeight;
            double variance = (double)backgroundWeight * foregroundWeight * (meanB - meanF) * (meanB - meanF);
            if (variance > bestVariance) { bestVariance = variance; threshold = t; }
        }
        return threshold;
    }

    private static void RemoveSolidBlobs(bool[] image, int width, int height, int maxArea)
    {
        bool[] seen = new bool[image.Length];
        var queue = new Queue<int>();
        var component = new List<int>();
        for (int i = 0; i < image.Length; i++)
        {
            if (!image[i] || seen[i]) continue;
            queue.Clear(); component.Clear(); queue.Enqueue(i); seen[i] = true;
            int minX = width, minY = height, maxX = 0, maxY = 0;
            while (queue.Count > 0)
            {
                int p = queue.Dequeue(); component.Add(p);
                int x = p % width, y = p / width;
                minX = Math.Min(minX, x); minY = Math.Min(minY, y);
                maxX = Math.Max(maxX, x); maxY = Math.Max(maxY, y);
                for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    if (dx == 0 && dy == 0) continue;
                    int nx = x + dx, ny = y + dy;
                    if (nx < 0 || ny < 0 || nx >= width || ny >= height) continue;
                    int ni = ny * width + nx;
                    if (image[ni] && !seen[ni]) { seen[ni] = true; queue.Enqueue(ni); }
                }
            }
            int boxArea = Math.Max(1, (maxX - minX + 1) * (maxY - minY + 1));
            double density = component.Count / (double)boxArea;
            // 只移除面积大且填充度很高的实心块，不误删细长的连续线稿。
            if (component.Count > maxArea && density > 0.62)
                foreach (int p in component) image[p] = false;
        }
    }

    private static List<List<Point>> TraceGraphPaths(bool[] image, int width, int height)
    {
        var result = new List<List<Point>>();
        var visited = new HashSet<long>();
        List<int> Neighbors(int index)
        {
            var list = new List<int>(8);
            int x = index % width, y = index / width;
            for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
            {
                if (dx == 0 && dy == 0) continue;
                int nx = x + dx, ny = y + dy;
                if (nx < 0 || ny < 0 || nx >= width || ny >= height) continue;
                int ni = ny * width + nx;
                if (!image[ni]) continue;
                // 避免 2x2 邻接像素的对角线捷径，减少重复路径和交叉处碎段。
                if (dx != 0 && dy != 0 && (image[y * width + nx] || image[ny * width + x])) continue;
                list.Add(ni);
            }
            return list;
        }
        long Key(int a, int b)
        {
            int lo = Math.Min(a, b), hi = Math.Max(a, b);
            return ((long)lo << 32) | (uint)hi;
        }
        double Straightness(int previous, int current, int next)
        {
            double ax = current % width - previous % width;
            double ay = current / width - previous / width;
            double bx = next % width - current % width;
            double by = next / width - current / width;
            double al = Math.Sqrt(ax * ax + ay * ay), bl = Math.Sqrt(bx * bx + by * by);
            return al < 0.001 || bl < 0.001 ? -1 : (ax * bx + ay * by) / (al * bl);
        }
        void Walk(int start, int first)
        {
            var path = new List<Point> { new(start % width, start / width) };
            int previous = start, current = first;
            visited.Add(Key(previous, current));
            path.Add(new Point(current % width, current / width));
            int guard = image.Length;
            while (guard-- > 0)
            {
                var candidates = Neighbors(current).Where(n => n != previous && !visited.Contains(Key(current, n))).ToList();
                if (candidates.Count == 0) break;
                int next = candidates.OrderByDescending(n => Straightness(previous, current, n)).First();
                visited.Add(Key(current, next));
                previous = current; current = next;
                path.Add(new Point(current % width, current / width));
                if (current == start) break;
            }
            if (path.Count >= 2) result.Add(path);
        }

        // 先从端点和交叉点出发；遇到交叉点时优先沿最直的方向继续，减少不必要的断笔。
        for (int i = 0; i < image.Length; i++)
        {
            if (!image[i]) continue;
            var neighbors = Neighbors(i);
            if (neighbors.Count == 2) continue;
            foreach (int next in neighbors)
                if (!visited.Contains(Key(i, next))) Walk(i, next);
        }
        // 最后处理没有端点的闭合环。
        for (int i = 0; i < image.Length; i++)
        {
            if (!image[i]) continue;
            foreach (int next in Neighbors(i))
                if (!visited.Contains(Key(i, next))) Walk(i, next);
        }
        return result;
    }

    private float[] RunSegmentation(Bitmap image, string modelFile)
    {
        string modelPath = Path.Combine(AppContext.BaseDirectory, "Models", modelFile);
        if (!File.Exists(modelPath))
            throw new FileNotFoundException($"找不到模型文件：{modelPath}。请确认 Models 文件夹与 EXE 在同一目录。", modelPath);

        lock (sessionLock)
        {
            if (modelSession == null || !string.Equals(loadedModelPath, modelPath, StringComparison.OrdinalIgnoreCase))
            {
                modelSession?.Dispose();
                var options = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL };
                modelSession = new InferenceSession(modelPath, options);
                loadedModelPath = modelPath;
            }

            int size = modelFile.Equals("anime.onnx", StringComparison.OrdinalIgnoreCase) ? 1024 : 320;
            bool keepAspect = size == 1024;
            float scale = keepAspect ? Math.Min(size / (float)image.Width, size / (float)image.Height) : 0;
            int resizedW = keepAspect ? Math.Max(1, (int)Math.Round(image.Width * scale)) : size;
            int resizedH = keepAspect ? Math.Max(1, (int)Math.Round(image.Height * scale)) : size;
            int offsetX = keepAspect ? (size - resizedW) / 2 : 0;
            int offsetY = keepAspect ? (size - resizedH) / 2 : 0;

            using var inputBitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(inputBitmap))
            {
                g.Clear(Color.Black);
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(image, new Rectangle(offsetX, offsetY, resizedW, resizedH));
            }
            float[] inputData = BuildInputTensor(inputBitmap, size, keepAspect);
            string inputName = modelSession.InputMetadata.Keys.First();
            var tensor = new DenseTensor<float>(inputData, new[] { 1, 3, size, size });
            var input = NamedOnnxValue.CreateFromTensor(inputName, tensor);
            using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> outputs = modelSession.Run(new[] { input });
            var output = outputs.First().AsTensor<float>();
            int[] dims = output.Dimensions.ToArray();
            int outH = dims[^2], outW = dims[^1];
            float[] raw = output.ToArray();
            // U²-Net / IS-Net 的常见导出输出已经是概率值，不能逐张图 min-max：
            // min-max 会把背景噪声也拉伸成前景，导致主体掩膜发花。
            float min = raw.Min(), max = raw.Max();
            if (min < -0.001f || max > 1.001f)
            {
                // 兼容导出为 logits 的模型输出。
                for (int i = 0; i < raw.Length; i++)
                    raw[i] = 1f / (1f + MathF.Exp(-Math.Clamp(raw[i], -30f, 30f)));
            }
            else
            {
                for (int i = 0; i < raw.Length; i++) raw[i] = Math.Clamp(raw[i], 0f, 1f);
            }

            float[] result = new float[image.Width * image.Height];
            for (int y = 0; y < image.Height; y++)
            for (int x = 0; x < image.Width; x++)
            {
                float mx = keepAspect ? offsetX + x * scale : x * (size / (float)image.Width);
                float my = keepAspect ? offsetY + y * scale : y * (size / (float)image.Height);
                mx *= outW / (float)size;
                my *= outH / (float)size;
                result[y * image.Width + x] = SampleBilinear(raw, outW, outH, mx, my);
            }
            return result;
        }
    }

    private static float[] SmoothMask(float[] mask, int width, int height)
    {
        // 5x5 Gaussian-like blur，比 3x3 更能压制分割边缘的毛刺。
        int[] kernel = { 1, 4, 6, 4, 1 };
        float[] temp = new float[mask.Length];
        float[] result = new float[mask.Length];
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            float sum = 0, weight = 0;
            for (int k = -2; k <= 2; k++)
            {
                int nx = x + k;
                if (nx < 0 || nx >= width) continue;
                sum += mask[y * width + nx] * kernel[k + 2];
                weight += kernel[k + 2];
            }
            temp[y * width + x] = sum / weight;
        }
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            float sum = 0, weight = 0;
            for (int k = -2; k <= 2; k++)
            {
                int ny = y + k;
                if (ny < 0 || ny >= height) continue;
                sum += temp[ny * width + x] * kernel[k + 2];
                weight += kernel[k + 2];
            }
            result[y * width + x] = sum / weight;
        }
        return result;
    }

    // 闭运算：填补边缘上的微小断点，减少一条轮廓被拆成很多短线。
    private static void CloseBinaryGaps(bool[] image, int width, int height)
    {
        bool[] dilated = new bool[image.Length];
        for (int y = 1; y < height - 1; y++)
        for (int x = 1; x < width - 1; x++)
        {
            int i = y * width + x;
            for (int dy = -1; dy <= 1 && !dilated[i]; dy++)
            for (int dx = -1; dx <= 1; dx++)
                if (image[(y + dy) * width + x + dx]) { dilated[i] = true; break; }
        }
        bool[] closed = new bool[image.Length];
        for (int y = 1; y < height - 1; y++)
        for (int x = 1; x < width - 1; x++)
        {
            bool all = true;
            for (int dy = -1; dy <= 1 && all; dy++)
            for (int dx = -1; dx <= 1; dx++)
                if (!dilated[(y + dy) * width + x + dx]) { all = false; break; }
            closed[y * width + x] = all;
        }
        Array.Copy(closed, image, image.Length);
    }

    private static float[] BuildInputTensor(Bitmap bitmap, int size, bool animeModel)
    {
        var rect = new Rectangle(0, 0, size, size);
        var data = bitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            byte[] pixels = new byte[data.Stride * size];
            Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);
            float[] tensor = new float[3 * size * size];
            // U²-Net 使用 ImageNet mean/std；IS-Net Anime 使用 [0,1] RGB 输入。
            float[] mean = animeModel
                ? new[] { 0f, 0f, 0f }
                : new[] { 0.485f, 0.456f, 0.406f };
            float[] std = animeModel
                ? new[] { 1.0f, 1.0f, 1.0f }
                : new[] { 0.229f, 0.224f, 0.225f };
            int plane = size * size;
            for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                int p = y * data.Stride + x * 4;
                int i = y * size + x;
                float r = pixels[p + 2] / 255f;
                float g = pixels[p + 1] / 255f;
                float b = pixels[p] / 255f;
                tensor[i] = (r - mean[0]) / std[0];
                tensor[plane + i] = (g - mean[1]) / std[1];
                tensor[2 * plane + i] = (b - mean[2]) / std[2];
            }
            return tensor;
        }
        finally { bitmap.UnlockBits(data); }
    }

    private static float SampleBilinear(float[] data, int width, int height, float x, float y)
    {
        x = Math.Clamp(x, 0, width - 1);
        y = Math.Clamp(y, 0, height - 1);
        int x0 = (int)x, y0 = (int)y;
        int x1 = Math.Min(width - 1, x0 + 1), y1 = Math.Min(height - 1, y0 + 1);
        float fx = x - x0, fy = y - y0;
        float a = data[y0 * width + x0] * (1 - fx) + data[y0 * width + x1] * fx;
        float b = data[y1 * width + x0] * (1 - fx) + data[y1 * width + x1] * fx;
        return a * (1 - fy) + b * fy;
    }

    private static byte[] ReadGray(Bitmap bmp)
    {
        int w = bmp.Width, h = bmp.Height;
        byte[] gray = new byte[w * h];
        var rect = new Rectangle(0, 0, w, h);
        var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            byte[] pixels = new byte[data.Stride * h];
            Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int p = y * data.Stride + x * 4;
                gray[y * w + x] = (byte)(0.299 * pixels[p + 2] + 0.587 * pixels[p + 1] + 0.114 * pixels[p]);
            }
        }
        finally { bmp.UnlockBits(data); }
        return gray;
    }

    private static byte[] SmoothGray(byte[] gray, int w, int h)
    {
        byte[] smooth = (byte[])gray.Clone();
        for (int y = 1; y < h - 1; y++)
        for (int x = 1; x < w - 1; x++)
        {
            int i = y * w + x;
            int sum = gray[i] * 4 + gray[i - 1] + gray[i + 1] + gray[i - w] + gray[i + w]
                    + (gray[i - w - 1] + gray[i - w + 1] + gray[i + w - 1] + gray[i + w + 1]) / 2;
            smooth[i] = (byte)(sum / 8);
        }
        return smooth;
    }

    private void UpdateLinePreview()
    {
        var bmp = new Bitmap(340, 190);
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.White);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (strokeWidth > 0 && strokeHeight > 0 && strokes.Count > 0)
            {
                float scale = Math.Min(320f / strokeWidth, 170f / strokeHeight);
                float ox = (340 - strokeWidth * scale) / 2f;
                float oy = (190 - strokeHeight * scale) / 2f;
                using var pen = new Pen(Color.Black, 1.35f);
                foreach (var path in strokes)
                {
                    if (path.Count < 2) continue;
                    var pts = path.Select(p => new PointF(ox + p.X * scale, oy + p.Y * scale)).ToArray();
                    g.DrawLines(pen, pts);
                }
            }
        }
        var old = linePreview.Image;
        linePreview.Image = bmp;
        old?.Dispose();
    }

    private static void ThinBinaryImage(bool[] image, int width, int height)
    {
        bool changed;
        var remove = new List<int>();
        do
        {
            changed = false;
            for (int phase = 0; phase < 2; phase++)
            {
                remove.Clear();
                for (int y = 1; y < height - 1; y++)
                for (int x = 1; x < width - 1; x++)
                {
                    int i = y * width + x;
                    if (!image[i]) continue;
                    bool p2 = image[i - width], p3 = image[i - width + 1], p4 = image[i + 1], p5 = image[i + width + 1];
                    bool p6 = image[i + width], p7 = image[i + width - 1], p8 = image[i - 1], p9 = image[i - width - 1];
                    bool[] n = { p2, p3, p4, p5, p6, p7, p8, p9 };
                    int count = n.Count(v => v);
                    if (count < 2 || count > 6) continue;
                    int transitions = 0;
                    for (int k = 0; k < 8; k++) if (!n[k] && n[(k + 1) % 8]) transitions++;
                    if (transitions != 1) continue;
                    bool condition = phase == 0
                        ? !(p2 && p4 && p6) && !(p4 && p6 && p8)
                        : !(p2 && p4 && p8) && !(p2 && p6 && p8);
                    if (condition) remove.Add(i);
                }
                if (remove.Count > 0)
                {
                    foreach (int i in remove) image[i] = false;
                    changed = true;
                }
            }
        } while (changed);
    }

    private static void RemoveTinyComponents(bool[] image, int width, int height, int minimumSize)
    {
        bool[] seen = new bool[image.Length];
        var queue = new Queue<int>();
        var component = new List<int>();
        for (int i = 0; i < image.Length; i++)
        {
            if (!image[i] || seen[i]) continue;
            queue.Clear(); component.Clear(); queue.Enqueue(i); seen[i] = true;
            while (queue.Count > 0)
            {
                int p = queue.Dequeue(); component.Add(p);
                int x = p % width, y = p / width;
                for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    if (dx == 0 && dy == 0) continue;
                    int nx = x + dx, ny = y + dy;
                    if (nx < 0 || ny < 0 || nx >= width || ny >= height) continue;
                    int ni = ny * width + nx;
                    if (image[ni] && !seen[ni]) { seen[ni] = true; queue.Enqueue(ni); }
                }
            }
            if (component.Count < minimumSize) foreach (int p in component) image[p] = false;
        }
    }

    private static List<List<Point>> TraceContours(bool[] image, int width, int height)
    {
        var result = new List<List<Point>>();
        var visitedEdges = new HashSet<long>();
        List<int> Neighbors(int index)
        {
            var list = new List<int>(8);
            int x = index % width, y = index / width;
            for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
            {
                if (dx == 0 && dy == 0) continue;
                int nx = x + dx, ny = y + dy;
                if (nx < 0 || ny < 0 || nx >= width || ny >= height) continue;
                int ni = ny * width + nx;
                if (image[ni]) list.Add(ni);
            }
            return list;
        }
        long EdgeKey(int a, int b)
        {
            int lo = Math.Min(a, b), hi = Math.Max(a, b);
            return ((long)lo << 32) | (uint)hi;
        }
        for (int i = 0; i < image.Length; i++)
        {
            if (!image[i]) continue;
            var neighbors = Neighbors(i);
            if (neighbors.Count == 2) continue;
            foreach (int next in neighbors)
            {
                long key = EdgeKey(i, next);
                if (!visitedEdges.Add(key)) continue;
                var path = new List<Point> { new(i % width, i / width) };
                int previous = i, current = next;
                path.Add(new Point(current % width, current / width));
                while (true)
                {
                    var around = Neighbors(current);
                    if (around.Count != 2) break;
                    int candidate = around[0] == previous ? around[1] : around[0];
                    if (!visitedEdges.Add(EdgeKey(current, candidate))) break;
                    previous = current; current = candidate;
                    path.Add(new Point(current % width, current / width));
                }
                if (path.Count >= 2) result.Add(path);
            }
        }
        for (int i = 0; i < image.Length; i++)
        {
            if (!image[i]) continue;
            foreach (int next in Neighbors(i))
            {
                if (visitedEdges.Contains(EdgeKey(i, next))) continue;
                var path = new List<Point> { new(i % width, i / width) };
                int previous = i, current = next;
                visitedEdges.Add(EdgeKey(i, next));
                path.Add(new Point(current % width, current / width));
                int guard = image.Length;
                while (current != i && guard-- > 0)
                {
                    int candidate = Neighbors(current).FirstOrDefault(n => n != previous && !visitedEdges.Contains(EdgeKey(current, n)), -1);
                    if (candidate < 0) break;
                    visitedEdges.Add(EdgeKey(current, candidate));
                    previous = current; current = candidate;
                    if (current != i) path.Add(new Point(current % width, current / width));
                }
                if (path.Count >= 3) result.Add(path);
            }
        }
        return result;
    }

    private static double PathLength(List<Point> path)
    {
        double length = 0;
        for (int i = 1; i < path.Count; i++)
        {
            int dx = path[i].X - path[i - 1].X, dy = path[i].Y - path[i - 1].Y;
            length += Math.Sqrt(dx * dx + dy * dy);
        }
        return length;
    }

    private static List<Point> SimplifyPath(List<Point> points, double tolerance)
    {
        if (points.Count <= 2) return points;
        bool[] keep = new bool[points.Count];
        keep[0] = keep[^1] = true;
        var stack = new Stack<(int start, int end)>();
        stack.Push((0, points.Count - 1));
        double toleranceSquared = tolerance * tolerance;
        while (stack.Count > 0)
        {
            var (start, end) = stack.Pop();
            Point a = points[start], b = points[end];
            double dx = b.X - a.X, dy = b.Y - a.Y, denom = dx * dx + dy * dy;
            double maxDistance = -1; int maxIndex = -1;
            for (int i = start + 1; i < end; i++)
            {
                double t = denom == 0 ? 0 : Math.Clamp(((points[i].X - a.X) * dx + (points[i].Y - a.Y) * dy) / denom, 0, 1);
                double px = a.X + t * dx, py = a.Y + t * dy;
                double ex = points[i].X - px, ey = points[i].Y - py;
                double distance = ex * ex + ey * ey;
                if (distance > maxDistance) { maxDistance = distance; maxIndex = i; }
            }
            if (maxDistance > toleranceSquared && maxIndex > start)
            {
                keep[maxIndex] = true; stack.Push((start, maxIndex)); stack.Push((maxIndex, end));
            }
        }
        var simplified = new List<Point>();
        for (int i = 0; i < points.Count; i++) if (keep[i]) simplified.Add(points[i]);
        return simplified;
    }

    // Catmull-Rom 曲线拟合：让预览和实际鼠标绘画共用平滑后的路径。
    // 急转弯处保留折角，避免眼角、耳尖、爪尖等结构被过度圆滑。
    private static List<Point> SmoothCurvePath(List<Point> points)
    {
        if (points.Count < 3) return points;
        const double sampleSpacing = 2.2;
        var output = new List<Point>(points.Count * 3) { points[0] };

        bool IsSharp(int index)
        {
            if (index <= 0 || index >= points.Count - 1) return false;
            Point a = points[index - 1], b = points[index], c = points[index + 1];
            double ax = a.X - b.X, ay = a.Y - b.Y;
            double cx = c.X - b.X, cy = c.Y - b.Y;
            double al = Math.Sqrt(ax * ax + ay * ay), cl = Math.Sqrt(cx * cx + cy * cy);
            if (al < 0.001 || cl < 0.001) return false;
            double cosine = (ax * cx + ay * cy) / (al * cl);
            return cosine > -0.45; // 内角较尖时不做曲线圆角
        }

        for (int i = 0; i < points.Count - 1; i++)
        {
            Point p0 = points[Math.Max(0, i - 1)];
            Point p1 = points[i];
            Point p2 = points[i + 1];
            Point p3 = points[Math.Min(points.Count - 1, i + 2)];
            double dx = p2.X - p1.X, dy = p2.Y - p1.Y;
            double distance = Math.Sqrt(dx * dx + dy * dy);
            int steps = Math.Max(1, (int)Math.Ceiling(distance / sampleSpacing));
            bool linear = IsSharp(i) || IsSharp(i + 1);

            for (int step = 1; step <= steps; step++)
            {
                double t = step / (double)steps;
                double x, y;
                if (linear)
                {
                    x = p1.X + (p2.X - p1.X) * t;
                    y = p1.Y + (p2.Y - p1.Y) * t;
                }
                else
                {
                    double t2 = t * t, t3 = t2 * t;
                    x = 0.5 * ((2 * p1.X) + (-p0.X + p2.X) * t
                        + (2 * p0.X - 5 * p1.X + 4 * p2.X - p3.X) * t2
                        + (-p0.X + 3 * p1.X - 3 * p2.X + p3.X) * t3);
                    y = 0.5 * ((2 * p1.Y) + (-p0.Y + p2.Y) * t
                        + (2 * p0.Y - 5 * p1.Y + 4 * p2.Y - p3.Y) * t2
                        + (-p0.Y + 3 * p1.Y - 3 * p2.Y + p3.Y) * t3);
                }
                var point = new Point((int)Math.Round(x), (int)Math.Round(y));
                if (point != output[^1]) output.Add(point);
            }
        }
        return output;
    }

    private void BeginCapture(bool top)
    {
        if (cts != null) { MessageBox.Show("请先停止当前绘画，再校准画布。"); return; }
        captureTop = top;
        status.Text = "请切换到游戏，把鼠标放到画布" + (top ? "左上角" : "右下角") + "，3.5 秒后记录。";
        WindowState = FormWindowState.Minimized;
        captureTimer.Start();
    }

    private void FinishCapture()
    {
        captureTimer.Stop();
        GetCursorPos(out POINT p);
        if (captureTop) topLeft = new Point(p.X, p.Y); else bottomRight = new Point(p.X, p.Y);
        WindowState = FormWindowState.Normal;
        Activate();
        status.Text = $"已记录 {(captureTop ? "左上角" : "右下角" )}：{p.X},{p.Y}";
    }

    // 缺失的停止方法：供停止按钮、F9 和关闭窗口共用。
    private void StopDrawing()
    {
        var current = cts;
        if (current == null)
        {
            mouse_event(MOUSE_UP, 0, 0, 0, UIntPtr.Zero);
            return;
        }

        try { current.Cancel(); }
        catch (ObjectDisposedException) { }

        // 唤醒可能正在等待 F8 继续的绘画任务，让取消流程退出。
        try { pauseGate.Set(); }
        catch (ObjectDisposedException) { }

        // 立即抬笔；绘画任务的 finally 还会再次释放左键。
        mouse_event(MOUSE_UP, 0, 0, 0, UIntPtr.Zero);
        paused = false;
        if (!IsDisposed && IsHandleCreated)
            status.Text = "状态：正在停止…";
    }

    private async Task StartDrawing()
    {
        if (cts != null) return;
        if (source == null || strokes.Count == 0)
        {
            MessageBox.Show("请先选择图片并等待 AI 识别完成。");
            return;
        }
        if (topLeft == null || bottomRight == null ||
            bottomRight.Value.X <= topLeft.Value.X ||
            bottomRight.Value.Y <= topLeft.Value.Y)
        {
            MessageBox.Show("请先正确校准画布。");
            return;
        }

        var paths = strokes.Where(s => s != null && s.Count >= 2).Select(s => s.ToArray()).ToArray();
        if (paths.Length == 0)
        {
            MessageBox.Show("没有可绘制的有效笔画。");
            return;
        }

        var tl = topLeft.Value;
        var br = bottomRight.Value;
        int cw = br.X - tl.X - 20;
        int ch = br.Y - tl.Y - 20;
        if (cw <= 0 || ch <= 0 || strokeWidth <= 0 || strokeHeight <= 0)
        {
            MessageBox.Show("画布尺寸或线稿尺寸无效，请重新校准。");
            return;
        }

        double scale = Math.Min(cw / (double)strokeWidth, ch / (double)strokeHeight);
        double ox = tl.X + 10 + (cw - strokeWidth * scale) / 2.0;
        double oy = tl.Y + 10 + (ch - strokeHeight * scale) / 2.0;
        // SendInput 发送真实鼠标移动事件；适当放慢采样，避免游戏漏掉曲线中间点。
        int delay = speed.SelectedIndex switch { 0 => 12, 2 => 5, _ => 8 };
        // 使用适中的坐标间距与节奏，避免过密坐标被游戏合并，同时控制总绘制时间。
        const double maxMovePixels = 2.8;
        const int pressSettleMs = 25;
        const int strokeGapMs = 35;

        cts = new CancellationTokenSource();
        CancellationToken token = cts.Token;
        paused = false;
        pauseGate.Set();
        Hide();

        bool leftButtonDown = false;
        void SetLeftButton(bool down)
        {
            if (down == leftButtonDown) return;
            SendMouseButton(down);
            leftButtonDown = down;
        }

        async Task CheckPauseAsync(Point resumePosition)
        {
            token.ThrowIfCancellationRequested();
            if (!pauseGate.IsSet)
            {
                SetLeftButton(false);
                pauseGate.Wait(token);
                token.ThrowIfCancellationRequested();
                MoveMouse(resumePosition);
                await Task.Delay(pressSettleMs, token);
                SetLeftButton(true);
                await Task.Delay(pressSettleMs, token);
            }
        }

        try
        {
            await Task.Run(async () =>
            {
                await Task.Delay(4000, token);
                foreach (var path in paths)
                {
                    token.ThrowIfCancellationRequested();
                    pauseGate.Wait(token);
                    token.ThrowIfCancellationRequested();

                    Point first = new(
                        (int)Math.Round(ox + path[0].X * scale),
                        (int)Math.Round(oy + path[0].Y * scale));
                    SetLeftButton(false);
                    MoveMouse(first);
                    await Task.Delay(pressSettleMs, token);
                    SetLeftButton(true);
                    await Task.Delay(pressSettleMs, token);

                    Point previous = first;
                    for (int i = 1; i < path.Length; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        Point target = new(
                            (int)Math.Round(ox + path[i].X * scale),
                            (int)Math.Round(oy + path[i].Y * scale));
                        double dx = target.X - previous.X;
                        double dy = target.Y - previous.Y;
                        double distance = Math.Sqrt(dx * dx + dy * dy);
                        int steps = Math.Max(1, (int)Math.Ceiling(distance / maxMovePixels));

                        for (int step = 1; step <= steps; step++)
                        {
                            token.ThrowIfCancellationRequested();
                            double t = step / (double)steps;
                            Point current = new(
                                (int)Math.Round(previous.X + dx * t),
                                (int)Math.Round(previous.Y + dy * t));
                            await CheckPauseAsync(current);
                            MoveMouse(current);
                            await Task.Delay(delay, token);
                        }
                        previous = target;
                    }

                    SetLeftButton(false);
                    await Task.Delay(strokeGapMs, token);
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
            try { SetLeftButton(false); }
            catch { mouse_event(MOUSE_UP, 0, 0, 0, UIntPtr.Zero); }
            mouse_event(MOUSE_UP, 0, 0, 0, UIntPtr.Zero);

            Show();
            WindowState = FormWindowState.Normal;
            Activate();

            cts?.Dispose();
            cts = null;
            paused = false;
            try { pauseGate.Set(); } catch (ObjectDisposedException) { }
        }
    }
}
