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
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion U;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx, dy;
        public uint mouseData, dwFlags, time;
        public UIntPtr dwExtraInfo;
    }
    // WH_KEYBOARD_LL 全局键盘钩子：即使绘画窗口最小化、游戏处于前台，也能收到 F8/F9。
    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);
    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode, scanCode, flags, time;
        public UIntPtr dwExtraInfo;
    }
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc callback, IntPtr hMod, uint threadId);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Auto)] private static extern IntPtr GetModuleHandle(string? moduleName);
    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")] private static extern uint TimeBeginPeriod(uint period);
    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")] private static extern uint TimeEndPeriod(uint period);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    private static INPUT CreateMouseInput(uint flags, int x = 0, int y = 0)
    {
        return new INPUT
        {
            type = INPUT_MOUSE,
            U = new InputUnion
            {
                mi = new MOUSEINPUT
                {
                    dx = x, dy = y, mouseData = 0, dwFlags = flags,
                    time = 0, dwExtraInfo = UIntPtr.Zero
                }
            }
        };
    }

    private static void SendMouseInputs(params INPUT[] inputs)
    {
        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        if (sent != (uint)inputs.Length)
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "SendInput 鼠标事件发送失败");
    }

    private static void SendMouseInput(uint flags, int x = 0, int y = 0) =>
        SendMouseInputs(CreateMouseInput(flags, x, y));

    private static (int X, int Y) NormalizeScreenPoint(int screenX, int screenY)
    {
        int left = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int top = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int width = Math.Max(1, GetSystemMetrics(SM_CXVIRTUALSCREEN));
        int height = Math.Max(1, GetSystemMetrics(SM_CYVIRTUALSCREEN));
        int normalizedX = width <= 1 ? 0 : (int)Math.Round((screenX - left) * 65535.0 / (width - 1));
        int normalizedY = height <= 1 ? 0 : (int)Math.Round((screenY - top) * 65535.0 / (height - 1));
        return (Math.Clamp(normalizedX, 0, 65535), Math.Clamp(normalizedY, 0, 65535));
    }

    private static void SendMouseMove(int screenX, int screenY)
    {
        var p = NormalizeScreenPoint(screenX, screenY);
        SendMouseInput(MOUSE_MOVE | MOUSE_ABSOLUTE | MOUSE_VIRTUALDESK, p.X, p.Y);
    }

    // 将一小组连续轨迹点一次性交给 SendInput，减少每个点单独 P/Invoke 的开销。
    // 每组仍保持点的先后顺序，调用方会在组与组之间让出时间并检查暂停/停止。
    private static void SendMouseMoves(Point[] points, int start, int count)
    {
        if (count <= 0) return;
        var inputs = new INPUT[count];
        for (int i = 0; i < count; i++)
        {
            var p = NormalizeScreenPoint(points[start + i].X, points[start + i].Y);
            inputs[i] = CreateMouseInput(MOUSE_MOVE | MOUSE_ABSOLUTE | MOUSE_VIRTUALDESK, p.X, p.Y);
        }
        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        if (sent != (uint)inputs.Length)
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "SendInput 连续轨迹发送失败");
    }

    private static void SendMouseButton(bool down) => SendMouseInput(down ? MOUSE_DOWN : MOUSE_UP);

    private static void TryReleaseMouseButton()
    {
        try { SendMouseButton(false); }
        catch { /* 停止/关闭阶段尽最大努力释放，不让输入注入异常再次阻断退出 */ }
    }

    private const uint INPUT_MOUSE = 0;
    private const uint MOUSE_MOVE = 0x0001;
    private const uint MOUSE_DOWN = 0x0002, MOUSE_UP = 0x0004;
    private const uint MOUSE_ABSOLUTE = 0x8000, MOUSE_VIRTUALDESK = 0x4000;
    private const int SM_XVIRTUALSCREEN = 76, SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78, SM_CYVIRTUALSCREEN = 79;
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100, WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104, WM_SYSKEYUP = 0x0105;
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
    private readonly PictureBox printPreview = new()
    {
        Width = 340, Height = 190, SizeMode = PictureBoxSizeMode.Zoom,
        BorderStyle = BorderStyle.FixedSingle, BackColor = Color.White,
        Margin = new Padding(3, 5, 3, 8)
    };
    private readonly Label calibrationInfo = new()
    {
        AutoSize = true, Text = "画布区域：尚未校准", MaximumSize = new Size(440, 0),
        Margin = new Padding(3, 2, 3, 6)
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
    private readonly Label orderInfo = new()
    {
        AutoSize = true, Text = "绘画顺序：等待生成线稿", MaximumSize = new Size(440, 0),
        Margin = new Padding(3, 2, 3, 6)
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
    private bool captureTop, paused, allowClose;
    private IntPtr keyboardHook = IntPtr.Zero;
    private LowLevelKeyboardProc? keyboardProc;
    private int f8KeyDown, f9KeyDown;
    private CancellationTokenSource? cts;
    private InferenceSession? modelSession;
    private string? loadedModelPath;
    private InferenceSession? animePartsSession;
    private string? loadedAnimePartsPath;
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
            Text = "AI 主体分割 + 双层边缘提取 → 统一笔画路径 → 预览 → 模拟鼠标绘画",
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
        processingMode.Items.AddRange(new object[] { "描边模式（简洁轮廓）", "单线模式（线稿 / 图标）", "混合模式（日漫推荐：主体 + 内部细节）", "双阶段模式（单线底稿 → 描边补充）" });
        processingMode.SelectedIndex = 2;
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
        content.Controls.Add(orderInfo);
        content.Controls.Add(new Label { Text = "模拟打印预览（按实际画布比例适配）：", AutoSize = true, Margin = new Padding(3, 4, 3, 0) });
        content.Controls.Add(printPreview);
        content.Controls.Add(calibrationInfo);

        var row2 = NewRow();
        row2.Controls.Add(new Label { Text = "细节程度：", AutoSize = true, Padding = new Padding(0, 8, 0, 0) });
        row2.Controls.Add(detail);
        detail.ValueChanged += (_, _) => ScheduleGenerate();
        content.Controls.Add(row2);

        var row3 = NewRow();
        row3.Controls.Add(new Label { Text = "速度：", AutoSize = true, Padding = new Padding(0, 7, 0, 0) });
        speed.Items.AddRange(new object[] { "慢速", "正常", "快速", "极速" });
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
            Text = "开始后有 4 秒切回游戏。绘画期间：全局 F8 暂停/继续，F9 紧急停止；也可使用窗口内停止按钮。曲线使用分组 SendInput 轨迹；默认采用日漫中等细节线稿，模型在本机运行，不需要联网。",
            AutoSize = true, MaximumSize = new Size(450, 0), Margin = new Padding(3)
        });
        content.Controls.Add(status);

        captureTimer.Tick += (_, _) => FinishCapture();
        generateTimer.Tick += async (_, _) => { generateTimer.Stop(); await GenerateAsync(); };
        FormClosing += async (_, e) =>
        {
            // 正在绘画时先取消并等待后台任务退出，避免窗口关闭后释放暂停锁，
            // 导致后台线程卡死或抛出 ObjectDisposedException。
            if (!allowClose && cts != null)
            {
                e.Cancel = true;
                StopDrawing();
                while (cts != null && !IsDisposed)
                    await Task.Delay(40);
                if (!IsDisposed)
                {
                    allowClose = true;
                    Close();
                }
            }
        };
        FormClosed += (_, _) =>
        {
            captureTimer.Stop();
            generateTimer.Stop();
            StopDrawing();
            source?.Dispose();
            sourcePreview.Image?.Dispose();
            linePreview.Image?.Dispose();
            printPreview.Image?.Dispose();
            lock (sessionLock) { modelSession?.Dispose(); modelSession = null; animePartsSession?.Dispose(); animePartsSession = null; }
            pauseGate.Dispose();
        };
    }

    private static FlowLayoutPanel NewRow() => new()
    {
        AutoSize = true, WrapContents = true, FlowDirection = FlowDirection.LeftToRight,
        Margin = new Padding(0, 3, 0, 3), MaximumSize = new Size(455, 0)
    };

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        InstallKeyboardHook();
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        RemoveKeyboardHook();
        base.OnHandleDestroyed(e);
    }

    private void InstallKeyboardHook()
    {
        if (keyboardHook != IntPtr.Zero) return;
        keyboardProc = KeyboardHookCallback;
        keyboardHook = SetWindowsHookEx(WH_KEYBOARD_LL, keyboardProc, GetModuleHandle(null), 0);
        if (keyboardHook == IntPtr.Zero)
        {
            int error = Marshal.GetLastWin32Error();
            status.Text = $"状态：全局 F8/F9 快捷键初始化失败（错误 {error}），请尝试管理员身份运行。";
        }
        else
        {
            status.Text = "状态：全局快捷键已就绪（F8 暂停/继续，F9 停止）";
        }
    }

    private void RemoveKeyboardHook()
    {
        if (keyboardHook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(keyboardHook);
            keyboardHook = IntPtr.Zero;
        }
        keyboardProc = null;
        Interlocked.Exchange(ref f8KeyDown, 0);
        Interlocked.Exchange(ref f9KeyDown, 0);
    }

    private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && lParam != IntPtr.Zero)
        {
            int message = wParam.ToInt32();
            uint key = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam).vkCode;
            bool keyDown = message == WM_KEYDOWN || message == WM_SYSKEYDOWN;
            bool keyUp = message == WM_KEYUP || message == WM_SYSKEYUP;

            if (key == VK_F8)
            {
                if (keyDown && Interlocked.Exchange(ref f8KeyDown, 1) == 0) QueueHotkeyAction(true);
                else if (keyUp) Interlocked.Exchange(ref f8KeyDown, 0);
            }
            else if (key == VK_F9)
            {
                if (keyDown && Interlocked.Exchange(ref f9KeyDown, 1) == 0) QueueHotkeyAction(false);
                else if (keyUp) Interlocked.Exchange(ref f9KeyDown, 0);
            }
        }
        return CallNextHookEx(keyboardHook, nCode, wParam, lParam);
    }

    private void QueueHotkeyAction(bool pauseToggle)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try
        {
            BeginInvoke(new Action(() =>
            {
                if (IsDisposed || Disposing || cts == null) return;
                if (pauseToggle)
                {
                    paused = !paused;
                    if (paused)
                    {
                        pauseGate.Reset();
                        status.Text = "状态：已暂停（F8 继续，F9 停止）";
                    }
                    else
                    {
                        pauseGate.Set();
                        status.Text = "状态：继续绘制";
                    }
                }
                else
                {
                    StopDrawing();
                }
            }));
        }
        catch (InvalidOperationException) { }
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
            0 => $"状态：描边模式，正在运行主体识别和边缘提取（{modelFile}）…",
            1 => "状态：单线模式，正在执行 Otsu 二值化和骨架提取…",
            2 => $"状态：混合模式，正在提取 AI 主体和内部线稿（{modelFile}）…",
            3 => "状态：双阶段模式，先生成单线底稿，再补充描边细节…",
            _ => $"状态：混合模式，正在提取 AI 主体和内部线稿（{modelFile}）…"
        };
        try
        {
            var result = await Task.Run(() => GenerateStrokes(snapshot, modelFile, detailValue, mode));
            if (version != Volatile.Read(ref generationVersion)) return;
            strokes = result.Strokes;
            strokeWidth = result.Width;
            strokeHeight = result.Height;
            UpdateLinePreview();
            UpdatePrintPreview();
            int p1 = Math.Max(1, (int)Math.Ceiling(strokes.Count * 0.14));
            int p2 = Math.Max(p1, (int)Math.Ceiling(strokes.Count * 0.42));
            int p3 = Math.Max(p2, (int)Math.Ceiling(strokes.Count * 0.78));
            orderInfo.Text = $"绘画顺序：大轮廓 {p1} 笔 → 主要结构 {p2-p1} 笔 → 关键细节 {p3-p2} 笔 → 辅助细节 {strokes.Count-p3} 笔";
            status.Text = $"状态：线稿生成完成，已规划 {strokes.Count} 条笔画（{strokeWidth}×{strokeHeight}）";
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
        // 双阶段：先生成高分辨率单线底稿，再生成描边补充；统一坐标后过滤高度重合的重复线。
        if (mode == 3)
        {
            var baseResult = GenerateStrokes(original, modelFile, detailValue, 1);
            var outlineResult = GenerateStrokes(original, modelFile, detailValue, 0);
            double sx = baseResult.Width / (double)Math.Max(1, outlineResult.Width);
            double sy = baseResult.Height / (double)Math.Max(1, outlineResult.Height);
            bool[] occupied = new bool[baseResult.Width * baseResult.Height];
            foreach (var stroke in baseResult.Strokes)
                MarkStrokeNeighborhood(occupied, baseResult.Width, baseResult.Height, stroke, 6);

            var combined = new List<List<Point>>(baseResult.Strokes);
            foreach (var stroke in outlineResult.Strokes)
            {
                var mapped = stroke.Select(p => new Point(
                    Math.Clamp((int)Math.Round(p.X * sx), 0, baseResult.Width - 1),
                    Math.Clamp((int)Math.Round(p.Y * sy), 0, baseResult.Height - 1))).ToList();

                // 第二阶段不仅要避开底稿，也要避开已经接纳的描边线；
                // 否则同一张脸/同一条衣褶会被多条相邻边缘反复描黑。
                if (mapped.Count < 2 || IsMostlyCoveredByBase(mapped, occupied, baseResult.Width, baseResult.Height))
                    continue;

                combined.Add(mapped);
                MarkStrokeNeighborhood(occupied, baseResult.Width, baseResult.Height, mapped, 5);
            }
            // 不再全局重排：列表前半段必须完整画完单线底稿，后半段才补描边。
            return new StrokeResult { Strokes = combined, Width = baseResult.Width, Height = baseResult.Height };
        }
        // 单线模式保留更高的输入分辨率，减少放大画布时五官和发丝细节丢失；
        // 其他模式也小幅提高分辨率，但控制上限以兼顾处理速度和内存。
        // 适度提高处理分辨率：单线负责保留小五官，描边层保留饰品与外轮廓；
        // 采用 1600/1200 上限，避免 16GB 内存设备在多张临时掩膜上出现过高峰值。
        int maxProcessingSide = mode == 1 ? 1600 : 1200;
        double downscale = Math.Min(1.0, maxProcessingSide / (double)Math.Max(original.Width, original.Height));
        int w = Math.Max(5, (int)Math.Round(original.Width * downscale));
        int h = Math.Max(5, (int)Math.Round(original.Height * downscale));
        using var work = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (Graphics workGraphics = Graphics.FromImage(work))
        {
            workGraphics.Clear(Color.White);
            workGraphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            workGraphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            workGraphics.SmoothingMode = SmoothingMode.HighQuality;
            workGraphics.DrawImage(original, new Rectangle(0, 0, w, h));
        }

        byte[] gray = ReadGray(work);
        // 铅笔素描/灰度漫画先做纸面光照归一化：压低纸张底色与大面积铅笔铺灰，
        // 强化真正的细线；彩色图片仍走原始灰度流程，避免破坏色彩边界。
        bool grayscaleInput = IsMostlyGrayscale(work);
        byte[] analysisGray = grayscaleInput
            ? NormalizePencilSketch(gray, w, h)
            : gray;
        byte[]? animePartLabels = null;
        bool[]? diagnosticForeground = null;
        bool[]? diagnosticEdges = null;
        List<List<Point>> paths;
        if (mode == 0 || mode == 2)
        {
            // 描边/混合模式：AI 主体掩膜限制照片边缘范围，Canny 保留主要结构边缘。
            float[] mask = RunSegmentation(work, modelFile);
            // 动漫模式额外运行 7 类语义分割：头发、眼睛、嘴部、脸部、皮肤、衣服。
            // 模型异常时不影响原有主体分割流程，自动回退到原版边缘识别。
            if (modelFile.Equals("anime.onnx", StringComparison.OrdinalIgnoreCase))
            {
                try { animePartLabels = RunAnimePartSegmentation(work); }
                catch { animePartLabels = null; }
            }
            float[] softenedMask = SmoothMask(mask, w, h);
            bool[] foreground = new bool[w * h];
            // 细节滑块只适度放宽主体边界，避免高细节时把背景也大量纳入前景。
            float maskThreshold = 0.62f - (detailValue - 20) * (0.12f / 75f);
            for (int i = 0; i < foreground.Length; i++) foreground[i] = softenedMask[i] >= maskThreshold;
            RemoveTinyComponents(foreground, w, h, Math.Max(35, 75 - detailValue / 3));
            PruneForegroundComponents(foreground, w, h);
            // 先闭运算修补主体掩膜，再轻微扩张一圈，避免发丝、耳尖等边界被裁掉。
            CloseBinaryGaps(foreground, w, h);
            DilateBinary(foreground, w, h, 1);

            byte[] blurred = GaussianBlurGray(analysisGray, w, h);
            bool[] edge = CannyEdges(blurred, w, h, detailValue);
            // 描边模式只提取主体轮廓和主要结构以缩短处理时间；只有混合模式才额外跑细节边缘。
            if (mode == 2)
            {
                bool[] detailEdges = CannyEdges(blurred, w, h, Math.Max(38, detailValue + 2));
                for (int i = 0; i < edge.Length; i++)
                {
                    // 动漫语义分割时不再把头发内部纹理、皮肤阴影全部并入边缘图。
                    if (animePartLabels != null)
                    {
                        byte region = animePartLabels[i];
                        if (region == 0 || region == 1 || region == 5) continue;
                    }
                    edge[i] |= detailEdges[i];
                }
            }
            // 将主体外轮廓并入 Canny 结果，避免主体轮廓因为局部低对比而缺失。
            diagnosticForeground = foreground;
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
            CloseBinaryGaps(edge, w, h);
            RemoveTinyComponents(edge, w, h, Math.Max(5, 10 - detailValue / 20));
            diagnosticEdges = edge;
            paths = TraceGraphPaths(edge, w, h)
                .Where(p => p.Count >= 5 && PathLength(p) >= Math.Max(12, 17 - detailValue * 0.045))
                .Select(p => SimplifyPath(p, detailValue >= 75 ? 1.35 : 1.8))
                .Select(SmoothCurvePath)
                .Where(p => p.Count >= 2)
                .ToList();

            // 混合模式额外提取主体内部的单线结构（眼睛、嘴部、衣褶、动物纹理等），
            // 但严格限制在 AI 前景内，避免把整张背景转成杂乱线条。
            if (mode == 2)
            {
                int threshold = CalculateOtsuThreshold(analysisGray);
                bool[] innerLines = new bool[w * h];
                for (int i = 0; i < innerLines.Length; i++)
                    innerLines[i] = foreground[i] && analysisGray[i] < threshold;
                RemoveTinyComponents(innerLines, w, h, Math.Max(4, 8 - detailValue / 22));
                RemoveSolidBlobs(innerLines, w, h, Math.Max(160, (w * h) / 100));
                ThinBinaryImage(innerLines, w, h);
                RemoveTinyComponents(innerLines, w, h, Math.Max(4, 7 - detailValue / 28));
                var innerPaths = TraceGraphPaths(innerLines, w, h)
                    .Where(p => p.Count >= 4 && PathLength(p) >= Math.Max(7, 9 - detailValue * 0.02))
                    .Select(p => SimplifyPath(p, 1.35))
                    .Select(SmoothCurvePath)
                    .Where(p => p.Count >= 2);
                paths.AddRange(innerPaths);
            }
        }
        else
        {
            // 单线模式启用动漫部位分割：头发、脸部、眼睛、嘴部、皮肤分别筛选，
            // 避免脸部阴影纹理与铅笔交叉线覆盖五官。
            if (modelFile.Equals("anime.onnx", StringComparison.OrdinalIgnoreCase))
            {
                try { animePartLabels = RunAnimePartSegmentation(work); }
                catch { animePartLabels = null; }
            }

            // 单线模式：Otsu 自动阈值 + 连通域清理 + Zhang-Suen 骨架化。
            int threshold = CalculateOtsuThreshold(analysisGray);
            bool[] binary = new bool[w * h];
            for (int i = 0; i < binary.Length; i++) binary[i] = analysisGray[i] < threshold;

            // 只在动漫头发语义区域使用局部自适应阈值；脸部、五官、衣服继续沿用原单线算法。
            // OpenCV 处理失败时保留原始 Otsu 结果，确保旧流程可回退。
            if (animePartLabels != null)
            {
                try
                {
                    bool[] hairAdaptive = BuildHairAdaptiveBinary(analysisGray, animePartLabels, w, h);
                    for (int i = 0; i < binary.Length; i++)
                        if (animePartLabels[i] == 1) binary[i] = hairAdaptive[i];
                }
                catch { /* OpenCV/本地运行库异常时回退 Otsu，不影响绘画 */ }
            }
            RemoveTinyComponents(binary, w, h, Math.Max(3, 7 - detailValue / 25));
            // 实心大色块会产生冗长的内部骨架；先识别过大的实心区域并清除，
            // 让该模式主要处理线稿和轮廓，而不是把整片黑色区域画成蜘蛛网。
            RemoveSolidBlobs(binary, w, h, Math.Max(180, (w * h) / 90));
            ThinBinaryImage(binary, w, h);
            RemoveTinyComponents(binary, w, h, Math.Max(4, 7 - detailValue / 30));
            diagnosticEdges = binary;
            paths = TraceGraphPaths(binary, w, h)
                .Where(p => p.Count >= 4 && PathLength(p) >= Math.Max(8, 10 - detailValue * 0.02))
                .Select(p => SimplifyPath(p, 1.25))
                .Select(SmoothCurvePath)
                .Where(p => p.Count >= 2)
                .OrderByDescending(PathLength)
                .ToList();
        }

        // 动漫眼睛独立精修：只在眼睛语义掩膜内重新提取虹膜/眼眶边缘，
        // 并与现有路径做覆盖去重，避免把整张图的细节一起加密。
        if (animePartLabels != null)
        {
            try
            {
                AddAnimeEyeRefinementPaths(paths, analysisGray, animePartLabels, w, h, detailValue);
            }
            catch { /* 局部精修失败时保留原始识别结果 */ }
        }

        // 日漫中等细节：保留主体轮廓，同时按空间区域分配内部细节，
        // 避免旧版“全图只留 155/210 笔”把眼睛、发束和衣褶等短线一并删掉。
        paths = SimplifySketchPaths(paths, w, h, mode, detailValue, animePartLabels);

        // C 方案：先按笔画长度分层（大轮廓/主要结构/关键细节/辅助细节），
        // 再在每层内部用最近端点优先安排顺序，并在必要时反转笔画方向。
        paths = OrderStrokesByLayers(paths, w, h);
        SaveDiagnosticImages(mode, w, h, analysisGray, diagnosticEdges, diagnosticForeground, animePartLabels, paths);
        return new StrokeResult { Strokes = paths, Width = w, Height = h };
    }

    private static void SaveDiagnosticImages(
        int mode, int width, int height, byte[] gray, bool[]? edges,
        bool[]? foreground, byte[]? labels, List<List<Point>> paths)
    {
        try
        {
            string directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DrawGuessAutoPainter", "Diagnostics");
            Directory.CreateDirectory(directory);
            string prefix = mode == 0 ? "outline" : mode == 1 ? "singleline" : "mixed";

            using (var grayBitmap = new Bitmap(width, height, PixelFormat.Format24bppRgb))
            {
                for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    byte value = gray[y * width + x];
                    grayBitmap.SetPixel(x, y, Color.FromArgb(value, value, value));
                }
                grayBitmap.Save(Path.Combine(directory, prefix + "_01_gray.png"), ImageFormat.Png);
            }

            if (edges != null && edges.Length == width * height)
            {
                using var edgeBitmap = new Bitmap(width, height, PixelFormat.Format24bppRgb);
                for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                    edgeBitmap.SetPixel(x, y, edges[y * width + x] ? Color.Black : Color.White);
                edgeBitmap.Save(Path.Combine(directory, prefix + "_02_edges.png"), ImageFormat.Png);
            }

            if (foreground != null && foreground.Length == width * height)
            {
                using var maskBitmap = new Bitmap(width, height, PixelFormat.Format24bppRgb);
                for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    bool inside = foreground[y * width + x];
                    maskBitmap.SetPixel(x, y, inside ? Color.White : Color.Black);
                }
                maskBitmap.Save(Path.Combine(directory, prefix + "_03_subject_mask.png"), ImageFormat.Png);
            }

            if (labels != null && labels.Length == width * height)
            {
                Color[] palette =
                {
                    Color.Black, Color.FromArgb(35, 90, 220), Color.FromArgb(255, 70, 70),
                    Color.FromArgb(255, 180, 40), Color.FromArgb(255, 110, 180),
                    Color.FromArgb(80, 210, 210), Color.FromArgb(70, 180, 90)
                };
                using var semanticBitmap = new Bitmap(width, height, PixelFormat.Format24bppRgb);
                for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    byte label = labels[y * width + x];
                    semanticBitmap.SetPixel(x, y, palette[Math.Min(label, (byte)(palette.Length - 1))]);
                }
                semanticBitmap.Save(Path.Combine(directory, prefix + "_04_semantic_mask.png"), ImageFormat.Png);
            }

            using (var pathBitmap = new Bitmap(width, height, PixelFormat.Format24bppRgb))
            using (var graphics = Graphics.FromImage(pathBitmap))
            using (var pen = new Pen(Color.Black, 1.0f))
            {
                graphics.Clear(Color.White);
                graphics.SmoothingMode = SmoothingMode.None;
                foreach (var path in paths)
                    if (path.Count >= 2) graphics.DrawLines(pen, path.ToArray());
                pathBitmap.Save(Path.Combine(directory, prefix + "_05_final_paths.png"), ImageFormat.Png);
            }

            File.WriteAllText(Path.Combine(directory, "README.txt"),
                "DrawGuessAutoPainter diagnostic images.\r\n" +
                "01_gray: resized grayscale/normalized input.\r\n" +
                "02_edges: edge/binary image before path tracing.\r\n" +
                "03_subject_mask: IS-Net foreground mask (outline/mixed only).\r\n" +
                "04_semantic_mask: anime part labels; black=background, blue=hair, red=eyes, orange=mouth, pink=face, cyan=skin, green=clothes.\r\n" +
                "05_final_paths: paths after filtering and ordering.\r\n" +
                "Processing size: " + width + " x " + height + "\r\n");
        }
        catch (Exception ex)
        {
            // 诊断导出不能中断正常识别和绘画。
            System.Diagnostics.Debug.WriteLine("Diagnostic export failed: " + ex);
            try
            {
                MessageBox.Show(
                    "诊断图片导出失败：\r\n" + ex.Message + "\r\n\r\n保存位置：\r\n" +
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DrawGuessAutoPainter", "Diagnostics"),
                    "自动绘画器 - 诊断导出错误",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            }
            catch { /* UI 提示失败时仍不影响正常识别 */ }
        }
    }

    private static void MarkStrokeNeighborhood(bool[] mask, int width, int height, IReadOnlyList<Point> path, int radius)
    {
        foreach (var p in path)
        {
            for (int dy = -radius; dy <= radius; dy++)
            for (int dx = -radius; dx <= radius; dx++)
            {
                if (dx * dx + dy * dy > radius * radius) continue;
                int x = p.X + dx, y = p.Y + dy;
                if (x >= 0 && y >= 0 && x < width && y < height)
                    mask[y * width + x] = true;
            }
        }
    }

    private static bool IsMostlyCoveredByBase(IReadOnlyList<Point> path, bool[] occupied, int width, int height)
    {
        int samples = 0, covered = 0;
        int stride = Math.Max(1, path.Count / 24);
        for (int i = 0; i < path.Count; i += stride)
        {
            Point p = path[i];
            if (p.X < 0 || p.Y < 0 || p.X >= width || p.Y >= height) continue;
            samples++;
            if (occupied[p.Y * width + p.X]) covered++;
        }
        if (path.Count > 0)
        {
            Point p = path[^1];
            if (p.X >= 0 && p.Y >= 0 && p.X < width && p.Y < height)
            {
                samples++;
                if (occupied[p.Y * width + p.X]) covered++;
            }
        }
        return samples > 0 && covered / (double)samples >= 0.68;
    }

    private static List<List<Point>> SimplifySketchPaths(List<List<Point>> input, int width, int height, int mode, int detailValue, byte[]? animePartLabels = null)
    {
        // 动漫模式提高通用最短笔画长度到 15，过滤短碎线；
        // 眼睛与嘴部通过语义区域例外保留必要的小五官线条。
        double scale = Math.Sqrt((double)width * height);
        double minLength = animePartLabels != null ? 15.0 : Math.Max(6.5, scale * (detailValue >= 70 ? 0.0075 : 0.0095));
        double tolerance = detailValue >= 75 ? 1.05 : detailValue >= 45 ? 1.25 : 1.45;

        var candidates = input
            .Where(p => p != null && p.Count >= 3 &&
                (animePartLabels == null
                    ? PathLength(p) >= minLength
                    : MeetsAnimeMinimumLength(p, animePartLabels, width, minLength)) &&
                (animePartLabels == null || KeepAnimeRegionStroke(p, animePartLabels, width, height, detailValue, hairOnly: false)))
            .Select(p => SmoothCurvePath(SimplifyPath(p, tolerance)))
            .Where(p => p.Count >= 2 &&
                (animePartLabels == null
                    ? PathLength(p) >= minLength * 0.82
                    : MeetsAnimeMinimumLength(p, animePartLabels, width, minLength * 0.82)))
            .ToList();
        if (candidates.Count <= 420)
            return candidates.OrderByDescending(PathLength).ToList();

        // 保底优先保留完整的大轮廓和长结构线；其余名额按 6×6 空间网格分配，
        // 让主体不同部位都能留下细节，而不是只留下全图最长的几百条线。
        const int safetyLimit = 420; // 与后续最近端点排序的性能阈值匹配，不是日常的硬性删线目标。
        int structuralQuota = 150;
        var selected = candidates.OrderByDescending(PathLength).Take(structuralQuota).ToList();
        var selectedSet = new HashSet<List<Point>>(selected);
        var regions = new Dictionary<int, List<List<Point>>>();

        foreach (var path in candidates)
        {
            if (selectedSet.Contains(path)) continue;
            double cx = path.Average(pt => pt.X) / Math.Max(1.0, width - 1.0);
            double cy = path.Average(pt => pt.Y) / Math.Max(1.0, height - 1.0);
            int gx = Math.Clamp((int)(cx * 6), 0, 5);
            int gy = Math.Clamp((int)(cy * 6), 0, 5);
            int key = gy * 6 + gx;
            if (!regions.TryGetValue(key, out var bucket)) regions[key] = bucket = new List<List<Point>>();
            bucket.Add(path);
        }

        // 每个区域优先保留有一定长度、转折和曲率的笔画；短线不会被一概丢弃。
        int perRegion = Math.Max(5, (safetyLimit - structuralQuota) / 36);
        foreach (var bucket in regions.Values)
        {
            var ranked = bucket
                .Select(path => new { Path = path, Score = MangaDetailScore(path) })
                .OrderByDescending(item => item.Score)
                .Take(perRegion)
                .Select(item => item.Path);
            foreach (var path in ranked)
            {
                if (selected.Count >= safetyLimit) break;
                if (selectedSet.Add(path)) selected.Add(path);
            }
            if (selected.Count >= safetyLimit) break;
        }

        // 网格分配后若仍有空余名额，再从剩余细节中补足，避免主体集中在少数区域时浪费配额。
        if (selected.Count < safetyLimit)
        {
            foreach (var path in candidates.OrderByDescending(MangaDetailScore))
            {
                if (selected.Count >= safetyLimit) break;
                if (selectedSet.Add(path)) selected.Add(path);
            }
        }
        return selected.OrderByDescending(PathLength).ToList();
    }

    // 眼睛专用补充通道：Canny 只在模型标出的眼睛区域运行，
    // 让虹膜边缘/眼眶细节有独立阈值，不会增加头发、衣服和背景的碎线。
    private static void AddAnimeEyeRefinementPaths(
        List<List<Point>> paths, byte[] gray, byte[] labels, int width, int height, int detailValue)
    {
        if (gray.Length != width * height || labels.Length != gray.Length) return;
        bool hasEyePixels = labels.Any(label => label == 2);
        if (!hasEyePixels) return;

        byte[] blurred = GaussianBlurGray(gray, width, height);
        bool[] eyeEdges = CannyEdges(blurred, width, height, Math.Max(28, detailValue - 12));
        for (int i = 0; i < eyeEdges.Length; i++)
            eyeEdges[i] = eyeEdges[i] && labels[i] == 2;

        CloseBinaryGaps(eyeEdges, width, height);
        RemoveTinyComponents(eyeEdges, width, height, detailValue >= 70 ? 3 : 4);

        var existing = new bool[width * height];
        foreach (var path in paths)
            MarkStrokeNeighborhood(existing, width, height, path, 2);

        var eyePaths = TraceGraphPaths(eyeEdges, width, height)
            .Where(path => path.Count >= 3)
            .Select(path => SimplifyPath(path, 0.85))
            .Select(SmoothCurvePath)
            .Where(path =>
            {
                if (path.Count < 2) return false;
                double length = PathLength(path);
                double minX = path.Min(p => p.X), maxX = path.Max(p => p.X);
                double minY = path.Min(p => p.Y), maxY = path.Max(p => p.Y);
                double diagonal = Math.Sqrt(Math.Pow(maxX - minX, 2) + Math.Pow(maxY - minY, 2));
                return length >= 4.0 && length <= 110.0 && diagonal >= 2.5;
            })
            .ToList();

        foreach (var path in eyePaths)
        {
            if (!IsMostlyCoveredByBase(path, existing, width, height))
            {
                paths.Add(path);
                MarkStrokeNeighborhood(existing, width, height, path, 2);
            }
        }
    }

    // 小型闭合轮廓常见于耳饰、扣环、发饰和项链连接环。
    // 只对脸/皮肤/衣服语义区域开放，且要求有实际尺寸和闭合形态，避免保留单个噪点。
    private static bool IsCompactAccessoryStroke(List<Point> path, double length)
    {
        if (path.Count < 6 || length < 7.5) return false;
        double minX = path.Min(p => p.X), maxX = path.Max(p => p.X);
        double minY = path.Min(p => p.Y), maxY = path.Max(p => p.Y);
        double width = maxX - minX, height = maxY - minY;
        double diagonal = Math.Sqrt(width * width + height * height);
        if (diagonal < 4.0 || diagonal > 34.0) return false;
        double closure = DistanceSquared(path[0], path[^1]);
        return closure <= Math.Max(16.0, length * length * 0.04) &&
               length / Math.Max(1.0, diagonal) <= 5.5;
    }

    // 7 类标签：0 背景、1 头发、2 眼睛、3 嘴部、4 脸部、5 皮肤、6 衣服。
    // 发区压制短碎边缘，眼睛/嘴部保留更短的线，衣服只保留主要结构线。
    private static bool MeetsAnimeMinimumLength(List<Point> path, byte[] labels, int width, double generalMinimum)
    {
        // 采样路径上的语义标签，找出占比最高的区域；只给眼睛/嘴部保留短线例外。
        int[] votes = new int[7];
        int stride = Math.Max(1, path.Count / 24);
        for (int i = 0; i < path.Count; i += stride)
        {
            Point p = path[i];
            if (p.X < 0 || p.Y < 0 || p.X >= width || p.Y * width + p.X >= labels.Length) continue;
            byte label = labels[p.Y * width + p.X];
            if (label < votes.Length) votes[label]++;
        }

        int region = 0;
        for (int i = 1; i < votes.Length; i++)
            if (votes[i] > votes[region]) region = i;

        double minimum = region switch
        {
            2 => 7.0,  // 眼睛：保留眼眶与瞳孔关键线
            3 => 4.5,  // 嘴部：保留短小但必要的表情线
            _ => generalMinimum
        };
        return PathLength(path) >= minimum;
    }

    private static bool KeepAnimeRegionStroke(List<Point> path, byte[] labels, int width, int height, int detailValue, bool hairOnly = false)
    {
        int[] votes = new int[7];
        int stride = Math.Max(1, path.Count / 24);
        for (int i = 0; i < path.Count; i += stride)
        {
            Point p = path[i];
            if (p.X < 0 || p.Y < 0 || p.X >= width || p.Y >= height) continue;
            byte label = labels[p.Y * width + p.X];
            if (label < votes.Length) votes[label]++;
        }
        int region = 0;
        for (int i = 1; i < votes.Length; i++) if (votes[i] > votes[region]) region = i;
        double length = PathLength(path);
        // 动漫单线模式对所有语义区域做筛选：眼睛/嘴部保留关键短线，
        // 脸部与皮肤压制阴影纹理，衣服保留结构；不能只过滤头发而放任脸部噪声。
        if (hairOnly && region != 1) return true;
        // 过滤短小、锯齿状的发区碎片：优先保留能表达完整发束走向的长曲线。
        // 眼睛和嘴部继续保留短线，避免牺牲五官辨识度。
        // 标签 0 是背景：绝不把背景边缘当作绘画内容。
        if (region == 0) return false;
        if (region == 1)
        {
            // 头发只保留主发束：短碎发、局部高光边缘和纹理不进入画布。
            if (length < (detailValue >= 70 ? 18.0 : 21.0)) return false;
            double minX = path.Min(p => p.X), maxX = path.Max(p => p.X);
            double minY = path.Min(p => p.Y), maxY = path.Max(p => p.Y);
            double diagonal = Math.Sqrt((maxX - minX) * (maxX - minX) + (maxY - minY) * (maxY - minY));
            if (diagonal < 8.0 || length / Math.Max(1.0, diagonal) > 3.2) return false;
            return true;
        }
        // 眼睛区域容易把瞳孔高光、睫毛和虹膜边缘拆成大量短碎线。
        // 短眼线只保留形状相对稳定的路径；闭合小环（如瞳孔/饰品环）单独放行。
        double diagonalSize = Math.Sqrt(
            Math.Pow(path.Max(p => p.X) - path.Min(p => p.X), 2) +
            Math.Pow(path.Max(p => p.Y) - path.Min(p => p.Y), 2));
        double tortuosity = length / Math.Max(1.0, diagonalSize);
        bool compactLoop = path.Count >= 5 &&
            DistanceSquared(path[0], path[^1]) <= Math.Max(9.0, length * length * 0.025) &&
            diagonalSize >= 2.0;
        bool accessoryLoop = (region == 4 || region == 5 || region == 6) &&
            IsCompactAccessoryStroke(path, length);
        if (accessoryLoop) return true;
        return region switch
        {
            2 => compactLoop ? length >= 5.5 && diagonalSize <= 22.0
                : length >= 7.0 && diagonalSize <= 34.0 && tortuosity <= 2.15, // 眼睛只留紧凑、平顺的眼眶/瞳孔线
            3 => length >= 4.5 && length <= 28.0 && tortuosity <= 2.8, // 嘴部只留局部结构，避免长纹理穿过面部
            4 => length >= 14.0 && diagonalSize >= 8.0 && tortuosity <= 2.15, // 脸部只留完整、平顺的外轮廓
            5 => length >= 16.0 && tortuosity <= 2.0, // 皮肤区域强力压制铅笔阴影与交叉纹理
            6 => compactLoop ? length >= 5.5 : length >= 9.0, // 饰品环优先保留，衣褶仍过滤碎线
            _ => false
        };
    }

    private static double MangaDetailScore(List<Point> path)
    {
        double length = PathLength(path);
        double turning = 0;
        for (int i = 1; i < path.Count - 1; i++)
        {
            double ax = path[i].X - path[i - 1].X, ay = path[i].Y - path[i - 1].Y;
            double bx = path[i + 1].X - path[i].X, by = path[i + 1].Y - path[i].Y;
            double al = Math.Sqrt(ax * ax + ay * ay), bl = Math.Sqrt(bx * bx + by * by);
            if (al > 0.001 && bl > 0.001)
                turning += 1.0 - Math.Clamp((ax * bx + ay * by) / (al * bl), -1.0, 1.0);
        }
        // 长度保证结构线优先，转折度让眼角、发束、衣褶等短而有形的线条也能留下。
        return Math.Log(1.0 + length) * 2.0 + Math.Sqrt(turning) * 1.8 + Math.Min(path.Count, 80) * 0.012;
    }

    private static List<List<Point>> OrderStrokesByLayers(List<List<Point>> input, int width, int height)
    {
        var valid = input.Where(p => p != null && p.Count >= 2).ToList();
        if (valid.Count <= 1) return valid;

        // 以路径长度分位数划分层级，避免固定像素阈值对不同尺寸图片失效。
        var ranked = valid.Select((path, index) => new
        {
            Path = path, Index = index, Length = PathLength(path)
        }).OrderByDescending(x => x.Length).ToList();

        int n = ranked.Count;
        // 大量碎笔画时，逐笔寻找最近端点会退化为 O(n²)，识别时间会明显拉长。
        // 超过阈值直接沿用长度排序（本身已经按长到短排列），避免卡在排序阶段。
        if (n > 420) return ranked.Select(x => x.Path).ToList();
        int primaryEnd = Math.Max(1, (int)Math.Ceiling(n * 0.14));
        int structureEnd = Math.Max(primaryEnd, (int)Math.Ceiling(n * 0.42));
        int detailEnd = Math.Max(structureEnd, (int)Math.Ceiling(n * 0.78));

        var layers = new List<List<List<Point>>>(4)
        {
            ranked.Take(primaryEnd).Select(x => x.Path).ToList(),
            ranked.Skip(primaryEnd).Take(structureEnd-primaryEnd).Select(x => x.Path).ToList(),
            ranked.Skip(structureEnd).Take(detailEnd-structureEnd).Select(x => x.Path).ToList(),
            ranked.Skip(detailEnd).Select(x => x.Path).ToList()
        };

        var ordered = new List<List<Point>>(valid.Count);
        Point current = new(width / 2, height / 2);
        foreach (var layer in layers)
        {
            var layerRoute = new List<List<Point>>(layer.Count);
            while (layer.Count > 0)
            {
                int bestIndex = -1;
                bool reverse = false;
                double bestDistance = double.MaxValue;
                for (int i = 0; i < layer.Count; i++)
                {
                    var path = layer[i];
                    double start = DistanceSquared(current, path[0]);
                    double end = DistanceSquared(current, path[^1]);
                    double candidate = Math.Min(start, end);
                    if (candidate < bestDistance)
                    {
                        bestDistance = candidate;
                        bestIndex = i;
                        reverse = end < start;
                    }
                }

                var chosen = layer[bestIndex];
                layer.RemoveAt(bestIndex);
                if (reverse) chosen.Reverse();
                layerRoute.Add(chosen);
                current = chosen[^1];
            }

            // 最近端点贪心先给出稳定初始路线，再用有限轮 2-opt 消除明显的交叉空跑。
            // 仅调整同一优先级层内部的笔画顺序和方向，不跨层移动，不连接原本不相连的线。
            ImproveLayerRoute(layerRoute, maxPasses: 2);
            ordered.AddRange(layerRoute);
            if (layerRoute.Count > 0) current = layerRoute[^1][^1];
        }
        return ordered;
    }

    private static void ImproveLayerRoute(List<List<Point>> route, int maxPasses)
    {
        int count = route.Count;
        if (count < 4) return;

        for (int pass = 0; pass < maxPasses; pass++)
        {
            bool improved = false;
            for (int i = 0; i < count - 2; i++)
            {
                if (route[i].Count < 2) continue;
                for (int k = i + 1; k < count - 1; k++)
                {
                    if (route[k].Count < 2 || route[i + 1].Count < 2) continue;

                    // 原路线：A.end -> B.start，以及 C.end -> D.start。
                    // 反转 B..C 的访问顺序并逐笔反向后，连接变为 A.end -> C.end、
                    // B.start -> D.start。笔画本身的几何形状完全不变。
                    double oldCost =
                        DistanceSquared(route[i][^1], route[i + 1][0]) +
                        DistanceSquared(route[k][^1], route[k + 1][0]);
                    double newCost =
                        DistanceSquared(route[i][^1], route[k][^1]) +
                        DistanceSquared(route[i + 1][0], route[k + 1][0]);

                    if (newCost + 0.01 >= oldCost) continue;

                    route.Reverse(i + 1, k - i);
                    for (int j = i + 1; j <= k; j++)
                        route[j].Reverse();
                    improved = true;
                }
            }

            if (!improved) break;
        }
    }

    private static double DistanceSquared(Point a, Point b)
    {
        double dx = a.X - b.X, dy = a.Y - b.Y;
        return dx * dx + dy * dy;
    }

    private static bool IsMostlyGrayscale(Bitmap bitmap)
    {
        int samples = 0, graySamples = 0;
        int stepX = Math.Max(1, bitmap.Width / 48), stepY = Math.Max(1, bitmap.Height / 48);
        for (int y = 0; y < bitmap.Height; y += stepY)
        for (int x = 0; x < bitmap.Width; x += stepX)
        {
            Color c = bitmap.GetPixel(x, y);
            if (Math.Abs(c.R - c.G) <= 10 && Math.Abs(c.G - c.B) <= 10) graySamples++;
            samples++;
        }
        return samples > 0 && graySamples >= samples * 0.88;
    }

    private static byte[] StretchGrayContrast(byte[] gray)
    {
        int[] histogram = new int[256];
        foreach (byte value in gray) histogram[value]++;
        int count = gray.Length;
        int lowTarget = Math.Max(1, count / 100), highTarget = Math.Max(1, count - count / 100);
        int cumulative = 0, low = 0, high = 255;
        for (int i = 0; i < 256; i++) { cumulative += histogram[i]; if (cumulative >= lowTarget) { low = i; break; } }
        cumulative = 0;
        for (int i = 0; i < 256; i++) { cumulative += histogram[i]; if (cumulative >= highTarget) { high = i; break; } }
        if (high - low < 24) return gray;
        byte[] enhanced = new byte[gray.Length];
        float scale = 255f / (high - low);
        for (int i = 0; i < gray.Length; i++) enhanced[i] = (byte)Math.Clamp((int)Math.Round((gray[i] - low) * scale), 0, 255);
        return enhanced;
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

    private static byte[] NormalizePencilSketch(byte[] gray, int width, int height)
    {
        if (gray.Length != width * height)
            throw new ArgumentException("素描归一化输入尺寸不匹配。");

        using var source = new OpenCvSharp.Mat(height, width, OpenCvSharp.MatType.CV_8UC1);
        System.Runtime.InteropServices.Marshal.Copy(gray, 0, source.Data, gray.Length);

        // 大尺度形态学开运算估计纸面底色，再做 black-hat（底色 - 原图）。
        // 这样保留铅笔细线，同时削弱纸张阴影、扫描渐变和大面积灰色铺调。
        int kernelSize = Math.Clamp(Math.Min(width, height) / 18, 9, 31);
        if (kernelSize % 2 == 0) kernelSize++;
        using var kernel = OpenCvSharp.Cv2.GetStructuringElement(
            OpenCvSharp.MorphShapes.Ellipse,
            new OpenCvSharp.Size(kernelSize, kernelSize));
        using var background = new OpenCvSharp.Mat();
        using var ink = new OpenCvSharp.Mat();
        using var denoised = new OpenCvSharp.Mat();
        using var normalized = new OpenCvSharp.Mat();

        OpenCvSharp.Cv2.MorphologyEx(source, background, OpenCvSharp.MorphTypes.Open, kernel);
        OpenCvSharp.Cv2.Subtract(background, source, ink);
        OpenCvSharp.Cv2.GaussianBlur(ink, denoised, new OpenCvSharp.Size(3, 3), 0);
        OpenCvSharp.Cv2.Normalize(denoised, normalized, 0, 255, OpenCvSharp.NormTypes.MinMax);

        byte[] result = new byte[gray.Length];
        System.Runtime.InteropServices.Marshal.Copy(normalized.Data, result, 0, result.Length);
        // 下游统一使用“黑线为低值、白底为高值”的灰度约定。
        for (int i = 0; i < result.Length; i++) result[i] = (byte)(255 - result[i]);
        return result;
    }

    private static bool[] BuildHairAdaptiveBinary(byte[] gray, byte[] labels, int width, int height)
    {
        if (gray.Length != width * height || labels.Length != gray.Length)
            throw new ArgumentException("头发自适应阈值输入尺寸不匹配。");

        // 头发分区太少时不做局部增强，避免错误分割把背景误当头发。
        int hairPixels = labels.Count(label => label == 1);
        if (hairPixels < Math.Max(80, gray.Length / 500)) return new bool[gray.Length];

        using var source = new OpenCvSharp.Mat(height, width, OpenCvSharp.MatType.CV_8UC1);
        System.Runtime.InteropServices.Marshal.Copy(gray, 0, source.Data, gray.Length);
        using var adaptive = new OpenCvSharp.Mat();
        using var kernel = OpenCvSharp.Cv2.GetStructuringElement(
            OpenCvSharp.MorphShapes.Ellipse, new OpenCvSharp.Size(3, 3));

        // 高斯自适应阈值适合处理头发局部明暗变化；轻微闭运算连接被高光切断的发束边缘。
        OpenCvSharp.Cv2.AdaptiveThreshold(
            source, adaptive, 255,
            OpenCvSharp.AdaptiveThresholdTypes.GaussianC,
            OpenCvSharp.ThresholdTypes.BinaryInv, 25, 9);
        using var connected = new OpenCvSharp.Mat();
        OpenCvSharp.Cv2.MorphologyEx(adaptive, connected, OpenCvSharp.MorphTypes.Close, kernel);

        byte[] pixels = new byte[gray.Length];
        System.Runtime.InteropServices.Marshal.Copy(connected.Data, pixels, 0, pixels.Length);
        bool[] result = new bool[pixels.Length];
        for (int i = 0; i < pixels.Length; i++)
            result[i] = pixels[i] != 0;
        return result;
    }

    private byte[] RunAnimePartSegmentation(Bitmap image)
    {
        string modelPath = Path.Combine(AppContext.BaseDirectory, "Models", "face_unet.onnx");
        if (!File.Exists(modelPath)) throw new FileNotFoundException("找不到动漫五官分区模型 face_unet.onnx。", modelPath);
        const int size = 512;
        lock (sessionLock)
        {
            if (animePartsSession == null || !string.Equals(loadedAnimePartsPath, modelPath, StringComparison.OrdinalIgnoreCase))
            {
                animePartsSession?.Dispose();
                var options = new SessionOptions
                {
                    GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                    ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
                    IntraOpNumThreads = Math.Max(2, Math.Min(Environment.ProcessorCount, 6)),
                    InterOpNumThreads = 1
                };
                animePartsSession = new InferenceSession(modelPath, options);
                loadedAnimePartsPath = modelPath;
            }
            // 保持原图比例并居中补边，避免宽屏/竖图中的脸部被拉伸。模型输入为 RGB [0,1]。
            float scale = Math.Min(size / (float)image.Width, size / (float)image.Height);
            int rw = Math.Max(1, (int)Math.Round(image.Width * scale));
            int rh = Math.Max(1, (int)Math.Round(image.Height * scale));
            int ox = (size - rw) / 2, oy = (size - rh) / 2;
            using var inputBitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(inputBitmap))
            {
                g.Clear(Color.Black);
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                g.DrawImage(image, new Rectangle(ox, oy, rw, rh));
            }
            float[] inputData = BuildInputTensor(inputBitmap, size, true);
            string inputName = animePartsSession.InputMetadata.Keys.First();
            var tensor = new DenseTensor<float>(inputData, new[] { 1, 3, size, size });
            var input = NamedOnnxValue.CreateFromTensor(inputName, tensor);
            using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> outputs = animePartsSession.Run(new[] { input });
            var output = outputs.First().AsTensor<float>();
            int[] dims = output.Dimensions.ToArray();
            if (dims.Length != 4 || dims[1] != 7) throw new InvalidDataException("动漫五官模型输出形状不正确，预期 [1,7,H,W]。");
            int outH = dims[2], outW = dims[3];
            float[] raw = output.ToArray();
            int plane = outH * outW;
            byte[] labels = new byte[image.Width * image.Height];
            for (int y = 0; y < image.Height; y++)
            for (int x = 0; x < image.Width; x++)
            {
                float mx = (ox + (x + 0.5f) * scale) * outW / size;
                float my = (oy + (y + 0.5f) * scale) * outH / size;
                int px = Math.Clamp((int)Math.Round(mx), 0, outW - 1);
                int py = Math.Clamp((int)Math.Round(my), 0, outH - 1);
                int index = py * outW + px;
                int best = 0; float bestValue = raw[index];
                for (int c = 1; c < 7; c++)
                {
                    float value = raw[c * plane + index];
                    if (value > bestValue) { bestValue = value; best = c; }
                }
                labels[y * image.Width + x] = (byte)best;
            }
            return labels;
        }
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
                var options = new SessionOptions
                {
                    GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                    ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
                    IntraOpNumThreads = Math.Max(2, Math.Min(Environment.ProcessorCount, 8)),
                    InterOpNumThreads = 1
                };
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

    // 主体分割偶尔会在背景产生零散小区域；保留主要连通区域及足够大的附属区域。
    private static void PruneForegroundComponents(bool[] image, int width, int height)
    {
        bool[] seen = new bool[image.Length];
        var queue = new Queue<int>();
        var components = new List<List<int>>();
        for (int i = 0; i < image.Length; i++)
        {
            if (!image[i] || seen[i]) continue;
            var component = new List<int>();
            queue.Clear(); queue.Enqueue(i); seen[i] = true;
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
            components.Add(component);
        }
        if (components.Count <= 1) return;
        int largest = components.Max(c => c.Count);
        int keepAtLeast = Math.Max(24, (int)(largest * 0.012));
        foreach (var component in components)
            if (component.Count < keepAtLeast)
                foreach (int index in component) image[index] = false;
    }

    private static void DilateBinary(bool[] image, int width, int height, int radius)
    {
        if (radius <= 0) return;
        bool[] source = (bool[])image.Clone();
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int i = y * width + x;
            if (source[i]) continue;
            bool found = false;
            for (int dy = -radius; dy <= radius && !found; dy++)
            for (int dx = -radius; dx <= radius; dx++)
            {
                int nx = x + dx, ny = y + dy;
                if (nx < 0 || ny < 0 || nx >= width || ny >= height) continue;
                if (source[ny * width + nx]) { found = true; break; }
            }
            if (found) image[i] = true;
        }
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

    private void UpdatePrintPreview()
    {
        const int previewWidth = 340, previewHeight = 190, outerPadding = 10;
        var bmp = new Bitmap(previewWidth, previewHeight);
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.White);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var framePen = new Pen(Color.DimGray, 1.2f);
            using var innerPen = new Pen(Color.LightGray, 1f) { DashStyle = DashStyle.Dash };

            float frameX = 9, frameY = 8, frameW = previewWidth - 18, frameH = previewHeight - 16;
            g.DrawRectangle(framePen, frameX, frameY, frameW, frameH);

            if (topLeft.HasValue && bottomRight.HasValue &&
                bottomRight.Value.X > topLeft.Value.X && bottomRight.Value.Y > topLeft.Value.Y)
            {
                double targetW = bottomRight.Value.X - topLeft.Value.X;
                double targetH = bottomRight.Value.Y - topLeft.Value.Y;
                float pageScale = (float)Math.Min(frameW / targetW, frameH / targetH);
                float pageW = (float)(targetW * pageScale);
                float pageH = (float)(targetH * pageScale);
                float pageX = frameX + (frameW - pageW) / 2f;
                float pageY = frameY + (frameH - pageH) / 2f;
                g.DrawRectangle(framePen, pageX, pageY, pageW, pageH);

                float inset = Math.Max(2f, outerPadding * pageScale);
                float drawX = pageX + inset, drawY = pageY + inset;
                float drawW = Math.Max(1f, pageW - inset * 2f);
                float drawH = Math.Max(1f, pageH - inset * 2f);
                g.DrawRectangle(innerPen, drawX, drawY, drawW, drawH);

                if (strokeWidth > 0 && strokeHeight > 0 && strokes.Count > 0)
                {
                    float scale = Math.Min(drawW / strokeWidth, drawH / strokeHeight);
                    float ox = drawX + (drawW - strokeWidth * scale) / 2f;
                    float oy = drawY + (drawH - strokeHeight * scale) / 2f;
                    using var ink = new Pen(Color.Black, 1.05f);
                    foreach (var path in strokes)
                    {
                        if (path == null || path.Count < 2) continue;
                        var points = path.Select(pt => new PointF(ox + pt.X * scale, oy + pt.Y * scale)).ToArray();
                        g.DrawLines(ink, points);
                    }
                }
            }
            else
            {
                using var hintFont = new Font("Microsoft YaHei UI", 9f);
                using var hintBrush = new SolidBrush(Color.Gray);
                using var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                g.DrawString("先记录画布左上角和右下角", hintFont, hintBrush,
                    new RectangleF(frameX, frameY, frameW, frameH), format);
            }
        }

        var old = printPreview.Image;
        printPreview.Image = bmp;
        old?.Dispose();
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
        UpdatePrintPreview();
        if (topLeft.HasValue && bottomRight.HasValue)
        {
            int w = bottomRight.Value.X - topLeft.Value.X;
            int h = bottomRight.Value.Y - topLeft.Value.Y;
            calibrationInfo.Text = $"画布区域：{w} × {h} 像素（已记录左上角和右下角）";
        }
    }

    // 缺失的停止方法：供停止按钮、F9 和关闭窗口共用。
    private void StopDrawing()
    {
        var current = cts;
        if (current == null)
        {
            TryReleaseMouseButton();
            return;
        }

        try { if (!current.IsCancellationRequested) current.Cancel(); }
        catch (ObjectDisposedException) { }

        // 唤醒可能正在等待 F8 继续的绘画任务，让取消流程退出。
        try { pauseGate.Set(); }
        catch (ObjectDisposedException) { }

        // 立即抬笔；绘画任务的 finally 还会再次释放左键。
        TryReleaseMouseButton();
        paused = false;
        if (!IsDisposed && IsHandleCreated)
            status.Text = "状态：正在停止…";
    }

    private static List<Point> ResamplePath(IReadOnlyList<Point> points, double spacing)
    {
        if (points.Count <= 2) return points.ToList();
        var result = new List<Point> { points[0] };
        double carry = 0;
        Point last = points[0];
        for (int i = 1; i < points.Count; i++)
        {
            Point target = points[i];
            double dx = target.X - last.X, dy = target.Y - last.Y;
            double distance = Math.Sqrt(dx * dx + dy * dy);
            if (distance < 0.001) continue;
            double travelled = spacing - carry;
            while (travelled <= distance)
            {
                double t = travelled / distance;
                var sample = new Point(
                    (int)Math.Round(last.X + dx * t),
                    (int)Math.Round(last.Y + dy * t));
                if (sample != result[^1]) result.Add(sample);
                travelled += spacing;
            }
            carry = (carry + distance) % spacing;
            last = target;
        }
        if (result[^1] != points[^1]) result.Add(points[^1]);
        return result;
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

        int selectedSpeed = speed.SelectedIndex;
        // strokes 已按预览顺序排序；实际绘制直接使用同一顺序，不再二次排序。
        var paths = strokes.Where(s => s != null && s.Count >= 2)
            .Select(s => s.ToArray()).ToArray();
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
        // 2K 画布上不必每隔 2~3 屏幕像素注入一个事件；略增采样间距仍能保持顺滑曲线。
        // 关键优化：按小批次发送 SendInput，不再对每一个采样点都执行一次 Task.Delay。
        // 统一采用逐点节拍发送，避免 SendInput 将一大批点瞬间塞进游戏队列：
        // 旧版批量大小 2/3/4 会造成开头队列堆积，随后游戏限流，看起来先飞快再变慢。
        // 每个速度档从第一点到最后一点都使用同一固定节拍。
        int pressSettleMs = selectedSpeed switch { 0 => 8, 1 => 6, 2 => 4, _ => 3 };
        int strokeGapMs = selectedSpeed switch { 0 => 7, 1 => 5, 2 => 3, _ => 2 };
        int penUpTransitionMs = selectedSpeed switch { 0 => 8, 1 => 6, 2 => 4, _ => 3 };
        int moveBatchSize = 1;
        int moveBatchDelayMs = selectedSpeed switch { 0 => 8, 1 => 5, 2 => 3, _ => 2 };
        // 适当加密屏幕轨迹采样，减少大画布上曲线拐角和小细节被跨过的情况。
        // 仍按速度档控制事件数量，极速档不会骤然产生过密轨迹。
        double screenSampleSpacing = selectedSpeed switch { 0 => 3.4, 1 => 3.8, 2 => 4.2, _ => 4.6 };

        cts = new CancellationTokenSource();
        CancellationToken token = cts.Token;
        bool timerResolutionRaised = TimeBeginPeriod(1) == 0;
        paused = false;
        pauseGate.Set();
        // 最小化而不是 Hide：保持主窗体 HWND 不变，避免全局热键失去目标窗口。
        WindowState = FormWindowState.Minimized;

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
                SendMouseMove(resumePosition.X, resumePosition.Y);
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
                foreach (var sourcePath in paths)
                {
                    token.ThrowIfCancellationRequested();
                    pauseGate.Wait(token);
                    token.ThrowIfCancellationRequested();

                    // 先映射到屏幕坐标，再按屏幕像素间距重采样；不同画布缩放比例下
                    // 都能保持合适的曲线密度，避免放大画布时产生过多鼠标事件。
                    var screenPoints = sourcePath.Select(p => new Point(
                        (int)Math.Round(ox + p.X * scale),
                        (int)Math.Round(oy + p.Y * scale))).ToArray();
                    var path = ResamplePath(screenPoints, screenSampleSpacing).ToArray();
                    if (path.Length < 2) continue;

                    Point first = path[0];
                    SetLeftButton(false);
                    // 强制发送抬笔事件，并留出明确的抬笔窗口，再移动到下一笔起点。
                    // 这样即使游戏按帧轮询鼠标状态，也不会把上一笔末端与下一笔起点连起来。
                    SendMouseButton(false);
                    await Task.Delay(penUpTransitionMs, token);
                    SendMouseMove(first.X, first.Y);
                    await Task.Delay(pressSettleMs, token);
                    SetLeftButton(true);
                    await Task.Delay(pressSettleMs, token);

                    // 分组发送中间轨迹点：每组最多 4 点，组间只等待一次并检查热键状态。
                    // 避免几千个点各自 await Task.Delay(1) 后产生累积调度开销，导致越画越慢。
                    for (int i = 1; i < path.Length; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        await CheckPauseAsync(path[i]);
                        // 每次只投递一个位置，再等待固定节拍；不让游戏一次性消费积压的鼠标事件。
                        SendMouseMoves(path, i, 1);
                        await Task.Delay(moveBatchDelayMs, token);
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
            catch { TryReleaseMouseButton(); }
            TryReleaseMouseButton();
            if (timerResolutionRaised) TimeEndPeriod(1);

            if (!IsDisposed && !Disposing)
            {
                if (WindowState == FormWindowState.Minimized)
                    WindowState = FormWindowState.Normal;
                Activate();
                BringToFront();
            }

            cts?.Dispose();
            cts = null;
            paused = false;
            try { pauseGate.Set(); } catch (ObjectDisposedException) { }
        }
    }
}
