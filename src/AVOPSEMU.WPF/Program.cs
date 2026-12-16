using System.Collections.Concurrent;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AVOPSEMU.Core;

internal static class Program
{
    [System.Runtime.InteropServices.DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms);
    [System.Runtime.InteropServices.DllImport("winmm.dll")] static extern uint timeEndPeriod(uint ms);

    [STAThread]
    static void Main()
    {
        Cpu? cpu = null; Bus? bus = null; byte[]? bios = null;
        PerfMeter? meter = null;
        Task job = Task.CompletedTask;
        bool stop = true;
        string? disc = null;
        string error = "";
        var tty = new ConcurrentQueue<char>();
        using var audio = new AudioOut(() => Volatile.Read(ref stop) ? null : bus?.Io.Spu);
        PadButton held = 0;
        var keys = new Dictionary<Key, PadButton>
        {
            [Key.Up] = PadButton.Up, [Key.Down] = PadButton.Down, [Key.Left] = PadButton.Left, [Key.Right] = PadButton.Right,
            [Key.Z] = PadButton.Cross, [Key.X] = PadButton.Circle, [Key.A] = PadButton.Square, [Key.S] = PadButton.Triangle,
            [Key.Q] = PadButton.L1, [Key.W] = PadButton.R1, [Key.D1] = PadButton.L2, [Key.D2] = PadButton.R2,
            [Key.Enter] = PadButton.Start, [Key.Back] = PadButton.Select
        };
        TextBox Box() => new() { IsReadOnly = true, FontFamily = new FontFamily("Consolas"), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4) };
        var log = Box(); var regs = Box(); regs.Width = 260;
        var status = new TextBlock { Margin = new Thickness(6), Text = "Mở file BIOS để bắt đầu. Phím: mũi tên, Z=✕ X=○ A=□ S=△, Q/W=L1/R1, 1/2=L2/R2, Enter=Start, Backspace=Select." };
        var perfText = new TextBlock { Margin = new Thickness(6, 0, 6, 4), FontFamily = new FontFamily("Consolas"), FontSize = 11, TextWrapping = TextWrapping.Wrap };
        var bar = new ToolBar();
        var root = new DockPanel();
        void Dock_(UIElement e, Dock d) { DockPanel.SetDock(e, d); root.Children.Add(e); }
        Dock_(bar, Dock.Top); Dock_(status, Dock.Bottom); Dock_(perfText, Dock.Bottom); Dock_(regs, Dock.Right); var screen = new System.Windows.Media.Imaging.WriteableBitmap(640, 480, 96, 96, PixelFormats.Bgr32, null);
        var pix = new int[640 * 480];
        long shownSeq = -1;
        log.Height = 120; Dock_(log, Dock.Bottom); root.Children.Add(new Image { Source = screen, Stretch = Stretch.Uniform });

        async Task Stop() { Volatile.Write(ref stop, true); await job; }
        void Reset()
        {
            if (bios is null) return;
            bus = new Bus(bios); cpu = new Cpu(bus) { Tty = tty.Enqueue }; cpu.Reset();
            meter = new PerfMeter(cpu, bus.Io, () => (audio.Played, audio.Underruns));
            if (disc != null) bus.Io.Cd.Open(disc);
            bus.Io.Sio.Buttons = held;
            error = ""; tty.Clear(); log.Clear(); shownSeq = -1;
        }
        void Run()
        {
            if (cpu is null || !job.IsCompleted) return;
            stop = false; var c = cpu; var spu = bus!.Io.Spu;
            var io = bus.Io;
            job = Task.Factory.StartNew(() =>
            {
                // giữ nhịp theo đồng hồ từng VBlank (FramePacer); cần timer Windows mịn 1 ms
                var pacer = new FramePacer();
                var clock = System.Diagnostics.Stopwatch.StartNew();
                timeBeginPeriod(1);
                try
                {
                    while (!Volatile.Read(ref stop))
                    {
                        long vblank = io.VBlanks;
                        while (io.VBlanks == vblank && !Volatile.Read(ref stop))
                            for (int i = 0; i < 500; i++) c.Step();
                        double now = clock.Elapsed.TotalSeconds;
                        double until = now + pacer.Delay(now, audio.Ok ? spu.Buffered : -1);
                        while (until - clock.Elapsed.TotalSeconds > 0.0015 && !Volatile.Read(ref stop)) Thread.Sleep(1);
                    }
                }
                catch (Exception e) { error = e.Message; }
                finally { timeEndPeriod(1); }
            }, TaskCreationOptions.LongRunning);
        }
        void Button_(string text, Action a) { var b = new Button { Content = text, Padding = new Thickness(12, 4, 12, 4) }; b.Click += (_, _) => a(); bar.Items.Add(b); }
        Button_("Mở BIOS", async () =>
        {
            var d = new Microsoft.Win32.OpenFileDialog { Filter = "BIOS (*.bin)|*.bin" };
            if (d.ShowDialog() != true) return;
            var data = File.ReadAllBytes(d.FileName);
            if (data.Length != 0x80000) { MessageBox.Show("BIOS phải đúng 512 KB"); return; }
            await Stop(); bios = data; Reset(); Run();
        });
        Button_("Mở đĩa", async () =>
        {
            var d = new Microsoft.Win32.OpenFileDialog { Filter = "Đĩa (*.cue;*.bin)|*.cue;*.bin" };
            if (d.ShowDialog() != true) return;
            await Stop();
            try { new Bus(new byte[0x80000]).Io.Cd.Open(d.FileName); disc = d.FileName; Reset(); Run(); }
            catch (Exception e) { MessageBox.Show(e.Message); }
        });
        Button_("Lưu log", async () =>
        {
            if (cpu is null) return;
            await Stop();
            var path = Path.Combine(AppContext.BaseDirectory, "avopsemu.log");
            File.WriteAllText(path, bus!.Io.Diag.Report(cpu, bus) + "\n== Hiệu năng (trung bình từ lúc Reset, gồm cả lúc tạm dừng)\n" + meter?.Summary() + "\n");
            MessageBox.Show("Đã lưu " + path);
        });
        Button_("Chạy", Run);
        Button_("Tạm dừng", async () => await Stop());
        Button_("Reset", async () => { await Stop(); Reset(); });

        // Vẽ theo nhịp dựng hình của WPF. DispatcherTimer 16 ms dễ bị làm tròn theo nhịp hệ thống 15,6 ms (~32 FPS).
        var textClock = System.Diagnostics.Stopwatch.StartNew();
        var ttyBatch = new System.Text.StringBuilder();
        CompositionTarget.Rendering += (_, _) =>
        {
            // Chữ chỉ cập nhật 4 lần/giây: dựng lại TextBox/TextBlock mỗi khung tốn thời gian luồng giao diện
            bool text = textClock.ElapsedMilliseconds >= 250;
            if (text)
            {
                textClock.Restart();
                while (tty.TryDequeue(out var ch)) ttyBatch.Append(ch);
                if (ttyBatch.Length > 0) { log.AppendText(ttyBatch.ToString()); ttyBatch.Clear(); }
            }
            if (cpu is null) return;
            // Chỉ vẽ ảnh đã chụp tại VBlank (không đọc VRAM đang được luồng giả lập vẽ dở)
            var fr = bus!.Io.Gpu.AcquireFrame();
            bool fresh = fr.Seq != shownSeq;
            if (fresh)
            {
                shownSeq = fr.Seq;
                fr.Blit(pix, 640, 480);
                screen.WritePixels(new Int32Rect(0, 0, 640, 480), pix, 640 * 4, 0);
            }
            if (meter is { } m)
            {
                if (fresh) m.Present();
                var sample = m.Update();
                if (text) perfText.Text = PerfMeter.Format(sample);
            }
            if (!text) return;
            regs.Text = $"PC {cpu.Pc:X8}\nHI {cpu.Hi:X8}\nLO {cpu.Lo:X8}\nSR {cpu.Cop0[12]:X8}\n\n" + string.Join("\n", cpu.R.Select((v, i) => $"r{i,-2} {v:X8}"));
            status.Text = error != "" ? "Dừng: " + error : $"{(job.IsCompleted ? "Tạm dừng" : "Đang chạy")} | chu kỳ ≈ {cpu.Cycles:N0} | Z=✕ X=○ A=□ S=△ Enter=Start";
        };
        var window = new Window { Title = "AVOPSEMU", Width = 900, Height = 720, Content = root };
        void Apply() { if (bus != null) bus.Io.Sio.Buttons = held; }
        void OnKey(KeyEventArgs e, bool down)
        {
            var key = e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key;
            if (!keys.TryGetValue(key, out var b)) return;
            held = down ? held | b : held & ~b;
            Apply();
            e.Handled = true; // không để mũi tên/Enter điều khiển nút trên thanh công cụ
        }
        window.PreviewKeyDown += (_, e) => OnKey(e, true);
        window.PreviewKeyUp += (_, e) => OnKey(e, false);
        window.Deactivated += (_, _) => { held = 0; Apply(); }; // tránh kẹt phím khi chuyển cửa sổ
        new Application().Run(window);
        Volatile.Write(ref stop, true);
    }
}
