using System.Diagnostics;
using System.Numerics;
using BepuPhysics;
using BepuPhysics.Collidables;

namespace Recubin;

internal partial class PhysicsEngine {
    internal const int WaterRenderThrottleVisits = 2048;
    private readonly List<SmoothTerrain> terrains = new();
    private readonly Dictionary<SmoothTerrain,TerrainPhysics> terrainPhysics = new();
    private readonly HashSet<CollidableReference> terrainCollidables = new();
    private bool terrainTreeDirty = true;
    private float fluidTime;
    private int nextFluidTerrain;
    private bool fluidFallbackPending;

    private sealed class TerrainPhysics {
        internal readonly Dictionary<VoxelCoord,(StaticHandle Handle, TypedIndex Shape)> Statics = new();
        internal readonly HashSet<VoxelCoord> Invalid = new();
        internal HashSet<VoxelBounds> Interest = new();
        internal bool Dirty = true;
        internal string? Error;
        internal required Action<VoxelCoord?,bool,bool> Changed;
    }

    private void OnTerrainTreeChanged(Instance? oldParent,Instance? newParent) {
        terrainTreeDirty |= BelongsToWorkspace(oldParent) || BelongsToWorkspace(newParent);

        bool BelongsToWorkspace(Instance? parent) {
            for (;parent != null;parent=parent.Parent) {
                if (parent is Workspace owner) return owner == workspace;
            }
            return false;
        }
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
        } else {
            state.Invalid.UnionWith(state.Statics.Keys);
        }
    }

    private void SyncTerrain(SmoothTerrain terrain, TerrainPhysics state, float deltaTime) {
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
            RemoveTerrainStatic(state,key);
        }
        foreach (var key in desired) {
            if (!state.Statics.ContainsKey(key)) AddTerrainStatic(terrain,state,key);
        }
        state.Invalid.Clear();
        state.Interest = interest;
        state.Dirty = false;
    }

    private VoxelBounds BodyInterest(Cube cube, PhysicsBody entry, SmoothTerrain terrain, float deltaTime) {
        var body = simulation.Bodies[entry.Body];
        Vector3 from = body.Pose.Position * StudsPerMeter;
        Vector3 to = from + body.Velocity.Linear * (StudsPerMeter*deltaTime) + workspace.Gravity*(deltaTime*deltaTime);
        float radius = cube.Size.Length()/2 + entry.Center.Length()*StudsPerMeter + terrain.CellSize;
        Vector3 margin = new(radius);
        return terrain.ChunkRange(Vector3.Min(from,to)-margin,Vector3.Max(from,to)+margin);
    }

    private void AddTerrainStatic(SmoothTerrain terrain, TerrainPhysics state, VoxelCoord key) {
        TerrainMesh mesh = terrain.SolidMesh(key);
        if (mesh.Indices.Length == 0) return;
        pool.Take<Triangle>(mesh.Indices.Length/3,out var triangles);
        // Terrain triangles face outward counterclockwise. Bepu's meshes collide from the clockwise side.
        float scale = terrain.CellSize/StudsPerMeter;
        for (int i=0;i<triangles.Length;i++) {
            int index = i*3;
            triangles[i] = new(mesh.Vertices[mesh.Indices[index]].Position*scale,
                mesh.Vertices[mesh.Indices[index+2]].Position*scale,mesh.Vertices[mesh.Indices[index+1]].Position*scale);
        }
        TypedIndex shape = simulation.Shapes.Add(new Mesh(triangles,Vector3.One,pool));
        StaticHandle handle = simulation.Statics.Add(new StaticDescription(terrain.ChunkOrigin(key)/StudsPerMeter,shape));
        terrainCollidables.Add(new CollidableReference(handle));
        state.Statics.Add(key,(handle,shape));
    }

    private void RemoveTerrainStatic(TerrainPhysics state, VoxelCoord key) {
        if (!state.Statics.Remove(key,out var entry)) return;
        terrainCollidables.Remove(new CollidableReference(entry.Handle));
        simulation.Statics.Remove(entry.Handle);
        simulation.Shapes.RemoveAndDispose(entry.Shape,pool);
    }

    private void RemoveTerrain(SmoothTerrain terrain) {
        if (!terrainPhysics.Remove(terrain,out var state)) return;
        terrain.GeometryChanged -= state.Changed;
        foreach (var key in state.Statics.Keys.ToArray()) RemoveTerrainStatic(state,key);
    }

    private bool CanCollide(CollidableReference reference) =>
        terrainCollidables.Contains(reference) || (collidables.TryGetValue(reference,out var cube) && cube.CanCollide);
}
