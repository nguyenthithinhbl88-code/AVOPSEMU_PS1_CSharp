namespace AVOPSEMU.Core;

// Controller CD rút gọn. Độ trễ là giá trị XẤP XỈ; chưa có subchannel, báo cáo vị trí khi Play.
public sealed partial class CdRom
{
    readonly List<(Stream Data, int Start, int Count)> files = new();
    readonly Queue<byte> param = new(), result = new();
    readonly Queue<(long Due, int Int, byte[] Data)> queue = new();
    readonly byte[] sector = new byte[2352];
    readonly List<int> tracks = new() { 0 }; // LBA đầu mỗi track
    int total;
    int index, enable, flag, mode, lba, target, pos, end;
    bool reading, motor, line;
    long now, nextSector;

    public void Open(string path)
    {
        var starts = new List<int>();
        var paths = new List<string>();
        if (path.EndsWith(".cue", StringComparison.OrdinalIgnoreCase))
        { // mọi FILE/INDEX 01; các FILE nối tiếp nhau trên đĩa
            var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
            int fileStart = 0, fileSize = 0;
            foreach (var line in File.ReadLines(path))
            {
                var t = line.Trim();
                if (t.StartsWith("FILE"))
                {
                    var file = Path.Combine(dir, t.Split('"')[1]);
                    paths.Add(file);
                    fileStart += fileSize;
                    fileSize = (int)(new FileInfo(file).Length / 2352);
                }
                else if (t.StartsWith("INDEX 01"))
                {
                    var p = t[8..].Trim().Split(':');
                    starts.Add(fileStart + (int.Parse(p[0]) * 60 + int.Parse(p[1])) * 75 + int.Parse(p[2]));
                }
            }
            if (paths.Count == 0) throw new InvalidDataException("File CUE không có dòng FILE");
        }
        else paths.Add(path);
        var opened = new List<(Stream, int, int)>();
        int sectors = 0;
        foreach (var file in paths)
        {
            var stream = File.OpenRead(file);
            int count = (int)(stream.Length / 2352);
            opened.Add((stream, sectors, count));
            sectors += count;
        }
        foreach (var f in files) f.Data.Dispose();
        files.Clear(); files.AddRange(opened);
        motor = true;
        tracks.Clear(); tracks.AddRange(starts.Count > 0 ? starts : [0]);
        total = sectors;
    }

    void ReadSector(int n, byte[] dst)
    {
        Array.Clear(dst);
        foreach (var (data, start, count) in files)
            if (n >= start && n < start + count)
            {
                data.Position = (long)(n - start) * 2352;
                data.ReadAtLeast(dst, 2352, false);
                return;
            }
    }

    // GetTD: track 0 = cuối đĩa; thời gian tuyệt đối tính cả 2 giây lead-in
    void GetTD(int n)
    {
        if (n > tracks.Count) { Reply(5, 0xC4E1, (byte)(Stat | 1), 0x10); return; }
        int f = (n == 0 ? total : tracks[n - 1]) + 150;
        Reply(3, 0xC4E1, Stat, Bcd(f / 4500), Bcd(f / 75 % 60));
    }

    byte Stat => (byte)((motor ? 2 : 0) | (reading ? 0x20 : 0) | (playing ? 0x80 : 0));
    static int Bin(byte b) => (b >> 4) * 10 + (b & 15);
    static byte Bcd(int n) => (byte)((n / 10 << 4) | (n % 10));
    void Reply(int irq, long delay, params byte[] data) => queue.Enqueue((now + delay, irq, data));

    public byte Read(int port) => port switch
    {
        0 => (byte)(index | (param.Count == 0 ? 8 : 0) | (param.Count < 16 ? 16 : 0) | (result.Count > 0 ? 32 : 0) | (pos < end ? 64 : 0)),
        1 => result.Count > 0 ? result.Dequeue() : (byte)0,
        2 => ReadData(),
        _ => (byte)(0xE0 | ((index & 1) == 0 ? enable : flag))
    };

    public byte ReadData() => pos < end ? sector[pos++] : (byte)0;

    public void Write(int port, byte v)
    {
        if (port == 0) index = v & 3;
        else if (port != 0 && index >= 2) SetVolume(port, v);
        else if (port == 1 && index == 0) Command(v);
        else if (port == 2 && index == 0) { if (param.Count < 16) param.Enqueue(v); }
        else if (port == 2 && index == 1) enable = v & 0x1F;
        else if (port == 3 && index == 0)
        {
            if ((v & 0x80) == 0) pos = end = 0;
            else if (pos >= end)
            {
                pos = (mode & 0x20) != 0 ? 12 : sector[15] == 1 ? 16 : 24;
                end = pos + ((mode & 0x20) != 0 ? 0x924 : 0x800);
            }
        }
        else if (port == 3 && index == 1) { flag &= ~(v & 0x1F); if ((v & 0x40) != 0) param.Clear(); }
    }

    void Command(byte cmd)
    {
        var p = param.ToArray(); param.Clear(); queue.Clear();
        const long Ack = 0xC4E1;
        void Ok() => Reply(3, Ack, Stat);
        if (files.Count == 0 && cmd is 0x03 or 0x06 or 0x15 or 0x1B or 0x13 or 0x14 or 0x1E) { Reply(5, Ack, 0x11, 0x80); return; }
        switch (cmd)
        {
            case 0x01: Ok(); break;
            case 0x0B: muted = true; Ok(); break;
            case 0x0C: muted = false; Ok(); break;
            case 0x0D: if (p.Length >= 2) { filterFile = p[0]; filterChannel = p[1]; } Ok(); break;
            case 0x02: if (p.Length >= 3) target = (Bin(p[0]) * 60 + Bin(p[1])) * 75 + Bin(p[2]) - 150; seekPending = true; Ok(); break;
            case 0x06: case 0x1B: Ok(); playing = false; ResetXa(); if (seekPending) lba = target; seekPending = false; motor = reading = true; nextSector = now + 1_000_000; break;
            case 0x07: motor = true; Ok(); Reply(2, 0x100000, Stat); break;
            case 0x08: playing = false; Ok(); reading = motor = false; Reply(2, 0x100000, Stat); break;
            case 0x09: Ok(); reading = playing = false; Reply(2, 0x200000, Stat); break;
            case 0x0A: Ok(); mode = 0x20; reading = playing = muted = false; motor = files.Count > 0; Reply(2, 0x13CCE, Stat); break;
            case 0x0E: if (p.Length > 0) mode = p[0]; Ok(); break;
            case 0x10: Reply(3, Ack, sector[12..20]); break;
            case 0x03: Play(p); Ok(); break;
            case 0x13: Reply(3, Ack, Stat, 1, Bcd(tracks.Count)); break;
            case 0x14: GetTD(p.Length > 0 ? Bin(p[0]) : 0); break;
            case 0x15: case 0x16: Ok(); reading = playing = false; lba = target; seekPending = false; motor = true; Reply(2, 0x100000, Stat); break;
            case 0x19 when p.Length > 0 && p[0] == 0x20: Reply(3, Ack, 0x97, 0x01, 0x10, 0xC2); break; // ĐX
            case 0x1A:
                if (files.Count == 0) { Ok(); Reply(5, Ack + 0x4A00, 0x08, 0x40, 0, 0, 0, 0, 0, 0); }
                else { Ok(); Reply(2, Ack + 0x4A00, 0x02, 0, 0x20, 0, (byte)'S', (byte)'C', (byte)'E', (byte)'A'); }
                break;
            case 0x1E: Ok(); Reply(2, 0x200000, Stat); break;
            default: Reply(5, Ack, (byte)(Stat | 1), 0x40); break;
        }
    }

    // true đúng một lần khi đường IRQ chuyển 0 -> 1
    public bool Tick(long cycles)
    {
        now = cycles;
        if (flag == 0 && queue.Count > 0 && now >= queue.Peek().Due)
        {
            var r = queue.Dequeue(); flag = r.Int;
            result.Clear(); foreach (var b in r.Data) result.Enqueue(b);
        }
        else if (flag == 0 && queue.Count == 0 && reading && now >= nextSector && files.Count > 0)
        {
            ReadSector(lba++, raw);
            nextSector = now + ((mode & 0x80) != 0 ? 225792 : 451584);
            if (!HandleXa(raw))
            {
                raw.CopyTo(sector, 0);
                flag = 1; result.Clear(); result.Enqueue(Stat);
            }
        }
        if (playing && now >= nextSector) PlaySector();
        bool level = (flag & enable) != 0, edge = level && !line;
        line = level;
        return edge;
    }
}
