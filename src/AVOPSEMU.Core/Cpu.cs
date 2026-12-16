namespace AVOPSEMU.Core;

public sealed class Cpu(Bus bus)
{
    public readonly uint[] R = new uint[32], Cop0 = new uint[32];
    public uint Pc = 0xBFC00000, Hi, Lo;
    uint next = 0xBFC00004, cur, wv, lv;
    int wr, lr;
    bool branch, slot;
    public long Cycles; long mulReady, gteReady;
    int sample;
    public readonly Gte Gte = new();
    public Action<char>? Tty;
    ref uint Sr => ref Cop0[12];
    public void Reset() { Sr = 0x400000; Cop0[15] = 2; Pc = 0xBFC00000; next = Pc + 4; lr = 0; branch = false; }
    void Set(int r, uint v) { wr = r; wv = v; }
    void Load(int r, uint v) { lr = r; lv = v; }
    void Jump(uint target) { next = target; }

    public void Raise(int code, int ce = 0)
    {
        if (code is not (0 or 8)) bus.Io.Diag.Event($"[{Cycles}] ngoại lệ {code} tại {cur:X8}");
        if (code is not (0 or 8) && bus.Io.Diag.Crash == null) Capture(code); // chỉ giữ lỗi đầu tiên
        Sr = (Sr & ~0x3Fu) | ((Sr << 2) & 0x3F);
        Cop0[13] = (Cop0[13] & 0x700) | (uint)(code << 2) | (uint)(ce << 28) | (slot ? 0x80000000 : 0);
        Cop0[14] = slot ? cur - 4 : cur;
        Pc = (Sr & 0x400000) != 0 ? 0xBFC00180 : 0x80000080;
        next = Pc + 4; branch = false;
    }

    // Chụp trạng thái tại lỗi đầu tiên, trước khi nhân BIOS ghi đè
    void Capture(int code)
    {
        var s = new System.Text.StringBuilder($"ngoại lệ {code} tại {cur:X8} chu kỳ {Cycles} delay-slot={slot} BadVaddr={Cop0[8]:X8}\n");
        for (int i = 0; i < 32; i++) s.Append($"r{i,-2}={R[i]:X8}{(i % 8 == 7 ? "\n" : " ")}");
        s.AppendLine($"HI={Hi:X8} LO={Lo:X8}");
        void Dump(string title, uint from, int count)
        {
            s.AppendLine(title);
            for (int i = 0; i < count; i++)
            {
                uint a = from + (uint)i * 4, w = 0, p = a & 0x1FFFFFFF;
                // chỉ đọc RAM/BIOS để không chạm thanh ghi I/O
                if (p < 0x800000 || p - 0x1FC00000 < 0x80000) { bus.Access(a, 4, ref w, false); s.AppendLine($"{a:X8}: {w:X8}"); }
            }
        }
        Dump("== Mã quanh lỗi", (cur & ~3u) - 160, 56);
        Dump("== Mã tại nơi gọi (ra)", (R[31] & ~3u) - 64, 24);
        bus.Io.Diag.Capture(s.ToString());
    }

    bool Mem(uint a, int size, ref uint v, bool write)
    {
        if ((a & (uint)(size - 1)) != 0) { Cop0[8] = a; Raise(write ? 5 : 4); return false; }
        // Cache isolate: chưa mô phỏng i-cache, chỉ chặn để RAM không bị ghi đè
        if ((Sr & 0x10000) != 0) { if (!write) v = 0; return true; }
        if (bus.Access(a, size, ref v, write)) return true;
        Raise(7); return false;
    }

    public void Step()
    {
        cur = Pc; slot = branch; branch = false; Cycles += 2; // ĐX: xấp xỉ 2 chu kỳ/lệnh (chưa mô phỏng waitstate/i-cache)
        int dr = lr; uint dv = lv; lr = 0; wr = 0;
        uint op = 0;
        bus.Io.Tick(Cycles);
        Cop0[13] = (Cop0[13] & ~0x400u) | (bus.Io.Pending ? 0x400u : 0);
        bool irq = (Sr & 1) != 0 && (Sr & Cop0[13] & 0xFF00) != 0;
        // CPU-09: không ngắt ngay trên lệnh GTE
        if (irq && !(bus.Access(cur & ~3u, 4, ref op, false) && op >> 25 == 0x25)) Raise(0);
        else
        if ((cur & 3) != 0) { Cop0[8] = cur; Raise(4); }
        else if ((cur & 0x1FFFFC00) == 0x1F800000 || !bus.Fetch(cur, out op)) Raise(6);
        else
        {
            uint fn = cur & 0x1FFFFFFF;
            if (++sample == 997) { sample = 0; bus.Io.Diag.Pc(cur); }
            if (fn is 0xA0 or 0xB0 or 0xC0) bus.Io.Diag.Call(fn, R[9], Cycles);
            if (fn == 0xA0 && R[9] == 0x3C || fn == 0xB0 && R[9] == 0x3D) { bus.Io.Diag.Put((char)R[4]); Tty?.Invoke((char)R[4]); }
            Pc = next; next += 4;
            Execute(op, dr, dv);
        }
        // load delay: lệnh ghi trực tiếp hoặc load mới sẽ huỷ load cũ
        if (dr != lr) R[dr] = dv;
        R[wr] = wv; R[0] = 0;
    }

    void Execute(uint op, int dr, uint dv)
    {
        int rs = (int)(op >> 21) & 31, rt = (int)(op >> 16) & 31, rd = (int)(op >> 11) & 31, sh = (int)(op >> 6) & 31;
        uint s = R[rs], t = R[rt], u = op & 0xFFFF, imm = (uint)(short)u, a = s + imm, rel = Pc + (imm << 2), v = 0;
        switch (op >> 26)
        {
            case 0: Special(op & 63, s, t, rd, sh); break;
            case 1:
                bool take = ((int)s < 0) ^ ((rt & 1) != 0);
                if ((rt & 0x1E) == 0x10) Set(31, next);
                branch = true; if (take) Jump(rel); break;
            case 2: case 3:
                if (op >> 26 == 3) Set(31, next);
                branch = true; Jump((Pc & 0xF0000000) | ((op & 0x3FFFFFF) << 2)); break;
            case 4: branch = true; if (s == t) Jump(rel); break;
            case 5: branch = true; if (s != t) Jump(rel); break;
            case 6: branch = true; if ((int)s <= 0) Jump(rel); break;
            case 7: branch = true; if ((int)s > 0) Jump(rel); break;
            case 8: Add(rt, s, imm); break;
            case 9: Set(rt, a); break;
            case 10: Set(rt, (int)s < (int)imm ? 1u : 0); break;
            case 11: Set(rt, s < imm ? 1u : 0); break;
            case 12: Set(rt, s & u); break;
            case 13: Set(rt, s | u); break;
            case 14: Set(rt, s ^ u); break;
            case 15: Set(rt, u << 16); break;
            case 16: // COP0
                if ((Sr & 2) != 0 && (Sr & 0x10000000) == 0) Raise(11);
                else if (rs == 0) Load(rt, Cop0[rd]);
                else if (rs == 4) { if (rd == 13) Cop0[13] = (Cop0[13] & ~0x300u) | (t & 0x300); else if (rd is not (8 or 14 or 15)) Cop0[rd] = t; }
                else if (rs >= 16 && (op & 63) == 16) Sr = (Sr & ~0xFu) | ((Sr >> 2) & 0xF);
                else Raise(10);
                break;
            case 17: case 19: Raise(11, (int)(op >> 26) & 3); break;
            case 18: case 50: case 58:
                if ((Sr & 0x40000000) == 0) Raise(11, 2);
                else
                {
                    Cycles = Math.Max(Cycles, gteReady);
                    if (op >> 26 == 50) { if (Mem(a, 4, ref v, false)) Gte.Write(rt, v); }
                    else if (op >> 26 == 58) { v = Gte.Read(rt); Mem(a, 4, ref v, true); }
                    else if ((op & 0x02000000) != 0) gteReady = Cycles + Gte.Execute(op);
                    else if (rs == 0) Load(rt, Gte.Read(rd));
                    else if (rs == 2) Load(rt, Gte.Read(rd + 32));
                    else if (rs == 4) Gte.Write(rd, t);
                    else if (rs == 6) Gte.Write(rd + 32, t);
                    else Raise(10);
                }
                break;
            case 32: if (Mem(a, 1, ref v, false)) Load(rt, (uint)(sbyte)v); break;
            case 33: if (Mem(a, 2, ref v, false)) Load(rt, (uint)(short)v); break;
            case 35: if (Mem(a, 4, ref v, false)) Load(rt, v); break;
            case 36: if (Mem(a, 1, ref v, false)) Load(rt, v); break;
            case 37: if (Mem(a, 2, ref v, false)) Load(rt, v); break;
            case 34: case 38: // LWL, LWR
                if (!Mem(a & ~3u, 4, ref v, false)) break;
                uint old = dr == rt ? dv : t; int n = (int)(a & 3) * 8;
                Load(rt, op >> 26 == 34 ? (old & (0x00FFFFFFu >> n)) | (v << (24 - n))
                                        : (old & ~(0xFFFFFFFFu >> n)) | (v >> n));
                break;
            case 40: v = t; Mem(a, 1, ref v, true); break; // I/O 8/16-bit nhận đủ 32 bit: chưa mô phỏng
            case 41: v = t; Mem(a, 2, ref v, true); break;
            case 43: v = t; Mem(a, 4, ref v, true); break;
            case 42: case 46: // SWL, SWR
                if (!Mem(a & ~3u, 4, ref v, false)) break;
                int m = (int)(a & 3) * 8;
                v = op >> 26 == 42 ? (v & (0xFFFFFF00u << m)) | (t >> (24 - m))
                                   : (v & ~(0xFFFFFFFFu << m)) | (t << m);
                Mem(a & ~3u, 4, ref v, true); break;
            default: Raise(10); break;
        }
    }

    void Add(int r, uint x, uint y)
    {
        uint z = x + y;
        if ((~(x ^ y) & (x ^ z) & 0x80000000) != 0) Raise(12); else Set(r, z);
    }

    void Busy(int c) => mulReady = Cycles + c;
    void Wait() => Cycles = Math.Max(Cycles, mulReady);
    static int MulTime(uint x) => x < 0x800 ? 6 : x < 0x100000 ? 9 : 13;

    void Special(uint f, uint s, uint t, int rd, int sh)
    {
        switch (f)
        {
            case 0: Set(rd, t << sh); break;
            case 2: Set(rd, t >> sh); break;
            case 3: Set(rd, (uint)((int)t >> sh)); break;
            case 4: Set(rd, t << (int)s); break;
            case 6: Set(rd, t >> (int)s); break;
            case 7: Set(rd, (uint)((int)t >> (int)s)); break;
            case 8: branch = true; Jump(s); break;
            case 9: Set(rd, next); branch = true; Jump(s); break;
            case 12: Raise(8); break;
            case 13: Raise(9); break;
            case 16: Wait(); Set(rd, Hi); break;
            case 17: Hi = s; break;
            case 18: Wait(); Set(rd, Lo); break;
            case 19: Lo = s; break;
            case 24: { long p = (long)(int)s * (int)t; Lo = (uint)p; Hi = (uint)(p >> 32); Busy(MulTime((int)s < 0 ? ~s : s)); break; }
            case 25: { ulong p = (ulong)s * t; Lo = (uint)p; Hi = (uint)(p >> 32); Busy(MulTime(s)); break; }
            case 26:
                if (t == 0) { Lo = (int)s >= 0 ? 0xFFFFFFFF : 1; Hi = s; }
                else if (s == 0x80000000 && t == 0xFFFFFFFF) { Lo = s; Hi = 0; }
                else { Lo = (uint)((int)s / (int)t); Hi = (uint)((int)s % (int)t); }
                Busy(36); break;
            case 27:
                if (t == 0) { Lo = 0xFFFFFFFF; Hi = s; } else { Lo = s / t; Hi = s % t; }
                Busy(36); break;
            case 32: Add(rd, s, t); break;
            case 33: Set(rd, s + t); break;
            case 34:
                uint z = s - t;
                if (((s ^ t) & (s ^ z) & 0x80000000) != 0) Raise(12); else Set(rd, z);
                break;
            case 35: Set(rd, s - t); break;
            case 36: Set(rd, s & t); break;
            case 37: Set(rd, s | t); break;
            case 38: Set(rd, s ^ t); break;
            case 39: Set(rd, ~(s | t)); break;
            case 42: Set(rd, (int)s < (int)t ? 1u : 0); break;
            case 43: Set(rd, s < t ? 1u : 0); break;
            default: Raise(10); break;
        }
    }
}
