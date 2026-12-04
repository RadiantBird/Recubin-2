using System.Diagnostics;
using System.Globalization;

namespace Recubin;

internal sealed class Heartbeat : IDisposable {
    private readonly Process watchman;
    private long lastSent;

    internal Heartbeat() {
        string file = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "Watchman.exe" : "Watchman");
        string? host = Environment.ProcessPath;
        bool launchedByDotnet = string.Equals(Path.GetFileNameWithoutExtension(host), "dotnet", StringComparison.OrdinalIgnoreCase);
        var settings = new ProcessStartInfo(launchedByDotnet ? host! : file) {
            UseShellExecute = false,
            RedirectStandardInput = true,
            CreateNoWindow = true
        };
        if (launchedByDotnet) settings.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Watchman.dll"));
        using var engine = Process.GetCurrentProcess();
        settings.ArgumentList.Add("--monitor");
        settings.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        settings.ArgumentList.Add(engine.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture));
        watchman = Process.Start(settings) ?? throw new InvalidOperationException("Could not start Watchman.");
    }

    internal void Pulse() {
        long now = Stopwatch.GetTimestamp();
        if (lastSent != 0 && Stopwatch.GetElapsedTime(lastSent, now).TotalMilliseconds < 250) return;
        if (watchman.HasExited) throw new InvalidOperationException("Watchman exited during playback.");

        var pipe = watchman.StandardInput.BaseStream;
        pipe.WriteByte(1);
        pipe.Flush();
        lastSent = now;
    }

    public void Dispose() {
        using (watchman) {
            try {
                watchman.StandardInput.Close();
            }
            catch (IOException) {
                // A terminated Watchman may already have closed the pipe.
            }
            watchman.WaitForExit(2000);
        }
    }
}
