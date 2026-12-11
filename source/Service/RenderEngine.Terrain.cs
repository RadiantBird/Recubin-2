using Bgfx.Net;
using Graphics = Bgfx.Net.Bgfx;
using System.Numerics;
using System.Diagnostics;

namespace Recubin;

internal unsafe partial class RenderEngine {
    private const int TerrainUploadBudget = 6;
    private const int TerrainGpuLimit = 384;
    private const int TerrainCpuMeshLimit = 96;
    private const int LiquidUpdatesPerFrame = 2;
    private const double TerrainPrepareBudgetMilliseconds = 2;
    private static long nextTerrainEpoch;
    private static readonly TimeSpan LiquidRefreshInterval = TimeSpan.FromMilliseconds(150);
    private readonly List<SmoothTerrain> terrains = new();
    private readonly Dictionary<SmoothTerrain,TerrainView> terrainViews = new();
    private readonly List<TerrainDraw> opaqueTerrain = new();
    private readonly List<TerrainDraw> visibleLiquids = new();
    private readonly List<TerrainDraw> shadowTerrain = new();
    private ProgramHandle terrainProgram = new(ushort.MaxValue);
    private VertexLayout terrainLayout;
    private int terrainRotation;
    private TerrainMeshWorker? terrainMeshWorker;
    internal bool TerrainUploadPending { get; private set; }
    internal int LiquidMeshRefreshCount { get; private set; }
    internal TimeProvider TerrainClock { get; init; } = TimeProvider.System;

    private readonly record struct TerrainDraw(GpuTerrainMesh Mesh, Matrix4x4 Transform, float DistanceSquared);
    private readonly record struct ChunkMeshVersions(long Solid, long Fluid);
    private sealed class CandidateScan {
        internal readonly VoxelBounds Range;
        internal readonly HashSet<VoxelCoord> Keys = new();
        internal readonly HashSet<int> RemainingSlices = new();

        internal CandidateScan(VoxelBounds range) {
            Range = range;
            for (long x = range.Min.X; x <= range.Max.X; x++) {
                RemainingSlices.Add((int)x);
                if (x == range.Max.X) break;
            }
        }
    }
    private readonly record struct GpuTerrainMesh(VertexBufferHandle Vertices, IndexBufferHandle Indices,
        TerrainEmitter[] Emitters) {
        internal void Release() {
            Graphics.DestroyVertexBuffer(Vertices);
            Graphics.DestroyIndexBuffer(Indices);
        }
    }

    private sealed class TerrainView {
        internal readonly Dictionary<VoxelCoord, RenderChunk> Buffers = new();
        internal HashSet<VoxelCoord> SolidKeys = new(), FluidKeys = new();
        internal VoxelBounds? Range;
        internal bool SolidIndexDirty = true, FluidIndexDirty = true;
        internal bool LiquidHalo;
        internal long Epoch;
        internal readonly Dictionary<VoxelCoord,ChunkMeshVersions> Generations = new();
        internal readonly HashSet<VoxelCoord> SolidCandidateUpdates = new(), FluidCandidateUpdates = new();
        internal readonly HashSet<VoxelCoord> EditedSolid = new();
        internal CandidateScan? SolidScan, FluidScan;
        internal readonly Dictionary<TerrainMeshCacheKey,TerrainMesh> Meshes = new();
        internal readonly LinkedList<TerrainMeshCacheKey> MeshOrder = new();
        internal readonly Dictionary<TerrainMeshCacheKey,LinkedListNode<TerrainMeshCacheKey>> MeshNodes = new();
        internal readonly HashSet<TerrainMeshIdentity> FailedMeshes = new();
        internal string? Error;
        internal required Action<VoxelCoord?,bool,bool> Changed;
    }

    private sealed class RenderChunk {
        internal GpuTerrainMesh? Solid, Liquid;
        internal bool SolidReady, FluidReady, FluidDirty;
        internal long? SolidDirtySince;
        internal long LastFluidUpload;
        internal TerrainMeshVersion SolidVersion, FluidVersion;
        internal Vector3 Down;
    }

    private void InitializeTerrain(string backend) {
        terrainProgram = Graphics.CreateProgram(LoadShader(backend,"vs_terrain.bin"),LoadShader(backend,"fs_cube.bin"),true);
        if (!terrainProgram.Valid) throw new InvalidOperationException("Could not create the terrain shader program.");
        var layout = default(VertexLayout);
        Graphics.VertexLayoutBegin(&layout,rendererType);
        Graphics.VertexLayoutAdd(&layout,Attrib.Position,3,AttribType.Float,false,false);
        Graphics.VertexLayoutAdd(&layout,Attrib.Normal,3,AttribType.Float,false,false);
        Graphics.VertexLayoutAdd(&layout,Attrib.Color0,4,AttribType.Float,false,false);
        Graphics.VertexLayoutEnd(&layout);
        terrainLayout = layout;
    }

    private void FreeTerrain() {
        StopTerrainMeshWorker();
        foreach (var terrain in terrainViews.Keys.ToArray()) RemoveTerrainView(terrain);
        if (terrainProgram.Valid) {
            Graphics.DestroyProgram(terrainProgram);
            terrainProgram = new(ushort.MaxValue);
        }
    }

    private void RemoveTerrainView(SmoothTerrain terrain) {
        if (!terrainViews.Remove(terrain,out var view)) return;
        terrain.GeometryChanged -= view.Changed;
        foreach (var buffer in view.Buffers.Values) Release(buffer,true,true);
        view.Buffers.Clear();
    }

    private TerrainView GetTerrainView(SmoothTerrain terrain) {
        if (terrainViews.TryGetValue(terrain,out var existing)) return existing;
        var view = new TerrainView {
            Epoch = Interlocked.Increment(ref nextTerrainEpoch),
            Changed = (chunk,solid,fluid) => TerrainChanged(terrain,chunk,solid,fluid)
        };
        terrainViews.Add(terrain,view);
        terrain.GeometryChanged += view.Changed;
        return view;
    }

    private void TerrainChanged(SmoothTerrain terrain, VoxelCoord? key, bool solid, bool fluid) {
        var view = terrainViews[terrain];
        view.Error = null;
        if (key is { } coordinate) {
            terrainMeshWorker?.DiscardQueued(terrain, coordinate, solid, fluid);
            if (solid && view.Range is { } currentRange && currentRange.Contains(coordinate))
                view.EditedSolid.Add(coordinate);
            var generations = view.Generations.GetValueOrDefault(coordinate);
            if (solid) generations = generations with { Solid = generations.Solid + 1 };
            if (fluid) generations = generations with { Fluid = generations.Fluid + 1 };
            view.Generations[coordinate] = generations;
            foreach (var cached in view.Meshes.Keys.Where(cached => cached.Key == coordinate &&
                ((solid && !cached.Fluid) || (fluid && cached.Fluid))).ToArray()) {
                view.Meshes.Remove(cached);
                view.MeshOrder.Remove(view.MeshNodes[cached]);
                view.MeshNodes.Remove(cached);
            }
            view.FailedMeshes.RemoveWhere(failed => failed.Key == coordinate &&
                ((solid && !failed.Fluid) || (fluid && failed.Fluid)));
            if (view.Range is { } range && range.Contains(coordinate)) {
                if (solid) view.SolidCandidateUpdates.Add(coordinate);
                if (fluid) view.FluidCandidateUpdates.Add(coordinate);
            } else if (view.Range == null) {
                view.SolidIndexDirty |= solid;
                view.FluidIndexDirty |= fluid;
            }
            if (view.Buffers.TryGetValue(coordinate,out var buffer)) {
                // Keep the meshes drawable until their replacements can be submitted.
                if (solid) buffer.SolidDirtySince ??= TerrainClock.GetTimestamp();
                buffer.FluidDirty |= fluid;
            }
        } else {
            view.SolidIndexDirty = true;
            view.FluidIndexDirty = true;
            view.Epoch++;
            view.Generations.Clear();
            view.SolidCandidateUpdates.Clear();
            view.EditedSolid.Clear();
            view.FluidCandidateUpdates.Clear();
            view.SolidKeys.Clear();
            view.FluidKeys.Clear();
            view.SolidScan = view.FluidScan = null;
            view.Meshes.Clear();
            view.MeshNodes.Clear();
            view.MeshOrder.Clear();
            view.FailedMeshes.Clear();
            foreach (var buffer in view.Buffers.Values) Release(buffer,true,true);
            view.Buffers.Clear();
        }
    }

    private void StopTerrainMeshWorker() {
        terrainMeshWorker?.Dispose();
        terrainMeshWorker = null;
    }

    private static TerrainMeshVersion Version(TerrainView view, VoxelCoord key, bool fluid) {
        var generations = view.Generations.GetValueOrDefault(key);
        return new(view.Epoch,fluid ? generations.Fluid : generations.Solid);
    }

    private static TerrainMesh? CachedMesh(TerrainView view, TerrainMeshCacheKey key) {
        if (!view.Meshes.TryGetValue(key,out var mesh)) return null;
        view.MeshOrder.Remove(view.MeshNodes[key]);
        view.MeshOrder.AddFirst(view.MeshNodes[key]);
        return mesh;
    }

    private static void CacheMesh(TerrainView view, TerrainMeshCacheKey key, TerrainMesh mesh) {
        if (view.Meshes.ContainsKey(key)) {
            view.Meshes[key] = mesh;
            view.MeshOrder.Remove(view.MeshNodes[key]);
            view.MeshOrder.AddFirst(view.MeshNodes[key]);
            return;
        }
        if (view.Meshes.Count == TerrainCpuMeshLimit) {
            var oldest = view.MeshOrder.Last!.Value;
            view.MeshOrder.RemoveLast();
            view.MeshNodes.Remove(oldest);
            view.Meshes.Remove(oldest);
        }
        view.Meshes.Add(key,mesh);
        view.MeshNodes.Add(key,view.MeshOrder.AddFirst(key));
    }

    private void CollectTerrainMeshResults(long deadline) {
        if (terrainMeshWorker == null) return;
        while (Stopwatch.GetTimestamp() < deadline && terrainMeshWorker.TryTakeCompleted(out var result)) {
            if (!terrainViews.TryGetValue(result.Identity.Terrain,out var view) ||
                result.Identity.Version != Version(view,result.Identity.Key,result.Identity.Fluid)) continue;
            if (result.Error != null) {
                view.FailedMeshes.Add(result.Identity);
                Console.Error.WriteLine($"Terrain mesh generation failed for '{result.Identity.Terrain.Name}' chunk {result.Identity.Key}: {result.Error}");
                continue;
            }
            CacheMesh(view,new(result.Identity.Key,result.Identity.Fluid,result.Identity.Version,result.Identity.Down),
                result.Mesh ?? throw new InvalidOperationException("Terrain mesh worker returned no mesh."));
        }
    }

    private bool ScheduleTerrainMesh(SmoothTerrain terrain, VoxelCoord key, bool fluid,
        TerrainView view, TerrainMeshVersion version, Vector3 down, TerrainMeshWorkPriority priority) {
        if (!fluid && terrain.RenderDistance <= 1) {
            TerrainMeshSource snapshot = TerrainMeshSource.Snapshot(terrain,key);
            TerrainMesh mesh = TerrainMesher.Solid(snapshot,key,collectEmission:true);
            if (Version(view,key,fluid:false) == version)
                CacheMesh(view,new(key,false,version,Vector3.Zero),mesh);
            return true;
        }
        terrainMeshWorker ??= new TerrainMeshWorker();
        var identity = new TerrainMeshIdentity(terrain,key,fluid,version,down);
        if (view.FailedMeshes.Contains(identity)) return false;
        return terrainMeshWorker.TryQueue(identity,priority,
            () => TerrainMeshSource.Snapshot(terrain,key));
    }

    private static void Release(RenderChunk buffer, bool solid, bool fluid) {
        if (solid) {
            buffer.Solid?.Release();
            buffer.Solid = null;
            buffer.SolidReady = false;
            buffer.SolidDirtySince = null;
        }
        if (fluid) {
            buffer.Liquid?.Release();
            buffer.Liquid = null;
            buffer.FluidReady = false;
            buffer.FluidDirty = false;
        }
    }

    private void PrepareTerrain() {
        using var timing = TerrainProfile.Measure("terrain_prepare");
        TimeSpan gcPauseBefore = GC.GetTotalPauseDuration();
        long deadline = Stopwatch.GetTimestamp() + (long)(TerrainPrepareBudgetMilliseconds * Stopwatch.Frequency / 1000);
        TerrainUploadPending = false;
        opaqueTerrain.Clear();
        visibleLiquids.Clear();
        shadowTerrain.Clear();
        Matrix4x4 viewProjection = Camera.View * Camera.Projection;
        Vector3 eye = Camera.WorldPosition;
        Vector3 forward = Camera.Direction;
        terrainMeshWorker?.Reprioritize(identity => CurrentMeshPriority(identity,eye,forward,viewProjection));
        CollectTerrainMeshResults(deadline);
        foreach (var terrain in terrainViews.Keys.Where(t => !terrains.Contains(t) || t.FilePath.Length == 0).ToArray()) RemoveTerrainView(terrain);
        int liquidBudget = LiquidUpdatesPerFrame;
        long now = TerrainClock.GetTimestamp();
        if (terrains.Count == 0) return;
        int first = terrainRotation % terrains.Count;
        terrainRotation = (first + 1) % terrains.Count;
        for (int index = 0; index < terrains.Count; index++) {
            var terrain = terrains[(first + index) % terrains.Count];
            if (terrain.FilePath.Length == 0 || !terrain.RenderEnabled) continue;
            var view = GetTerrainView(terrain);
            if (view.Error != null) continue;
            try {
                PrepareTerrain(terrain,view,eye,forward,viewProjection,ref liquidBudget,now,deadline);
            } catch (Exception error) when (error is IOException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException) {
                view.Error = error.Message;
                Console.Error.WriteLine($"Terrain '{terrain.Name}' ({terrain.FilePath}): {error.Message}");
            }
        }
        TerrainProfile.Record("terrain_prepare_gc_pause_ms",(GC.GetTotalPauseDuration()-gcPauseBefore).TotalMilliseconds);
    }

    private void PrepareTerrain(SmoothTerrain terrain, TerrainView view, Vector3 eye, Vector3 forward, Matrix4x4 viewProjection,
        ref int liquidBudget, long now, long deadline) {
        Vector3 radius = new(terrain.RenderDistance);
        VoxelBounds range = terrain.ChunkRange(eye-radius,eye+radius);
        bool rangeChanged = view.Range != range;
        if (rangeChanged) {
            view.SolidKeys.RemoveWhere(key => !range.Contains(key));
            view.FluidKeys.RemoveWhere(key => !range.Contains(key));
        }
        if (view.SolidIndexDirty || rangeChanged) {
            view.SolidScan = new(range);
            view.SolidIndexDirty = false;
        }
        Vector3 down = terrain.FluidDown(workspace);
        bool liquidHalo = terrain.FluidGravityCenter.HasValue || down != Vector3.Zero;
        if (view.FluidIndexDirty || rangeChanged || view.LiquidHalo != liquidHalo) {
            view.FluidScan = new(range);
            view.LiquidHalo = liquidHalo;
            view.FluidIndexDirty = false;
        }
        view.Range = range;
        view.EditedSolid.RemoveWhere(key => !range.Contains(key));
        UpdateTerrainCandidates(terrain,view,liquidHalo,eye,forward,deadline);
        TerrainUploadPending |= view.SolidScan != null || view.FluidScan != null;

        var selection = TerrainProfile.Measure("terrain_sort_cull");
        float scale = terrain.CellSize;
        float width = scale*TerrainChunk.Size;
        var selected = view.SolidKeys.Union(view.FluidKeys)
            .Select(key => {
                Vector3 position = terrain.ChunkOrigin(key);
                Vector3 center = position + new Vector3(width*0.5f);
                Vector3 offset = center-eye;
                float distance = offset.LengthSquared();
                float forwardDistance = distance > 0 ? Vector3.Dot(offset,forward)/MathF.Sqrt(distance) : 1;
                return (Key:key, Position:position, Visible:InFrustum(position-new Vector3(scale*0.5f),
                    position+new Vector3(width),viewProjection),
                    Distance:distance, Forward:forwardDistance);
            })
            .OrderByDescending(candidate => candidate.Visible)
            .ThenBy(candidate => candidate.Distance)
            .Take(TerrainGpuLimit).ToArray();
        TerrainProfile.Record("terrain_candidate_count",view.SolidKeys.Count+view.FluidKeys.Count);
        selection.Dispose();
        var retained = selected.Select(candidate => candidate.Key).ToHashSet();
        using (TerrainProfile.Measure("terrain_buffer_eviction")) {
            foreach (var key in view.Buffers.Keys.Where(key => !retained.Contains(key)).ToArray()) {
                Release(view.Buffers[key],true,true);
                view.Buffers.Remove(key);
            }
        }

        int budget = TerrainUploadBudget;
        var liquidRequests = selected.Where(candidate => candidate.Visible && view.FluidKeys.Contains(candidate.Key))
            .OrderBy(candidate => view.Buffers.GetValueOrDefault(candidate.Key) is { FluidReady: true } buffer
                ? buffer.LastFluidUpload : long.MinValue);
        foreach (var candidate in liquidRequests) {
            if (selected.Any(item => item.Visible && view.EditedSolid.Contains(item.Key))) break;
            var key = candidate.Key;
            var buffer = view.Buffers.GetValueOrDefault(key);
            TerrainMeshVersion version = Version(view,key,fluid:true);
            var cacheKey = new TerrainMeshCacheKey(key,true,version,down);
            bool needsUpdate = buffer is not { FluidReady: true } || buffer.FluidVersion != version || buffer.Down != down;
            if (!needsUpdate) continue;
            TerrainUploadPending = true;
            bool cooldown = buffer is { FluidReady: true } &&
                TerrainClock.GetElapsedTime(buffer.LastFluidUpload,now) < LiquidRefreshInterval;
            if (cooldown || liquidBudget == 0 || Stopwatch.GetTimestamp() >= deadline) continue;

            liquidBudget--;
            TerrainMesh? mesh = CachedMesh(view,cacheKey);
            if (mesh == null) {
                ScheduleTerrainMesh(terrain,key,fluid:true,view,version,down,
                    MeshPriority(candidate.Visible,candidate.Forward,fluid:true,candidate.Distance));
                continue;
            }
            if (mesh.Indices.Length != 0 && budget == 0) continue;
            if (mesh.Indices.Length != 0) budget--;
            if (!TryUploadTerrain(mesh,out var replacement)) continue;
            if (buffer == null) view.Buffers.Add(key,buffer = new());
            var previous = buffer.Liquid;
            buffer.Liquid = replacement;
            buffer.FluidReady = true;
            buffer.FluidDirty = false;
            buffer.FluidVersion = version;
            buffer.Down = down;
            buffer.LastFluidUpload = now;
            previous?.Release();
            if (replacement.HasValue) LiquidMeshRefreshCount++;
        }
        foreach (var candidate in selected
            .OrderByDescending(candidate => view.EditedSolid.Contains(candidate.Key))
            .ThenByDescending(candidate => candidate.Visible)
            .ThenBy(candidate => view.Buffers.GetValueOrDefault(candidate.Key)?.SolidDirtySince ?? long.MinValue)) {
            var key = candidate.Key;
            bool hasSolid = view.SolidKeys.Contains(key);
            if (!view.Buffers.TryGetValue(key,out var buffer)) {
                if (!candidate.Visible && !hasSolid) continue;
                view.Buffers.Add(key,buffer = new());
            }
            Matrix4x4 transform = Matrix4x4.CreateScale(scale)*Matrix4x4.CreateTranslation(candidate.Position);
            if (!hasSolid) {
                if (buffer.SolidReady) Release(buffer,solid:true,fluid:false);
                if (!view.SolidCandidateUpdates.Contains(key)) view.EditedSolid.Remove(key);
            } else {
                TerrainMeshVersion version = Version(view,key,fluid:false);
                var cacheKey = new TerrainMeshCacheKey(key,false,version,Vector3.Zero);
                if (!buffer.SolidReady || buffer.SolidVersion != version) {
                    TerrainUploadPending |= candidate.Visible;
                    if (Stopwatch.GetTimestamp() < deadline) {
                        TerrainMesh? mesh = CachedMesh(view,cacheKey);
                        if (mesh == null) {
                            var priority = view.EditedSolid.Contains(key)
                                ? new TerrainMeshWorkPriority(-1,candidate.Distance)
                                : MeshPriority(candidate.Visible,candidate.Forward,fluid:false,candidate.Distance);
                            ScheduleTerrainMesh(terrain,key,fluid:false,view,version,Vector3.Zero,priority);
                        } else if (mesh.Indices.Length == 0 || budget > 0) {
                            if (mesh.Indices.Length != 0) budget--;
                            if (TryUploadTerrain(mesh,out var replacement)) {
                                var previous = buffer.Solid;
                                buffer.Solid = replacement;
                                buffer.SolidReady = true;
                                buffer.SolidVersion = version;
                                buffer.SolidDirtySince = null;
                                view.EditedSolid.Remove(key);
                                previous?.Release();
                            }
                        }
                    }
                }
            }
            if (buffer.Solid is { } solid) {
                var draw = new TerrainDraw(solid,transform,candidate.Distance);
                shadowTerrain.Add(draw);
                if (candidate.Visible) opaqueTerrain.Add(draw);
            }
            if (!view.FluidKeys.Contains(key)) {
                if (buffer.FluidReady) Release(buffer,solid:false,fluid:true);
                continue;
            }
            if (!candidate.Visible) continue;

            bool fluidCurrent = buffer.FluidReady && buffer.FluidVersion == Version(view,key,fluid:true) && buffer.Down == down;
            TerrainUploadPending |= !fluidCurrent;
            if (buffer.Liquid is { } liquid) visibleLiquids.Add(new(liquid,transform,candidate.Distance));
        }
    }

    private void UpdateTerrainCandidates(SmoothTerrain terrain, TerrainView view, bool liquidHalo,
        Vector3 eye, Vector3 forward, long deadline) {
        while (view.SolidCandidateUpdates.Count != 0 && Stopwatch.GetTimestamp() < deadline) {
            VoxelCoord key = view.SolidCandidateUpdates.First();
            view.SolidCandidateUpdates.Remove(key);
            bool present = terrain.HasSolidMeshCandidate(key);
            Update(view.SolidKeys,key,present);
            if (view.SolidScan != null) Update(view.SolidScan.Keys,key,present);
        }
        while (view.FluidCandidateUpdates.Count != 0 && Stopwatch.GetTimestamp() < deadline) {
            VoxelCoord key = view.FluidCandidateUpdates.First();
            view.FluidCandidateUpdates.Remove(key);
            bool present = terrain.HasFluidMeshCandidate(key,liquidHalo);
            Update(view.FluidKeys,key,present);
            if (view.FluidScan != null) Update(view.FluidScan.Keys,key,present);
        }
        bool scanSolidNext = true;
        while ((view.SolidScan != null || view.FluidScan != null) && Stopwatch.GetTimestamp() < deadline) {
            CandidateScan? scan = scanSolidNext ? view.SolidScan : view.FluidScan;
            bool solid = scanSolidNext;
            if (scan == null) {
                scan = solid ? view.FluidScan : view.SolidScan;
                solid = !solid;
            }
            if (scan == null) break;
            int x = ClosestRemainingSlice(scan,terrain,eye,forward);
            var slice = new VoxelBounds(new(x,scan.Range.Min.Y,scan.Range.Min.Z),
                new(x,scan.Range.Max.Y,scan.Range.Max.Z));
            var found = terrain.MeshCandidates(slice,solid:solid,fluid:!solid,liquidHalo);
            scan.Keys.UnionWith(found);
            AddAll(solid ? view.SolidKeys : view.FluidKeys,found);
            scan.RemainingSlices.Remove(x);
            if (scan.RemainingSlices.Count == 0) {
                if (solid) {
                    view.SolidKeys = scan.Keys;
                    view.SolidScan = null;
                } else {
                    view.FluidKeys = scan.Keys;
                    view.FluidScan = null;
                }
            }
            scanSolidNext = !solid;
        }
        TerrainUploadPending |= view.SolidCandidateUpdates.Count != 0 || view.FluidCandidateUpdates.Count != 0 ||
            view.SolidScan != null || view.FluidScan != null;

        static void Update(HashSet<VoxelCoord> keys, VoxelCoord key, bool present) {
            if (present) keys.Add(key);
            else keys.Remove(key);
        }

        static void AddAll(HashSet<VoxelCoord> keys, IEnumerable<VoxelCoord> additions) => keys.UnionWith(additions);
    }

    private static int ClosestRemainingSlice(CandidateScan scan, SmoothTerrain terrain, Vector3 eye, Vector3 forward) {
        int best = scan.RemainingSlices.First();
        double bestDistance = double.PositiveInfinity;
        int bestAgainstForward = 1;
        foreach (int x in scan.RemainingSlices) {
            double center = terrain.Origin.X + ((double)x * TerrainChunk.Size + TerrainChunk.Size * 0.5) * terrain.CellSize;
            double offset = center - eye.X;
            double distance = Math.Abs(offset);
            int againstForward = offset * forward.X < 0 ? 1 : 0;
            if (distance < bestDistance || (distance == bestDistance && againstForward < bestAgainstForward) ||
                (distance == bestDistance && againstForward == bestAgainstForward && x < best)) {
                best = x;
                bestDistance = distance;
                bestAgainstForward = againstForward;
            }
        }
        return best;
    }

    private static TerrainMeshWorkPriority MeshPriority(bool visible, float forward, bool fluid, float distanceSquared) {
        int tier = visible ? (fluid ? 1 : 0) : forward > 0 ? (fluid ? 3 : 2) : (fluid ? 5 : 4);
        return new(tier,distanceSquared);
    }

    private TerrainMeshWorkPriority CurrentMeshPriority(TerrainMeshIdentity identity, Vector3 eye,
        Vector3 forward, Matrix4x4 viewProjection) {
        float scale = identity.Terrain.CellSize;
        float width = scale * TerrainChunk.Size;
        Vector3 position = identity.Terrain.ChunkOrigin(identity.Key);
        Vector3 center = position + new Vector3(width * 0.5f);
        Vector3 offset = center - eye;
        float distance = offset.LengthSquared();
        float forwardDistance = distance > 0 ? Vector3.Dot(offset,forward) / MathF.Sqrt(distance) : 1;
        bool visible = InFrustum(position - new Vector3(scale * 0.5f),position + new Vector3(width),viewProjection);
        if (!identity.Fluid && terrainViews.TryGetValue(identity.Terrain, out var view) &&
            view.EditedSolid.Contains(identity.Key)) return new(-1,distance);
        return MeshPriority(visible,forwardDistance,identity.Fluid,distance);
    }

    private static bool InFrustum(Vector3 min, Vector3 max, Matrix4x4 viewProjection) {
        int outside = 63;
        for (int i=0;i<8;i++) {
            Vector4 clip = Vector4.Transform(new Vector4((i&1)==0 ? min.X : max.X,
                (i&2)==0 ? min.Y : max.Y,(i&4)==0 ? min.Z : max.Z,1),viewProjection);
            outside &= (clip.X < -clip.W ? 1 : 0) | (clip.X > clip.W ? 2 : 0) |
                (clip.Y < -clip.W ? 4 : 0) | (clip.Y > clip.W ? 8 : 0) |
                (clip.Z < 0 ? 16 : 0) | (clip.Z > clip.W ? 32 : 0);
            if (outside == 0) return true;
        }
        return false;
    }

    private bool TryUploadTerrain(TerrainMesh mesh, out GpuTerrainMesh? replacement) {
        replacement = null;
        if (mesh.Indices.Length == 0) return true;
        using var timing = TerrainProfile.Measure("terrain_gpu_upload");
        var layout = terrainLayout;
        VertexBufferHandle vertex;
        IndexBufferHandle index;
        fixed (TerrainVertex* data = mesh.Vertices) {
            vertex = Graphics.CreateVertexBuffer(Graphics.Copy(data,checked((uint)(mesh.Vertices.Length*sizeof(TerrainVertex)))),&layout,0);
        }
        fixed (int* data = mesh.Indices) {
            index = Graphics.CreateIndexBuffer(Graphics.Copy(data,checked((uint)(mesh.Indices.Length*sizeof(int)))),(ushort)BufferFlags.Index32);
        }
        if (vertex.Valid && index.Valid) {
            replacement = new(vertex,index,mesh.Emitters);
            return true;
        }
        if (vertex.Valid) Graphics.DestroyVertexBuffer(vertex);
        if (index.Valid) Graphics.DestroyIndexBuffer(index);
        return false;
    }

    private static void BindTerrain(TerrainDraw draw) {
        Matrix4x4 model = draw.Transform;
        Graphics.SetTransform(&model,1);
        Graphics.SetVertexBuffer(0,draw.Mesh.Vertices,0,uint.MaxValue);
        Graphics.SetIndexBuffer(draw.Mesh.Indices,0,uint.MaxValue);
    }

    private void DrawTerrain(TerrainDraw draw, bool preserveAlpha, bool transparent) {
        BindTerrain(draw);
        BindLighting();
        BindEmission(0);
        var color = new Color4(1,1,1,transparent ? 0.65f : 1f);
        Graphics.SetUniform(colorUniform,&color,1);
        Graphics.SetState(SceneState(preserveAlpha,transparent),0);
        Graphics.Submit(SceneView,terrainProgram,0,255);
    }

    private void DrawTerrainShadows(ushort viewId, Matrix4x4 viewProjection) {
        using var timing = TerrainProfile.Measure("terrain_shadow_submit");
        foreach (var draw in shadowTerrain) {
            Vector3 min = draw.Transform.Translation;
            Vector3 max = min + new Vector3(draw.Transform.M11 * TerrainChunk.Size);
            if (!InFrustum(min,max,viewProjection)) continue;
            BindTerrain(draw);
            Graphics.SetState((ulong)(StateFlags.WriteRgb | StateFlags.WriteZ | StateFlags.DepthTestLess | StateFlags.CullCw),0);
            Graphics.Submit(viewId,shadowProgram,0,255);
        }
    }
}
