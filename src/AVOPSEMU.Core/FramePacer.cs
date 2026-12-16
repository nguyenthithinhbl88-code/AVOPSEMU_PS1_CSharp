namespace AVOPSEMU.Core;

// Giữ nhịp luồng giả lập theo đồng hồ, mỗi lần một VBlank, để khung hình ra đều.
// Chờ theo vòng đệm âm thanh làm giả lập chạy dồn (loa lấy mỗi lần 1024 mẫu ≈ 1,4 khung), giao diện bỏ lỡ khung.
// Mức đệm chỉ dùng để chỉnh nhịp tối đa ±1% cho khớp đồng hồ loa.
public sealed class FramePacer
{
    public const double Period = Io.CyclesPerFrame / PerfMeter.CpuHz;
    const int Target = 3584, Low = 2048; // mẫu stereo
    double next = double.NaN;

    // Gọi sau mỗi VBlank. now: giây; buffered: mẫu đang chờ loa, -1 nếu không có loa. Trả về số giây cần đợi.
    public double Delay(double now, int buffered)
    {
        if (double.IsNaN(next) || now - next > 0.1) next = now; // mới chạy hoặc tụt quá xa: không đuổi theo
        if (buffered >= 0 && buffered < Low) { next = now; return 0; } // đệm sắp cạn: chạy ngay
        double adjust = buffered < 0 ? 0 : Math.Clamp((buffered - Target) / (double)Target * 0.02, -0.01, 0.01);
        next += Period * (1 + adjust);
        return Math.Max(0, next - now);
    }
}
