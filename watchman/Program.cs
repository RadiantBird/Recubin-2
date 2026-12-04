using System.Diagnostics;
using System.Globalization;

if (args is not ["--monitor", var pid, var start] || !Console.IsInputRedirected ||
    !int.TryParse(pid, NumberStyles.None, CultureInfo.InvariantCulture, out int processId) ||
    !long.TryParse(start, NumberStyles.None, CultureInfo.InvariantCulture, out long startTicks)) {
    Console.Error.WriteLine("Usage: Watchman --monitor <engine PID> <UTC start ticks> (redirected heartbeat input required)");
    return 2;
}

try {
    using var engine = Process.GetProcessById(processId);
    // Linux computes StartTime from boot time and can round it differently across processes.
    if (engine.HasExited || Math.Abs(engine.StartTime.ToUniversalTime().Ticks - startTicks) >= TimeSpan.TicksPerSecond) return 0;

    using var input = Console.OpenStandardInput();
    try {
        while (true) {
            // The deadline must work even when the platform's console pipe read cannot be canceled.
            int heartbeat = await Task.Run(input.ReadByte).WaitAsync(TimeSpan.FromSeconds(7));
            if (heartbeat < 0 || engine.HasExited) return 0;
        }
    }
    catch (TimeoutException) {
        if (!engine.HasExited) {
            engine.Kill();
            Console.Error.WriteLine("Watchman: the engine stopped responding for 7 seconds and was terminated.");
        }
    }
    catch (IOException) when (engine.HasExited) {
    }
    return 0;
}
catch (ArgumentException) {
    // The process may have exited before lookup.
    return 0;
}
catch (InvalidOperationException) {
    // The process may have exited between the last check and Kill().
    return 0;
}
catch (Exception ex) {
    Console.Error.WriteLine($"Watchman: {ex.Message}");
    return 1;
}
