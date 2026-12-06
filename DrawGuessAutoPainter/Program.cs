using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

internal static class Program
{
    [STAThread] static void Main() { ApplicationConfiguration.Initialize(); Application.Run(new MainForm()); }
}

public sealed class MainForm : Form
{
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
    const uint DOWN = 0x0002, UP = 0x0004;

    readonly PictureBox preview = new() { Width = 360, Height = 230, SizeMode = PictureBoxSizeMode.Zoom, BorderStyle = BorderStyle.FixedSingle };
    readonly Label fileLabel = new() { AutoSize = true, Text = "尚未选择图片" };
    readonly Label status = new() { AutoSize = true, Text = "状态：等待操作" };
    readonly TrackBar detail = new() { Minimum = 20, Maximum = 95, Value = 55, TickFrequency = 15, Width = 260 };
    readonly ComboBox speed = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 100 };
    Bitmap? source;
    readonly List<List<Point>> strokes = new();
    Point? topLeft, bottomRight;
    bool captureTop, paused;
    readonly System.Windows.Forms.Timer captureTimer = new() { Interval = 3500 };
    CancellationTokenSource? cts;

    public MainForm()
    {
        Text = "Draw & Guess 自动绘画器"; Width = 650; Height = 650; MinimumSize = new Size(650, 650);
        var panel = new FlowLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(14), FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true };
        Controls.Add(panel);
        panel.Controls.Add(new Label { Text = "Draw & Guess 自动绘画器", Font = new Font("Microsoft YaHei UI", 16, FontStyle.Bold), AutoSize = true });
        panel.Controls.Add(new Label { Text = "上传图片 → 提取轮廓 → 校准画布 → 模拟鼠标绘画", AutoSize = true });
        var r1 = new FlowLayoutPanel { AutoSize = true };
        var open = new Button { Text = "选择图片", AutoSize = true }; open.Click += (_, _) => LoadImage();
        r1.Controls.Add(open); r1.Controls.Add(fileLabel); panel.Controls.Add(r1);
        panel.Controls.Add(preview);
        var r2 = new FlowLayoutPanel { AutoSize = true };
        r2.Controls.Add(new Label { Text = "细节程度：", AutoSize = true, Padding = new Padding(0, 8, 0, 0) });
        r2.Controls.Add(detail); detail.ValueChanged += (_, _) => Generate(); panel.Controls.Add(r2);
        var r3 = new FlowLayoutPanel { AutoSize = true };
        r3.Controls.Add(new Label { Text = "速度：", AutoSize = true, Padding = new Padding(0, 7, 0, 0) });
        speed.Items.AddRange(new object[] { "慢速", "正常", "快速" }); speed.SelectedIndex = 1; r3.Controls.Add(speed); panel.Controls.Add(r3);
        var r4 = new FlowLayoutPanel { AutoSize = true };
        var b1 = new Button { Text = "记录画布左上角", AutoSize = true };
        var b2 = new Button { Text = "记录画布右下角", AutoSize = true };
        b1.Click += (_, _) => BeginCapture(true); b2.Click += (_, _) => BeginCapture(false);
        r4.Controls.Add(b1); r4.Controls.Add(b2); panel.Controls.Add(r4);
        var r5 = new FlowLayoutPanel { AutoSize = true };
        var start = new Button { Text = "开始绘制", AutoSize = true };
        var stop = new Button { Text = "停止", AutoSize = true };
        start.Click += async (_, _) => await StartDrawing(); stop.Click += (_, _) => cts?.Cancel();
        r5.Controls.Add(start); r5.Controls.Add(stop); panel.Controls.Add(r5);
        panel.Controls.Add(new Label { Text = "校准时只框选白色画纸，不要包含左侧工具栏。", AutoSize = true });
        panel.Controls.Add(new Label { Text = "F8 暂停/继续，F9 停止。开始后有 4 秒切回游戏。", AutoSize = true });
        panel.Controls.Add(status);
        captureTimer.Tick += (_, _) => FinishCapture();
        KeyPreview = true;
        KeyDown += (_, e) => {
            if (e.KeyCode == Keys.F9) cts?.Cancel();
            if (e.KeyCode == Keys.F8 && cts != null) { paused = !paused; status.Text = paused ? "状态：已暂停（F8 继续）" : "状态：继续绘制"; }
        };
    }

    void LoadImage()
    {
        using var dlg = new OpenFileDialog { Filter = "图片|*.png;*.jpg;*.jpeg;*.bmp" };
        if (dlg.ShowDialog() != DialogResult.OK) return;
        source?.Dispose();
        using var tmp = new Bitmap(dlg.FileName); source = new Bitmap(tmp);
        preview.Image?.Dispose(); preview.Image = new Bitmap(source);
        fileLabel.Text = Path.GetFileName(dlg.FileName); Generate();
    }

    void Generate()
    {
        if (source == null) return;
        strokes.Clear();
        double factor = Math.Min(1.0, 700.0 / Math.Max(source.Width, source.Height));
        int w = Math.Max(3, (int)(source.Width * factor)), h = Math.Max(3, (int)(source.Height * factor));
        using var bmp = new Bitmap(source, new Size(w, h));
        byte[] gray = new byte[w * h];
        for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) {
            Color c = bmp.GetPixel(x, y); gray[y*w+x] = (byte)(0.299*c.R + 0.587*c.G + 0.114*c.B);
        }
        bool[] edge = new bool[w*h]; int threshold = 230 - detail.Value * 2;
        for (int y = 1; y < h-1; y++) for (int x = 1; x < w-1; x++) {
            int i = y*w+x;
            int gx = -gray[i-w-1] + gray[i-w+1] - 2*gray[i-1] + 2*gray[i+1] - gray[i+w-1] + gray[i+w+1];
            int gy = -gray[i-w-1] - 2*gray[i-w] - gray[i-w+1] + gray[i+w-1] + 2*gray[i+w] + gray[i+w+1];
            edge[i] = Math.Sqrt(gx*gx + gy*gy) > threshold;
        }
        for (int y = 1; y < h-1; y++) {
            int x = 1;
            while (x < w-1) {
                while (x < w-1 && !edge[y*w+x]) x++;
                int begin = x;
                while (x < w-1 && edge[y*w+x]) x++;
                if (x - begin >= 2) strokes.Add(new() { new Point(begin,y), new Point(x-1,y) });
            }
        }
        status.Text = $"状态：提取到 {strokes.Count} 段线条";
    }

    void BeginCapture(bool top)
    {
        captureTop = top; status.Text = "请切换到游戏，把鼠标放到画布" + (top ? "左上角" : "右下角") + "，3.5 秒后记录。";
        WindowState = FormWindowState.Minimized; captureTimer.Start();
    }
    void FinishCapture()
    {
        captureTimer.Stop(); GetCursorPos(out POINT p);
        if (captureTop) topLeft = new Point(p.X,p.Y); else bottomRight = new Point(p.X,p.Y);
        WindowState = FormWindowState.Normal;
        status.Text = $"已记录 {(captureTop ? "左上角" : "右下角")}：{p.X},{p.Y}";
    }

    async Task StartDrawing()
    {
        if (source == null || strokes.Count == 0) { MessageBox.Show("请先选择图片。"); return; }
        if (topLeft == null || bottomRight == null || bottomRight.Value.X <= topLeft.Value.X || bottomRight.Value.Y <= topLeft.Value.Y) { MessageBox.Show("请先正确校准画布。"); return; }
        cts = new CancellationTokenSource(); paused = false; var token = cts.Token;
        int cw = bottomRight.Value.X - topLeft.Value.X - 20, ch = bottomRight.Value.Y - topLeft.Value.Y - 20;
        double scale = Math.Min(cw/(double)source.Width, ch/(double)source.Height);
        double ox = topLeft.Value.X + 10 + (cw-source.Width*scale)/2, oy = topLeft.Value.Y + 10 + (ch-source.Height*scale)/2;
        int delay = speed.SelectedIndex switch { 0 => 12, 2 => 2, _ => 5 };
        Hide();
        try {
            await Task.Delay(4000, token);
            foreach (var stroke in strokes) {
                token.ThrowIfCancellationRequested();
                while (paused) await Task.Delay(100, token);
                for (int i=0; i<stroke.Count; i++) {
                    token.ThrowIfCancellationRequested();
                    while (paused) await Task.Delay(100, token);
                    int x=(int)(ox+stroke[i].X*scale), y=(int)(oy+stroke[i].Y*scale);
                    SetCursorPos(x,y);
                    if (i==0) mouse_event(DOWN,0,0,0,UIntPtr.Zero);
                    await Task.Delay(delay,token);
                }
                mouse_event(UP,0,0,0,UIntPtr.Zero);
            }
            status.Text = "状态：绘制完成";
        } catch (OperationCanceledException) { status.Text = "状态：已停止"; }
        finally { mouse_event(UP,0,0,0,UIntPtr.Zero); Show(); WindowState = FormWindowState.Normal; cts.Dispose(); cts = null; }
    }
}
