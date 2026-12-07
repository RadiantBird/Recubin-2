using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using Recubin;

internal static class SolidMeshBenchmark {
    private const int ProbeRepetitions = 3;
    private const int WarmRepetitions = 15;
    private const int ColdRepetitions = 5;
    private static readonly VoxelBounds CandidateRange = new(new(-128,-128,-128),new(128,128,128));
    private static readonly string[] Fixtures = ["SmoothTerrainTest.sterrain","PlanetWater.sterrain","DamBreak.sterrain"];

    private readonly record struct SurfaceSample(VoxelCoord Key, VoxelCoord SolidCell);

    private sealed class ChunkProbe(VoxelCoord key, TerrainMesh reference) {
        internal VoxelCoord Key { get; } = key;
        internal TerrainMesh Reference { get; } = reference;
        internal List<SolidMeshMetrics> Samples { get; } = new();
    }

    internal static void Run(string? fixturePath = null) {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        string temporary = Directory.CreateTempSubdirectory("recubin-solid-mesh-").FullName;
        try {
            Console.WriteLine("Solid mesh benchmark: direct SolidMesh cache misses; no renderer, GPU, physics, or collider construction.");
            Console.WriteLine("Store-cold means a fresh TerrainStore instance with an empty chunk cache; OS filesystem pages are not flushed.");
            string[] fixtures = fixturePath == null ? Fixtures : [Path.GetFullPath(fixturePath)];
            string fixtureDirectory = Path.Combine(AppContext.BaseDirectory,"terrain-fixtures","Assets");
            foreach (string fixturePathOrName in fixtures) {
                string path = fixturePath == null
                    ? Path.Combine(fixtureDirectory,fixturePathOrName)
                    : fixturePathOrName;
                string fixture = Path.GetFileName(path);
                if (!File.Exists(path)) throw new FileNotFoundException("Terrain benchmark fixture is missing.",path);
                byte[] originalHash = SHA256.HashData(File.ReadAllBytes(path));
                RunFixture(fixture,path,temporary);
                if (!SHA256.HashData(File.ReadAllBytes(path)).SequenceEqual(originalHash)) {
                    throw new InvalidOperationException($"Benchmark modified source fixture '{fixture}'.");
                }
                Console.WriteLine($"{fixture}: source fixture hash unchanged.");
            }
        } finally {
            Directory.Delete(temporary,recursive:true);
        }
    }

    private static void RunFixture(string fixture, string path, string temporary) {
        var discovery = Open(path);
        VoxelCoord[] keys;
        SurfaceSample surface;
        try {
            keys = discovery.MeshCandidates(CandidateRange,solid:true,fluid:false)
                .OrderBy(key => key.X).ThenBy(key => key.Y).ThenBy(key => key.Z).ToArray();
            if (keys.Length == 0) throw new InvalidDataException($"'{fixture}' has no solid mesh candidates.");
            surface = FindSurfaceSample(discovery,keys) ??
                throw new InvalidDataException($"'{fixture}' has no sign-changing solid sample in its mesh candidates.");
        } finally {
            discovery.DiscardChanges();
        }

        MeasureFirstInvocation(fixture,path,surface);
        SolidMeshMetrics.CalibrateTimerPair();
        Console.WriteLine($"{fixture} sampled timer pair baseline={SolidMeshMetrics.TimerPairOverheadNanoseconds:F1} ns.");
        WarmJit(path,surface.Key);
        var probes = SurveyChunks(path,keys);
        ChunkProbe[] nonempty = probes.Where(probe => probe.Reference.Indices.Length != 0).ToArray();
        if (nonempty.Length == 0) throw new InvalidDataException($"'{fixture}' produced no solid triangles.");
        ChunkProbe representative = nonempty.OrderBy(probe => probe.Reference.Indices.Length)
            .ThenBy(probe => probe.Key.X).ThenBy(probe => probe.Key.Y).ThenBy(probe => probe.Key.Z)
            .ElementAt(nonempty.Length / 2);
        ChunkProbe slowest = nonempty.OrderByDescending(probe => probe.Samples[0].MixedCells)
            .ThenByDescending(probe => probe.Samples[0].MixedTetrahedra)
            .ThenByDescending(probe => probe.Samples[0].EdgeLookups)
            .ThenByDescending(probe => probe.Reference.Indices.Length)
            .ThenBy(probe => probe.Key.X).ThenBy(probe => probe.Key.Y).ThenBy(probe => probe.Key.Z)
            .First();

        Console.WriteLine($"{fixture}: {keys.Length} candidate chunks, {nonempty.Length} with triangles; " +
            $"representative={Format(representative.Key)} ({representative.Reference.Indices.Length / 3} tris, " +
            "median triangle count), " +
            $"highest-work={Format(slowest.Key)} ({slowest.Reference.Indices.Length / 3} tris, " +
            $"mixed cells/tetrahedra/edges={slowest.Samples[0].MixedCells}/" +
            $"{slowest.Samples[0].MixedTetrahedra}/{slowest.Samples[0].EdgeLookups}).");
        MeasureWarmStore(fixture,path,representative);
        if (slowest.Key != representative.Key) MeasureWarmStore(fixture,path,slowest);
        MeasureColdStore(fixture,path,representative);
        MeasureProfiledCold(fixture,path,slowest.Key,temporary);
        MeasureEditedCopy(fixture,path,slowest,FindSurfaceSampleForKey(path,slowest.Key),temporary);
    }

    private static SmoothTerrain Open(string path) => new() { FilePath = Path.GetFullPath(path) };

    private static void MeasureFirstInvocation(string fixture, string path, SurfaceSample surface) {
        var terrain = Open(path);
        try {
            _ = terrain.CellSize;
            int before = terrain.CachedChunks;
            var clock = Stopwatch.StartNew();
            TerrainMesh mesh = terrain.SolidMesh(surface.Key);
            clock.Stop();
            Console.WriteLine($"{fixture} first Solid invocation (JIT + store-cold): key={Format(surface.Key)}, " +
                $"time={clock.Elapsed.TotalMilliseconds:F3} ms, triangles={mesh.Indices.Length / 3}, " +
                $"store cache={before}->{terrain.CachedChunks}; this is a one-off, not steady-state.");
        } finally {
            terrain.DiscardChanges();
        }
    }

    private static void WarmJit(string path, VoxelCoord key) {
        var terrain = Open(path);
        try {
            _ = terrain.CellSize;
            _ = terrain.SolidMesh(key);
            InvalidateMeshes(terrain);
            _ = terrain.SolidMesh(key);
        } finally {
            terrain.DiscardChanges();
        }
    }

    private static ChunkProbe[] SurveyChunks(string path, VoxelCoord[] keys) {
        var terrain = Open(path);
        try {
            _ = terrain.CellSize;
            var references = new Dictionary<VoxelCoord,TerrainMesh>();
            foreach (VoxelCoord key in keys) references.Add(key,terrain.SolidMesh(key));

            var probes = new List<ChunkProbe>(keys.Length);
            foreach (VoxelCoord key in keys) {
                var probe = new ChunkProbe(key,references[key]);
                for (int i = 0; i < ProbeRepetitions; i++) {
                    InvalidateMeshes(terrain);
                    var metrics = new SolidMeshMetrics();
                    TerrainMesh mesh = terrain.SolidMesh(key,metrics:metrics);
                    EnsureSameMesh(references[key],mesh,Path.GetFileName(path),key);
                    probe.Samples.Add(metrics);
                }
                probes.Add(probe);
            }
            return probes.ToArray();
        } finally {
            terrain.DiscardChanges();
        }
    }

    private static void MeasureWarmStore(string fixture, string path, ChunkProbe probe) {
        var terrain = Open(path);
        var plain = new List<double>(WarmRepetitions);
        var countersOnly = new List<double>(WarmRepetitions);
        var measured = new List<double>(WarmRepetitions);
        var samples = new List<SolidMeshMetrics>(WarmRepetitions);
        try {
            _ = terrain.CellSize;
            EnsureSameMesh(probe.Reference,terrain.SolidMesh(probe.Key),fixture,probe.Key);
            for (int i = 0; i < WarmRepetitions; i++) {
                switch (i % 3) {
                    case 0:
                        plain.Add(BuildUnmeasured(terrain,probe));
                        _ = BuildMeasured(terrain,probe,countersOnly,timingsEnabled:false);
                        samples.Add(BuildMeasured(terrain,probe,measured));
                        break;
                    case 1:
                        _ = BuildMeasured(terrain,probe,countersOnly,timingsEnabled:false);
                        samples.Add(BuildMeasured(terrain,probe,measured));
                        plain.Add(BuildUnmeasured(terrain,probe));
                        break;
                    default:
                        samples.Add(BuildMeasured(terrain,probe,measured));
                        plain.Add(BuildUnmeasured(terrain,probe));
                        _ = BuildMeasured(terrain,probe,countersOnly,timingsEnabled:false);
                        break;
                }
            }
            Console.WriteLine($"{fixture} warm store / cache-miss key={Format(probe.Key)}: " +
                $"plain {Summarize(plain)}, measured {Summarize(measured)}, active-instrumentation overhead=" +
                $"{PercentOverhead(plain,measured):F1}%; counters-only={Summarize(countersOnly)}, " +
                $"counter overhead={PercentOverhead(plain,countersOnly):F1}%, sampled-timer overhead vs counters=" +
                $"{PercentOverhead(countersOnly,measured):F1}%.");
            PrintMetrics("warm stages",samples,storeMisses:0);
        } finally {
            terrain.DiscardChanges();
        }
    }

    private static double BuildUnmeasured(SmoothTerrain terrain, ChunkProbe probe) {
        InvalidateMeshes(terrain);
        var clock = Stopwatch.StartNew();
        TerrainMesh mesh = terrain.SolidMesh(probe.Key);
        clock.Stop();
        EnsureSameMesh(probe.Reference,mesh,Path.GetFileName(terrain.FilePath),probe.Key);
        return clock.Elapsed.TotalMilliseconds;
    }

    private static SolidMeshMetrics BuildMeasured(SmoothTerrain terrain, ChunkProbe probe, List<double> timings,
        bool timingsEnabled = true) {
        InvalidateMeshes(terrain);
        var metrics = new SolidMeshMetrics(timingsEnabled);
        var clock = Stopwatch.StartNew();
        TerrainMesh mesh = terrain.SolidMesh(probe.Key,metrics:metrics);
        clock.Stop();
        EnsureSameMesh(probe.Reference,mesh,Path.GetFileName(terrain.FilePath),probe.Key);
        if (metrics.SamplesCollected != 19 * 19 * 19) {
            throw new InvalidOperationException("Metrics were not populated; SolidMesh did not rebuild on a cache miss.");
        }
        timings.Add(clock.Elapsed.TotalMilliseconds);
        return metrics;
    }

    private static void MeasureColdStore(string fixture, string path, ChunkProbe probe) {
        var timings = new List<double>(ColdRepetitions);
        var metricsSamples = new List<SolidMeshMetrics>(ColdRepetitions);
        int storeMisses = 0;
        for (int i = 0; i < ColdRepetitions; i++) {
            var terrain = Open(path);
            try {
                _ = terrain.CellSize;
                int before = terrain.CachedChunks;
                if (before != 0) throw new InvalidOperationException("Cold-store run did not start with an empty chunk cache.");
                var metrics = new SolidMeshMetrics();
                var clock = Stopwatch.StartNew();
                TerrainMesh mesh = terrain.SolidMesh(probe.Key,metrics:metrics);
                clock.Stop();
                EnsureSameMesh(probe.Reference,mesh,fixture,probe.Key);
                timings.Add(clock.Elapsed.TotalMilliseconds);
                metricsSamples.Add(metrics);
                storeMisses = terrain.CachedChunks - before;
            } finally {
                terrain.DiscardChanges();
            }
        }
        Console.WriteLine($"{fixture} JIT-warm/store-cold/cache-miss key={Format(probe.Key)}: " +
            $"{Summarize(timings)}, chunk-cache misses={storeMisses}/{metricsSamples[0].ChunkReadRequests}; OS page cache is unspecified.");
        PrintMetrics("cold stages",metricsSamples,storeMisses);
    }

    private static void MeasureProfiledCold(string fixture, string path, VoxelCoord key, string temporary) {
        string profilePath = Path.Combine(temporary,$"{Path.GetFileNameWithoutExtension(fixture)}-profile.csv");
        var terrain = Open(path);
        string? previous = Environment.GetEnvironmentVariable("RECUBIN_TERRAIN_PROFILE");
        TerrainProfile? profile = null;
        SolidMeshMetrics metrics = new();
        try {
            _ = terrain.CellSize;
            Environment.SetEnvironmentVariable("RECUBIN_TERRAIN_PROFILE",profilePath);
            profile = TerrainProfile.Start();
            TerrainMesh mesh = terrain.SolidMesh(key,metrics:metrics);
            if (mesh.Indices.Length == 0) throw new InvalidOperationException("Profiled slow chunk unexpectedly produced no triangles.");
        } finally {
            profile?.Dispose();
            Environment.SetEnvironmentVariable("RECUBIN_TERRAIN_PROFILE",previous);
            terrain.DiscardChanges();
        }

        var values = File.ReadLines(profilePath).Skip(1)
            .Select(line => line.Split(','))
            .Where(fields => fields.Length == 3)
            .Select(fields => (Name:fields[0], Value:double.Parse(fields[2],CultureInfo.InvariantCulture)))
            .ToArray();
        double? total = values.Where(value => value.Name == "solid_mesh").Select(value => (double?)value.Value).FirstOrDefault();
        if (total is not { } solidMeshMs) throw new InvalidDataException("Profile output contains no solid_mesh span.");
        double sqlMs = values.Where(value => value.Name == "chunk_sql_lookup").Sum(value => value.Value);
        double decodeMs = values.Where(value => value.Name == "chunk_decode").Sum(value => value.Value);
        Console.WriteLine($"{fixture} existing profiler cold span key={Format(key)}: solid_mesh={solidMeshMs:F3} ms, " +
            $"SQL={sqlMs:F3} ms, decode={decodeMs:F3} ms, profiler-vs-metrics delta=" +
            $"{solidMeshMs-metrics.TotalMs:+0.000;-0.000;0.000} ms; output={Path.GetFileName(profilePath)} (temporary).");
    }

    private static void MeasureEditedCopy(string fixture, string sourcePath, ChunkProbe probe,
        SurfaceSample surface, string temporary) {
        string editDirectory = Directory.CreateDirectory(Path.Combine(temporary,"edit")).FullName;
        string copyPath = Path.Combine(editDirectory,fixture);
        File.Copy(sourcePath,copyPath,overwrite:true);
        var terrain = Open(copyPath);
        var editedTimings = new List<double>(WarmRepetitions);
        var metricsSamples = new List<SolidMeshMetrics>(WarmRepetitions);
        try {
            _ = terrain.CellSize;
            _ = terrain.SolidMesh(probe.Key);
            Voxel original = terrain.GetVoxel(surface.SolidCell);
            if (original.Density <= 0) throw new InvalidDataException("Selected edit sample is no longer solid.");
            float densityA = original.Density * 0.75f;
            float densityB = original.Density * 0.5f;
            terrain.SetVoxel(surface.SolidCell,original with { Density = densityA });
            TerrainMesh expectedA = terrain.SolidMesh(probe.Key);
            terrain.SetVoxel(surface.SolidCell,original with { Density = densityB });
            TerrainMesh expectedB = terrain.SolidMesh(probe.Key);
            if (SameMesh(expectedA,expectedB)) throw new InvalidOperationException("Density edit did not alter the mesh.");

            for (int i = 0; i < WarmRepetitions; i++) {
                float density = (i & 1) == 0 ? densityA : densityB;
                TerrainMesh expected = (i & 1) == 0 ? expectedA : expectedB;
                terrain.SetVoxel(surface.SolidCell,original with { Density = density });
                var metrics = new SolidMeshMetrics();
                var clock = Stopwatch.StartNew();
                TerrainMesh mesh = terrain.SolidMesh(probe.Key,metrics:metrics);
                clock.Stop();
                EnsureSameMesh(expected,mesh,fixture + " edit",probe.Key);
                editedTimings.Add(clock.Elapsed.TotalMilliseconds);
                metricsSamples.Add(metrics);
            }
            Console.WriteLine($"{fixture} temporary-copy density edit key={Format(probe.Key)}, sample={Format(surface.SolidCell)}: " +
                $"{Summarize(editedTimings)}; source asset untouched.");
            PrintMetrics("edited stages",metricsSamples,storeMisses:0);
        } finally {
            terrain.DiscardChanges();
        }
    }

    private static SurfaceSample FindSurfaceSampleForKey(string path, VoxelCoord key) {
        var terrain = Open(path);
        try {
            return FindSurfaceSample(terrain,[key]) ??
                throw new InvalidDataException($"No mixed solid cell found in selected chunk {Format(key)}.");
        } finally {
            terrain.DiscardChanges();
        }
    }

    private static SurfaceSample? FindSurfaceSample(SmoothTerrain terrain, VoxelCoord[] keys) {
        foreach (VoxelCoord key in keys) {
            VoxelCoord start = TerrainChunk.Start(key);
            for (int z = 0; z < TerrainChunk.Size; z++)
            for (int y = 0; y < TerrainChunk.Size; y++)
            for (int x = 0; x < TerrainChunk.Size; x++) {
                var cell = new VoxelCoord(start.X+x,start.Y+y,start.Z+z);
                int mask = 0;
                VoxelCoord solidCell = default;
                bool foundSolid = false;
                for (int i = 0; i < 8; i++) {
                    var point = new VoxelCoord(cell.X+(i&1),cell.Y+((i>>1)&1),cell.Z+((i>>2)&1));
                    if (terrain.ReadCell(point).Density > 0) {
                        mask |= 1 << i;
                        if (!foundSolid) { solidCell = point; foundSolid = true; }
                    }
                }
                if (mask is not 0 and not 255) return new(key,solidCell);
            }
        }
        return null;
    }

    private static void InvalidateMeshes(SmoothTerrain terrain) {
        Vector3 origin = terrain.Origin;
        terrain.Origin = origin + new Vector3(0.001f,0,0);
        terrain.Origin = origin;
    }

    private static void PrintMetrics(string label, List<SolidMeshMetrics> samples, int storeMisses) {
        SolidMeshMetrics metrics = samples[0];
        double total = Median(samples.Select(sample => sample.TotalMs));
        double sampleMs = Median(samples.Select(sample => sample.SampleCollectionMs));
        double cellMs = Median(samples.Select(sample => sample.CellClassificationMs));
        double tetrahedronMs = Median(samples.Select(sample => sample.TetrahedronClassificationMs));
        double edgeMs = Median(samples.Select(sample => sample.EdgeVertexMs));
        double gradientMs = Median(samples.Select(sample => sample.GradientMs));
        double triangleMs = Median(samples.Select(sample => sample.TriangleMs));
        double outputMs = Median(samples.Select(sample => sample.OutputArrayMs));
        long allocated = (long)Median(samples.Select(sample => (double)sample.AllocatedBytes));
        double stageSum = Median(samples.Select(sample => sample.SampleCollectionMs +
            sample.CellClassificationMs + sample.TetrahedronClassificationMs + sample.EdgeVertexMs +
            sample.TriangleMs + sample.OutputArrayMs));
        double residual = Median(samples.Select(sample => sample.TotalMs - sample.SampleCollectionMs -
            sample.CellClassificationMs - sample.TetrahedronClassificationMs - sample.EdgeVertexMs -
            sample.TriangleMs - sample.OutputArrayMs));
        Console.WriteLine($"  {label}: samples={metrics.SamplesCollected}, chunk reads={metrics.ChunkReadRequests}, " +
            $"cells={metrics.CellsVisited}, mixed={metrics.MixedCells}, tetrahedra={metrics.TetrahedraVisited}, " +
            $"mixed tetrahedra={metrics.MixedTetrahedra}, edge lookup hit/miss=" +
            $"{metrics.EdgeDictionaryHits}/{metrics.EdgeDictionaryMisses}, vertices={metrics.VertexCount}, " +
            $"triangles={metrics.TrianglesEmitted}, degenerate={metrics.DegenerateTriangles}, " +
            $"allocated p50={allocated} B, store misses={storeMisses}.");
        Console.WriteLine($"  {label} ms: total p50={total:F3}, samples p50={sampleMs:F3}, " +
            $"classification~p50 {cellMs:F3}, tetra-case~p50 {tetrahedronMs:F3}, " +
            $"edge/vertex~p50 {edgeMs:F3} (gradient subset~p50 {gradientMs:F3}), " +
            $"triangles~p50 {triangleMs:F3}, output p50={outputMs:F3}, stage sum={stageSum:F3}, " +
            $"paired residual p50={residual:+0.000;-0.000;0.000} ms; timed cells/tetrahedra/edges/gradients/triangles=" +
            $"{metrics.CellTimingSamples}/{metrics.TetrahedronTimingSamples}/{metrics.EdgeTimingSamples}/" +
            $"{metrics.GradientTimingSamples}/{metrics.TriangleTimingSamples}.");
    }

    private static bool SameMesh(TerrainMesh left, TerrainMesh right) =>
        left.Vertices.SequenceEqual(right.Vertices) && left.Indices.SequenceEqual(right.Indices);

    private static void EnsureSameMesh(TerrainMesh expected, TerrainMesh actual, string fixture, VoxelCoord key) {
        if (!SameMesh(expected,actual)) {
            throw new InvalidOperationException($"Instrumented Solid output differs for '{fixture}' chunk {Format(key)}.");
        }
    }

    private static double Median(IEnumerable<double> values) {
        double[] sorted = values.Order().ToArray();
        return sorted.Length == 0 ? 0 : sorted[sorted.Length / 2];
    }

    private static string Summarize(List<double> samples) {
        double[] sorted = samples.Order().ToArray();
        double p50 = sorted[sorted.Length / 2];
        double p95 = sorted[(int)Math.Ceiling(0.95 * sorted.Length) - 1];
        return $"n={sorted.Length}, p50={p50:F3} ms, p95={p95:F3} ms";
    }

    private static double PercentOverhead(List<double> plain, List<double> measured) =>
        (Median(measured) / Median(plain) - 1) * 100;

    private static string Format(VoxelCoord key) => $"({key.X},{key.Y},{key.Z})";
}
