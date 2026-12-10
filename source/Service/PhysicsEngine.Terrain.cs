using System.Diagnostics;
using System.Numerics;
using System.Runtime;
using BepuPhysics;
using BepuPhysics.Collidables;
using BepuPhysics.Trees;
using BepuUtilities;
using BepuUtilities.Memory;

namespace Recubin;

internal partial class PhysicsEngine {
    internal const int WaterRenderThrottleVisits = 2048;
    private const int InactiveTerrainShapeLimit = 32;
    private readonly List<SmoothTerrain> terrains = new();
    private readonly Dictionary<SmoothTerrain,TerrainPhysics> terrainPhysics = new();
    private readonly Dictionary<CollidableReference,TerrainMaterial> terrainCollidables = new();
    private readonly BufferPool?[] terrainMeshWorkerPools = new BufferPool?[3];
    private bool terrainTreeDirty = true;
    private float fluidTime;
    private int nextFluidTerrain;
    private bool fluidFallbackPending;

    private readonly record struct CachedTerrainShape(VoxelCoord Key,
        Dictionary<TerrainMaterial,(TypedIndex Shape,BufferPool Pool)> Shapes);

    private sealed class TerrainStatic {
        internal readonly Dictionary<TerrainMaterial,(StaticHandle Handle,TypedIndex Shape,BufferPool Pool)> Parts = new();
    }

    private sealed class TerrainPhysics {
        internal readonly Dictionary<VoxelCoord,TerrainStatic> Statics = new();
        internal readonly Dictionary<VoxelCoord,LinkedListNode<CachedTerrainShape>> Inactive = new();
        internal readonly LinkedList<CachedTerrainShape> InactiveLru = new();
        internal readonly HashSet<VoxelCoord> Invalid = new();
        internal HashSet<VoxelBounds> Interest = new();
        internal HashSet<VoxelBounds> PrefetchRanges = new();
        internal readonly PriorityQueue<VoxelCoord,float> PrefetchKeys = new();
        internal bool Dirty = true;
        internal string? Error;
        internal required Action<VoxelCoord?> Changed;
    }

    private void OnTerrainTreeChanged(Instance? oldParent,Instance? newParent) {
        terrainTreeDirty |= BelongsToWorkspace(oldParent) || BelongsToWorkspace(newParent);
    }

    private bool BelongsToWorkspace(Instance? parent) {
        for (;parent != null;parent=parent.Parent) {
            if (parent is Workspace owner) return owner == workspace;
        }
        return false;
    }

    private void UpdateTerrain(float deltaTime) {
        CompleteTerrainPrefetch();
        foreach (var key in terrainPhysics.Keys.Where(t => !terrains.Contains(t) || t.FilePath.Length == 0).ToArray()) RemoveTerrain(key);
        if (terrains.Count == 0) return;
        fluidTime += deltaTime;
        bool liquidStep = fluidTime >= SmoothTerrain.FluidStep;
        if (liquidStep) fluidTime -= SmoothTerrain.FluidStep;

        foreach (var terrain in terrains) {
            if (terrain.FilePath.Length == 0) continue;
            if (!terrainPhysics.TryGetValue(terrain,out var state)) {
                terrainPhysics.Add(terrain,state = new() {
                    Changed = key => TerrainChanged(terrain,key)
                });
                terrain.CollisionGeometryChanged += state.Changed;
            }
            if (state.Error != null) continue;
            try {
                SyncTerrain(terrain,state,deltaTime);
                if (liquidStep) {
                    terrain.ScheduleFluidStep(workspace);
                    fluidFallbackPending |= terrain.HasScheduledFluidWork;
                }
            } catch (Exception error) when (error is IOException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException) {
                ReportTerrainFailure(terrain,state,error);
            }
        }
    }

    internal bool ShouldThrottleWaterRendering(bool alreadyThrottled) {
        long pending = 0;
        foreach (var terrain in terrains) {
            if (!terrainPhysics.TryGetValue(terrain, out var state) || state.Error != null || !terrain.HasRunningFluid) continue;
            // Stay throttled between fluid steps until every running terrain is idle.
            if (alreadyThrottled) return true;
            pending += terrain.PendingFluidVisits;
            if (pending >= WaterRenderThrottleVisits) return true;
        }
        return false;
    }

    internal bool ProcessPendingFluid(double idleSeconds) {
        if (terrains.Count == 0 || (idleSeconds < 0.00075 && !fluidFallbackPending)) return false;
        // Give other terrain instances and the next engine deadline a chance between slices.
        double sliceSeconds = Math.Clamp(idleSeconds - 0.00025, 0.0005, 0.006);
        long deadline = Stopwatch.GetTimestamp() + (long)(sliceSeconds * Stopwatch.Frequency);
        for (int i = 0; i < terrains.Count; i++) {
            int index = (nextFluidTerrain + i) % terrains.Count;
            var terrain = terrains[index];
            if (!terrain.HasScheduledFluidWork || !terrainPhysics.TryGetValue(terrain, out var state) || state.Error != null) continue;
            nextFluidTerrain = (index + 1) % terrains.Count;
            fluidFallbackPending = false;
            try {
                TerrainProfile.Record("fluid_slice_budget_ms",sliceSeconds * 1000);
                TerrainProfile.Record("fluid_pending_visits",terrain.PendingFluidVisits);
                terrain.ProcessFluidSlice(deadline);
            } catch (Exception error) when (error is IOException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException) {
                ReportTerrainFailure(terrain,state,error);
            }
            return true;
        }
        fluidFallbackPending = false;
        return false;
    }

    private void ReportTerrainFailure(SmoothTerrain terrain, TerrainPhysics state, Exception error) {
        foreach (var key in state.Statics.Keys.ToArray()) RemoveTerrainStatic(state,key);
        ClearInactiveTerrainShapes(state);
        state.Error = error.Message;
        Console.Error.WriteLine($"Terrain '{terrain.Name}' ({terrain.FilePath}): {error.Message}");
    }

    private void TerrainChanged(SmoothTerrain terrain, VoxelCoord? key) {
        var state = terrainPhysics[terrain];
        state.Dirty = true;
        state.Error = null;
        state.PrefetchRanges.Clear();
        state.PrefetchKeys.Clear();
        if (terrainPrefetch is { } job && job.State == state && (key == null || key == job.Key)) job.Invalid = true;
        if (key is { } coordinate) {
            if (state.Statics.ContainsKey(coordinate)) state.Invalid.Add(coordinate);
            if (state.Inactive.TryGetValue(coordinate,out var inactive)) DiscardTerrainShape(state,inactive);
        } else {
            state.Invalid.UnionWith(state.Statics.Keys);
            ClearInactiveTerrainShapes(state);
        }
    }

    private void SyncTerrain(SmoothTerrain terrain, TerrainPhysics state, float deltaTime) {
        using var timing = TerrainProfile.Measure("terrain_physics_sync");
        var interest = new HashSet<VoxelBounds>();
        foreach (var (cube, entry) in bodies) {
            if (!entry.Anchored) interest.Add(BodyInterest(cube,entry,terrain,deltaTime));
        }
        if (!state.Dirty && interest.SetEquals(state.Interest)) return;
        var desired = new HashSet<VoxelCoord>();
        foreach (var range in interest) desired.UnionWith(terrain.MeshCandidates(range,solid:true,fluid:false));

        // Wake bodies before removing a surface that may be supporting them.
        if (state.Invalid.Count != 0) {
            foreach (var (cube, entry) in bodies) {
                if (entry.Anchored) continue;
                VoxelBounds bounds = BodyInterest(cube,entry,terrain,deltaTime);
                if (state.Invalid.Any(bounds.Contains)) simulation.Awakener.AwakenBody(entry.Body);
            }
        }

        foreach (var key in state.Statics.Keys.Where(key => !desired.Contains(key) || state.Invalid.Contains(key)).ToArray()) {
            RemoveTerrainStatic(state,key,retainShape: !state.Invalid.Contains(key));
        }
        AddTerrainStatics(terrain,state,desired);
        state.Invalid.Clear();
        state.Interest = interest;
        state.Dirty = false;
    }

    private VoxelBounds BodyInterest(BaseCube cube, PhysicsBody entry, SmoothTerrain terrain, float deltaTime, float padding = 0) {
        var body = simulation.Bodies[entry.Body];
        Vector3 from = body.Pose.Position * StudsPerMeter;
        Vector3 to = from + body.Velocity.Linear * (StudsPerMeter*deltaTime) + workspace.Gravity*(deltaTime*deltaTime);
        float radius = cube.Size.Length()/2 + entry.Center.Length()*StudsPerMeter + terrain.CellSize;
        Vector3 margin = new(radius + padding);
        return terrain.ChunkRange(Vector3.Min(from,to)-margin,Vector3.Max(from,to)+margin);
    }

    private void AddTerrainStatics(SmoothTerrain terrain, TerrainPhysics state, HashSet<VoxelCoord> desired) {
        var pending = new List<(VoxelCoord Key, Vector3 Position, TerrainMesh Source)>();
        // Resolve terrain data and its shared mesh cache on the game thread.
        foreach (var key in desired) {
            if (state.Statics.ContainsKey(key)) continue;
            Vector3 position = terrain.ChunkOrigin(key)/StudsPerMeter;
            if (state.Inactive.TryGetValue(key,out var inactive)) {
                RegisterTerrainStatic(state,key,position,inactive.Value.Shapes);
                state.Inactive.Remove(key);
                state.InactiveLru.Remove(inactive);
                RecordTerrainShape("terrain_collider_reuse",key);
                continue;
            }
            var mesh = terrain.SolidMesh(key);
            if (mesh.Indices.Length != 0) pending.Add((key,position,mesh));
        }
        if (pending.Count == 0) return;

        float scale = terrain.CellSize/StudsPerMeter;
        bool incremental = state.Interest.Count != 0;
        if (incremental) TerrainProfile.Record("terrain_collider_incremental_batch",pending.Count);
        int workers = Math.Min(pending.Count,Math.Min(Environment.ProcessorCount,1 + terrainMeshWorkerPools.Length));
        var prepared = new (Dictionary<TerrainMaterial,Mesh> Meshes, BufferPool Pool)?[pending.Count];
        var measured = TerrainProfile.Enabled
            ? new (double WaitMs, double BuildMs, long AllocatedBytes, double JitMs)[pending.Count]
            : null;
        var gcBefore = measured != null ? GC.GetTotalPauseDuration() : default;
        var jitBefore = measured != null ? JitInfo.GetCompilationTime() : default;
        long batchStart = measured != null ? Stopwatch.GetTimestamp() : 0;
        try {
            using (TerrainProfile.Measure("terrain_collider_build")) {
                if (workers == 1) BuildMeshes(0);
                else Parallel.For(0,workers,BuildMeshes);
            }
            if (measured != null) {
                TerrainProfile.Record("terrain_collider_batch_gc_pause_ms",(GC.GetTotalPauseDuration()-gcBefore).TotalMilliseconds);
                TerrainProfile.Record("terrain_collider_batch_jit_ms",(JitInfo.GetCompilationTime()-jitBefore).TotalMilliseconds);
                for (int i = 0; i < measured.Length; i++) {
                    var key = pending[i].Key;
                    string suffix = $"/{key.X}/{key.Y}/{key.Z}";
                    var sample = measured[i];
                    TerrainProfile.Record("terrain_collider_worker_wait_ms"+suffix,sample.WaitMs);
                    TerrainProfile.Record("terrain_collider_worker_build_ms"+suffix,sample.BuildMs);
                    TerrainProfile.Record("terrain_collider_worker_alloc_bytes"+suffix,sample.AllocatedBytes);
                    TerrainProfile.Record("terrain_collider_worker_jit_ms"+suffix,sample.JitMs);
                    TerrainProfile.Record("terrain_collider_triangles"+suffix,pending[i].Source.Indices.Length/3);
                }
            }
            for (int i = 0; i < pending.Count; i++) {
                var (key,position,_) = pending[i];
                var (meshes,owner) = prepared[i]!.Value;
                AddTerrainStatic(state,key,position,meshes,owner);
                prepared[i] = null;
                RecordTerrainShape("terrain_collider_new",key);
            }
        } finally {
            foreach (var entry in prepared) {
                if (entry is { } unused) foreach (var mesh in unused.Meshes.Values) mesh.Dispose(unused.Pool);
            }
        }

        void BuildMeshes(int worker) {
            // A lane owns its pool until the parallel loop joins.
            BufferPool owner = worker == 0 ? pool : terrainMeshWorkerPools[worker-1] ??= new();
            for (int i = worker; i < pending.Count; i += workers) {
                if (measured == null) {
                    prepared[i] = (BuildTerrainMeshes(pending[i].Source,scale,owner,incremental),owner);
                    continue;
                }
                long started = Stopwatch.GetTimestamp();
                long allocated = GC.GetAllocatedBytesForCurrentThread();
                var jit = JitInfo.GetCompilationTime(currentThread:true);
                prepared[i] = (BuildTerrainMeshes(pending[i].Source,scale,owner,incremental),owner);
                measured[i] = (Stopwatch.GetElapsedTime(batchStart,started).TotalMilliseconds,
                    Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                    GC.GetAllocatedBytesForCurrentThread()-allocated,
                    (JitInfo.GetCompilationTime(currentThread:true)-jit).TotalMilliseconds);
            }
        }
    }

    private static Dictionary<TerrainMaterial,Mesh> BuildTerrainMeshes(TerrainMesh mesh, float scale, BufferPool owner,
        bool incremental = false, TerrainMaterial? onlyMaterial = null) {
        var trianglesByMaterial = new Dictionary<TerrainMaterial,List<int>>();
        int triangleCount = mesh.Indices.Length / 3;
        for (int triangle = 0; triangle < triangleCount; triangle++) {
            TerrainMaterial material = mesh.TriangleMaterials is { Length: > 0 } materials
                ? materials[triangle] : TerrainMaterial.Rock;
            if (material == TerrainMaterial.None) material = TerrainMaterial.Rock;
            if (onlyMaterial is { } filter && material != filter) continue;
            if (!trianglesByMaterial.TryGetValue(material,out var selected)) trianglesByMaterial.Add(material,selected = new());
            selected.Add(triangle);
        }

        var result = new Dictionary<TerrainMaterial,Mesh>();
        try {
            foreach (var (material,trianglesForMaterial) in trianglesByMaterial) {
                owner.Take<Triangle>(trianglesForMaterial.Count,out var triangles);
                try {
                    // Terrain triangles face outward counterclockwise. Bepu's meshes collide from the clockwise side.
                    for (int i = 0; i < triangles.Length; i++) {
                        int index = trianglesForMaterial[i] * 3;
                        triangles[i] = new(mesh.Vertices[mesh.Indices[index]].Position*scale,
                            mesh.Vertices[mesh.Indices[index+2]].Position*scale,mesh.Vertices[mesh.Indices[index+1]].Position*scale);
                    }
                    Mesh built = incremental ? BuildIncrementalTerrainMesh(triangles,owner) : new Mesh(triangles,Vector3.One,owner);
                    result.Add(material,built);
                } catch {
                    owner.Return(ref triangles);
                    throw;
                }
            }
            return result;
        } catch {
            foreach (var built in result.Values) built.Dispose(owner);
            throw;
        }
    }

    private static Mesh BuildIncrementalTerrainMesh(Buffer<Triangle> triangles, BufferPool owner) {
        var tree = new Tree(owner,triangles.Length);
        try {
            for (int i = 0; i < triangles.Length; i++) {
                ref var triangle = ref triangles[i];
                var bounds = new BoundingBox(
                    Vector3.Min(triangle.A,Vector3.Min(triangle.B,triangle.C)),
                    Vector3.Max(triangle.A,Vector3.Max(triangle.B,triangle.C)));
                // Bepu uses the leaf index to look up the corresponding triangle.
                if (tree.Add(ref bounds,owner) != i) throw new InvalidOperationException("Terrain triangle and leaf indices differ.");
            }
            if (triangles.Length > 2) tree.RefitAndRefine(owner,0,1);
            return new Mesh { Tree = tree, Triangles = triangles, Scale = Vector3.One };
        } catch {
            tree.Dispose(owner);
            throw;
        }
    }

    private void AddTerrainStatic(TerrainPhysics state, VoxelCoord key, Vector3 position,
        Dictionary<TerrainMaterial,Mesh> meshes, BufferPool owner) {
        using var timing = TerrainProfile.Measure("terrain_collider_add");
        var shapes = new Dictionary<TerrainMaterial,(TypedIndex Shape,BufferPool Pool)>();
        try {
            foreach (var (material,mesh) in meshes) shapes.Add(material,(simulation.Shapes.Add(mesh),owner));
            RegisterTerrainStatic(state,key,position,shapes);
        } catch {
            // The caller still owns the meshes until the prepared batch is committed.
            foreach (var (shape,_) in shapes.Values) simulation.Shapes.Remove(shape);
            throw;
        }
    }

    private void RegisterTerrainStatic(TerrainPhysics state, VoxelCoord key, Vector3 position,
        Dictionary<TerrainMaterial,(TypedIndex Shape,BufferPool Pool)> shapes) {
        var entry = new TerrainStatic();
        try {
            foreach (var (material,(shape,owner)) in shapes) {
                StaticHandle handle = simulation.Statics.Add(new StaticDescription(position,shape));
                var reference = new CollidableReference(handle);
                terrainCollidables.Add(reference,material);
                entry.Parts.Add(material,(handle,shape,owner));
            }
            state.Statics.Add(key,entry);
        } catch {
            foreach (var (handle,_,_) in entry.Parts.Values) {
                terrainCollidables.Remove(new CollidableReference(handle));
                simulation.Statics.Remove(handle);
            }
            throw;
        }
    }

    private void RemoveTerrainStatic(TerrainPhysics state, VoxelCoord key, bool retainShape = false) {
        if (!state.Statics.Remove(key,out var entry)) return;
        using var timing = TerrainProfile.Measure("terrain_collider_remove");
        var shapes = new Dictionary<TerrainMaterial,(TypedIndex Shape,BufferPool Pool)>();
        foreach (var (material,(handle,shape,owner)) in entry.Parts) {
            terrainCollidables.Remove(new CollidableReference(handle));
            simulation.Statics.Remove(handle);
            shapes.Add(material,(shape,owner));
        }

        if (!retainShape) {
            foreach (var (shape,owner) in shapes.Values) simulation.Shapes.RemoveAndDispose(shape,owner);
            return;
        }

        CacheTerrainShape(state,key,shapes);
        RecordTerrainShape("terrain_collider_retire",key);
    }

    private void CacheTerrainShape(TerrainPhysics state, VoxelCoord key,
        Dictionary<TerrainMaterial,(TypedIndex Shape,BufferPool Pool)> shapes) {
        if (state.Inactive.Count == InactiveTerrainShapeLimit) DiscardTerrainShape(state,state.InactiveLru.Last!);
        state.Inactive.Add(key,state.InactiveLru.AddFirst(new CachedTerrainShape(key,shapes)));
    }

    private void DiscardTerrainShape(TerrainPhysics state, LinkedListNode<CachedTerrainShape> node) {
        var (key,shapes) = node.Value;
        state.Inactive.Remove(key);
        state.InactiveLru.Remove(node);
        foreach (var (shape,owner) in shapes.Values) simulation.Shapes.RemoveAndDispose(shape,owner);
    }

    private void ClearInactiveTerrainShapes(TerrainPhysics state) {
        while (state.InactiveLru.Last is { } node) DiscardTerrainShape(state,node);
    }

    private static void RecordTerrainShape(string name, VoxelCoord key) {
        if (TerrainProfile.Enabled) TerrainProfile.Record($"{name}/{key.X}/{key.Y}/{key.Z}");
    }

    private void RemoveTerrain(SmoothTerrain terrain) {
        if (!terrainPhysics.Remove(terrain,out var state)) return;
        terrain.CollisionGeometryChanged -= state.Changed;
        foreach (var key in state.Statics.Keys.ToArray()) RemoveTerrainStatic(state,key);
        ClearInactiveTerrainShapes(state);
    }

    private bool CanCollide(CollidableReference reference) =>
        terrainCollidables.ContainsKey(reference) || (collidables.TryGetValue(reference,out var cube) && cube.CanCollide);
}
