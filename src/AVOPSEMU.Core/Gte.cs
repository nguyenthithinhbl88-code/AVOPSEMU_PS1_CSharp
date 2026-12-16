namespace AVOPSEMU.Core;

public sealed class Gte
{
    readonly uint[] d = new uint[32], c = new uint[32];
    uint flag; int sf; bool lm;
    static readonly byte[] Unr = Enumerable.Range(0, 257).Select(i => (byte)Math.Max(0, (0x40000 / (i + 0x100) + 1) / 2 - 0x101)).ToArray();

    static uint Sx(uint v) => (uint)(short)v;
    public uint Read(int r)
    {
        if (r >= 32) { int k = r - 32; return k == 31 ? c[31] : k is 4 or 12 or 20 or 26 or 27 or 29 or 30 ? Sx(c[k]) : c[k]; }
        return r switch
        {
            1 or 3 or 5 or 8 or 9 or 10 or 11 => Sx(d[r]),
            7 or 16 or 17 or 18 or 19 => (ushort)d[r],
            15 => d[14],
            28 or 29 => (uint)(C5(9) | C5(10) << 5 | C5(11) << 10),
            _ => d[r]
        };
    }
    int C5(int r) => Math.Clamp((short)d[r] >> 7, 0, 31);
    public void Write(int r, uint v)
    {
        if (r == 63) { v &= 0x7FFFF000; if ((v & 0x7F87E000) != 0) v |= 0x80000000; }
        if (r >= 32) { c[r - 32] = v; return; }
        if (r == 15) { PushXy(v); return; }
        if (r is 29 or 31) return;
        d[r] = v;
        if (r == 28) for (int i = 0; i < 3; i++) d[9 + i] = (v >> (5 * i) & 31) << 7;
        if (r == 30) d[31] = (uint)System.Numerics.BitOperations.LeadingZeroCount((int)v < 0 ? ~v : v);
    }

    void PushXy(uint v) { d[12] = d[13]; d[13] = d[14]; d[14] = v; }
    int Lim(long v, int lo, int hi, int bit) { if (v < lo) { flag |= 1u << bit; return lo; } if (v > hi) { flag |= 1u << bit; return hi; } return (int)v; }
    long A(int i, long v) // i = 1..3, kiểm tra tràn 44 bit
    {
        if (v > 0x7FFFFFFFFFF) flag |= 1u << (31 - i);
        if (v < -0x80000000000) flag |= 1u << (28 - i);
        return v << 20 >> 20;
    }
    long Mac0(long v) { if (v > int.MaxValue) flag |= 1u << 16; if (v < int.MinValue) flag |= 1u << 15; d[24] = (uint)v; return v; }
    int IR(int i) => (short)d[8 + i];
    void SetIr(int i, long v) => d[8 + i] = (uint)Lim(v, lm ? 0 : -0x8000, 0x7FFF, 25 - i);
    void Mac(int i, long v) { d[24 + i] = (uint)(A(i, v) >> sf); SetIr(i, (int)d[24 + i]); }
    void PushColor()
    {
        uint v = d[6] & 0xFF000000;
        for (int i = 0; i < 3; i++) v |= (uint)Lim((int)d[25 + i] >> 4, 0, 255, 21 - i) << (8 * i);
        d[20] = d[21]; d[21] = d[22]; d[22] = v;
    }
    int M(int b, int k) => (short)(c[b + k / 2] >> (16 * (k & 1)));
    void Mul(Func<int, int> m, int tr, int x, int y, int z) // tr < 0: không tịnh tiến
    {
        for (int i = 0; i < 3; i++)
        {
            long a = tr < 0 ? 0 : (long)(int)c[tr + i] << 12;
            a = A(i + 1, a + (long)m(3 * i) * x);
            if (tr == 21) { SetFar(i + 1, a); a = 0; } // lỗi phần cứng khi cộng Far Color
            a = A(i + 1, a + (long)m(3 * i + 1) * y);
            Mac(i + 1, a + (long)m(3 * i + 2) * z);
        }
    }
    void SetFar(int i, long a) { bool old = lm; lm = false; SetIr(i, (int)(a >> sf)); lm = old; }
    void Light(int b, int tr, int x, int y, int z) => Mul(k => M(b, k), tr, x, y, z);
    void Depth(long r, long g, long b)
    {
        Span<long> m = [r, g, b]; Span<int> t = stackalloc int[3];
        for (int i = 0; i < 3; i++) t[i] = Lim(A(i + 1, ((long)(int)c[21 + i] << 12) - m[i]) >> sf, -0x8000, 0x7FFF, 24 - i);
        for (int i = 0; i < 3; i++) Mac(i + 1, (long)t[i] * IR(0) + m[i]);
        PushColor();
    }
    long Col(uint rgb, int i) => (rgb >> (8 * i) & 255) << 4;
    void Tint(bool depth) // (R,G,B) * IR
    {
        long r = Col(d[6], 0) * IR(1), g = Col(d[6], 1) * IR(2), b = Col(d[6], 2) * IR(3);
        if (depth) Depth(r, g, b); else { Mac(1, r); Mac(2, g); Mac(3, b); PushColor(); }
    }
    void Normal(int n, int kind) // 0 = NCS, 1 = NCCS, 2 = NCDS
    {
        Light(8, -1, (short)d[n * 2], (short)(d[n * 2] >> 16), (short)d[n * 2 + 1]);
        Light(16, 13, IR(1), IR(2), IR(3));
        if (kind == 0) PushColor(); else Tint(kind == 2);
    }

    long Div()
    {
        uint h = (ushort)c[26], z = (ushort)d[19];
        if (h >= z * 2) { flag |= 1u << 17; return 0x1FFFF; }
        int s = System.Numerics.BitOperations.LeadingZeroCount(z) - 16;
        long n = (long)h << s, q = z << s, u = Unr[(q - 0x7FC0) >> 7] + 0x101;
        q = (0x2000080 - q * u) >> 8; q = (0x80 + q * u) >> 8;
        return Math.Min(0x1FFFF, (n * q + 0x8000) >> 16);
    }

    void Rtp(int n, bool last)
    {
        int x = (short)d[n * 2], y = (short)(d[n * 2] >> 16), z = (short)d[n * 2 + 1];
        long full = 0;
        for (int i = 0; i < 3; i++)
        {
            long a = A(i + 1, ((long)(int)c[5 + i] << 12) + (long)M(0, 3 * i) * x);
            a = A(i + 1, a + (long)M(0, 3 * i + 1) * y);
            a = A(i + 1, a + (long)M(0, 3 * i + 2) * z);
            d[25 + i] = (uint)(a >> sf);
            if (i < 2) SetIr(i + 1, (int)d[25 + i]); else full = a;
        }
        Lim(full >> 12, -0x8000, 0x7FFF, 22);
        d[11] = (uint)Math.Clamp((int)d[27], lm ? 0 : -0x8000, 0x7FFF);
        d[16] = d[17]; d[17] = d[18]; d[18] = d[19]; d[19] = (uint)Lim(full >> 12, 0, 0xFFFF, 18);
        long q = Div();
        int sx = Lim(Mac0(q * IR(1) + (int)c[24]) >> 16, -0x400, 0x3FF, 14);
        int sy = Lim(Mac0(q * IR(2) + (int)c[25]) >> 16, -0x400, 0x3FF, 13);
        PushXy((uint)(ushort)sx | (uint)sy << 16);
        if (last) d[8] = (uint)Lim(Mac0(q * (short)c[27] + (int)c[28]) >> 12, 0, 0x1000, 12);
    }

    // trả về số chu kỳ (GTE-01)
    public int Execute(uint op)
    {
        sf = (op & 0x80000) != 0 ? 12 : 0; lm = (op & 0x400) != 0; flag = 0;
        int cycles = 8;
        switch (op & 63)
        {
            case 0x01: Rtp(0, true); cycles = 15; break;
            case 0x30: Rtp(0, false); Rtp(1, false); Rtp(2, true); cycles = 23; break;
            case 0x06:
                int X(int i) => (short)d[12 + i]; int Y(int i) => (short)(d[12 + i] >> 16);
                Mac0((long)X(0) * (Y(1) - Y(2)) + (long)X(1) * (Y(2) - Y(0)) + (long)X(2) * (Y(0) - Y(1))); break;
            case 0x0C:
                int d1 = M(0, 0), d2 = M(0, 4), d3 = (short)c[4], a1 = IR(1), a2 = IR(2), a3 = IR(3);
                Mac(1, (long)a3 * d2 - (long)a2 * d3); Mac(2, (long)a1 * d3 - (long)a3 * d1); Mac(3, (long)a2 * d1 - (long)a1 * d2); cycles = 6; break;
            case 0x10: Depth(Col(d[6], 0) << 12, Col(d[6], 1) << 12, Col(d[6], 2) << 12); break;
            case 0x2A: for (int i = 0; i < 3; i++) Depth(Col(d[20], 0) << 12, Col(d[20], 1) << 12, Col(d[20], 2) << 12); cycles = 17; break;
            case 0x11: Depth((long)IR(1) << 12, (long)IR(2) << 12, (long)IR(3) << 12); break;
            case 0x29: Tint(true); break;
            case 0x12:
                int mx = (int)(op >> 17) & 3, v = (int)(op >> 15) & 3, cv = (int)(op >> 13) & 3;
                int vx = v == 3 ? IR(1) : (short)d[v * 2], vy = v == 3 ? IR(2) : (short)(d[v * 2] >> 16), vz = v == 3 ? IR(3) : (short)d[v * 2 + 1];
                int r = (int)(d[6] & 255) << 4;
                int[] bad = [-r, r, IR(0), M(0, 2), M(0, 2), M(0, 2), M(0, 4), M(0, 4), M(0, 4)];
                Mul(k => mx == 3 ? bad[k] : M(mx * 8, k), cv == 3 ? -1 : new[] { 5, 13, 21 }[cv], vx, vy, vz); break;
            case 0x1E: Normal(0, 0); cycles = 14; break;
            case 0x20: for (int i = 0; i < 3; i++) Normal(i, 0); cycles = 30; break;
            case 0x1B: Normal(0, 1); cycles = 17; break;
            case 0x3F: for (int i = 0; i < 3; i++) Normal(i, 1); cycles = 39; break;
            case 0x13: Normal(0, 2); cycles = 19; break;
            case 0x16: for (int i = 0; i < 3; i++) Normal(i, 2); cycles = 44; break;
            case 0x1C: case 0x14: Light(16, 13, IR(1), IR(2), IR(3)); Tint((op & 63) == 0x14); cycles = (op & 63) == 0x14 ? 13 : 11; break;
            case 0x28: for (int i = 1; i <= 3; i++) Mac(i, (long)IR(i) * IR(i)); cycles = 5; break;
            case 0x2D: case 0x2E:
                bool four = (op & 63) == 0x2E;
                long sum = (long)(ushort)d[17] + (ushort)d[18] + (ushort)d[19] + (four ? (ushort)d[16] : 0);
                d[7] = (uint)Lim(Mac0(sum * (short)c[four ? 30 : 29]) >> 12, 0, 0xFFFF, 18); cycles = four ? 6 : 5; break;
            case 0x3D: case 0x3E:
                for (int i = 1; i <= 3; i++) Mac(i, ((op & 63) == 0x3E ? (long)(int)d[24 + i] << sf : 0) + (long)IR(0) * IR(i));
                PushColor(); cycles = 5; break;
        }
        c[31] = flag | ((flag & 0x7F87E000) != 0 ? 0x80000000 : 0);
        return cycles;
    }
}
