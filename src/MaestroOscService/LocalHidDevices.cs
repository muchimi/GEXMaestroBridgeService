#if !MOCK_ONLY
using System.Buffers.Binary;
using HIDMaestro;

namespace GEXMaestroBridgeService;

// Separate from the UDP controller catalog. Only an authorized pipe session owns these devices.
internal sealed class LocalHidDevices : ILocalHidSession
{
    private readonly HMContext _context = new();
    private HMController? _keyboard;
    private HMController? _mouse;

    internal static HMProfile KeyboardProfile() =>
        Profile("gex-kbd", "keyboard", 0x4901, new HidDescriptorBuilder().KeyboardNkro(reportId: 1).ConsumerControl(slots: 8, reportId: 2).Build());

    internal static HMProfile MouseProfile() =>
        Profile("gex-mouse", "mouse", 0x4902, new HidDescriptorBuilder().Mouse(reportId: 1)
            .Mouse(absolute: true, wheel: false, pan: false, reportId: 2).Build());

    private static HMProfile Profile(string name, string type, ushort pid, byte[] descriptor) =>
        new HMProfileBuilder().Id(name).Name(name).Vendor("GEX").Type(type).Connection("usb")
            .Vid(GexDeviceIdentity.VendorId).Pid(pid).ManufacturerString("GEX").ProductString(name)
            .DeviceDescription(name).Descriptor(descriptor).Build();

    public void Keyboard(byte modifiers, ReadOnlySpan<byte> keys)
    {
        _keyboard ??= _context.CreateController(KeyboardProfile(), "GEX:local-hid:gex-kbd");
        Span<HMKey> usages = stackalloc HMKey[keys.Length];
        for (int i = 0; i < keys.Length; i++) usages[i] = (HMKey)keys[i];
        _keyboard.SubmitKeyboard((HMKeyModifiers)modifiers, usages);
    }

    public void Mouse(byte buttons, short x, short y, sbyte wheel, sbyte pan)
    {
        _mouse ??= _context.CreateController(MouseProfile(), "GEX:local-hid:gex-mouse");
        _mouse.SubmitMouse(new HMMouseState { Buttons = (HMMouseButtons)buttons, X = x, Y = y, Wheel = wheel, Pan = pan });
    }

    public void Position(ushort x, ushort y)
    {
        _mouse ??= _context.CreateController(MouseProfile(), "GEX:local-hid:gex-mouse");
        _mouse.SubmitRawExtendedReport(AbsoluteMouseReport(x, y));
    }

    // The SDK's typed mouse submit addresses the first (relative) collection.
    // The absolute collection has its own report ID and contains only position.
    internal static byte[] AbsoluteMouseReport(ushort x, ushort y)
    {
        byte[] report = [2, 0, 0, 0, 0, 0];
        BinaryPrimitives.WriteUInt16LittleEndian(report.AsSpan(2), x);
        BinaryPrimitives.WriteUInt16LittleEndian(report.AsSpan(4), y);
        return report;
    }

    public void Consumer(ReadOnlySpan<ushort> usages)
    {
        _keyboard ??= _context.CreateController(KeyboardProfile(), "GEX:local-hid:gex-kbd");
        _keyboard.SubmitConsumer(usages);
    }

    public void Release()
    {
        try
        {
            _keyboard?.SubmitKeyboard(HMKeyModifiers.None, ReadOnlySpan<HMKey>.Empty);
            _keyboard?.SubmitConsumer(ReadOnlySpan<ushort>.Empty);
        }
        finally { _mouse?.SubmitMouse(default); }
    }

    public void Dispose()
    {
        try { Release(); }
        finally { _context.Dispose(); }
    }
}
#endif
