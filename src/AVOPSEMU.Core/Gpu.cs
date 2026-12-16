namespace AVOPSEMU.Core;

// Rasterizer phần mềm theo PSX-SPX. Vẽ theo từng đoạn ngang, nội suy cộng dồn (fixed point 16 bit).
// Chưa mô phỏng: texture cache, thời gian vẽ.
public sealed class Gpu
{
    public readonly ushort[] Vram = new ushort[1024 * 512];
    public int Frame, DispX, DispY, Width = 320, Height = 240;
    public long Flips; // số lần GP1(05h) đổi vị trí vùng hiển thị (lật đệm kép) ≈ số khung game
    public bool Color24; // chế độ hiển thị 24 bit (thường dùng khi phát phim)

    // Điểm ảnh trong vùng đang hiển thị, dạng 0x00RRGGBB
    public int Rgb(int x, int y)
    {
        int line = (DispY + y & 511) * 1024;
        if (!Color24)
        {
            int p = Vram[line + (DispX + x & 1023)];
            return (p & 31) << 19 | (p >> 5 & 31) << 11 | (p >> 10 & 31) << 3;
        }
        int o = DispX * 2 + x * 3;
        int Byte(int i) => Vram[line + (i / 2 & 1023)] >> (i % 2 * 8) & 255;
        return Byte(o) << 16 | Byte(o + 1) << 8 | Byte(o + 2);
    }

    // Bộ đệm ba không khoá: luồng giả lập chụp tại VBlank, luồng giao diện lấy ảnh mới nhất.
    // writeIdx chỉ do luồng giả lập dùng, readIdx chỉ do luồng giao diện dùng, ready là khung đã công bố (bit 2 = chưa ai lấy).
    readonly DisplayFrame[] frames = [new(), new(), new()];
    int writeIdx, readIdx = 2, ready = 1;
    const int NewFlag = 4;

    // Gọi trên luồng giả lập tại VBlank, lúc không có lệnh vẽ nào đang chạy dở
    public void PublishFrame(long seq)
    {
        var f = frames[writeIdx];
        int h = Height, dy = DispY;
        f.Width = Width; f.Height = h; f.DispX = DispX; f.Color24 = Color24; f.Seq = seq;
        for (int y = 0; y < h; y++) Array.Copy(Vram, (dy + y & 511) * 1024, f.Rows, y * 1024, 1024);
        writeIdx = Interlocked.Exchange(ref ready, writeIdx | NewFlag) & 3;
    }

    // Chỉ gọi từ MỘT luồng giao diện. Ảnh trả về không bị ghi đè cho tới lần gọi tiếp theo.
    public DisplayFrame AcquireFrame()
    {
        if ((Volatile.Read(ref ready) & NewFlag) != 0) readIdx = Interlocked.Exchange(ref ready, readIdx) & 3;
        return frames[readIdx];
    }

    public uint Status => 0x1C002000 | (uint)(Frame & 1) << 31;
    readonly List<uint> f = new();
    int x0, y0, x1 = 1023, y1 = 511, ox, oy, mask;
    uint page;
    bool checkMask;
    int winAndU = 255, winOrU, winAndV = 255, winOrV; // texture window (E2h)
    // trạng thái của hình đang vẽ, tính một lần cho mỗi hình
    bool textured, raw, semi, dither;
    int texX, texY, depth, blend, clutX, clutRow;
    readonly V[] verts = new V[4];
    static readonly sbyte[] DitherTable = [-4, 0, -3, 1, 2, -2, 3, -1, -3, 1, -4, 0, 3, -1, 2, -2];
    int lx, ly, lw, lh, li, ln, rx, ry, rw, ri, rn;

    record struct V(int X, int Y, int R, int G, int B, int U, int Vt);
    static int S11(uint v) => (int)(v << 21) >> 21;
    V Vert(uint xy, uint c, uint uv) => new(S11(xy) + ox, S11(xy >> 16) + oy, (int)c & 255, (int)(c >> 8) & 255, (int)(c >> 16) & 255, (int)uv & 255, (int)(uv >> 8) & 255);
    ref ushort At(int x, int y) => ref Vram[(y & 511) * 1024 + (x & 1023)];

    public void Gp1(uint v)
    {
        switch (v >> 24)
        {
            case 0: f.Clear(); ln = 0; page = 0; mask = 0; checkMask = false; winAndU = winAndV = 255; winOrU = winOrV = 0; break;
            case 1: f.Clear(); ln = 0; break;
            case 5: { int nx = (int)v & 1023, ny = (int)(v >> 10) & 511; if (nx != DispX || ny != DispY) Flips++; DispX = nx; DispY = ny; break; }
            case 8: Color24 = (v & 16) != 0; Width = (v & 64) != 0 ? 368 : new[] { 256, 320, 512, 640 }[v & 3]; Height = (v & 0x24) == 0x24 ? 480 : 240; break;
        }
    }

    public uint Read()
    {
        uint v = 0;
        for (int k = 0; k < 2 && ri < rn; k++, ri++) v |= (uint)At(rx + ri % rw, ry + ri / rw) << (16 * k);
        return v;
    }

    public void Gp0(uint v)
    {
        if (li < ln)
        {
            for (int k = 0; k < 2 && li < ln; k++, li++) Copy(lx + li % lw, ly + li / lw, (ushort)(v >> (16 * k)));
            return;
        }
        f.Add(v);
        uint c = f[0]; int op = (int)(c >> 24), type = op >> 5;
        bool g = (op & 16) != 0, q = (op & 8) != 0, tex = (op & 4) != 0;
        if (type == 2 && q) // polyline
        {
            if (f.Count > (g ? 4 : 3) && (v & 0xF000F000) == 0x50005000)
            {
                for (int k = 1; k + (g ? 3 : 2) < f.Count; k += g ? 2 : 1)
                    Line(Vert(f[k], c, 0), Vert(f[k + (g ? 2 : 1)], c, 0), op);
                f.Clear();
            }
            return;
        }
        int need = type switch
        {
            1 => 1 + (q ? 4 : 3) * (1 + (tex ? 1 : 0) + (g ? 1 : 0)) - (g ? 1 : 0),
            2 => g ? 4 : 3,
            3 => 2 + (tex ? 1 : 0) + ((op >> 3 & 3) == 0 ? 1 : 0),
            4 => 4, 5 or 6 => 3, _ => op == 2 ? 3 : 1
        };
        if (f.Count < need) return;
        int X(uint p) => (int)p & 1023; int Y(uint p) => (int)(p >> 16) & 511;
        int W(uint p) => (((int)p - 1) & 1023) + 1; int H(uint p) => (((int)(p >> 16) - 1) & 511) + 1;
        if (type == 1)
        {
            var p = verts; int clut = 0, i = 1; uint col = c;
            for (int k = 0; k < (q ? 4 : 3); k++)
            {
                if (g && k > 0) col = f[i++];
                uint xy = f[i++], uv = tex ? f[i++] : 0;
                if (tex && k == 0) clut = (int)(uv >> 16);
                if (tex && k == 1) page = (page & ~0x1FFu) | (uv >> 16 & 0x1FF);
                p[k] = Vert(xy, col, uv);
            }
            Setup(op, clut);
            // dither chỉ áp dụng cho đa giác gouraud hoặc trộn màu texture
            dither = (page & 0x200) != 0 && (g || textured && !raw);
            Tri(p[0], p[1], p[2], g); if (q) Tri(p[1], p[2], p[3], g);
        }
        else if (type == 2) Line(Vert(f[1], c, 0), Vert(f[g ? 3 : 2], g ? f[2] : c, 0), op);
        else if (type == 3)
        {
            var o = Vert(f[1], c, tex ? f[2] : 0);
            int clut = tex ? (int)(f[2] >> 16) : 0, size = (op >> 3 & 3) switch { 1 => 1, 2 => 8, 3 => 16, _ => 0 };
            int w = size != 0 ? size : (int)f[^1] & 1023, h = size != 0 ? size : (int)(f[^1] >> 16) & 511;
            Setup(op, clut);
            Rect(o, w, h);
        }
        else if (type == 4)
            for (int y = 0; y < H(f[3]); y++)
                for (int x = 0; x < W(f[3]); x++) Copy(X(f[2]) + x, Y(f[2]) + y, At(X(f[1]) + x, Y(f[1]) + y));
        else if (type == 5) { lx = X(f[1]); ly = Y(f[1]); lw = W(f[2]); lh = H(f[2]); li = 0; ln = lw * lh; }
        else if (type == 6) { rx = X(f[1]); ry = Y(f[1]); rw = W(f[2]); ri = 0; rn = rw * H(f[2]); }
        else if (op == 2)
        {
            ushort px = (ushort)((c >> 3 & 31) | (c >> 11 & 31) << 5 | (c >> 19 & 31) << 10);
            int left = (int)f[1] & 0x3F0, width = ((int)f[2] & 1023) + 15 & ~15, height = (int)(f[2] >> 16) & 511;
            for (int y = 0; y < height; y++)
                if (left + width <= 1024) Vram.AsSpan((Y(f[1]) + y & 511) * 1024 + left, width).Fill(px);
                else for (int x = 0; x < width; x++) At(left + x, Y(f[1]) + y) = px;
        }
        else if (op == 0xE1) page = c & 0x3FFF;
        else if (op == 0xE2)
        {
            int mx = (int)c & 31, my = (int)(c >> 5) & 31;
            winAndU = 255 & ~(mx * 8); winOrU = ((int)(c >> 10) & mx) * 8;
            winAndV = 255 & ~(my * 8); winOrV = ((int)(c >> 15) & my) * 8;
        }
        else if (op == 0xE3) { x0 = (int)c & 1023; y0 = (int)(c >> 10) & 511; }
        else if (op == 0xE4) { x1 = (int)c & 1023; y1 = (int)(c >> 10) & 511; }
        else if (op == 0xE5) { ox = S11(c); oy = S11(c >> 11); }
        else if (op == 0xE6) { mask = (c & 1) != 0 ? 0x8000 : 0; checkMask = (c & 2) != 0; }
        f.Clear();
    }

    // ghi cho các lệnh chép VRAM: chịu ảnh hưởng của mask
    void Copy(int x, int y, ushort v)
    {
        ref ushort d = ref At(x, y);
        if (!checkMask || (d & 0x8000) == 0) d = (ushort)(v | mask);
    }

    void Setup(int op, int clut)
    {
        textured = (op & 4) != 0 && op >> 5 != 2;
        raw = textured && (op & 1) != 0;
        semi = (op & 2) != 0;
        dither = false;
        blend = (int)(page >> 5 & 3);
        depth = (int)(page >> 7 & 3);
        texX = (int)(page & 15) * 64; texY = (int)(page >> 4 & 1) * 256;
        clutX = (clut & 63) * 16; clutRow = (clut >> 6 & 511) * 1024;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    int Texel(int u, int v)
    {
        u = u & winAndU | winOrU; v = v & winAndV | winOrV;
        int row = (texY + v) * 1024;
        if (depth >= 2) return Vram[row + (texX + u & 1023)];
        int index = depth == 0
            ? Vram[row + (texX + (u >> 2) & 1023)] >> ((u & 3) * 4) & 15
            : Vram[row + (texX + (u >> 1) & 1023)] >> ((u & 1) * 8) & 255;
        return Vram[clutRow + (clutX + index & 1023)];
    }

    // một điểm ảnh đã nằm trong vùng vẽ; r g b là 8 bit
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    void Shade(int x, int y, ref ushort d, int r, int g, int b, int u, int v)
    {
        if (checkMask && (d & 0x8000) != 0) return;
        bool stp = true; int keep = 0;
        if (textured)
        {
            int t = Texel(u, v);
            if (t == 0) return;
            stp = (t & 0x8000) != 0; keep = t & 0x8000;
            int tr = (t & 31) << 3, tg = (t >> 5 & 31) << 3, tb = (t >> 10 & 31) << 3;
            if (raw) { r = tr; g = tg; b = tb; }
            else { r = Math.Min(255, tr * r >> 7); g = Math.Min(255, tg * g >> 7); b = Math.Min(255, tb * b >> 7); }
        }
        if (dither)
        {
            int o = DitherTable[(y & 3) * 4 + (x & 3)];
            r = Math.Clamp(r + o, 0, 255); g = Math.Clamp(g + o, 0, 255); b = Math.Clamp(b + o, 0, 255);
        }
        r >>= 3; g >>= 3; b >>= 3;
        if (semi && stp) { r = Mix(d & 31, r); g = Mix(d >> 5 & 31, g); b = Mix(d >> 10 & 31, b); }
        d = (ushort)(r | g << 5 | b << 10 | keep | mask);
    }

    int Mix(int back, int front) => blend switch
    {
        0 => (back + front) >> 1,
        1 => Math.Min(31, back + front),
        2 => Math.Max(0, back - front),
        _ => Math.Min(31, back + (front >> 2))
    };

    static ushort Pack(int r, int g, int b) => (ushort)(r >> 3 | (g >> 3) << 5 | (b >> 3) << 10);

    void Rect(V o, int w, int h)
    {
        int left = Math.Max(o.X, x0), right = Math.Min(o.X + w - 1, x1);
        int top = Math.Max(o.Y, y0), bottom = Math.Min(o.Y + h - 1, Math.Min(y1, 511));
        if (left > right || top > bottom) return;
        int du = (page & 0x1000) != 0 ? -1 : 1, dv = (page & 0x2000) != 0 ? -1 : 1;
        bool solid = !textured && !semi && !checkMask;
        for (int y = top; y <= bottom; y++)
        {
            var row = Vram.AsSpan(y * 1024 + left, right - left + 1);
            if (solid) { row.Fill((ushort)(Pack(o.R, o.G, o.B) | mask)); continue; }
            int u = o.U + (left - o.X) * du, v = o.Vt + (y - o.Y) * dv;
            for (int i = 0; i < row.Length; i++, u += du)
                Shade(left + i, y, ref row[i], o.R, o.G, o.B, u & 255, v & 255);
        }
    }

    void Tri(V a, V b, V c, bool gouraud)
    {
        static long E(V p, V q, int x, int y) => (long)(q.X - p.X) * (y - p.Y) - (long)(q.Y - p.Y) * (x - p.X);
        long area = E(a, b, c.X, c.Y);
        if (area == 0) return;
        if (area < 0) { (b, c) = (c, b); area = -area; }
        int minX = Math.Min(a.X, Math.Min(b.X, c.X)), maxX = Math.Max(a.X, Math.Max(b.X, c.X));
        int minY = Math.Min(a.Y, Math.Min(b.Y, c.Y)), maxY = Math.Max(a.Y, Math.Max(b.Y, c.Y));
        if (maxX - minX > 1023 || maxY - minY > 511) return;
        static int Bias(V p, V q) => q.Y < p.Y || q.Y == p.Y && q.X > p.X ? 0 : 1; // top-left
        int left = Math.Max(minX, x0), right = Math.Min(maxX, x1);
        int top = Math.Max(minY, y0), bottom = Math.Min(maxY, Math.Min(y1, 511));
        if (left > right || top > bottom) return;

        // hệ số x của ba cạnh, và độ biến thiên của từng thuộc tính theo một điểm ảnh
        long ai = b.Y - c.Y, aj = c.Y - a.Y, ak = a.Y - b.Y;
        long Step(int pa, int pb, int pc) => (ai * pa + aj * pb + ak * pc << 16) / area;
        long dr = Step(a.R, b.R, c.R), dg = Step(a.G, b.G, c.G), db = Step(a.B, b.B, c.B);
        long du = Step(a.U, b.U, c.U), dv = Step(a.Vt, b.Vt, c.Vt);
        bool solid = !textured && !gouraud && !semi && !dither && !checkMask;

        for (int y = top; y <= bottom; y++)
        {
            int from = left, to = right;
            // thu hẹp đoạn [from, to] theo cạnh p->q: E(x) = slope * x + E(0) >= bias
            bool Clip(V p, V q)
            {
                long slope = p.Y - q.Y, need = Bias(p, q) - E(p, q, 0, y);
                if (slope > 0) from = (int)Math.Max(from, CeilDiv(need, slope));
                else if (slope < 0) to = (int)Math.Min(to, FloorDiv(-need, -slope));
                else if (need > 0) return false;
                return from <= to;
            }
            if (!Clip(b, c) || !Clip(c, a) || !Clip(a, b)) continue;

            var row = Vram.AsSpan(y * 1024 + from, to - from + 1);
            if (solid) { row.Fill((ushort)(Pack(a.R, a.G, a.B) | mask)); continue; }

            long i = E(b, c, from, y), j = E(c, a, from, y), k = E(a, b, from, y);
            // +800h: bù sai số làm tròn của bước cộng dồn
            long Start(int pa, int pb, int pc) => ((i * pa + j * pb + k * pc) << 16) / area + 0x800;
            long r = Start(a.R, b.R, c.R), g = Start(a.G, b.G, c.G), bl = Start(a.B, b.B, c.B);
            long u = Start(a.U, b.U, c.U), v = Start(a.Vt, b.Vt, c.Vt);
            // đường tắt: không texture, không trộn, không kiểm tra mask; công thức giống Shade
            if (!textured && !semi && !checkMask)
            {
                if (!dither)
                    for (int n = 0; n < row.Length; n++, r += dr, g += dg, bl += db)
                        row[n] = (ushort)((int)(r >> 16) >> 3 | ((int)(g >> 16) >> 3) << 5 | ((int)(bl >> 16) >> 3) << 10 | mask);
                else
                {
                    int line = (y & 3) * 4;
                    for (int n = 0; n < row.Length; n++, r += dr, g += dg, bl += db)
                    {
                        int o = DitherTable[line + (from + n & 3)];
                        row[n] = (ushort)(Math.Clamp((int)(r >> 16) + o, 0, 255) >> 3
                            | (Math.Clamp((int)(g >> 16) + o, 0, 255) >> 3) << 5
                            | (Math.Clamp((int)(bl >> 16) + o, 0, 255) >> 3) << 10 | mask);
                    }
                }
                continue;
            }
            for (int n = 0; n < row.Length; n++, r += dr, g += dg, bl += db, u += du, v += dv)
                Shade(from + n, y, ref row[n], (int)(r >> 16), (int)(g >> 16), (int)(bl >> 16), (int)(u >> 16), (int)(v >> 16));
        }
    }

    static long FloorDiv(long a, long b) => a >= 0 ? a / b : -((-a + b - 1) / b); // b > 0
    static long CeilDiv(long a, long b) => -FloorDiv(-a, b);

    void Line(V a, V b, int op)
    {
        int n = Math.Max(Math.Abs(b.X - a.X), Math.Abs(b.Y - a.Y));
        if (n > 1023) return;
        Setup(op, 0);
        dither = (page & 0x200) != 0; // đoạn thẳng luôn được dither khi bật
        for (int i = 0, d = Math.Max(n, 1); i <= n; i++)
        {
            int x = a.X + (b.X - a.X) * i / d, y = a.Y + (b.Y - a.Y) * i / d;
            if (x < x0 || x > x1 || y < y0 || y > Math.Min(y1, 511)) continue;
            Shade(x, y, ref At(x, y), a.R + (b.R - a.R) * i / d, a.G + (b.G - a.G) * i / d, a.B + (b.B - a.B) * i / d, 0, 0);
        }
    }
}
