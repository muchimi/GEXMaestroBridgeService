# GexThree

This Windows x64 test program creates three neutral HIDMaestro joysticks directly. Each has 8 axes, 128 buttons and 4 hats. It uses the original GEX identity keys and makes one attempt per device, even if an earlier attempt fails. It runs without Gremlin, OSC or the bridge and never reads or changes the bridge's saved definitions.

1. Extract the ZIP into a private folder. Place the official HIDMaestro 2.1.0 `HIDMaestro.Core.dll` beside `GexThree.exe`. You can copy the DLL from an existing bridge installation. The .NET runtime is included in the EXE.
2. For an isolated test, close applications using the virtual devices and stop the GEX Maestro Bridge service or console on this PC. This temporarily disconnects its devices. The test does not stop or restart the service for you.
3. Right-click `GexThree.exe` and choose **Run as administrator**. HIDMaestro may install its driver on first use.
4. Leave the console open and run `joy.cpl` to check for `gex-1`, `gex-2` and `gex-3`. Press Enter or Ctrl+C in the console to release the test devices. Restart the bridge if you stopped it.

The console prints the path of the timestamped `%TEMP%\GexThree-*.log`. If creation fails, collect that file and the matching section of `%TEMP%\HIDMaestro\teardown_diag.log` if present. The SDK log can include earlier runs.

Run `GexThree.exe --check` to build the three profiles without administrator rights or device creation. To build from source, use the .NET 10 SDK or later and run `dotnet publish -c Release -p:HidMaestroDll="C:\path\to\HIDMaestro.Core.dll"` in the project directory.
