using System.Buffers;
using System.Diagnostics;
using System.Numerics;
using BepuPhysics.Collidables;
using BepuUtilities.Memory;

namespace Recubin;

internal partial class PhysicsEngine {
    private const float TerrainPrefetchSeconds = 0.1f;
    private const float TerrainPrefetchPadding = 4f;
    private BufferPool? terrainPrefetchPool;
    private TerrainPrefetchJob? terrainPrefetch;

    private sealed class TerrainPrefetchJob(SmoothTerrain terrain, TerrainPhysics state, VoxelCoord key, Task<PrefetchedMesh> work) {
        internal readonly SmoothTerrain Terrain = terrain;
        internal readonly TerrainPhysics State = state;
        internal readonly VoxelCoord Key = key;
        internal readonly Task<PrefetchedMesh> Work = work;
        internal bool Invalid;
    }

    private readonly record struct PrefetchedMesh(byte[] Data, int Length, double BuildMs);

    internal bool TryStartTerrainPrefetch() {
        if (terrainPrefetch != null || terrains.Count == 0 || bodies.Count == 0) return false;
        using var timing = TerrainProfile.Measure("terrain_prefetch_schedule");
        foreach (var terrain in terrains) {
            if (!terrainPhysics.TryGetValue(terrain,out var state) || state.Error != null) continue;
            try {
                var ranges = new HashSet<VoxelBounds>();
                foreach (var (cube,entry) in bodies) {
                    if (!entry.Anchored) ranges.Add(BodyInterest(cube,entry,terrain,TerrainPrefetchSeconds,TerrainPrefetchPadding));
                }
                if (!ranges.SetEquals(state.PrefetchRanges)) {
                    state.PrefetchRanges = ranges;
                    state.PrefetchKeys.Clear();
                    var keys = new HashSet<VoxelCoord>();
                    foreach (var range in ranges) keys.UnionWith(terrain.MeshCandidates(range,solid:true,fluid:false));
                    var paths = new List<(Vector3 From,Vector3 Segment)>(bodies.Count);
                    foreach (var entry in bodies.Values) {
                        if (entry.Anchored) continue;
                        var body = simulation.Bodies[entry.Body];
                        Vector3 from = body.Pose.Position * StudsPerMeter;
                        Vector3 to = from + body.Velocity.Linear * (StudsPerMeter * TerrainPrefetchSeconds) +
                            workspace.Gravity * (TerrainPrefetchSeconds * TerrainPrefetchSeconds);
                        paths.Add((from,to-from));
                    }
                    foreach (var key in keys) state.PrefetchKeys.Enqueue(key,PrefetchDistanceSquared(terrain,key,paths));
                }

                while (state.PrefetchKeys.TryDequeue(out var key,out _)) {
                    if (state.Statics.ContainsKey(key) || state.Inactive.ContainsKey(key)) continue;
                    var mesh = terrain.SolidMesh(key);
                    if (mesh.Indices.Length == 0) return true;
                    float scale = terrain.CellSize/StudsPerMeter;
                    var owner = terrainPrefetchPool ??= new BufferPool();
                    terrainPrefetch = new(terrain,state,key,Task.Run(() => BuildPrefetchedMesh(mesh,scale,owner)));
                    RecordTerrainShape("terrain_prefetch_start",key);
                    return true;
                }
            } catch (Exception error) when (error is IOException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException) {
                // Leave the synchronous path in charge of handling errors when a shape is needed.
                state.PrefetchKeys.Clear();
                Console.Error.WriteLine($"Terrain prefetch '{terrain.Name}': {error.Message}");
            }
        }
        return false;
    }

    private static float PrefetchDistanceSquared(SmoothTerrain terrain, VoxelCoord key,
        IReadOnlyList<(Vector3 From,Vector3 Segment)> paths) {
        Vector3 center = terrain.ChunkOrigin(key) + new Vector3(terrain.CellSize * TerrainChunk.Size * 0.5f);
        float nearest = float.PositiveInfinity;
        foreach (var (from,segment) in paths) {
            float lengthSquared = segment.LengthSquared();
            float along = lengthSquared > 0 ? Math.Clamp(Vector3.Dot(center - from,segment) / lengthSquared,0,1) : 0;
            nearest = Math.Min(nearest,Vector3.DistanceSquared(center,from + segment * along));
        }
        return nearest;
    }

    private static PrefetchedMesh BuildPrefetchedMesh(TerrainMesh source, float scale, BufferPool owner) {
        long started = Stopwatch.GetTimestamp();
        var mesh = BuildTerrainMesh(source,scale,owner);
        try {
            int length = mesh.GetSerializedByteCount();
            byte[] data = ArrayPool<byte>.Shared.Rent(length);
            try {
                mesh.Serialize(data.AsSpan(0,length));
                return new(data,length,Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            } catch {
                ArrayPool<byte>.Shared.Return(data);
                throw;
            }
        } finally {
            mesh.Dispose(owner);
        }
    }

    private void CompleteTerrainPrefetch() {
        if (terrainPrefetch is not { Work.IsCompleted: true } job) return;
        terrainPrefetch = null;
        if (!job.Work.IsCompletedSuccessfully) {
            Console.Error.WriteLine($"Terrain prefetch '{job.Terrain.Name}': {job.Work.Exception?.GetBaseException().Message}");
            return;
        }
        var ready = job.Work.Result;
        try {
            if (job.Invalid || !terrainPhysics.TryGetValue(job.Terrain,out var state) || state != job.State ||
                state.Error != null || state.Statics.ContainsKey(job.Key) || state.Inactive.ContainsKey(job.Key)) return;
            using var timing = TerrainProfile.Measure("terrain_prefetch_restore");
            var mesh = new Mesh(ready.Data.AsSpan(0,ready.Length),pool);
            TypedIndex shape;
            try {
                shape = simulation.Shapes.Add(mesh);
            } catch {
                mesh.Dispose(pool);
                throw;
            }
            CacheTerrainShape(state,job.Key,shape,pool);
            RecordTerrainShape("terrain_prefetch_ready",job.Key);
            TerrainProfile.Record("terrain_prefetch_worker_ms",ready.BuildMs);
        } finally {
            ArrayPool<byte>.Shared.Return(ready.Data);
        }
    }

    private void DisposeTerrainPrefetch() {
        if (terrainPrefetch is { } job) {
            try {
                var ready = job.Work.GetAwaiter().GetResult();
                ArrayPool<byte>.Shared.Return(ready.Data);
            } catch (Exception error) {
                Console.Error.WriteLine($"Terrain prefetch '{job.Terrain.Name}': {error.Message}");
            }
            terrainPrefetch = null;
        }
        terrainPrefetchPool?.Clear();
    }
}
