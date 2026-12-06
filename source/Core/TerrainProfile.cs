using System.Diagnostics;
using System.Globalization;

namespace Recubin;

internal sealed class TerrainProfile : IDisposable {
    private const int SampleLimit = 1_000_000;
    [ThreadStatic]
    private static TerrainProfile? current;

    private readonly StreamWriter output;
    private readonly long started = Stopwatch.GetTimestamp();
    private readonly List<Sample> samples = new();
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
        return current = new TerrainProfile(path);
    }

    internal static bool Enabled => current != null;

    internal static Timing Measure(string name) =>
        current is { } profile ? new(profile, name, Stopwatch.GetTimestamp()) : default;

    internal static void Record(string name, double value = 0) {
        current?.Add(name, Stopwatch.GetTimestamp(), value);
    }

    private void Add(string name, long start, double value) {
        if (samples.Count < SampleLimit) samples.Add(new(name, start, value));
        else truncated = true;
    }

    public void Dispose() {
        current = null;
        using (output) {
            output.WriteLine("name,start_ms,value");
            foreach (var sample in samples) {
                double offset = Stopwatch.GetElapsedTime(started, sample.Start).TotalMilliseconds;
                output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{sample.Name},{offset:F4},{sample.Value:F4}"));
            }
        }
        if (truncated) Console.Error.WriteLine($"Terrain profile stopped recording after {SampleLimit} samples.");
    }
}
