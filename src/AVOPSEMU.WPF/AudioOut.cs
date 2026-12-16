using System.Runtime.InteropServices;
using AVOPSEMU.Core;

// Phát 44.1 kHz stereo 16 bit qua waveOut (winmm), không cần thư viện ngoài.
internal sealed class AudioOut : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    struct Format { public ushort Tag, Channels; public uint Rate, BytesPerSecond; public ushort Align, Bits, Extra; }
    [StructLayout(LayoutKind.Sequential)]
    struct Header { public IntPtr Data; public uint Length, Recorded; public IntPtr User; public uint Flags, Loops; public IntPtr Next, Reserved; }

    [DllImport("winmm.dll")] static extern int waveOutOpen(out IntPtr handle, uint device, ref Format format, IntPtr callback, IntPtr instance, uint flags);
    [DllImport("winmm.dll")] static extern int waveOutPrepareHeader(IntPtr handle, IntPtr header, int size);
    [DllImport("winmm.dll")] static extern int waveOutUnprepareHeader(IntPtr handle, IntPtr header, int size);
    [DllImport("winmm.dll")] static extern int waveOutWrite(IntPtr handle, IntPtr header, int size);
    [DllImport("winmm.dll")] static extern int waveOutReset(IntPtr handle);
    [DllImport("winmm.dll")] static extern int waveOutClose(IntPtr handle);

    const int Count = 4, Shorts = 1024 * 2; // 4 đệm, mỗi đệm khoảng 23 ms
    static readonly int FlagsOffset = (int)Marshal.OffsetOf<Header>(nameof(Header.Flags));
    readonly IntPtr handle;
    readonly IntPtr[] headers = new IntPtr[Count], data = new IntPtr[Count];
    readonly Thread? thread;
    volatile bool quit;
    public bool Ok => thread != null;
    long played, underruns;
    public long Played => Interlocked.Read(ref played);       // số mẫu stereo thật đã đưa ra loa
    public long Underruns => Interlocked.Read(ref underruns); // số lần vòng đệm cạn khi loa cần dữ liệu

    public AudioOut(Func<Spu?> source)
    {
        var f = new Format { Tag = 1, Channels = 2, Rate = 44100, BytesPerSecond = 44100 * 4, Align = 4, Bits = 16 };
        if (waveOutOpen(out handle, uint.MaxValue, ref f, IntPtr.Zero, IntPtr.Zero, 0) != 0) return; // không có thiết bị
        int size = Marshal.SizeOf<Header>();
        for (int i = 0; i < Count; i++)
        {
            data[i] = Marshal.AllocHGlobal(Shorts * 2);
            headers[i] = Marshal.AllocHGlobal(size);
            Marshal.StructureToPtr(new Header { Data = data[i], Length = Shorts * 2 }, headers[i], false);
            waveOutPrepareHeader(handle, headers[i], size);
        }
        thread = new Thread(() =>
        {
            var buffer = new short[Shorts];
            var queued = new bool[Count];
            int i = 0;
            while (!quit)
            {
                // cờ WHDR_DONE = 1
                if (queued[i] && (Marshal.ReadInt32(headers[i], FlagsOffset) & 1) == 0) { Thread.Sleep(2); continue; }
                Array.Clear(buffer);
                var spu = source();
                if (spu != null)
                {
                    int n = spu.Drain(buffer);
                    Interlocked.Add(ref played, n / 2);
                    if (n < Shorts) Interlocked.Increment(ref underruns);
                }
                Marshal.Copy(buffer, 0, data[i], Shorts);
                waveOutWrite(handle, headers[i], size);
                queued[i] = true;
                i = (i + 1) % Count;
            }
        }) { IsBackground = true };
        thread.Start();
    }

    public void Dispose()
    {
        if (thread is null) return;
        quit = true; thread.Join();
        waveOutReset(handle);
        for (int i = 0; i < Count; i++)
        {
            waveOutUnprepareHeader(handle, headers[i], Marshal.SizeOf<Header>());
            Marshal.FreeHGlobal(headers[i]); Marshal.FreeHGlobal(data[i]);
        }
        waveOutClose(handle);
    }
}
