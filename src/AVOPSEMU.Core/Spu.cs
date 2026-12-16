namespace AVOPSEMU.Core;

// SPU theo PSX-SPX: 24 voice ADPCM, ADSR, noise, điều biến pitch, reverb, trộn CD.
// Đơn giản hoá: truyền dữ liệu tức thời; reverb không lọc khi đổi tần số 44.1 <-> 22.05 kHz.
public sealed partial class Spu(Queue<(short L, short R)> cdAudio)
{
    const long CyclesPerSample = 768; // 33.8688 MHz / 44.1 kHz
    enum Phase { Off, Attack, Decay, Sustain, Release }

    struct Volume
    {
        int level, wait;
        public int Next(ushort reg)
        {
            if ((reg & 0x8000) == 0) { level = Math.Abs((int)(short)(reg << 1)); wait = 0; return (short)(reg << 1); }
            bool dec = (reg & 0x2000) != 0;
            Envelope(ref level, ref wait, (reg >> 2) & 31, reg & 3, (reg & 0x4000) != 0, dec);
            return (reg & 0x1000) != 0 ? -level : level;
        }
    }

    sealed class Voice
    {
        public int Cur, Env, Wait, Out, Flags;
        public uint Counter;
        public bool Loaded;
        public Phase Phase;
        public Volume Left, Right;
        public readonly short[] Buf = new short[31]; // 3 mẫu cũ + 28 mẫu của khối
    }

    public readonly byte[] Ram = new byte[0x80000];
    readonly ushort[] r = new ushort[0x200]; // 1F801C00h..1F801FFFh
    readonly Voice[] voices = Enumerable.Range(0, 24).Select(_ => new Voice()).ToArray();
    Volume mainLeft, mainRight;
    int transfer, capture, noiseTimer, reverbAddr, revInL, revInR, revOutL, revOutR;
    short noise;
    uint endx;
    bool irqFlag, irqEdge, oddSample;
    long next = CyclesPerSample;

    // Vòng đệm đầu ra: luồng giả lập ghi, luồng âm thanh đọc
    readonly short[] ring = new short[0x8000];
    int head, tail;
    // Số đo (luồng giả lập ghi, luồng giao diện đọc): mẫu đã sinh, mẫu bỏ vì đầy, tổng bình phương, đỉnh
    public long Generated, Dropped, SumSq;
    public int PeakAbs;
    public int Buffered => ((Volatile.Read(ref head) - Volatile.Read(ref tail)) & 0x7FFF) / 2;

    // Trả về số short đã chép (xen kẽ trái, phải)
    public int Drain(short[] dst)
    {
        int t = tail, h = Volatile.Read(ref head);
        int n = Math.Min((h - t) & 0x7FFF, dst.Length);
        int first = Math.Min(n, ring.Length - t); // đoạn tới cuối vòng đệm, phần còn lại ở đầu
        Array.Copy(ring, t, dst, 0, first);
        Array.Copy(ring, 0, dst, first, n - first);
        Volatile.Write(ref tail, (t + n) & 0x7FFF);
        return n;
    }

    void Output(int left, int right)
    {
        short sl = Sat(left), sr = Sat(right);
        int pk = Math.Max(Math.Abs((int)sl), Math.Abs((int)sr));
        if (pk > PeakAbs) PeakAbs = pk;
        SumSq += (long)sl * sl + (long)sr * sr;
        int h = head;
        if (((h - Volatile.Read(ref tail)) & 0x7FFF) >= 0x7FFE) { Dropped++; return; } // đầy: bỏ mẫu
        ring[h] = sl; ring[(h + 1) & 0x7FFF] = sr;
        Volatile.Write(ref head, (h + 2) & 0x7FFF);
    }

    static short Sat(long v) => (short)Math.Clamp(v, -32768, 32767);
    ushort Cnt => r[0x1AA >> 1];
    uint Bits(int off) => r[off >> 1] | (uint)r[(off >> 1) + 1] << 16;

    public uint Read(uint o) // o tính từ 1F801C00h
    {
        uint a = o & ~1u;
        uint v = Read16(a) | (uint)Read16(a + 2) << 16;
        return v >> (int)((o & 1) * 8);
    }

    ushort Read16(uint o)
    {
        if (o >= 0x400) return 0xFFFF;
        if (o < 0x180 && (o & 15) == 0xC) return (ushort)voices[o >> 4].Env;
        return o switch
        {
            0x19C => (ushort)endx,
            0x19E => (ushort)(endx >> 16),
            0x1AE => Status(),
            _ => r[o >> 1]
        };
    }

    ushort Status()
    {
        int mode = (Cnt >> 4) & 3;
        return (ushort)((Cnt & 0x3F) | (irqFlag ? 0x40 : 0) | ((Cnt & 0x20) << 2)
            | (mode == 2 ? 0x100 : 0) | (mode == 3 ? 0x200 : 0) | (capture >= 0x200 ? 0x800 : 0));
    }

    public void Write(uint o, int size, uint v)
    {
        if (size == 1 && (o & 1) != 0) return; // phần cứng bỏ qua ghi 8 bit vào địa chỉ lẻ
        Write16(o & ~1u, (ushort)v);
        if (size == 4) Write16((o & ~1u) + 2, (ushort)(v >> 16));
    }

    void Write16(uint o, ushort v)
    {
        if (o >= 0x400 || o is 0x19C or 0x19E or 0x1AE) return;
        r[o >> 1] = v;
        if (o < 0x180) { if ((o & 15) == 0xC) voices[o >> 4].Env = v & 0x7FFF; return; }
        switch (o)
        {
            case 0x188: KeyOn(v, 0); break;
            case 0x18A: KeyOn(v, 16); break;
            case 0x18C: KeyOff(v, 0); break;
            case 0x18E: KeyOff(v, 16); break;
            case 0x1A2: reverbAddr = v * 8; break;
            case 0x1A6: transfer = v * 8; break;
            case 0x1A8: Push(v); break;
            case 0x1AA: if ((v & 0x40) == 0) irqFlag = false; break;
        }
    }

    void KeyOn(int bits, int first)
    {
        for (int i = 0; i < 16 && first + i < 24; i++)
        {
            if ((bits & (1 << i)) == 0) continue;
            int n = first + i;
            var x = voices[n];
            x.Cur = r[n * 8 + 3] * 8;
            r[n * 8 + 7] = r[n * 8 + 3];
            x.Counter = 0; x.Loaded = false; x.Env = 0; x.Wait = 0; x.Phase = Phase.Attack;
            Array.Clear(x.Buf);
            endx &= ~(1u << n);
        }
    }

    void KeyOff(int bits, int first)
    {
        for (int i = 0; i < 16 && first + i < 24; i++)
            if ((bits & (1 << i)) != 0 && voices[first + i].Phase != Phase.Off)
            { voices[first + i].Phase = Phase.Release; voices[first + i].Wait = 0; }
    }

    void CheckIrq(int addr, int length)
    {
        int target = r[0x1A4 >> 1] * 8;
        if ((Cnt & 0x8040) != 0x8040 || irqFlag || target < addr || target >= addr + length) return;
        irqFlag = irqEdge = true;
    }

    void Store(int addr, short v) { Ram[addr] = (byte)v; Ram[addr + 1] = (byte)(v >> 8); CheckIrq(addr, 2); }
    short Load(int addr) => (short)(Ram[addr] | Ram[addr + 1] << 8);

    void Push(ushort v) { Store(transfer, (short)v); transfer = (transfer + 2) & 0x7FFFF; }
    ushort Pull() { ushort v = (ushort)Load(transfer); CheckIrq(transfer, 2); transfer = (transfer + 2) & 0x7FFFF; return v; }
    public void DmaWrite(uint v) { Push((ushort)v); Push((ushort)(v >> 16)); }
    public uint DmaRead() { uint lo = Pull(); return lo | (uint)Pull() << 16; }

    // Một bước envelope (ADSR và volume sweep dùng chung)
    static void Envelope(ref int level, ref int wait, int shift, int stepBits, bool exponential, bool decrease)
    {
        if (wait > 0) { wait--; return; }
        if (shift == 31 && stepBits == 3) return; // tốc độ 7Fh: đứng yên
        int cycles = 1 << Math.Max(0, shift - 11);
        int step = (decrease ? -8 + stepBits : 7 - stepBits) << Math.Max(0, 11 - shift);
        if (exponential && !decrease && level > 0x6000) cycles *= 4;
        if (exponential && decrease) step = (step * level) >> 15;
        wait = cycles - 1;
        level = Math.Clamp(level + step, 0, 0x7FFF);
    }

    void Adsr(Voice x, uint a)
    {
        switch (x.Phase)
        {
            case Phase.Attack:
                Envelope(ref x.Env, ref x.Wait, (int)(a >> 10) & 31, (int)(a >> 8) & 3, (a & 0x8000) != 0, false);
                if (x.Env >= 0x7FFF) { x.Phase = Phase.Decay; x.Wait = 0; }
                break;
            case Phase.Decay:
                Envelope(ref x.Env, ref x.Wait, (int)(a >> 4) & 15, 0, true, true);
                if (x.Env <= ((int)(a & 15) + 1) * 0x800) { x.Phase = Phase.Sustain; x.Wait = 0; }
                break;
            case Phase.Sustain:
                Envelope(ref x.Env, ref x.Wait, (int)(a >> 24) & 31, (int)(a >> 22) & 3, (a & 0x80000000) != 0, (a & 0x40000000) != 0);
                break;
            case Phase.Release:
                Envelope(ref x.Env, ref x.Wait, (int)(a >> 16) & 31, 0, (a & 0x200000) != 0, true);
                if (x.Env == 0) x.Phase = Phase.Off;
                break;
        }
    }

    static readonly int[] Positive = [0, 60, 115, 98, 122], Negative = [0, 0, -52, -55, -60];

    void Decode(Voice x, int n)
    {
        int a = x.Cur & 0x7FFF0;
        CheckIrq(a, 16);
        x.Buf[0] = x.Buf[28]; x.Buf[1] = x.Buf[29]; x.Buf[2] = x.Buf[30];
        int shift = Ram[a] & 15, filter = Math.Min((Ram[a] >> 4) & 7, 4);
        if (shift > 12) shift = 9;
        x.Flags = Ram[a + 1];
        if ((x.Flags & 4) != 0) r[n * 8 + 7] = (ushort)(a >> 3);
        int old = x.Buf[2], older = x.Buf[1];
        for (int i = 0; i < 28; i++)
        {
            int nibble = (Ram[a + 2 + i / 2] >> ((i & 1) * 4)) & 15;
            int s = (short)(nibble << 12) >> shift;
            s = Sat(s + ((old * Positive[filter] + older * Negative[filter] + 32) >> 6));
            x.Buf[3 + i] = (short)s;
            older = old; old = s;
        }
        x.Loaded = true;
    }

    int Sample(Voice x, int n, uint pmon, uint non)
    {
        if (!x.Loaded) Decode(x, n);
        // Env = 0 thì đầu ra chắc chắn bằng 0, voice noise thì mẫu bị thay: bỏ qua nội suy
        int s = 0;
        if (x.Env != 0 && (non & (1u << n)) == 0)
        {
            int i = (int)(x.Counter >> 12), g = (int)(x.Counter >> 4) & 255;
            s = ((Gauss[255 - g] * x.Buf[i]) >> 15) + ((Gauss[511 - g] * x.Buf[i + 1]) >> 15)
              + ((Gauss[256 + g] * x.Buf[i + 2]) >> 15) + ((Gauss[g] * x.Buf[i + 3]) >> 15);
        }

        int step = r[n * 8 + 2];
        if (n > 0 && (pmon & (1u << n)) != 0)
            step = (((short)step * (voices[n - 1].Out + 0x8000)) >> 15) & 0xFFFF;
        x.Counter += (uint)Math.Min(step, 0x4000);

        if (x.Counter >= 28 << 12)
        {
            x.Counter -= 28 << 12;
            x.Loaded = false;
            if ((x.Flags & 1) == 0) x.Cur = (x.Cur + 16) & 0x7FFFF;
            else
            {
                endx |= 1u << n;
                x.Cur = r[n * 8 + 7] * 8;
                if ((x.Flags & 2) == 0 && (non & (1u << n)) == 0) { x.Phase = Phase.Off; x.Env = 0; }
            }
        }
        return s;
    }

    void Noise()
    {
        noiseTimer -= ((Cnt >> 8) & 3) + 4;
        if (noiseTimer >= 0) return;
        int parity = ((noise >> 15) ^ (noise >> 12) ^ (noise >> 11) ^ (noise >> 10) ^ 1) & 1;
        noise = (short)(noise * 2 + parity);
        int reload = 0x20000 >> ((Cnt >> 10) & 15);
        noiseTimer += reload;
        if (noiseTimer < 0) noiseTimer += reload;
    }

    void Generate()
    {
        Noise();
        int left = 0, right = 0, echoL = 0, echoR = 0;
        uint pmon = Bits(0x190), non = Bits(0x194), eon = Bits(0x198);
        for (int n = 0; n < 24; n++)
        {
            var x = voices[n];
            int s = Sample(x, n, pmon, non); // voice tắt vẫn đọc RAM (có thể gây IRQ)
            if ((non & (1u << n)) != 0) s = noise;
            x.Out = (s * x.Env) >> 15;
            Adsr(x, Bits(n * 16 + 8));
            int l = (x.Out * x.Left.Next(r[n * 8])) >> 15, rr = (x.Out * x.Right.Next(r[n * 8 + 1])) >> 15;
            left += l; right += rr;
            if ((eon & (1u << n)) != 0) { echoL += l; echoR += rr; }
        }
        if ((Cnt & 0xC000) != 0xC000) left = right = echoL = echoR = 0; // tắt tiếng không ảnh hưởng CD

        var (cdL, cdR) = cdAudio.Count > 0 ? cdAudio.Dequeue() : ((short)0, (short)0);
        // vùng capture: CD trái/phải, voice 1, voice 3
        if ((r[0x1AC >> 1] & 0x0C) != 0)
        {
            Store(capture, cdL); Store(0x400 + capture, cdR);
            Store(0x800 + capture, Sat(voices[1].Out)); Store(0xC00 + capture, Sat(voices[3].Out));
        }
        capture = (capture + 2) & 0x3FF;

        if ((Cnt & 1) != 0)
        {
            int l = (cdL * (short)r[0x1B0 >> 1]) >> 15, rr = (cdR * (short)r[0x1B2 >> 1]) >> 15;
            left += l; right += rr;
            if ((Cnt & 4) != 0) { echoL += l; echoR += rr; }
        }

        oddSample = !oddSample;
        if (oddSample) { revInL = echoL; revInR = echoR; }
        else Reverb(Sat((revInL + echoL) >> 1), Sat((revInR + echoR) >> 1));

        int ml = mainLeft.Next(r[0x180 >> 1]), mr = mainRight.Next(r[0x182 >> 1]);
        Output((Sat(left + revOutL) * ml) >> 15, (Sat(right + revOutR) * mr) >> 15);
    }

    // Thanh ghi reverb thứ i (1F801DC0h + 2i)
    int Rev(int i) => (short)r[(0x1C0 >> 1) + i];
    int Disp(int i) => r[(0x1C0 >> 1) + i] * 8;

    int RevAddr(int offset)
    {
        int start = r[0x1A2 >> 1] * 8, size = 0x80000 - start;
        int p = (reverbAddr - start + offset) % size;
        return (start + (p < 0 ? p + size : p)) & 0x7FFFE;
    }
    int RevLoad(int offset) => Load(RevAddr(offset));
    void RevStore(int offset, int v) { if ((Cnt & 0x80) != 0) Store(RevAddr(offset), Sat(v)); }

    void Reflect(int dst, int src, int input)
    {
        int prev = RevLoad(Disp(dst) - 2);
        long t = input + ((RevLoad(Disp(src)) * Rev(7)) >> 15) - prev;
        RevStore(Disp(dst), Sat(((t * Rev(2)) >> 15) + prev));
    }

    static readonly int[] CombLeft = [12, 14, 20, 22], CombRight = [13, 15, 21, 23];

    int Side(int input, int comb, int apf1, int apf2)
    {
        // comb: các thanh ghi mCOMB1..4 của một bên
        long sum = 0;
        int[] reg = comb == 0 ? CombLeft : CombRight; // mảng tĩnh, không cấp phát mỗi mẫu
        for (int k = 0; k < 4; k++) sum += (Rev(3 + k) * RevLoad(Disp(reg[k]))) >> 15;
        int o = Sat(sum);
        int a = RevLoad(Disp(apf1) - Disp(0));
        o = Sat(o - ((Rev(8) * a) >> 15)); RevStore(Disp(apf1), o); o = Sat(((o * Rev(8)) >> 15) + a);
        int b = RevLoad(Disp(apf2) - Disp(1));
        o = Sat(o - ((Rev(9) * b) >> 15)); RevStore(Disp(apf2), o); o = Sat(((o * Rev(9)) >> 15) + b);
        return o;
    }

    void Reverb(int inL, int inR)
    {
        int l = (Rev(30) * inL) >> 15, rr = (Rev(31) * inR) >> 15;
        Reflect(10, 16, l);  // mLSAME <- dLSAME
        Reflect(11, 17, rr); // mRSAME <- dRSAME
        Reflect(18, 25, l);  // mLDIFF <- dRDIFF
        Reflect(19, 24, rr); // mRDIFF <- dLDIFF
        revOutL = (Side(l, 0, 26, 28) * (short)r[0x184 >> 1]) >> 15;
        revOutR = (Side(rr, 1, 27, 29) * (short)r[0x186 >> 1]) >> 15;
        int start = r[0x1A2 >> 1] * 8;
        reverbAddr = Math.Max(start, (reverbAddr + 2) & 0x7FFFE);
    }

    // true khi phát IRQ9
    public bool Tick(long cycles)
    {
        while (cycles >= next) { next += CyclesPerSample; Generate(); Generated++; }
        bool edge = irqEdge;
        irqEdge = false;
        return edge;
    }
}
