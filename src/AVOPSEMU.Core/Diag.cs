using System.Text;
namespace AVOPSEMU.Core;

// Ghi sự kiện gần nhất + thống kê điểm nóng để tìm chỗ bị kẹt.
public sealed class Diag
{
    readonly Queue<string> events = new();
    readonly Dictionary<uint, int> pcs = new();
    readonly IoCounter reads = new(), writes = new();
    readonly HashSet<string> calls = new();
    readonly StringBuilder ttyText = new();
    public string? Crash { get; private set; }
    public void Put(char c) { ttyText.Append(c); if (ttyText.Length > 8000) ttyText.Remove(0, 4000); }
    public void Capture(string cpuState) => Crash = cpuState + "== Sự kiện trước lỗi\n" + string.Join("\n", events) + "\n";
    public void Event(string s) { events.Enqueue(s); if (events.Count > 200) events.Dequeue(); }
    public void Pc(uint pc) => pcs[pc] = pcs.GetValueOrDefault(pc) + 1;
    public void Io(uint off, bool write) => (write ? writes : reads).Add(off);
    public void Call(uint table, uint fn, long cycle) { var k = $"{table:X}({fn & 0xFF:X2}h)"; if (calls.Add(k)) Event($"[{cycle}] BIOS gọi lần đầu {k}"); }
    // chỉ xoá thống kê, giữ sự kiện: để điểm nóng phản ánh giai đoạn đang kẹt
    public void NewWindow() { pcs.Clear(); reads.Clear(); writes.Clear(); }

    public string Report(Cpu cpu, Bus bus)
    {
        var s = new StringBuilder($"PC={cpu.Pc:X8} SR={cpu.Cop0[12]:X8} CAUSE={cpu.Cop0[13]:X8} EPC={cpu.Cop0[14]:X8} I_STAT={bus.Io.Stat:X3} I_MASK={bus.Io.Mask:X3}\n");
        void Top(string title, IEnumerable<KeyValuePair<uint, int>> m, bool code)
        {
            s.AppendLine($"== {title}");
            foreach (var (a, n) in m.OrderByDescending(x => x.Value).Take(12))
            {
                uint op = 0; if (code) bus.Access(a, 4, ref op, false);
                s.AppendLine($"{a:X8} x{n}" + (code ? $"  op={op:X8}" : ""));
            }
        }
        Top("PC nóng", pcs, true); Top("I/O đọc", reads.Items(), false); Top("I/O ghi", writes.Items(), false);
        s.AppendLine("== Sự kiện"); foreach (var e in events) s.AppendLine(e);
        s.AppendLine("== TTY (đoạn cuối)").AppendLine(ttyText.ToString());
        if (Crash != null) s.AppendLine("== LỖI ĐẦU TIÊN").Append(Crash);
        return s.ToString();
    }
}

// Đếm truy cập I/O bằng mảng thay cho Dictionary; giữ thứ tự xuất hiện đầu tiên để báo cáo không đổi
sealed class IoCounter
{
    readonly int[] n = new int[0x2000];
    readonly List<uint> order = new();
    public void Add(uint off) { if (n[off]++ == 0) order.Add(off); }
    public void Clear() { Array.Clear(n); order.Clear(); }
    public IEnumerable<KeyValuePair<uint, int>> Items() => order.Select(o => KeyValuePair.Create(0x1F801000 + o, n[o]));
}
