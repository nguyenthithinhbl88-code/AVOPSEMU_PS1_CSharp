using AVOPSEMU.Core;

if (args.Length < 1) { Console.WriteLine("Dùng: AVOPSEMU.App <bios.bin> [số lệnh]"); return 1; }
var bus = new Bus(File.ReadAllBytes(args[0]));
var cpu = new Cpu(bus) { Tty = Console.Write };
cpu.Reset();
if (args.Length > 2) bus.Io.Cd.Open(args[2]);
long max = args.Length > 1 ? long.Parse(args[1]) : 100_000_000;
var meter = new PerfMeter(cpu, bus.Io);
var pcm = new List<short>();
var chunk = new short[0x8000];
void Collect() { int n = bus.Io.Spu.Drain(chunk); pcm.AddRange(chunk.AsSpan(0, n)); }
try { for (long i = 0; i < max; i++) { if (i == max - 20_000_000) bus.Io.Diag.NewWindow(); cpu.Step(); if (i % 100_000 == 0) Collect(); } }
catch (NotSupportedException e) { Console.WriteLine($"\nDừng: {e.Message}"); }
Collect();
using (var wav = new BinaryWriter(File.Create("audio.wav")))
{
    int bytes = pcm.Count * 2;
    wav.Write("RIFF"u8); wav.Write(36 + bytes); wav.Write("WAVEfmt "u8);
    wav.Write(16); wav.Write((short)1); wav.Write((short)2); wav.Write(44100); wav.Write(44100 * 4); wav.Write((short)4); wav.Write((short)16);
    wav.Write("data"u8); wav.Write(bytes);
    foreach (var s in pcm) wav.Write(s);
}
Console.WriteLine($"\nĐã ghi audio.wav ({pcm.Count / 2 / 44100.0:F1} giây, đỉnh {pcm.Select(s => Math.Abs((int)s)).DefaultIfEmpty(0).Max()})");
var g = bus.Io.Gpu;
using (var img = File.Create("frame.ppm"))
{
    img.Write(System.Text.Encoding.ASCII.GetBytes($"P6 {g.Width} {g.Height} 255\n"));
    for (int y = 0; y < g.Height; y++)
        for (int x = 0; x < g.Width; x++)
        {
            int p = g.Rgb(x, y);
            img.Write([(byte)(p >> 16), (byte)(p >> 8), (byte)p]);
        }
}
Console.WriteLine($"\nPC={cpu.Pc:X8} chu kỳ≈{cpu.Cycles}");
var perf = meter.Summary();
Console.WriteLine("\n== Hiệu năng (trung bình cả lần chạy)\n" + perf);
File.WriteAllText("avopsemu.log", bus.Io.Diag.Report(cpu, bus) + "\n== Hiệu năng (trung bình cả lần chạy)\n" + perf + "\n");
Console.WriteLine("Đã ghi log: avopsemu.log");
return 0;
