using AVOPSEMU.Core;
using System.Diagnostics;
// Cùng phép đo như trước: luồng giả lập + luồng đọc bất đồng bộ. mode=live: đọc VRAM sống (cách WPF cũ); mode=snap: đọc ảnh chụp (cách mới)
string bios = args[0]; long maxCycles = long.Parse(args[1]); string mode = args[2]; int pauseUs = int.Parse(args[3]);
var bus = new Bus(File.ReadAllBytes(bios)); var cpu = new Cpu(bus); cpu.Reset(); var g = bus.Io.Gpu;
ulong HashLive() { int w = g.Width, h = g.Height; ulong x = 1469598103934665603UL; for (int y = 0; y < h; y++) for (int i = 0; i < w; i++) x = (x ^ (uint)g.Rgb(i, y)) * 1099511628211UL; return x ^ ((ulong)w << 40) ^ ((ulong)h << 52); }
ulong HashFrame(DisplayFrame f) { int w = f.Width, h = f.Height; ulong x = 1469598103934665603UL; for (int y = 0; y < h; y++) for (int i = 0; i < w; i++) x = (x ^ (uint)f.Rgb(i, y)) * 1099511628211UL; return x ^ ((ulong)w << 40) ^ ((ulong)h << 52); }
var seen = new HashSet<ulong>(); var reader = new List<(ulong h, long vb)>(); long done = 0; long frames = 0, newFrames = 0; long lastSeq = -1;
var t = new Thread(() =>
{
    var sw = Stopwatch.StartNew(); var rnd = new Random(7);
    while (Volatile.Read(ref done) == 0)
    {
        long vb0 = bus.Io.VBlanks; ulong h;
        if (mode == "live") h = HashLive();
        else { var f = g.AcquireFrame(); frames++; if (f.Seq == 0) { Thread.Sleep(1); continue; } if (f.Seq != lastSeq) { newFrames++; lastSeq = f.Seq; } h = HashFrame(f); }
        reader.Add((h, vb0));
        int us = pauseUs + rnd.Next(pauseUs); long end = sw.ElapsedTicks + us * Stopwatch.Frequency / 1_000_000; while (sw.ElapsedTicks < end) Thread.SpinWait(20);
    }
}) { IsBackground = true };
t.Start();
long lastVb = 0; var sw2 = Stopwatch.StartNew(); int vbs = 0;
while (cpu.Cycles < maxCycles)
{
    cpu.Step();
    if (bus.Io.VBlanks != lastVb) { lastVb = bus.Io.VBlanks; seen.Add(HashLive()); vbs++; }
}
Volatile.Write(ref done, 1); t.Join();
int unseen = reader.Count(r => !seen.Contains(r.h)); int u2 = 0, n2 = 0; foreach (var r in reader) if (r.vb >= 100) { n2++; if (!seen.Contains(r.h)) u2++; }
Console.WriteLine($"[{mode}] VBlank {vbs}, lần đọc {reader.Count}; ảnh KHÔNG TỪNG tồn tại tại VBlank: {unseen} ({100.0 * unseen / Math.Max(1, reader.Count):F2}%); từ VBlank 100: {u2}/{n2} ({100.0 * u2 / Math.Max(1, n2):F2}%)");
// chi phí chụp ảnh ở chế độ hiện tại (BIOS đang ở 640x480)
var sw3 = Stopwatch.StartNew(); for (int i = 0; i < 2000; i++) g.PublishFrame(1000 + i); sw3.Stop();
Console.WriteLine($"PublishFrame ({g.Width}x{g.Height}): {sw3.Elapsed.TotalMilliseconds / 2000:F3} ms/lần => ở 60 VBlank/s: {sw3.Elapsed.TotalMilliseconds / 2000 * 60:F1} ms/s");
