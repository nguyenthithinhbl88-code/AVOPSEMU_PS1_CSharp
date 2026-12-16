using AVOPSEMU.Core;

int fail = 0;
Cpu Run(int steps, params uint[] code)
{
    var bios = new byte[0x80000];
    Buffer.BlockCopy(code, 0, bios, 0, code.Length * 4);
    var c = new Cpu(new Bus(bios)); c.Reset();
    while (steps-- > 0) c.Step();
    return c;
}
void Check(string name, bool ok) { Console.WriteLine($"{(ok ? "OK  " : "FAIL")} {name}"); if (!ok) fail++; }

// CPU-01: sw 5 -> RAM; lw t1; đọc t1 ngay (cũ) rồi đọc lại (mới)
var c = Run(5, 0x24080005, 0xAC080000, 0x8C090000, 0x01205021, 0x01205821);
Check("load delay", c.R[10] == 0 && c.R[11] == 5);
// CPU-02: beq; delay slot vẫn chạy
c = Run(3, 0x10000002, 0x24080001, 0x24090001, 0x240A0001);
Check("branch delay", c.R[8] == 1 && c.R[9] == 0 && c.R[10] == 1);
// ADD tràn: lui; add
c = Run(2, 0x3C087FFF, 0x01084820);
Check("overflow", c.Pc == 0xBFC00180 && c.Cop0[14] == 0xBFC00004 && ((c.Cop0[13] >> 2) & 31) == 12);
// break: phải giữ lại lệnh và thanh ghi lúc lỗi
var crashBus = new Bus(new byte[0x80000]); var crashCpu = new Cpu(crashBus); crashCpu.Reset();
crashBus.Bios[2] = 0x07; crashBus.Bios[0] = 0x0D; // break 0x1C00
crashCpu.Step();
Check("crash dump", crashBus.Io.Diag.Crash is { } d && d.Contains("ngoại lệ 9 tại BFC00000") && d.Contains("BFC00000: 0007000D"));
// PERF: vòng lặp j tới chính nó; sau ~1,06 khung NTSC phải có đúng 1 VBlank, SPU sinh ≈ chu kỳ/768 mẫu
var perfBus = new Bus(new byte[0x80000]); var perfCpu = new Cpu(perfBus); perfCpu.Reset();
perfBus.Bios[2] = 0xF0; perfBus.Bios[3] = 0x0B; // j BFC00000 (0BF00000h), delay slot là nop
for (int i = 0; i < 300_000; i++) perfCpu.Step();
Check("perf vblank", perfBus.Io.VBlanks == 1 && perfCpu.Cycles >= Io.CyclesPerFrame);
Check("perf spu", Math.Abs(perfBus.Io.Spu.Generated - perfCpu.Cycles / 768) <= 1);
var perfGpu = perfBus.Io.Gpu; long f0 = perfGpu.Flips;
perfGpu.Gp1(0x05000400); perfGpu.Gp1(0x05000400); // đổi Y=1 rồi lặp lại cùng giá trị: chỉ tính 1 lần lật
Check("perf flip", perfGpu.Flips == f0 + 1);
var perfStats = new PerfMeter(perfCpu, perfBus.Io).Total();
Check("perf meter", perfStats.PeakDb == double.NegativeInfinity && perfStats.Seconds > 0);
// FRAME: ảnh chụp tại VBlank được công bố cho luồng giao diện
Check("frame published at vblank", perfBus.Io.Gpu.AcquireFrame().Seq == 1 && perfBus.Io.Gpu.AcquireFrame().Width == 320);
var fg = new Gpu(); var fv = fg.Vram;
for (int y = 0; y < 240; y++) for (int x = 0; x < 320; x++) fv[((500 + y) & 511) * 1024 + x] = (ushort)((x * 7 + y * 13) & 0x7FFF); // DispY=500 phải quấn vòng qua hàng 511
fg.Gp1(0x05000000 | 500 << 10);
fg.PublishFrame(5);
var before = new int[] { fg.Rgb(0, 0), fg.Rgb(319, 0), fg.Rgb(10, 15), fg.Rgb(0, 239), fg.Rgb(319, 239) };
for (int i = 0; i < fv.Length; i++) fv[i] = 0xFFFF; // VRAM đổi sau khi chụp: ảnh đã chụp không được đổi theo
var ff = fg.AcquireFrame();
Check("frame snapshot", ff.Seq == 5 && before.SequenceEqual(new[] { ff.Rgb(0, 0), ff.Rgb(319, 0), ff.Rgb(10, 15), ff.Rgb(0, 239), ff.Rgb(319, 239) }) && before[2] != 0xF8F8F8);
// 24 bit
var f24 = new Gpu(); for (int i = 0; i < 1024 * 8; i++) f24.Vram[i] = (ushort)(i * 31 + 7);
f24.Gp1(0x08000010 | 1); f24.Gp1(0x05000000 | 3); f24.PublishFrame(1);
var a24 = f24.AcquireFrame(); bool same24 = true;
for (int y = 0; y < 6; y++) for (int x = 0; x < 20; x++) if (a24.Rgb(x, y) != f24.Rgb(x, y)) same24 = false;
Check("frame snapshot 24-bit", same24 && a24.Color24);
// Không bao giờ thấy ảnh vẽ dở: luồng ghi tô nửa trên rồi nửa dưới bằng cùng một giá trị, công bố sau khi xong cả hai nửa
{
    var sg = new Gpu(); bool torn = false; int checkedFrames = 0; bool stop = false;
    var writer = new Thread(() =>
    {
        for (int k = 1; k <= 4000; k++)
        {
            ushort v = (ushort)(k & 0x7FFF);
            for (int y = 0; y < 120; y++) Array.Fill(sg.Vram, v, y * 1024, 320);
            Thread.Yield();
            for (int y = 120; y < 240; y++) Array.Fill(sg.Vram, v, y * 1024, 320);
            sg.PublishFrame(k);
        }
        Volatile.Write(ref stop, true);
    });
    var reader = new Thread(() =>
    {
        long lastSeq = 0;
        while (!Volatile.Read(ref stop))
        {
            var f = sg.AcquireFrame(); if (f.Seq == 0) continue;
            int top = f.Rgb(0, 0); Thread.Yield();
            if (f.Rgb(319, 239) != top || f.Rgb(0, 119) != top || f.Rgb(0, 120) != top || f.Seq < lastSeq) torn = true;
            lastSeq = f.Seq; checkedFrames++;
        }
    });
    writer.Start(); reader.Start(); writer.Join(); reader.Join();
    Check("frame never torn", !torn && checkedFrames > 0);
}
// CD: Setloc 00:02:01 -> ReadN -> đọc sector 1
var img = Path.GetTempFileName();
var raw = new byte[2352 * 2]; raw[2352 + 15] = 2; raw[2352 + 24] = 0x5A;
File.WriteAllBytes(img, raw);
var cd = new CdRom(); cd.Open(img);
long time = 0;
int Wait() { for (int i = 0; i < 100; i++) { cd.Tick(time += 100_000); cd.Write(0, 1); int f = cd.Read(3) & 7; if (f != 0) { cd.Write(3, 7); cd.Write(0, 0); return f; } } return 0; }
cd.Write(0, 0); cd.Write(2, 0); cd.Write(2, 2); cd.Write(2, 1); cd.Write(1, 2);
Check("cd setloc", Wait() == 3);
cd.Write(1, 6);
Check("cd readn", Wait() == 3 && Wait() == 1);
cd.Write(3, 0x80);
Check("cd data", cd.ReadData() == 0x5A);
// CD: phản hồi thứ hai của GetID không được đến ngay sau phản hồi đầu
cd = new CdRom(); cd.Open(img); cd.Write(0, 1); cd.Write(2, 0x1F); cd.Write(0, 0);
cd.Tick(time += 100_000); cd.Tick(time);
cd.Write(1, 0x1A); cd.Tick(time += 51_000); cd.Write(0, 1);
bool first = (cd.Read(3) & 7) == 3; cd.Write(3, 7); cd.Write(0, 0);
cd.Tick(time += 64); cd.Write(0, 1); bool early = (cd.Read(3) & 7) != 0; cd.Write(0, 0);
Check("cd getid", first && !early && Wait() == 2);
// CD: mục lục đĩa nhiều track từ file CUE
var cue = Path.GetTempFileName() + ".cue";
File.WriteAllText(cue, $"FILE \"{Path.GetFileName(img)}\" BINARY\n TRACK 01 MODE2/2352\n  INDEX 01 00:00:00\nFILE \"{Path.GetFileName(img)}\" BINARY\n TRACK 02 AUDIO\n  INDEX 01 00:00:01\n");
cd = new CdRom(); cd.Open(cue);
byte[] Ask(byte cmd, params byte[] args)
{
    cd.Write(0, 0); foreach (var a in args) cd.Write(2, a);
    cd.Write(1, cmd); cd.Tick(time += 100_000); cd.Write(0, 1);
    var r = new[] { cd.Read(1), cd.Read(1), cd.Read(1) };
    cd.Write(3, 7); cd.Write(0, 0); return r;
}
cd.Write(0, 1); cd.Write(2, 0x1F); cd.Tick(time += 100_000);
Check("cd gettn", Ask(0x13) is [_, 1, 2]);
Check("cd gettd", Ask(0x14, 2) is [_, 0, 2] && Ask(0x14, 0) is [_, 0, 2]);
// GTE: NCLIP và RTPS với ma trận đơn vị
var gte = new Gte();
gte.Write(12, 0); gte.Write(13, 10); gte.Write(14, 10u << 16); gte.Execute(0x06);
Check("gte nclip", gte.Read(24) == 100);
gte.Write(32, 0x1000); gte.Write(34, 0x1000); gte.Write(36, 0x1000); gte.Write(58, 100);
gte.Write(0, 10 | 20u << 16); gte.Write(1, 200); gte.Execute(0x80001);
Check("gte rtps", gte.Read(19) == 200 && (short)gte.Read(14) == 5 && gte.Read(14) >> 16 == 10);
// SIO0: hỏi tay cầm số ở cổng 1
var sio = new Sio { Buttons = PadButton.Cross | PadButton.Down };
long t = 0; int irqs = 0; var got = new List<uint>();
sio.Write(0x4A, 2, 0x1003);
foreach (byte tx in new byte[] { 0x01, 0x42, 0, 0, 0 })
{
    sio.Write(0x40, 1, tx);
    for (int i = 0; i < 40; i++) if (sio.Tick(t += 64)) irqs++;
    got.Add(sio.Read(0x40));
    sio.Write(0x4A, 2, 0x1013);
}
Check("pad poll", got.SequenceEqual(new uint[] { 0xFF, 0x41, 0x5A, 0xBF, 0xBF }) && irqs == 4);
// SPU: nạp sóng vuông lặp vô hạn, key on, phải có tiếng; key off phải tắt dần
var spuBus = new Bus(new byte[0x80000]); var spu = spuBus.Io.Spu;
void Reg(uint o, int v) => spu.Write(o, 2, (uint)v);
Reg(0x1A6, 0x200);                       // địa chỉ 1000h
Reg(0x1A8, 0x0700);                      // shift 0, cờ start + end + repeat
for (int i = 0; i < 7; i++) Reg(0x1A8, i < 3 ? 0x7777 : 0x9999);
Reg(0x1AA, 0xC000);
Reg(0x180, 0x3FFF); Reg(0x182, 0x3FFF); Reg(0x00, 0x3FFF); Reg(0x02, 0x3FFF);
Reg(0x04, 0x1000); Reg(0x06, 0x200); Reg(0x08, 0x000F); Reg(0x0A, 0x0000);
Reg(0x188, 1);
spu.Tick(768 * 1000);
var samples = new short[2000];
Check("spu tone", spu.Drain(samples) == 2000 && samples.Max() > 8000 && samples.Min() < -8000);
Check("spu endx", (spu.Read(0x19C) & 1) == 1);
Reg(0x18C, 1);
spu.Tick(768 * 2000);
Check("spu release", spu.Read(0x0C) % 0x10000 == 0);
// MDEC: một macroblock chỉ có DC (Y=100, không màu) qua DMA1 đang chờ rồi DMA0
var mdBus = new Bus(new byte[0x80000]); var io = mdBus.Io;
io.Write(0x820, 4, 0x40000001);                 // set_iqtab, sáng + màu
for (int i = 0; i < 32; i++) io.Write(0x820, 4, 0x08080808);
io.Write(0x820, 4, 0x60000000);                 // set_scale: chỉ cần hàng DC
for (int i = 0; i < 32; i++) io.Write(0x820, 4, i < 4 ? 0x5A825A82u : 0u);
uint[] stream = [0xFE000400, 0xFE000400, 0xFE000464, 0xFE000464, 0xFE000464, 0xFE000464];
for (int i = 0; i < stream.Length; i++) BitConverter.TryWriteBytes(mdBus.Ram.AsSpan(0x1000 + i * 4), stream[i]);
io.Write(0x90, 4, 0x2000); io.Write(0x94, 4, 0x00040020); io.Write(0x98, 4, 0x01000200); // DMA1: 128 word
Check("mdec dma1 waits", (io.Read(0x98) & 0x01000000) != 0);
io.Write(0x820, 4, 0x38000006);                 // decode 15 bit, 6 word
io.Write(0x80, 4, 0x1000); io.Write(0x84, 4, 0x00010006); io.Write(0x88, 4, 0x01000201);
Check("mdec decode", BitConverter.ToUInt32(mdBus.Ram, 0x2000) == 0x739C739C
    && BitConverter.ToUInt32(mdBus.Ram, 0x2000 + 127 * 4) == 0x739C739C);
Check("mdec done", (io.Read(0x98) & 0x01000000) == 0 && io.Read(0x824) == 0x8604FFFF);
// GPU: hai tam giác chung cạnh phủ kín hình vuông, không tô trùng (cộng màu); texture window
var gpu = new Gpu();
void Gp0(params uint[] words) { foreach (var w in words) gpu.Gp0(w); }
Gp0(0xE1000020, 0xE3000000, 0xE4000000 | 511u << 10 | 1023);     // chế độ B+F
Gp0(0x2A000008, 0x00000000, 0x00000010, 0x00100000, 0x00100010); // tứ giác 16x16 bán trong suốt
Check("gpu quad", Enumerable.Range(0, 256).All(i => gpu.Vram[i / 16 * 1024 + i % 16] == 1)
    && gpu.Vram[16] == 0 && gpu.Vram[16 * 1024] == 0);
for (int i = 0; i < 16; i++) gpu.Vram[256 * 1024 + 640 + i] = (ushort)(i + 1); // texture 15 bit tại (640,256)
Gp0(0xE100011A, 0xE2000001, 0x65000000, 100u << 16 | 100, 0, 1u << 16 | 16);    // cửa sổ: u bỏ bit 3
Check("gpu texture window", gpu.Vram[100 * 1024 + 100] == 1 && gpu.Vram[100 * 1024 + 108] == 1 && gpu.Vram[100 * 1024 + 109] == 2);
// Blit phải cho đúng điểm ảnh như Rgb ở mọi độ phân giải, 15 và 24 bit
var bg = new Gpu();
var rnd = new Random(1);
for (int i = 0; i < bg.Vram.Length; i++) bg.Vram[i] = (ushort)rnd.Next(65536);
var pixels = new int[640 * 480];
bool blitOk = true;
long seq = 0;
foreach (uint mode in new uint[] { 0, 1, 2, 3, 0x40, 0x25, 0x11, 0x37 })
{
    bg.Gp1(0x08000000 | mode); bg.Gp1(0x05000000 | 500u << 10 | 900); // vùng hiển thị vòng qua mép VRAM
    bg.PublishFrame(++seq);
    var fr = bg.AcquireFrame();
    fr.Blit(pixels, 640, 480);
    blitOk &= Enumerable.Range(0, pixels.Length).All(i => pixels[i] == fr.Rgb(i % 640 * fr.Width / 640, i / 640 * fr.Height / 480));
}
Check("gpu blit", blitOk);
// Giữ nhịp: đệm đúng mức thì chờ đúng một khung; đệm cạn thì không chờ; tụt quá xa thì không đuổi
var pace = new FramePacer();
Check("pacer period", Math.Abs(pace.Delay(10, 3584) - FramePacer.Period) < 1e-9);
Check("pacer low buffer", pace.Delay(10.01, 100) == 0);
Check("pacer resync", Math.Abs(pace.Delay(20, -1) - FramePacer.Period) < 1e-9);
return fail;
