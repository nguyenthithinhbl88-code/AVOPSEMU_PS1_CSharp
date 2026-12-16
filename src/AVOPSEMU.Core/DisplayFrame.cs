namespace AVOPSEMU.Core;

// Ảnh hiển thị đã "chụp" từ VRAM tại VBlank. Luồng giả lập ghi khi chụp, rồi công bố qua Gpu.PublishFrame;
// sau đó chỉ luồng giao diện đọc (Gpu.AcquireFrame), nên không bao giờ thấy dữ liệu vẽ dở.
public sealed class DisplayFrame
{
    public long Seq;                    // số VBlank lúc chụp; 0 = chưa có ảnh
    public int Width, Height, DispX;
    public bool Color24;
    internal readonly ushort[] Rows = new ushort[1024 * 512]; // hàng thứ y của vùng hiển thị nằm ở Rows[y * 1024 ..]

    // Điểm ảnh 0x00RRGGBB; công thức giống Gpu.Rgb nhưng đọc từ ảnh đã chụp
    public int Rgb(int x, int y)
    {
        int line = y * 1024;
        if (!Color24)
        {
            int p = Rows[line + (DispX + x & 1023)];
            return (p & 31) << 19 | (p >> 5 & 31) << 11 | (p >> 10 & 31) << 3;
        }
        int o = DispX * 2 + x * 3;
        int Byte(int i) => Rows[line + (i / 2 & 1023)] >> (i % 2 * 8) & 255;
        return Byte(o) << 16 | Byte(o + 1) << 8 | Byte(o + 2);
    }

    // Co giãn cả ảnh vào dst (dw x dh, lấy mẫu gần nhất), cùng kết quả với gọi Rgb từng điểm.
    // Mỗi hàng nguồn chỉ đổi màu một lần: hàng đích lặp lại được chép khối.
    public void Blit(int[] dst, int dw, int dh)
    {
        if (Width == 0 || Height == 0) { Array.Clear(dst, 0, dw * dh); return; }
        Span<int> line = stackalloc int[1024];
        int prev = -1;
        for (int y = 0; y < dh; y++)
        {
            int sy = y * Height / dh, row = y * dw;
            if (sy == prev) { Array.Copy(dst, row - dw, dst, row, dw); continue; }
            prev = sy;
            for (int x = 0; x < Width; x++) line[x] = Rgb(x, sy);
            for (int x = 0; x < dw; x++) dst[row + x] = line[x * Width / dw];
        }
    }
}
