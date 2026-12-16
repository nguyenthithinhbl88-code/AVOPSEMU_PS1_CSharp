namespace AVOPSEMU.Core;

[Flags]
public enum PadButton : ushort
{
    Select = 1, Start = 8, Up = 0x10, Right = 0x20, Down = 0x40, Left = 0x80,
    L2 = 0x100, R2 = 0x200, L1 = 0x400, R1 = 0x800,
    Triangle = 0x1000, Circle = 0x2000, Cross = 0x4000, Square = 0x8000
}

// SIO0 + một tay cầm số (ID 5A41h) ở cổng 1. Cổng 2 và thẻ nhớ: chưa cắm. Độ trễ là XẤP XỈ.
public sealed class Sio
{
    // ACK phải đến SAU khi byte đã vào RX, nếu không nhân BIOS huỷ lần đọc
    const long ByteDelay = 1100, AckDelay = 300, AckLength = 100;
    volatile ushort buttons; // bit 1 = đang nhấn; giao diện ghi từ luồng khác
    public PadButton Buttons { get => (PadButton)buttons; set => buttons = (ushort)value; }
    ushort mode, ctrl, baud, latched;
    int step; // -1: bỏ qua tới khi nhả chọn thiết bị
    byte reply = 0xFF, rx;
    bool hasRx, ack, irq, willAck;
    long now, due = -1, ackDue = -1, ackEnd;

    public uint Read(uint o) => o switch
    {
        0x40 => Pop(),
        0x44 => 5u | (hasRx ? 2u : 0) | (ack ? 0x80u : 0) | (irq ? 0x200u : 0),
        0x48 => mode | (uint)ctrl << 16,
        0x4A => ctrl,
        0x4E => baud,
        _ => 0
    };

    uint Pop() { uint v = hasRx ? rx : 0xFFu; hasRx = false; return v; }

    public void Write(uint o, int size, uint v)
    {
        if (o == 0x40) Send((byte)v);
        else if (o == 0x48) { mode = (ushort)v; if (size == 4) Control((ushort)(v >> 16)); }
        else if (o == 0x4A) Control((ushort)v);
        else if (o == 0x4E) baud = (ushort)v;
    }

    void Control(ushort v)
    {
        if ((v & 0x40) != 0) { mode = baud = ctrl = 0; hasRx = irq = ack = false; step = 0; due = ackDue = -1; return; }
        if ((v & 0x10) != 0) irq = false;
        if ((v & 2) == 0 || ((v ^ ctrl) & 0x2000) != 0) { step = 0; due = ackDue = -1; } // nhả chọn / đổi cổng
        ctrl = (ushort)(v & ~0x50);
    }

    void Send(byte tx)
    {
        willAck = false; reply = 0xFF;
        if ((ctrl & 3) == 3 && (ctrl & 0x2000) == 0)
            switch (step)
            {
                case 0: willAck = tx == 0x01; step = willAck ? 1 : -1; break;
                case 1: reply = 0x41; willAck = tx == 0x42; latched = (ushort)~buttons; step = willAck ? 2 : -1; break;
                case 2: reply = 0x5A; willAck = true; step = 3; break;
                case 3: reply = (byte)latched; willAck = true; step = 4; break;
                case 4: reply = (byte)(latched >> 8); step = -1; break;
            }
        due = now + ByteDelay;
    }

    // true khi phát IRQ7
    public bool Tick(long cycles)
    {
        now = cycles;
        if (ack && now >= ackEnd) ack = false;
        if (due >= 0 && now >= due)
        {
            due = -1; rx = reply; hasRx = true;
            if (willAck) ackDue = now + AckDelay;
        }
        if (ackDue < 0 || now < ackDue) return false;
        ackDue = -1;
        ack = true; ackEnd = now + AckLength;
        if ((ctrl & 0x1000) == 0 || irq) return false;
        irq = true;
        return true;
    }
}
