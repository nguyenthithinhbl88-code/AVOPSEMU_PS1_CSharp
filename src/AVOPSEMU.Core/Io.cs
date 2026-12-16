namespace AVOPSEMU.Core;

// Ngắt, DMA, timers. Thời gian là XẤP XỈ (DMA tức thời, timer theo lô chu kỳ).
public sealed class Io
{
    readonly byte[] ram;
    public Io(byte[] ram) { this.ram = ram; Spu = new Spu(Cd.Audio); }

    public readonly Gpu Gpu = new();
    public readonly CdRom Cd = new();
    public readonly Diag Diag = new();
    public readonly Sio Sio = new();
    public readonly Mdec Mdec = new();
    public readonly Spu Spu;
    public uint Stat, Mask;
    readonly uint[] regs = new uint[0x800];
    readonly long[] rem = new long[3];
    public const long CyclesPerFrame = 566107; // ≈ 16,71 ms ảo/khung NTSC không xen kẽ (263 dòng x 3413 xung GPU)
    public long VBlanks; // tổng số VBlank đã phát (do luồng giả lập ghi)
    long last, frame = CyclesPerFrame;
    public bool Pending => (Stat & Mask) != 0;

    // Gọi ở mỗi lệnh CPU: chỉ phần kiểm tra được inline, thiết bị vẫn chạy mỗi >= 64 chu kỳ như cũ
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public void Tick(long now) { if (now - last >= 64) RunDevices(now); }

    void RunDevices(long now)
    {
        long d = now - last; last = now;
        if (Cd.Tick(now)) Stat |= 4;
        if (Spu.Tick(now)) Stat |= 0x200;
        if (Sio.Tick(now)) Stat |= 0x80;
        if (now >= frame) { frame += CyclesPerFrame; Stat |= 1; Gpu.Frame++; VBlanks++; Gpu.PublishFrame(VBlanks); }
        for (int n = 0; n < 3; n++)
        {
            ref uint c = ref regs[0x40 + n * 4]; ref uint m = ref regs[0x41 + n * 4]; uint tg = regs[0x42 + n * 4] & 0xFFFF;
            int src = (int)(m >> 8) & 3, div = n == 1 && (src & 1) != 0 ? 2147 : n == 2 && src >= 2 ? 8 : 1;
            rem[n] += d; long v = c + rem[n] / div; rem[n] %= div;
            bool irq = false;
            if (c < tg && v >= tg) { m |= 0x800; irq |= (m & 0x10) != 0; if ((m & 8) != 0 && tg != 0) v %= tg; }
            if (v > 0xFFFF) { m |= 0x1000; irq |= (m & 0x20) != 0; }
            c = (uint)v & 0xFFFF;
            if (irq) Stat |= 16u << n;
        }
    }

    public uint Read(uint o)
    {
        Diag.Io(o, false);
        if (o is >= 0x800 and < 0x804) return Cd.Read((int)o & 3);
        if (o is >= 0x40 and < 0x50) return Sio.Read(o);
        if (o is >= 0xC00 and < 0x1000) return Spu.Read(o - 0xC00);
        if (o is >= 0x820 and < 0x828)
        {
            uint md = o < 0x824 ? Mdec.ReadData() : Mdec.ReadStatus();
            return md >> (int)((o & 3) * 8);
        }
        uint w = o & ~3u, v = w switch { 0x70 => Stat, 0x74 => Mask, 0x810 => Gpu.Read(), 0x814 => Gpu.Status, _ => regs[w >> 2] };
        if (w is 0x104 or 0x114 or 0x124) regs[w >> 2] &= ~0x1800u;
        return v >> (int)((o & 3) * 8);
    }

    public void Write(uint o, int size, uint v)
    {
        Diag.Io(o, true);
        if (o == 0x801 && (Cd.Read(0) & 3) == 0) Diag.Event($"CD lệnh {v & 0xFF:X2}h");
        if (o is >= 0x800 and < 0x804) { Cd.Write((int)o & 3, (byte)v); return; }
        if (o is >= 0x40 and < 0x50) { Sio.Write(o, size, v); return; }
        if (o is >= 0xC00 and < 0x1000) { Spu.Write(o - 0xC00, size, v); return; }
        if (o == 0x820) { Mdec.Write(v); DmaMdecOut(); return; }
        if (o == 0x824) { Mdec.Control(v); DmaMdecOut(); return; }
        uint w = o & ~3u; int s = (int)(o & 3) * 8, i = (int)(w >> 2);
        uint m = size == 4 ? uint.MaxValue : ((1u << (size * 8)) - 1) << s;
        uint x = (regs[i] & ~m) | ((v << s) & m);
        if (w == 0x70) Stat &= (v << s) | ~m;
        else if (w == 0x74) Mask = (Mask & ~m) | ((v << s) & m);
        else if (w == 0x810) Gpu.Gp0(v);
        else if (w == 0x814) Gpu.Gp1(v);
        else if (w == 0xF4) Dicr((x & 0x00FFFFFF) | (regs[i] & 0x7F000000 & ~((v << s) & m)));
        else
        {
            regs[i] = x;
            if (w is 0x100 or 0x110 or 0x120) rem[(w >> 4) & 3] = 0;
            if (w is 0x104 or 0x114 or 0x124) regs[i - 1] = 0;
            if (w is >= 0x80 and < 0xF0 && (w & 15) == 8 && (x & 0x01000000) != 0) Dma((int)(w - 0x80) >> 4);
        }
    }

    void Dicr(uint x)
    {
        bool old = (regs[0x3D] & 0x80000000) != 0;
        bool on = (x & 0x8000) != 0 || (x & 0x800000) != 0 && (x & 0x7F000000) != 0;
        regs[0x3D] = (x & 0x7FFFFFFF) | (on ? 0x80000000 : 0);
        if (on && !old) Stat |= 8;
    }

    // DMA1 (MDEC -> RAM) giữ trạng thái bận cho tới khi đủ dữ liệu giải mã
    void DmaMdecOut()
    {
        const int b = 0x24;
        uint ctl = regs[b + 2];
        if ((ctl & 0x01000000) == 0) return;
        uint a = regs[b] & 0x1FFFFC, bcr = regs[b + 1];
        int count = (int)(bcr & 0xFFFF); if (count == 0) count = 0x10000;
        if (((ctl >> 9) & 3) == 1) count *= (int)(bcr >> 16);
        if (Mdec.Available < count && (Mdec.Receiving || Mdec.Available == 0)) return;
        for (int k = 0; k < count; k++, a += (uint)((ctl & 2) != 0 ? -4 : 4))
            BitConverter.TryWriteBytes(ram.AsSpan((int)(a & 0x1FFFFC)), Mdec.ReadData());
        regs[b + 2] &= ~0x11000000u;
        if ((regs[0x3D] & (1u << 17)) != 0) Dicr(regs[0x3D] | (1u << 25));
    }

    void Dma(int n)
    {
        if (n == 1) { DmaMdecOut(); return; }
        int b = 0x20 + n * 4; uint a = regs[b] & 0x1FFFFC, bcr = regs[b + 1], ctl = regs[b + 2];
        int mode = (int)(ctl >> 9) & 3;
        if (mode == 0 && (ctl & 0x10000000) == 0) return;
        uint R(uint p) => BitConverter.ToUInt32(ram, (int)(p & 0x1FFFFC));
        void W(uint p, uint v) => BitConverter.TryWriteBytes(ram.AsSpan((int)(p & 0x1FFFFC)), v);
        if (n == 2 && mode == 2)
            for (int guard = 0; guard < 0x10000; guard++)
            {
                uint h = R(a);
                for (uint k = 1; k <= h >> 24; k++) Gpu.Gp0(R(a + k * 4));
                if ((h & 0x800000) != 0) break;
                a = h & 0x1FFFFC;
            }
        else
        {
            int count = (int)(bcr & 0xFFFF); if (count == 0) count = 0x10000;
            if (mode == 1) count *= (int)(bcr >> 16);
            for (int k = 0; k < count; k++, a += (uint)((ctl & 2) != 0 ? -4 : 4))
                if (n == 6) W(a, k == count - 1 ? 0xFFFFFF : (a - 4) & 0x1FFFFF);
                else if (n == 3) { uint d = 0; for (int j = 0; j < 4; j++) d |= (uint)Cd.ReadData() << (j * 8); W(a, d); }
                else if (n == 0) Mdec.Write(R(a));
                else if (n == 4) { if ((ctl & 1) != 0) Spu.DmaWrite(R(a)); else W(a, Spu.DmaRead()); }
                else if (n == 2) { if ((ctl & 1) != 0) Gpu.Gp0(R(a)); else W(a, Gpu.Read()); }
        }
        regs[b + 2] &= ~0x11000000u;
        if ((regs[0x3D] & (1u << (16 + n))) != 0) Dicr(regs[0x3D] | (1u << (24 + n)));
        if (n == 0) DmaMdecOut();
    }
}
