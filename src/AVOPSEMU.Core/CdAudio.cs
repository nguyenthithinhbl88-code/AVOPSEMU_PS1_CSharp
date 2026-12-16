namespace AVOPSEMU.Core;

// Âm thanh từ đĩa: CD-DA (lệnh Play) và XA-ADPCM (sector realtime khi đang đọc).
// Đơn giản hoá: XA đổi tần số bằng nội suy tuyến tính, không dùng bộ lọc của phần cứng.
public sealed partial class CdRom
{
    public readonly Queue<(short L, short R)> Audio = new(); // 44.1 kHz, SPU lấy ra
    readonly byte[] raw = new byte[2352];
    bool playing, muted, adpcmMuted, seekPending;
    byte filterFile, filterChannel;
    // ma trận volume CD -> SPU (80h = 100%): trái-trái, trái-phải, phải-phải, phải-trái
    readonly byte[] pending = { 0x80, 0, 0x80, 0 }, volume = { 0x80, 0, 0x80, 0 };
    readonly int[] history = new int[4];
    int phase, lastL, lastR;
    readonly short[] xaLeft = new short[28], xaRight = new short[28]; // dùng lại giữa các sector XA

    void SetVolume(int port, byte v)
    {
        if (index == 2 && port == 2) pending[0] = v;
        else if (index == 2 && port == 3) pending[1] = v;
        else if (index == 3 && port == 1) pending[2] = v;
        else if (index == 3 && port == 2) pending[3] = v;
        else if (index == 3 && port == 3)
        {
            adpcmMuted = (v & 1) != 0;
            if ((v & 0x20) != 0) pending.CopyTo(volume, 0);
        }
    }

    void Emit(int l, int r)
    {
        if (Audio.Count >= 44100) return;
        if (muted) l = r = 0;
        Audio.Enqueue(((short)Math.Clamp((l * volume[0] + r * volume[3]) >> 7, -32768, 32767),
                       (short)Math.Clamp((r * volume[2] + l * volume[1]) >> 7, -32768, 32767)));
    }

    void Play(byte[] p)
    {
        int track = p.Length > 0 ? Bin(p[0]) : 0;
        if (track > 0 && track <= tracks.Count) lba = tracks[track - 1];
        else if (seekPending) lba = target;
        seekPending = false;
        reading = false; motor = playing = true;
        nextSector = now + 451584;
    }

    void PlaySector()
    {
        // tự dừng khi hết track (mode bit 1) hoặc hết đĩa: INT4
        bool trackEnd = (mode & 2) != 0 && tracks.IndexOf(lba + 1) > 0;
        if (lba >= total) { playing = false; Reply(4, 0, Stat); return; }
        ReadSector(lba++, raw);
        for (int i = 0; i < 2352; i += 4)
            Emit((short)(raw[i] | raw[i + 1] << 8), (short)(raw[i + 2] | raw[i + 3] << 8));
        nextSector += 451584; // 588 mẫu * 768 chu kỳ
        if (trackEnd) { playing = false; Reply(4, 0, Stat); }
    }

    void ResetXa() { Array.Clear(history); phase = lastL = lastR = 0; }

    // true nếu sector đã được dùng cho âm thanh (hoặc bị lọc bỏ) và không giao cho CPU
    bool HandleXa(byte[] s)
    {
        if ((mode & 0x40) == 0 || s[15] != 2 || (s[18] & 0x44) != 0x44) return false;
        if ((mode & 8) != 0 && (s[16] != filterFile || s[17] != filterChannel)) return true;
        bool stereo = (s[19] & 3) == 1;
        int rate = ((s[19] >> 2) & 3) == 1 ? 18900 : 37800;
        if (((s[19] >> 4) & 3) != 0) return true; // XA 8 bit: chưa hỗ trợ
        short[] left = xaLeft, right = xaRight;
        for (int g = 24; g < 24 + 18 * 128; g += 128)
            for (int block = 0; block < 4; block++)
            {
                DecodeXa(s, g, block, 0, left, 0);
                DecodeXa(s, g, block, 1, right, stereo ? 2 : 0);
                if (stereo) Resample(left, right, rate);
                else { Resample(left, left, rate); Resample(right, right, rate); }
            }
        return true;
    }

    void DecodeXa(byte[] s, int group, int block, int nibble, short[] dst, int h)
    {
        ReadOnlySpan<int> positive = [0, 60, 115, 98], negative = [0, 0, -52, -55];
        int header = s[group + 4 + block * 2 + nibble];
        int shift = header & 15, filter = (header >> 4) & 3;
        if (shift > 12) shift = 9;
        for (int i = 0; i < 28; i++)
        {
            int t = (short)(((s[group + 16 + i * 4 + block] >> (nibble * 4)) & 15) << 12) >> shift;
            int v = Math.Clamp(t + ((history[h] * positive[filter] + history[h + 1] * negative[filter] + 32) >> 6), -32768, 32767);
            history[h + 1] = history[h]; history[h] = v;
            dst[i] = (short)v;
        }
    }

    void Resample(short[] left, short[] right, int rate)
    {
        for (int i = 0; i < 28; i++)
        {
            while (phase < 44100)
            {
                if (!adpcmMuted) Emit(lastL + (int)((long)(left[i] - lastL) * phase / 44100),
                                      lastR + (int)((long)(right[i] - lastR) * phase / 44100));
                phase += rate;
            }
            phase -= 44100;
            lastL = left[i]; lastR = right[i];
        }
    }
}
