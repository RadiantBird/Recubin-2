using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;

namespace Recubin;

internal readonly record struct TerrainMeshVersion(long Epoch, long Generation);
internal readonly record struct TerrainMeshCacheKey(VoxelCoord Key, bool Fluid, TerrainMeshVersion Version, Vector3 Down);
internal readonly record struct TerrainMeshIdentity(SmoothTerrain Terrain, VoxelCoord Key, bool Fluid,
    TerrainMeshVersion Version, Vector3 Down);
internal readonly record struct TerrainMeshJobSlot(SmoothTerrain Terrain, VoxelCoord Key, bool Fluid);
internal sealed record TerrainMeshBuildResult(TerrainMeshIdentity Identity, TerrainMesh? Mesh, Exception? Error);

internal sealed class TerrainMeshWorker : IDisposable {
    private const int MaxOutstandingJobs = 8;
    private readonly BlockingCollection<(TerrainMeshIdentity Identity, TerrainMeshSource Source)> jobs =
        new(new ConcurrentQueue<(TerrainMeshIdentity, TerrainMeshSource)>(), MaxOutstandingJobs);
    private readonly ConcurrentQueue<TerrainMeshBuildResult> completed = new();
    private readonly HashSet<TerrainMeshJobSlot> outstanding = new();
    private readonly object gate = new();
    private readonly Task worker;

    internal TerrainMeshWorker() {
        worker = Task.Factory.StartNew(Work, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    internal bool TryQueue(TerrainMeshIdentity identity, Func<TerrainMeshSource> snapshot) {
        var slot = new TerrainMeshJobSlot(identity.Terrain,identity.Key,identity.Fluid);
        lock (gate) {
            if (outstanding.Count >= MaxOutstandingJobs || !outstanding.Add(slot)) return false;
        }
        try {
            var source = snapshot();
            if (jobs.TryAdd((identity, source))) return true;
            lock (gate) outstanding.Remove(slot);
            return false;
        } catch {
            lock (gate) outstanding.Remove(slot);
            throw;
        }
    }

    internal bool TryTakeCompleted(out TerrainMeshBuildResult result) {
        if (!completed.TryDequeue(out result!)) return false;
        lock (gate) outstanding.Remove(new(result.Identity.Terrain,result.Identity.Key,result.Identity.Fluid));
        return true;
    }

    private void Work() {
        foreach (var (identity, source) in jobs.GetConsumingEnumerable()) {
            try {
                TerrainMesh mesh = identity.Fluid
                    ? TerrainMesher.Fluid(source, identity.Key, identity.Down)
                    : TerrainMesher.Solid(source, identity.Key);
                completed.Enqueue(new(identity,mesh,null));
            } catch (Exception error) {
                completed.Enqueue(new(identity,null,error));
            }
        }
    }

    public void Dispose() {
        jobs.CompleteAdding();
        worker.GetAwaiter().GetResult();
        jobs.Dispose();
    }
}
