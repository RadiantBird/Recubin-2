using System.Diagnostics;
using Recubin;

internal static class WatchmanChecks {
    internal static int RunChild(bool stall) {
        using var heartbeat = new Heartbeat();
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(8)) {
            heartbeat.Pulse();
            Thread.Sleep(100);
        }
        if (stall) {
            Console.WriteLine("Stalling");
            while (true) { }
        }
        return 0;
    }

    internal static void Run() {
        Test(false);
        Test(true);
        Console.WriteLine("Watchman checks passed.");
    }

    private static void Test(bool stall) {
        string host = Environment.ProcessPath ?? throw new InvalidOperationException("No test executable.");
        var settings = new ProcessStartInfo(host) {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        if (string.Equals(Path.GetFileNameWithoutExtension(host), "dotnet", StringComparison.OrdinalIgnoreCase)) {
            settings.ArgumentList.Add(typeof(WatchmanChecks).Assembly.Location);
        }
        settings.ArgumentList.Add(stall ? "--heartbeat-stall" : "--heartbeat-healthy");
        using var child = Process.Start(settings) ?? throw new InvalidOperationException("Could not run Watchman check.");
        var output = child.StandardOutput.ReadToEndAsync();
        var error = child.StandardError.ReadToEndAsync();
        try {
            if (!child.WaitForExit(25_000)) throw new TimeoutException("Watchman did not finish the heartbeat check.");
            if (!Task.WaitAll([output, error], 5000)) throw new TimeoutException("Watchman left the output pipes open.");
            bool correctlyTerminated = stall && child.ExitCode != 0 && output.Result.Contains("Stalling") &&
                error.Result.Contains("stopped responding for 7 seconds");
            if (!(stall ? correctlyTerminated : child.ExitCode == 0)) {
                throw new InvalidOperationException($"Unexpected watchdog result ({child.ExitCode}): {output.Result} {error.Result}");
            }
        }
        finally {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
        }
    }
}
