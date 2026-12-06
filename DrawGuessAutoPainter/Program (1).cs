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

        // 缩小到合理尺寸，避免超大图片导致处理过慢。
        double factor = Math.Min(1.0, 850.0 / Math.Max(source.Width, source.Height));
        int w = Math.Max(5, (int)(source.Width * factor));
        int h = Math.Max(5, (int)(source.Height * factor));
        using var bmp = new Bitmap(source, new Size(w, h));
        byte[] gray = new byte[w * h];

        // 快速读取灰度图。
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
                int q = y * stride + x * 4;
                gray[y * w + x] = (byte)(0.299 * pixels[q + 2] + 0.587 * pixels[q + 1] + 0.114 * pixels[q]);
            }
        }
        finally { bmp.UnlockBits(data); }

        // 轻微平滑，降低照片纹理和压缩噪点带来的碎线。
        byte[] smooth = new byte[gray.Length];
        for (int y = 1; y < h - 1; y++)
        for (int x = 1; x < w - 1; x++)
        {
            int i = y * w + x;
            int sum = gray[i] * 4 + gray[i - 1] + gray[i + 1] +
                      gray[i - w] + gray[i + w] +
                      gray[i - w - 1] / 2 + gray[i - w + 1] / 2 +
                      gray[i + w - 1] / 2 + gray[i + w + 1] / 2;
            smooth[i] = (byte)(sum / 8);
        }

        // Sobel 边缘检测。细节滑块越高，阈值越低，保留的轮廓越多。
        bool[] edge = new bool[w * h];
        int threshold = 330 - detail.Value * 3;
        for (int y = 1; y < h - 1; y++)
        for (int x = 1; x < w - 1; x++)
        {
            int i = y * w + x;
            int gx = -smooth[i - w - 1] + smooth[i - w + 1]
                   - 2 * smooth[i - 1] + 2 * smooth[i + 1]
                   - smooth[i + w - 1] + smooth[i + w + 1];
            int gy = -smooth[i - w - 1] - 2 * smooth[i - w] - smooth[i - w + 1]
                   + smooth[i + w - 1] + 2 * smooth[i + w] + smooth[i + w + 1];
            edge[i] = gx * gx + gy * gy > threshold * threshold;
        }

        // Zhang-Suen 细化：把较粗的边缘压成近似单像素线条。
        ThinBinaryImage(edge, w, h);

        // 过滤极短的孤立噪点，再按 8 邻域连接关系追踪连续轮廓。
        RemoveTinyComponents(edge, w, h, 5);
        strokes = TraceContours(edge, w, h);

        // 过滤太短的路径，并把相邻像素路径轻微简化，降低鼠标移动次数。
        strokes = strokes
            .Where(path => path.Count >= 3 && PathLength(path) >= 5)
            .Select(path => SimplifyPath(path, 1.0))
            .Where(path => path.Count >= 2)
            .OrderByDescending(PathLength)
            .ToList();

        status.Text = $"状态：提取到 {strokes.Count} 条连续轮廓线";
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

                    bool p2 = image[i - width];
                    bool p3 = image[i - width + 1];
                    bool p4 = image[i + 1];
                    bool p5 = image[i + width + 1];
                    bool p6 = image[i + width];
                    bool p7 = image[i + width - 1];
                    bool p8 = image[i - 1];
                    bool p9 = image[i - width - 1];

                    bool[] n = { p2, p3, p4, p5, p6, p7, p8, p9 };
                    int count = n.Count(v => v);
                    if (count < 2 || count > 6) continue;

                    int transitions = 0;
                    for (int k = 0; k < 8; k++)
                        if (!n[k] && n[(k + 1) % 8]) transitions++;
                    if (transitions != 1) continue;

                    bool conditionA = phase == 0
                        ? !(p2 && p4 && p6) && !(p4 && p6 && p8)
                        : !(p2 && p4 && p8) && !(p2 && p6 && p8);
                    if (conditionA) remove.Add(i);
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
            queue.Clear();
            component.Clear();
            queue.Enqueue(i);
            seen[i] = true;

            while (queue.Count > 0)
            {
                int p = queue.Dequeue();
                component.Add(p);
                int x = p % width, y = p / width;
                for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    if (dx == 0 && dy == 0) continue;
                    int nx = x + dx, ny = y + dy;
                    if (nx < 0 || ny < 0 || nx >= width || ny >= height) continue;
                    int ni = ny * width + nx;
                    if (image[ni] && !seen[ni])
                    {
                        seen[ni] = true;
                        queue.Enqueue(ni);
                    }
                }
            }

            if (component.Count < minimumSize)
                foreach (int p in component) image[p] = false;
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

        // 先从端点和交叉点出发，路径遇到下一个节点时结束。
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
                    long nextKey = EdgeKey(current, candidate);
                    if (!visitedEdges.Add(nextKey)) break;
                    previous = current;
                    current = candidate;
                    path.Add(new Point(current % width, current / width));
                }

                if (path.Count >= 2) result.Add(path);
            }
        }

        // 再处理没有端点的闭合轮廓。
        for (int i = 0; i < image.Length; i++)
        {
            if (!image[i]) continue;
            foreach (int next in Neighbors(i))
            {
                long key = EdgeKey(i, next);
                if (visitedEdges.Contains(key)) continue;

                var path = new List<Point> { new(i % width, i / width) };
                int previous = i, current = next;
                visitedEdges.Add(key);
                path.Add(new Point(current % width, current / width));

                int guard = image.Length;
                while (current != i && guard-- > 0)
                {
                    var around = Neighbors(current);
                    int candidate = around.FirstOrDefault(n => n != previous && !visitedEdges.Contains(EdgeKey(current, n)), -1);
                    if (candidate < 0) break;
                    visitedEdges.Add(EdgeKey(current, candidate));
                    previous = current;
                    current = candidate;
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
            int dx = path[i].X - path[i - 1].X;
            int dy = path[i].Y - path[i - 1].Y;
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
            double dx = b.X - a.X, dy = b.Y - a.Y;
            double denom = dx * dx + dy * dy;
            double maxDistance = -1;
            int maxIndex = -1;

            for (int i = start + 1; i < end; i++)
            {
                double t = denom == 0 ? 0 :
                    Math.Clamp(((points[i].X - a.X) * dx + (points[i].Y - a.Y) * dy) / denom, 0, 1);
                double px = a.X + t * dx, py = a.Y + t * dy;
                double ex = points[i].X - px, ey = points[i].Y - py;
                double distance = ex * ex + ey * ey;
                if (distance > maxDistance) { maxDistance = distance; maxIndex = i; }
            }

            if (maxDistance > toleranceSquared && maxIndex > start)
            {
                keep[maxIndex] = true;
                stack.Push((start, maxIndex));
                stack.Push((maxIndex, end));
            }
        }

        var simplified = new List<Point>();
        for (int i = 0; i < points.Count; i++)
            if (keep[i]) simplified.Add(points[i]);
        return simplified;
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
