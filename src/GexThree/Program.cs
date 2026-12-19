// SPDX-License-Identifier: GPL-3.0-or-later
using System.Security.Principal;
using HIDMaestro;

if (args is not ([] or ["--check"]))
{
    Console.WriteLine("GexThree.exe [--check]    Check builds profiles without creating hardware.");
    return 2;
}

bool check = args.Length != 0;
Environment.SetEnvironmentVariable("HIDMAESTRO_DIAG", "1");
string path = Path.Combine(Path.GetTempPath(), $"GexThree-{DateTime.Now:yyyyMMdd-HHmmss}-{Environment.ProcessId}.log");
using var log = new StreamWriter(path) { AutoFlush = true };
void Write(string text)
{
    string line = $"[{DateTime.Now:HH:mm:ss.fff}] {text}";
    Console.WriteLine(line);
    log.WriteLine(line);
}

Write($"GexThree | {Environment.OSVersion} | log: {path}");
Write($"SDK diagnostics: {Path.Combine(Path.GetTempPath(), "HIDMaestro", "teardown_diag.log")}");
try
{
    if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "HIDMaestro.Core.dll")))
        throw new FileNotFoundException("Put the official HIDMaestro.Core.dll beside GexThree.exe.");
    if (!check)
    {
        using var user = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator))
            throw new InvalidOperationException("Right-click GexThree.exe and choose Run as administrator.");
    }
    return Joysticks.Run(check, Write);
}
catch (Exception error)
{
    Write(error.ToString());
    if (!check && !Console.IsInputRedirected)
    {
        Console.WriteLine("Press Enter to close.");
        Console.ReadLine();
    }
    return 1;
}

static class Joysticks
{
    // Fixed snapshot of the GEX default joystick. No bridge code or profile files required.
    private static readonly string[] Keys =
    [
        "GEX:ordered-joystick:v1:01:142",
        "GEX:ordered-joystick:v1:02:77",
        "GEX:ordered-joystick:v1:03:35"
    ];
    private static readonly byte[] Descriptor = Convert.FromHexString(
        "05010904A101" +                                     // Joystick application
        "05091901298015002501750195808102" +                 // 128 buttons
        "050109300931093209330934093509360937" +
        "16018026FF7F36018046FF7F751095088102" +             // 8 signed axes
        "05010939093909390939150025073500463B0165147508950481426500C0"); // 4 hats
    private static readonly byte[] Neutral = [.. new byte[32], 255, 255, 255, 255];

    public static int Run(bool check, Action<string> write)
    {
        write($"HIDMaestro {typeof(HMContext).Assembly.GetName().Version} | 8 axes, 128 buttons, 4 hats");
        using var stop = new ManualResetEventSlim();
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; stop.Set(); };
        Console.CancelKeyPress += cancel;
        int successes = 0;
        try
        {
            using var context = check ? null : new HMContext();
            for (int i = 0; i < Keys.Length && !stop.IsSet; i++)
            {
                string id = $"gex-{i + 1}";
                ushort pid = (ushort)(0x4701 + i);
                write($"{id} | VID 0001 PID {pid:X4} | {Keys[i]}");
                try
                {
                    var profile = new HMProfileBuilder().Id("gex-" + id).Name(id).Vendor("GEX")
                        .Vid(1).Pid(pid).ProductString(id).ManufacturerString("GEX").DeviceDescription(id)
                        .Type("joystick").Connection("usb").Descriptor(Descriptor).InputReportSize(Neutral.Length)
                        .DeviceModel("none").XInput("{}").Build();
                    if (context is not null)
                    {
                        var controller = context.CreateController(profile, Keys[i]);
                        try { controller.SubmitRawReport(Neutral); }
                        catch { controller.Dispose(); throw; }
                        write($"{id} created at transport index {controller.TransportIndex}.");
                    }
                    else write($"{id} profile built, {Descriptor.Length} descriptor bytes, {Neutral.Length} report bytes.");
                    successes++;
                }
                catch (Exception error) { write($"{id} failed: {error}"); }
            }
            write($"{successes}/3 {(check ? "profiles built" : "devices created")}.");
            if (!check && !stop.IsSet)
            {
                write("Inspect the devices in joy.cpl. Press Enter or Ctrl+C to release them and exit.");
                if (Console.IsInputRedirected) stop.Wait();
                else while (!stop.Wait(100))
                    if (Console.KeyAvailable && Console.ReadKey(true).Key == ConsoleKey.Enter) break;
            }
        }
        finally { Console.CancelKeyPress -= cancel; }
        if (!check) write("HIDMaestro context disposed.");
        return successes == 3 ? 0 : 1;
    }
}
