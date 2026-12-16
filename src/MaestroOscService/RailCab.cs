namespace GEXMaestroBridgeService;

public sealed record RailCabFeedback(int Left = -1, int Middle = -1, int Right = -1, bool? SpeakerEnabled = null);

// The cab's analog and switch positions, in Windows HID report order after
// the leading zero for an unnumbered report. The last byte is reserved.
internal sealed class RailCab
{
    public const string ProfileId = "gex-rail";
    public const string Name = ProfileId;
    public const int VendorId = 0x05F3, ProductId = 0x00D2, ButtonCount = 44, InputBytes = 14, OutputBytes = 9;

    private static readonly string[] Names =
        ["Reverser", "Throttle", "AutoBrake", "IndependentBrake", "BailOff", "Wipers", "Headlights"];

    private static readonly string[] AxisNames = CustomJoystick.AxisNames[..Names.Length];

    public static ProfileInfo Capabilities() =>
        new(ProfileId, Name, VendorId, ProductId, "joystick", true,
            ButtonCount, [.. AxisNames], false, null, null, null, HatCount: 0, AddressableButtons: ButtonCount);

    // The descriptor has no Report ID item. Windows adds a zero prefix
    // to the user-mode buffers; the SDK accepts the 14-byte payload.
    public static byte[] Descriptor() =>
        [0x05, 0x0C, 0x09, 0x01, 0xA1, 0x01,
         0x09, 0x01, 0x15, 0x00, 0x26, 0xFF, 0x00, 0x75, 0x08, 0x95, InputBytes, 0x81, 0x02,
         0x09, 0x01, 0x15, 0x00, 0x26, 0xFF, 0x00, 0x75, 0x08, 0x95, OutputBytes, 0x91, 0x02,
         0xC0];

    private readonly byte[] _input = new byte[InputBytes];
    private readonly object _feedbackLock = new();
    private RailCabFeedback _feedback = new();

    public RailCab() { Reset(_ => { }); }

    private static int AxisIndex(string axis)
    {
        int index = Array.FindIndex(AxisNames, name => axis.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (index < 0) index = Array.FindIndex(Names, name => axis.Equals(name, StringComparison.OrdinalIgnoreCase));
        return index >= 0 ? index : throw new ArgumentException("Unknown rail-cab axis");
    }

    private static int ButtonIndex(object selector) => selector is int number and >= 1 and <= ButtonCount
        ? number - 1 : throw new ArgumentException($"Rail-cab buttons are numbered 1..{ButtonCount}");

    private void WriteByte(int offset, byte value, Action<byte[]> submit)
    {
        byte previous = _input[offset];
        _input[offset] = value;
        try { submit(_input); }
        catch { _input[offset] = previous; throw; }
    }

    public void Axis(string axis, float value, Action<byte[]> submit)
    {
        BackendValidation.AxisValue(value);
        WriteByte(AxisIndex(axis), (byte)MathF.Round(value * 255, MidpointRounding.AwayFromZero), submit);
    }

    public float ReadAxis(string axis) => _input[AxisIndex(axis)] / 255f;

    public void Button(object selector, bool pressed, Action<byte[]> submit)
    {
        int index = ButtonIndex(selector);
        int offset = Names.Length + index / 8;
        int mask = 1 << (index % 8);
        WriteByte(offset, (byte)(pressed ? _input[offset] | mask : _input[offset] & ~mask), submit);
    }

    public int ReadButton(object selector)
    {
        int index = ButtonIndex(selector);
        return (_input[Names.Length + index / 8] >> (index % 8)) & 1;
    }

    public void Reset(Action<byte[]> submit)
    {
        byte[] neutral = new byte[InputBytes];
        neutral[0] = neutral[1] = 128;  // reverser neutral, combined throttle/brake midpoint
        neutral[2] = neutral[3] = 255;  // brake levers released in the reference scaling
        submit(neutral);
        neutral.CopyTo(_input, 0);
    }

    // The HID SDK may separate the leading report/command byte. Support both
    // an unnumbered packet and the command delivered separately as ReportId.
    public void Receive(byte reportId, ReadOnlySpan<byte> data)
    {
        if (reportId == 0)
        {
            if (data.IsEmpty) return;
            if (data[0] == 0) data = data[1..];
            if (data.IsEmpty) return;
            reportId = data[0];
            data = data[1..];
        }
        lock (_feedbackLock)
        {
            if (reportId == 134 && data.Length >= 3)
                _feedback = _feedback with { Left = data[2], Middle = data[1], Right = data[0] };
            if (reportId == 133 && data.Length >= 6)
                _feedback = _feedback with { SpeakerEnabled = (data[5] & 1) != 0 };
        }
    }

    public RailCabFeedback Feedback()
    {
        lock (_feedbackLock) return _feedback;
    }

    public StateInfo State()
    {
        var axes = AxisNames.ToDictionary(axis => axis, ReadAxis);
        var pressed = Enumerable.Range(1, ButtonCount).Where(button => ReadButton(button) == 1).ToArray();
        long mask = pressed.Aggregate(0L, (bits, number) => bits | (1L << (number - 1)));
        return new(axes, mask, 0, pressed, [], Feedback());
    }
}
