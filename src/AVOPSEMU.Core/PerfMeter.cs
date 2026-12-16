using System.Diagnostics;
using System.Globalization;
namespace AVOPSEMU.Core;

// Số đo trong một cửa sổ thời gian THỰC (giây đồng hồ), tính từ bộ đếm của Io/Gpu/Spu.
public readonly record struct PerfStats(
    double Seconds,
    double VBlankHz,      // VBlank ảo phát ra mỗi giây thực
    double FlipHz,        // lần đổi vùng hiển thị mỗi giây ≈ FPS của game (0 nếu game không lật đệm)
    double UiFps,         // số lần giao diện vẽ khung mỗi giây (chỉ có khi giao diện gọi Present)
    double CpuMHz,        // chu kỳ ảo mỗi giây thực
    double SpeedPercent,  // CpuMHz so với 33,8688 MHz
    double SpuGenHz,      // mẫu SPU sinh ra mỗi giây thực (chuẩn 44100)
    double AudioPlayHz,   // mẫu stereo thật đã đưa ra loa mỗi giây (0 nếu không có AudioOut)
    int BufferedFrames,   // mẫu stereo đang chờ trong vòng đệm
    long Dropped,         // mẫu bị bỏ vì vòng đệm đầy
    long Underruns,       // số lần loa cần dữ liệu mà vòng đệm cạn
    double PeakDb,        // đỉnh, dBFS (-∞ nếu im lặng)
    double RmsDb);        // RMS, dBFS

// Đo hiệu năng. Gọi Update() từ luồng giao diện (tối đa 1 lần/giây thực mới tính lại),
// Total() cho trung bình từ lúc tạo bộ đo. Bộ đo chỉ ĐỌC bộ đếm, không đổi hành vi giả lập.
public sealed class PerfMeter
{
    public const double CpuHz = 33_868_800, SampleHz = 44_100;
    public static readonly double ExpectedVBlankHz = CpuHz / Io.CyclesPerFrame;

    readonly record struct C(long Cycles, long VBlanks, long Flips, long Gen, long Ui, long SumSq, long Dropped, long Played, long Underruns);

    readonly Cpu cpu;
    readonly Io io;
    readonly Func<(long Played, long Underruns)>? audio;
    readonly long startTime;
    readonly C first;
    long prevTime, uiFrames;
    C prev;
    PerfStats last;
    int peakAll;

    // audio: tuỳ chọn, trả về (mẫu đã phát ra loa, số underrun) của lớp xuất âm thanh
    public PerfMeter(Cpu cpu, Io io, Func<(long Played, long Underruns)>? audio = null)
    {
        this.cpu = cpu; this.io = io; this.audio = audio;
        startTime = prevTime = Stopwatch.GetTimestamp();
        first = prev = Read();
    }

    // Giao diện gọi mỗi lần vẽ xong một khung lên cửa sổ
    public void Present() => Interlocked.Increment(ref uiFrames);

    C Read()
    {
        var (played, under) = audio?.Invoke() ?? default;
        var s = io.Spu;
        return new C(cpu.Cycles, io.VBlanks, io.Gpu.Flips, Volatile.Read(ref s.Generated), Volatile.Read(ref uiFrames),
            Volatile.Read(ref s.SumSq), Volatile.Read(ref s.Dropped), played, under);
    }

    static double Db(double v) => v <= 0 ? double.NegativeInfinity : 20 * Math.Log10(v / 32768);

    PerfStats Rates(C a, C b, double dt, int peak)
    {
        double Rate(long x, long y) => (y - x) / dt;
        long gen = b.Gen - a.Gen;
        double rms = gen > 0 ? Math.Sqrt((double)(b.SumSq - a.SumSq) / (2.0 * gen)) : 0;
        double mhz = Rate(a.Cycles, b.Cycles) / 1e6;
        return new PerfStats(dt, Rate(a.VBlanks, b.VBlanks), Rate(a.Flips, b.Flips), Rate(a.Ui, b.Ui), mhz, mhz * 1e6 / CpuHz * 100,
            Rate(a.Gen, b.Gen), Rate(a.Played, b.Played), io.Spu.Buffered, b.Dropped - a.Dropped, b.Underruns - a.Underruns, Db(peak), Db(rms));
    }

    // Số đo của ~1 giây gần nhất (đỉnh âm thanh được đặt lại sau mỗi cửa sổ)
    public PerfStats Update()
    {
        long now = Stopwatch.GetTimestamp();
        double dt = (now - prevTime) / (double)Stopwatch.Frequency;
        if (dt < 1.0) return last;
        var cur = Read();
        int peak = Interlocked.Exchange(ref io.Spu.PeakAbs, 0);
        if (peak > peakAll) peakAll = peak;
        last = Rates(prev, cur, dt, peak);
        prev = cur; prevTime = now;
        return last;
    }

    // Trung bình từ lúc tạo bộ đo (gồm cả thời gian tạm dừng nếu có)
    public PerfStats Total()
    {
        double dt = Math.Max((Stopwatch.GetTimestamp() - startTime) / (double)Stopwatch.Frequency, 1e-9);
        return Rates(first, Read(), dt, Math.Max(peakAll, Volatile.Read(ref io.Spu.PeakAbs)));
    }

    static string Dbs(double v) => double.IsNegativeInfinity(v) ? "-∞" : v.ToString("F1", CultureInfo.InvariantCulture);

    public static string Format(PerfStats s) => string.Create(CultureInfo.InvariantCulture,
        $"VBlank {s.VBlankHz:F2}/s (chuẩn NTSC ≈ {ExpectedVBlankHz:F2}) | Flip hiển thị {s.FlipHz:F1}/s (≈ FPS game) | FPS giao diện {s.UiFps:F1}\nTốc độ {s.SpeedPercent:F1}% ({s.CpuMHz:F2} / {CpuHz / 1e6:F2} MHz ảo)\nSPU sinh {s.SpuGenHz:F0}/s (chuẩn {SampleHz:F0}) | ra loa {s.AudioPlayHz:F0}/s | đệm {s.BufferedFrames} mẫu ({s.BufferedFrames * 1000.0 / SampleHz:F1} ms) | bỏ mẫu {s.Dropped} | underrun {s.Underruns} | đỉnh {Dbs(s.PeakDb)} dBFS, RMS {Dbs(s.RmsDb)} dBFS");

    public string Summary() => Format(Total());
}
