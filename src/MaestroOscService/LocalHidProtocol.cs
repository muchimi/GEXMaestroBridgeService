using System.Buffers.Binary;

namespace GEXMaestroBridgeService;

internal interface ILocalHidSession : IDisposable
{
    void Keyboard(byte modifiers, ReadOnlySpan<byte> keys);
    void Mouse(byte buttons, short x, short y, sbyte wheel, sbyte pan);
    void Position(ushort x, ushort y);
    void Consumer(ReadOnlySpan<ushort> usages);
    void Release();
}

internal static class LocalHidProtocol
{
    public const byte Version = 2;
    public const int MaxReportLength = 34;

    // One request per pipe message. Validate the entire message before touching HID.
    public static bool Dispatch(ReadOnlySpan<byte> report, ILocalHidSession devices)
    {
        if (report.IsEmpty || report.Length > MaxReportLength) return false;
        switch (report[0])
        {
            case 1 when report.Length >= 2:
                var keys = report[2..];
                for (int i = 0; i < keys.Length; i++)
                {
                    if (keys[i] is < 0x04 or > 0xA4 || keys[..i].Contains(keys[i]))
                        return false;
                }
                devices.Keyboard(report[1], keys);
                return true;
            case 2 when report.Length == 8 && report[1] <= 0x1f:
                devices.Mouse(report[1], BinaryPrimitives.ReadInt16LittleEndian(report[2..]),
                    BinaryPrimitives.ReadInt16LittleEndian(report[4..]), (sbyte)report[6], (sbyte)report[7]);
                return true;
            case 3 when report.Length == 1:
                devices.Release();
                return true;
            case 4 when report.Length == 5:
                ushort x = BinaryPrimitives.ReadUInt16LittleEndian(report[1..]);
                ushort y = BinaryPrimitives.ReadUInt16LittleEndian(report[3..]);
                if (x > 32767 || y > 32767) return false;
                devices.Position(x, y);
                return true;
            case 5 when report.Length <= 17 && report.Length % 2 == 1:
                Span<ushort> usages = stackalloc ushort[(report.Length - 1) / 2];
                for (int i = 0; i < usages.Length; i++)
                {
                    ushort usage = BinaryPrimitives.ReadUInt16LittleEndian(report[(1 + 2 * i)..]);
                    if (usage is 0 or > 0x3ff || usages[..i].Contains(usage)) return false;
                    usages[i] = usage;
                }
                devices.Consumer(usages);
                return true;
            default:
                return false;
        }
    }
}
