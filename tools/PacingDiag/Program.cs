// Mô phỏng giao diện: loa lấy 1024 mẫu mỗi ~23 ms, giao diện hỏi ảnh 60 lần/giây. Đếm số ảnh MỚI mà giao diện thấy.
// Chỉ là mô phỏng: không có WPF hay waveOut thật. Dùng: PacingDiag <bios.bin>
using System.Diagnostics;
using AVOPSEMU.Core;

foreach (var (name, sleepMs) in new[] { ("cũ, Sleep 16 ms", 16), ("cũ, Sleep 1 ms", 1), ("mới, giữ nhịp khung", 0) })
{
    var bus = new Bus(File.ReadAllBytes(args[0])); var cpu = new Cpu(bus); cpu.Reset();
    var spu = bus.Io.Spu;
    var trash = new short[0x8000];
    for (int i = 0; i < 400_000_000; i++) { cpu.Step(); if (i % 100_000 == 0) spu.Drain(trash); } // tới menu BIOS
    spu.Drain(trash);
    var clock = Stopwatch.StartNew();
    double Now() => clock.Elapsed.TotalSeconds;
    void Until(double t) { while (t - Now() > 0.0005) Thread.Sleep(1); }
    long a = bus.Io.VBlanks; double s0 = Now();
    for (int i = 0; i < 100_000_000; i++) { cpu.Step(); if (i % 100_000 == 0) spu.Drain(trash); }
    spu.Drain(trash);
    Console.Write($"[tối đa {(bus.Io.VBlanks - a) / (Now() - s0):F0} VBlank/s] ");
    clock.Restart();
    bool stop = false, count = false;
    long fresh = 0, underruns = 0, buffered = 0, blocks = 0;
    var emu = new Thread(() =>
    {
        var pacer = new FramePacer();
        while (!Volatile.Read(ref stop))
        {
            if (sleepMs > 0)
            {
                if (spu.Buffered > 4096) { Thread.Sleep(sleepMs); continue; }
                for (int i = 0; i < 100_000; i++) cpu.Step();
            }
            else
            {
                long v = bus.Io.VBlanks;
                while (bus.Io.VBlanks == v) for (int i = 0; i < 500; i++) cpu.Step();
                Until(Now() + pacer.Delay(Now(), spu.Buffered));
            }
        }
    });
    var speaker = new Thread(() =>
    {
        var buf = new short[2048];
        for (long k = 1; !Volatile.Read(ref stop); k++)
        {
            Until(k * 1024 / 44100.0);
            if (count) { buffered += spu.Buffered; blocks++; }
            if (spu.Drain(buf) < buf.Length && count) underruns++;
        }
    });
    var ui = new Thread(() =>
    {
        var pix = new int[640 * 480]; long seen = -1;
        for (long k = 1; !Volatile.Read(ref stop); k++)
        {
            Until(k / 60.0);
            var f = bus.Io.Gpu.AcquireFrame();
            if (f.Seq == seen) continue;
            seen = f.Seq; f.Blit(pix, 640, 480);
            if (count) fresh++;
        }
    });
    emu.Start(); speaker.Start(); ui.Start();
    Thread.Sleep(3000);
    long v0 = bus.Io.VBlanks; double t0 = Now(); count = true;
    Thread.Sleep(12000);
    count = false; double dt = Now() - t0; long vb = bus.Io.VBlanks - v0;
    stop = true; emu.Join(); speaker.Join(); ui.Join();
    Console.WriteLine($"{name,-22} VBlank {vb / dt:F1}/s | FPS giao diện {fresh / dt:F1} | underrun {underruns} | đệm TB {buffered / Math.Max(blocks, 1)} mẫu");
}
