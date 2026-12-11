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
internal readonly record struct TerrainMeshWorkPriority(int Tier, float DistanceSquared);

internal sealed class TerrainMeshWorker : IDisposable {
    private const int MaxOutstandingJobs = 8;
    private sealed record Job(TerrainMeshIdentity Identity, TerrainMeshSource Source, long Sequence);
    private readonly PriorityQueue<Job,(int Tier,float DistanceSquared,long Sequence)> jobs = new();
    private readonly ConcurrentQueue<TerrainMeshBuildResult> completed = new();
    private readonly HashSet<TerrainMeshJobSlot> outstanding = new();
    private readonly object gate = new();
    private readonly Task worker;
    private long nextSequence;
    private bool stopping;

    internal TerrainMeshWorker() {
        worker = Task.Factory.StartNew(Work, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    internal bool TryQueue(TerrainMeshIdentity identity, TerrainMeshWorkPriority priority,
        Func<TerrainMeshSource> snapshot) {
        var slot = new TerrainMeshJobSlot(identity.Terrain,identity.Key,identity.Fluid);
        lock (gate) {
            if (stopping || (priority.Tier >= 0 && outstanding.Count >= MaxOutstandingJobs) || !outstanding.Add(slot)) return false;
        }
        try {
            var source = snapshot();
            lock (gate) {
                if (stopping) {
                    outstanding.Remove(slot);
                    return false;
                }
                long sequence = nextSequence++;
                jobs.Enqueue(new(identity,source,sequence),(priority.Tier,priority.DistanceSquared,sequence));
                Monitor.Pulse(gate);
                return true;
            }
        } catch {
            lock (gate) outstanding.Remove(slot);
            throw;
        }
    }

    internal void DiscardQueued(SmoothTerrain terrain, VoxelCoord key, bool solid, bool fluid) {
        lock (gate) {
            var pending = jobs.UnorderedItems.ToArray();
            jobs.Clear();
            foreach (var (job, priority) in pending) {
                if (job.Identity.Terrain == terrain && job.Identity.Key == key &&
                    (job.Identity.Fluid ? fluid : solid)) {
                    outstanding.Remove(new(job.Identity.Terrain, job.Identity.Key, job.Identity.Fluid));
                } else {
                    jobs.Enqueue(job, priority);
                }
            }
        }
    }

    internal bool TryTakeCompleted(out TerrainMeshBuildResult result) {
        if (!completed.TryDequeue(out result!)) return false;
        lock (gate) outstanding.Remove(new(result.Identity.Terrain,result.Identity.Key,result.Identity.Fluid));
        return true;
    }

    internal void Reprioritize(Func<TerrainMeshIdentity,TerrainMeshWorkPriority> getPriority) {
        lock (gate) {
            Job[] pending = jobs.UnorderedItems.Select(item => item.Element).ToArray();
            jobs.Clear();
            foreach (var job in pending) {
                var priority = getPriority(job.Identity);
                jobs.Enqueue(job,(priority.Tier,priority.DistanceSquared,job.Sequence));
            }
        }
    }

    private void Work() {
        while (true) {
            Job job;
            lock (gate) {
                while (jobs.Count == 0 && !stopping) Monitor.Wait(gate);
                if (jobs.Count == 0) return;
                job = jobs.Dequeue();
            }
            try {
                TerrainMesh mesh = job.Identity.Fluid
                    ? TerrainMesher.Fluid(job.Source, job.Identity.Key, job.Identity.Down)
                    : TerrainMesher.Solid(job.Source, job.Identity.Key, collectEmission: true);
                completed.Enqueue(new(job.Identity,mesh,null));
            } catch (Exception error) {
                completed.Enqueue(new(job.Identity,null,error));
            }
        }
    }

    public void Dispose() {
        lock (gate) {
            stopping = true;
            Monitor.PulseAll(gate);
        }
        worker.GetAwaiter().GetResult();
    }
}
