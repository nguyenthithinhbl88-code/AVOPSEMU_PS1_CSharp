using System.Buffers.Binary;
using System.Runtime.CompilerServices;
namespace AVOPSEMU.Core;

public sealed class Bus
{
    public readonly byte[] Ram = new byte[0x200000], Scratch = new byte[0x400], Bios = new byte[0x80000];
    public readonly HashSet<uint> UnknownIo = new();
    uint cacheControl;
    public readonly Io Io;

    public Bus(byte[] bios)
    {
        if (bios.Length != Bios.Length) throw new ArgumentException("BIOS phải đúng 512 KB");
        bios.CopyTo(Bios, 0);
        Io = new Io(Ram);
    }

    // false = bus error. size = 1, 2, 4; địa chỉ đã được CPU kiểm tra căn lề.
    public bool Access(uint addr, int size, ref uint value, bool write)
    {
        if (addr == 0xFFFE0130) { if (write) cacheControl = value; else value = cacheControl; return true; }
        uint seg = addr >> 29;
        if (seg is not (0 or 4 or 5)) return false;
        uint p = addr & 0x1FFFFFFF;
        if (p < 0x800000) return Mem(Ram, (int)(p & 0x1FFFFF), size, ref value, write);
        if (p - 0x1F800000 < 0x400 && seg != 5) return Mem(Scratch, (int)(p & 0x3FF), size, ref value, write);
        if (p - 0x1FC00000 < 0x80000) return write || Mem(Bios, (int)(p & 0x7FFFF), size, ref value, false);
        if (p - 0x1F801000 < 0x2000) { uint o = p - 0x1F801000; if (write) Io.Write(o, size, value); else value = Io.Read(o) & (0xFFFFFFFF >> (32 - size * 8)); return true; }
        if (p - 0x1F000000 < 0x800000) { if (!write) value = 0xFFFFFFFF >> (32 - size * 8); return true; } // ĐX: không có thiết bị
        return false;
    }

    // Đường nhanh cho nạp lệnh (địa chỉ đã căn 4): RAM và BIOS đọc thẳng, còn lại đi qua Access
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Fetch(uint addr, out uint op)
    {
        uint seg = addr >> 29, p = addr & 0x1FFFFFFF;
        if (seg is 0 or 4 or 5)
        {
            if (p < 0x800000) { op = BinaryPrimitives.ReadUInt32LittleEndian(Ram.AsSpan((int)(p & 0x1FFFFF))); return true; }
            if (p - 0x1FC00000 < 0x80000) { op = BinaryPrimitives.ReadUInt32LittleEndian(Bios.AsSpan((int)(p & 0x7FFFF))); return true; }
        }
        op = 0;
        return Access(addr, 4, ref op, false);
    }

    static bool Mem(byte[] m, int o, int size, ref uint v, bool write)
    {
        var s = m.AsSpan(o);
        if (size == 4) { if (write) BinaryPrimitives.WriteUInt32LittleEndian(s, v); else v = BinaryPrimitives.ReadUInt32LittleEndian(s); }
        else if (size == 2) { if (write) BinaryPrimitives.WriteUInt16LittleEndian(s, (ushort)v); else v = BinaryPrimitives.ReadUInt16LittleEndian(s); }
        else if (write) s[0] = (byte)v; else v = s[0];
        return true;
    }
}
