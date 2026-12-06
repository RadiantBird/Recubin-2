using System.Diagnostics;
using System.Numerics;
using BepuPhysics;
using BepuPhysics.Collidables;
using BepuUtilities.Memory;

namespace Recubin;

internal partial class PhysicsEngine {
    internal const int WaterRenderThrottleVisits = 2048;
    private const int InactiveTerrainShapeLimit = 32;
    private readonly List<SmoothTerrain> terrains = new();
    private readonly Dictionary<SmoothTerrain,TerrainPhysics> terrainPhysics = new();
    private readonly HashSet<CollidableReference> terrainCollidables = new();
    private readonly BufferPool?[] terrainMeshWorkerPools = new BufferPool?[3];
    private bool terrainTreeDirty = true;
    private float fluidTime;
    private int nextFluidTerrain;
    private bool fluidFallbackPending;

    private readonly record struct CachedTerrainShape(VoxelCoord Key, TypedIndex Shape, BufferPool Pool);

    private sealed class TerrainPhysics {
        internal readonly Dictionary<VoxelCoord,(StaticHandle Handle, TypedIndex Shape, BufferPool Pool)> Statics = new();
        internal readonly Dictionary<VoxelCoord,LinkedListNode<CachedTerrainShape>> Inactive = new();
        internal readonly LinkedList<CachedTerrainShape> InactiveLru = new();
        internal readonly HashSet<VoxelCoord> Invalid = new();
        internal HashSet<VoxelBounds> Interest = new();
        internal bool Dirty = true;
        internal string? Error;
        internal required Action<VoxelCoord?,bool,bool> Changed;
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
        foreach (var key in terrainPhysics.Keys.Where(t => !terrains.Contains(t) || t.FilePath.Length == 0).ToArray()) RemoveTerrain(key);
        if (terrains.Count == 0) return;
        fluidTime += deltaTime;
        bool liquidStep = fluidTime >= SmoothTerrain.FluidStep;
        if (liquidStep) fluidTime -= SmoothTerrain.FluidStep;

        foreach (var terrain in terrains) {
            if (terrain.FilePath.Length == 0) continue;
            if (!terrainPhysics.TryGetValue(terrain,out var state)) {
                terrainPhysics.Add(terrain,state = new() {
                    Changed = (key,solid,_) => TerrainChanged(terrain,key,solid)
                });
                terrain.GeometryChanged += state.Changed;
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

    private void TerrainChanged(SmoothTerrain terrain, VoxelCoord? key, bool solid) {
        if (!solid) return;
        var state = terrainPhysics[terrain];
        state.Dirty = true;
        state.Error = null;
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

    private VoxelBounds BodyInterest(BaseCube cube, PhysicsBody entry, SmoothTerrain terrain, float deltaTime) {
        var body = simulation.Bodies[entry.Body];
        Vector3 from = body.Pose.Position * StudsPerMeter;
        Vector3 to = from + body.Velocity.Linear * (StudsPerMeter*deltaTime) + workspace.Gravity*(deltaTime*deltaTime);
        float radius = cube.Size.Length()/2 + entry.Center.Length()*StudsPerMeter + terrain.CellSize;
        Vector3 margin = new(radius);
        return terrain.ChunkRange(Vector3.Min(from,to)-margin,Vector3.Max(from,to)+margin);
    }

    private void AddTerrainStatics(SmoothTerrain terrain, TerrainPhysics state, HashSet<VoxelCoord> desired) {
        var pending = new List<(VoxelCoord Key, Vector3 Position, TerrainMesh Source)>();
        // Resolve terrain data and its shared mesh cache on the game thread.
        foreach (var key in desired) {
            if (state.Statics.ContainsKey(key)) continue;
            Vector3 position = terrain.ChunkOrigin(key)/StudsPerMeter;
            if (state.Inactive.TryGetValue(key,out var inactive)) {
                RegisterTerrainStatic(state,key,position,inactive.Value.Shape,inactive.Value.Pool);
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
        int workers = Math.Min(pending.Count,Math.Min(Environment.ProcessorCount,1 + terrainMeshWorkerPools.Length));
        var prepared = new (Mesh Mesh, BufferPool Pool)?[pending.Count];
        try {
            using (TerrainProfile.Measure("terrain_collider_build")) {
                if (workers == 1) BuildMeshes(0);
                else Parallel.For(0,workers,BuildMeshes);
            }
            for (int i = 0; i < pending.Count; i++) {
                var (key,position,_) = pending[i];
                var (mesh,owner) = prepared[i]!.Value;
                AddTerrainStatic(state,key,position,mesh,owner);
                prepared[i] = null;
                RecordTerrainShape("terrain_collider_new",key);
            }
        } finally {
            foreach (var entry in prepared) {
                if (entry is { } unused) unused.Mesh.Dispose(unused.Pool);
            }
        }

        void BuildMeshes(int worker) {
            // A lane owns its pool until the parallel loop joins.
            BufferPool owner = worker == 0 ? pool : terrainMeshWorkerPools[worker-1] ??= new();
            for (int i = worker; i < pending.Count; i += workers) {
                prepared[i] = (BuildTerrainMesh(pending[i].Source,scale,owner),owner);
            }
        }
    }

    private static Mesh BuildTerrainMesh(TerrainMesh mesh, float scale, BufferPool owner) {
        owner.Take<Triangle>(mesh.Indices.Length/3,out var triangles);
        try {
            // Terrain triangles face outward counterclockwise. Bepu's meshes collide from the clockwise side.
            for (int i = 0; i < triangles.Length; i++) {
                int index = i*3;
                triangles[i] = new(mesh.Vertices[mesh.Indices[index]].Position*scale,
                    mesh.Vertices[mesh.Indices[index+2]].Position*scale,mesh.Vertices[mesh.Indices[index+1]].Position*scale);
            }
            return new Mesh(triangles,Vector3.One,owner);
        } catch {
            owner.Return(ref triangles);
            throw;
        }
    }

    private void AddTerrainStatic(TerrainPhysics state, VoxelCoord key, Vector3 position, Mesh mesh, BufferPool owner) {
        using var timing = TerrainProfile.Measure("terrain_collider_add");
        TypedIndex shape = simulation.Shapes.Add(mesh);
        try {
            RegisterTerrainStatic(state,key,position,shape,owner);
        } catch {
            simulation.Shapes.Remove(shape);
            throw;
        }
    }

    private void RegisterTerrainStatic(TerrainPhysics state, VoxelCoord key, Vector3 position, TypedIndex shape, BufferPool owner) {
        StaticHandle handle = simulation.Statics.Add(new StaticDescription(position,shape));
        terrainCollidables.Add(new CollidableReference(handle));
        state.Statics.Add(key,(handle,shape,owner));
    }

    private void RemoveTerrainStatic(TerrainPhysics state, VoxelCoord key, bool retainShape = false) {
        if (!state.Statics.Remove(key,out var entry)) return;
        using var timing = TerrainProfile.Measure("terrain_collider_remove");
        terrainCollidables.Remove(new CollidableReference(entry.Handle));
        simulation.Statics.Remove(entry.Handle);
        if (!retainShape) {
            simulation.Shapes.RemoveAndDispose(entry.Shape,entry.Pool);
            return;
        }

        if (state.Inactive.Count == InactiveTerrainShapeLimit) DiscardTerrainShape(state,state.InactiveLru.Last!);
        state.Inactive.Add(key,state.InactiveLru.AddFirst(new CachedTerrainShape(key,entry.Shape,entry.Pool)));
        RecordTerrainShape("terrain_collider_retire",key);
    }

    private void DiscardTerrainShape(TerrainPhysics state, LinkedListNode<CachedTerrainShape> node) {
        var (key,shape,owner) = node.Value;
        state.Inactive.Remove(key);
        state.InactiveLru.Remove(node);
        simulation.Shapes.RemoveAndDispose(shape,owner);
    }

    private void ClearInactiveTerrainShapes(TerrainPhysics state) {
        while (state.InactiveLru.Last is { } node) DiscardTerrainShape(state,node);
    }

    private static void RecordTerrainShape(string name, VoxelCoord key) {
        if (TerrainProfile.Enabled) TerrainProfile.Record($"{name}/{key.X}/{key.Y}/{key.Z}");
    }

    private void RemoveTerrain(SmoothTerrain terrain) {
        if (!terrainPhysics.Remove(terrain,out var state)) return;
        terrain.GeometryChanged -= state.Changed;
        foreach (var key in state.Statics.Keys.ToArray()) RemoveTerrainStatic(state,key);
        ClearInactiveTerrainShapes(state);
    }

    private bool CanCollide(CollidableReference reference) =>
        terrainCollidables.Contains(reference) || (collidables.TryGetValue(reference,out var cube) && cube.CanCollide);
}
