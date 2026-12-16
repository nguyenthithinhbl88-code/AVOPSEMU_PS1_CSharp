namespace AVOPSEMU.Core;

// Macroblock Decoder theo PSX-SPX: RLE -> IDCT -> YUV sang RGB (4/8/15/24 bit).
// Đơn giản hoá: giải mã ngay khi đủ tham số; macroblock màu luôn ra theo thứ tự 16x16
// (như qua DMA1), kể cả khi CPU đọc trực tiếp.
public sealed class Mdec
{
    static readonly int[] Zigzag =
    [
        0, 1, 5, 6, 14, 15, 27, 28,
        2, 4, 7, 13, 16, 26, 29, 42,
        3, 8, 12, 17, 25, 30, 41, 43,
        9, 11, 18, 24, 31, 40, 44, 53,
        10, 19, 23, 32, 39, 45, 52, 54,
        20, 22, 33, 38, 46, 51, 55, 60,
        21, 34, 37, 47, 50, 56, 59, 61,
        35, 36, 48, 49, 57, 58, 62, 63
    ];
    static readonly int[] Zagzig = Invert(Zigzag);
    static int[] Invert(int[] z) { var r = new int[64]; for (int i = 0; i < 64; i++) r[z[i]] = i; return r; }

    readonly byte[] quantY = new byte[64], quantUv = new byte[64];
    readonly short[] scale = new short[64];
    readonly List<uint> input = new();
    readonly Queue<uint> output = new();
    int command, expected, format; // format: bit 28..25 của lệnh
    bool enableIn, enableOut;

    public int Available => output.Count; // số word đang chờ đọc
    public bool Receiving => expected > 0;
    int Depth => (format >> 2) & 3;       // 0=4bit 1=8bit 2=24bit 3=15bit

    public uint Status => (output.Count == 0 ? 0x80000000u : 0)
        | (Receiving ? 0x20000000u : 0)
        | (enableIn ? 0x10000000u : 0)
        | (enableOut && output.Count > 0 ? 0x08000000u : 0)
        | (uint)format << 23
        | 4u << 16
        | (uint)((expected - input.Count - 1) & 0xFFFF);

    int statusLow; // khi rảnh: 0 sau reset, FFFFh sau khi nhận đủ lệnh
    public uint ReadStatus() => Receiving ? Status : (Status & 0xFFFF0000) | (uint)statusLow;

    public uint ReadData() => output.Count > 0 ? output.Dequeue() : 0;

    public void Control(uint v)
    {
        if ((v & 0x80000000) != 0)
        {
            input.Clear(); output.Clear();
            command = expected = format = statusLow = 0;
        }
        enableIn = (v & 0x40000000) != 0;
        enableOut = (v & 0x20000000) != 0;
    }

    public void Write(uint v)
    {
        if (!Receiving)
        {
            command = (int)(v >> 29);
            format = (int)(v >> 25) & 15;
            expected = command switch { 1 => (int)(v & 0xFFFF), 2 => (v & 1) != 0 ? 32 : 16, 3 => 32, _ => 0 };
            statusLow = command is >= 1 and <= 3 ? 0xFFFF : (int)(v & 0xFFFF);
            input.Clear();
            if (command == 1) output.Clear();
            return;
        }
        input.Add(v);
        if (input.Count < expected) return;
        if (command == 1) Decode();
        else if (command == 2)
            for (int i = 0; i < expected * 4; i++)
            {
                byte b = (byte)(input[i / 4] >> (i % 4 * 8));
                if (i < 64) quantY[i] = b; else quantUv[i - 64] = b;
            }
        else
            for (int i = 0; i < 64; i++) scale[i] = (short)(input[i / 2] >> (i % 2 * 16));
        input.Clear(); expected = 0;
    }

    void Decode()
    {
        int pos = 0, end = input.Count * 2;
        ushort Next()
        {
            if (pos >= end) return 0xFE00;
            var h = (ushort)(input[pos / 2] >> (pos % 2 * 16));
            pos++;
            return h;
        }

        // false = hết dữ liệu (chỉ còn phần đệm FE00h)
        bool Block(int[] blk, byte[] quant)
        {
            Array.Clear(blk);
            ushort n;
            do { if (pos >= end) return false; n = Next(); } while (n == 0xFE00);
            int q = n >> 10, k = 0;
            int value = Signed10(n) * quant[0];
            while (true)
            {
                if (q == 0) value = Signed10(n) * 2;
                blk[q > 0 ? Zagzig[k] : k] = Math.Clamp(value, -0x400, 0x3FF);
                n = Next();
                k += (n >> 10) + 1;
                if (k > 63) break;
                value = (Signed10(n) * quant[k] * q + 4) / 8;
            }
            Idct(blk);
            return true;
        }

        var cr = new int[64];
        var cb = new int[64];
        var y = new int[64];
        var pixels = new int[256];
        var bytes = new List<byte>(768);
        while (pos < end)
        {
            bytes.Clear();
            if (Depth >= 2)
            {
                if (!Block(cr, quantUv) || !Block(cb, quantUv)) break;
                bool complete = true;
                for (int part = 0; part < 4 && complete; part++)
                {
                    complete = Block(y, quantY);
                    if (complete) ToRgb(y, cr, cb, pixels, (part & 1) * 8, (part >> 1) * 8);
                }
                if (!complete) break;
                foreach (int p in pixels)
                {
                    int r = p & 255, g = (p >> 8) & 255, b = (p >> 16) & 255;
                    if (Depth == 2) { bytes.Add((byte)r); bytes.Add((byte)g); bytes.Add((byte)b); }
                    else
                    {
                        int c = r >> 3 | (g >> 3) << 5 | (b >> 3) << 10 | (format & 1) << 15;
                        bytes.Add((byte)c); bytes.Add((byte)(c >> 8));
                    }
                }
            }
            else
            {
                if (!Block(y, quantY)) break;
                for (int i = 0; i < 64; i++)
                {
                    int m = Math.Clamp((y[i] << 23) >> 23, -128, 127); // cắt còn 9 bit có dấu
                    byte b = (byte)(m ^ ((format & 2) != 0 ? 0 : 0x80));
                    if (Depth == 1) bytes.Add(b);
                    else if ((i & 1) == 0) bytes.Add((byte)(b >> 4));
                    else bytes[^1] |= (byte)(b & 0xF0);
                }
            }
            for (int i = 0; i < bytes.Count; i += 4)
                output.Enqueue((uint)(bytes[i] | bytes[i + 1] << 8 | bytes[i + 2] << 16 | bytes[i + 3] << 24));
        }
    }

    static int Signed10(int n) => (n << 22) >> 22;

    // real_idct_core: hai lượt nhân ma trận với bảng scale
    void Idct(int[] blk)
    {
        var temp = new int[64];
        int[] src = blk, dst = temp;
        for (int pass = 0; pass < 2; pass++)
        {
            for (int x = 0; x < 8; x++)
                for (int y = 0; y < 8; y++)
                {
                    long sum = 0;
                    for (int z = 0; z < 8; z++) sum += (long)src[y + z * 8] * (scale[x + z * 8] / 8);
                    dst[x + y * 8] = (int)((sum + 0xFFF) >> 13);
                }
            (src, dst) = (dst, src);
        }
    }

    // một phần tư macroblock; pixels = 0x00BBGGRR
    void ToRgb(int[] luma, int[] cr, int[] cb, int[] pixels, int left, int top)
    {
        int flip = (format & 2) != 0 ? 0 : 0x80; // bit 26: đầu ra có dấu
        for (int y = 0; y < 8; y++)
            for (int x = 0; x < 8; x++)
            {
                int c = (x + left) / 2 + (y + top) / 2 * 8;
                int l = luma[x + y * 8], red = cr[c], blue = cb[c];
                int r = Math.Clamp(l + ((1436 * red) >> 10), -128, 127);
                int g = Math.Clamp(l - ((352 * blue + 731 * red) >> 10), -128, 127);
                int b = Math.Clamp(l + ((1815 * blue) >> 10), -128, 127);
                pixels[x + left + (y + top) * 16] = ((r ^ flip) & 255) | ((g ^ flip) & 255) << 8 | ((b ^ flip) & 255) << 16;
            }
    }
}
