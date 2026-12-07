using System.Diagnostics;
using System.Globalization;
using System.Threading;

namespace Recubin;

internal sealed class TerrainProfile : IDisposable {
    private const int SampleLimit = 1_000_000;
    private static readonly AsyncLocal<TerrainProfile?> current = new();

    private readonly StreamWriter output;
    private readonly long started = Stopwatch.GetTimestamp();
    private readonly List<Sample> samples = new();
    private readonly object samplesLock = new();
    private bool truncated;

    private readonly record struct Sample(string Name, long Start, double Value);
    internal readonly struct Timing(TerrainProfile? profile, string name, long start) : IDisposable {
        public void Dispose() {
            if (profile != null) {
                profile.Add(name, start, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }
        }
    }

    private TerrainProfile(string path) {
        output = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read));
    }

    internal static TerrainProfile? Start() {
        string? path = Environment.GetEnvironmentVariable("RECUBIN_TERRAIN_PROFILE");
        if (string.IsNullOrWhiteSpace(path)) return null;
        return current.Value = new TerrainProfile(path);
    }

    internal static bool Enabled => current.Value != null;

    internal static Timing Measure(string name) =>
        current.Value is { } profile ? new(profile, name, Stopwatch.GetTimestamp()) : default;

    internal static void Record(string name, double value = 0) {
        current.Value?.Add(name, Stopwatch.GetTimestamp(), value);
    }

    private void Add(string name, long start, double value) {
        lock (samplesLock) {
            if (samples.Count < SampleLimit) samples.Add(new(name, start, value));
            else truncated = true;
        }
    }

    public void Dispose() {
        current.Value = null;
        using (output) {
            output.WriteLine("name,start_ms,value");
            Sample[] snapshot;
            lock (samplesLock) snapshot = samples.ToArray();
            foreach (var sample in snapshot) {
                double offset = Stopwatch.GetElapsedTime(started, sample.Start).TotalMilliseconds;
                output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{sample.Name},{offset:F4},{sample.Value:F4}"));
            }
        }
        if (truncated) Console.Error.WriteLine($"Terrain profile stopped recording after {SampleLimit} samples.");
    }
}
