using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.Extensions.Logging;

namespace GEXMaestroBridgeService;

internal sealed class TobiiGaze(ILogger logger) : IDisposable
{
    private sealed record Sample(double X, double Y, long Received);
    private object? _host;
    private object? _stream;
    private Sample? _latest;

    public static TobiiGaze? Open(string sdkDirectory, ILogger logger)
    {
        if (!Environment.UserInteractive)
        {
            logger.LogWarning("Tobii gaze requires GEX Bridge to run in the interactive desktop session.");
            return null;
        }
        if (string.IsNullOrWhiteSpace(sdkDirectory))
            sdkDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tobii", "Tobii EyeX");

        var gaze = new TobiiGaze(logger);
        try
        {
            // Load the SDK from the local Tobii installation. The bridge installer does not redistribute it.
            string directory = Path.GetFullPath(sdkDirectory);
            var assembly = new TobiiLoadContext(directory).LoadFromAssemblyPath(Path.Combine(directory, "Tobii.Interaction.Net.dll"));
            var hostType = assembly.GetType("Tobii.Interaction.Host", throwOnError: true)!;
            gaze._host = Activator.CreateInstance(hostType, "GEX Bridge");
            var streams = hostType.GetProperty("Streams")!.GetValue(gaze._host)!;
            var create = streams.GetType().GetMethod("CreateGazePointDataStream")!;
            gaze._stream = create.Invoke(streams, [Type.Missing, Type.Missing])!;
            gaze._stream.GetType().GetMethod("GazePoint", [typeof(Action<double, double, double>)])!
                .Invoke(gaze._stream, [(Action<double, double, double>)gaze.OnGaze]);
            logger.LogInformation("Tobii.Interaction gaze input initialized.");
            return gaze;
        }
        catch (Exception error)
        {
            logger.LogWarning(error, "Could not initialize Tobii gaze from {Directory}", sdkDirectory);
            gaze.Dispose();
            return null;
        }
    }

    private void OnGaze(double x, double y, double timestamp)
    {
        Volatile.Write(ref _latest, double.IsFinite(x) && double.IsFinite(y)
            ? new Sample(x, y, Stopwatch.GetTimestamp()) : null);
    }

    public (double X, double Y)? Read()
    {
        var sample = Volatile.Read(ref _latest);
        return sample is not null && Stopwatch.GetElapsedTime(sample.Received).TotalMilliseconds < 750
            ? (sample.X, sample.Y) : null;
    }

    public void Dispose()
    {
        try { (_host as IDisposable)?.Dispose(); }
        catch (Exception error) { logger.LogWarning(error, "Could not close the Tobii gaze stream"); }
        _host = _stream = null;
        Volatile.Write(ref _latest, null);
    }

    private sealed class TobiiLoadContext(string directory) : AssemblyLoadContext
    {
        protected override Assembly? Load(AssemblyName name)
        {
            if (name.Name?.StartsWith("Tobii.", StringComparison.Ordinal) != true)
                return null;
            var path = Path.Combine(directory, name.Name + ".dll");
            return File.Exists(path) ? LoadFromAssemblyPath(path) : null;
        }

        protected override IntPtr LoadUnmanagedDll(string name)
        {
            var path = Path.Combine(directory, name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? name : name + ".dll");
            return File.Exists(path) ? LoadUnmanagedDllFromPath(path) : IntPtr.Zero;
        }
    }
}
