using Bgfx.Net;
using Graphics = Bgfx.Net.Bgfx;
using System.Numerics;

namespace Recubin;

internal unsafe partial class RenderEngine {
    private const int TerrainUploadBudget = 6;
    private const int TerrainGpuLimit = 384;
    private const int LiquidUploadsPerFrame = 2;
    private const int LiquidMeshChecksPerFrame = 8;
    private static readonly TimeSpan LiquidRefreshInterval = TimeSpan.FromMilliseconds(150);
    private readonly List<SmoothTerrain> terrains = new();
    private readonly Dictionary<SmoothTerrain,TerrainView> terrainViews = new();
    private readonly List<TerrainDraw> opaqueTerrain = new();
    private readonly List<TerrainDraw> visibleLiquids = new();
    private readonly List<TerrainDraw> shadowTerrain = new();
    private ProgramHandle terrainProgram = new(ushort.MaxValue);
    private VertexLayout terrainLayout;
    private int terrainRotation;
    internal bool TerrainUploadPending { get; private set; }
    internal int LiquidMeshRefreshCount { get; private set; }
    internal TimeProvider TerrainClock { get; init; } = TimeProvider.System;

    private readonly record struct TerrainDraw(GpuTerrainMesh Mesh, Matrix4x4 Transform, float DistanceSquared);
    private readonly record struct GpuTerrainMesh(VertexBufferHandle Vertices, IndexBufferHandle Indices) {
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
        internal string? Error;
        internal required Action<VoxelCoord?,bool,bool> Changed;
    }

    private sealed class RenderChunk {
        internal GpuTerrainMesh? Solid, Liquid;
        internal bool SolidReady, FluidReady, FluidDirty, Far;
        internal long? SolidDirtySince;
        internal long LastFluidUpload;
        internal Vector3 Down;
    }

    private void InitializeTerrain(string backend) {
        terrainProgram = Graphics.CreateProgram(LoadShader(backend,"vs_terrain.bin"),LoadShader(backend,"fs_cube.bin"),true);
        if (!terrainProgram.Valid) throw new InvalidOperationException("Could not create the terrain shader program.");
        var layout = default(VertexLayout);
        Graphics.VertexLayoutBegin(&layout,rendererType);
        Graphics.VertexLayoutAdd(&layout,Attrib.Position,3,AttribType.Float,false,false);
        Graphics.VertexLayoutAdd(&layout,Attrib.Normal,3,AttribType.Float,false,false);
        Graphics.VertexLayoutAdd(&layout,Attrib.Color0,3,AttribType.Float,false,false);
        Graphics.VertexLayoutEnd(&layout);
        terrainLayout = layout;
    }

    private void FreeTerrain() {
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
        var view = new TerrainView { Changed = (chunk,solid,fluid) => TerrainChanged(terrain,chunk,solid,fluid) };
        terrainViews.Add(terrain,view);
        terrain.GeometryChanged += view.Changed;
        return view;
    }

    private void TerrainChanged(SmoothTerrain terrain, VoxelCoord? key, bool solid, bool fluid) {
        var view = terrainViews[terrain];
        view.SolidIndexDirty |= solid;
        view.FluidIndexDirty |= fluid;
        view.Error = null;
        if (key is { } coordinate) {
            if (view.Buffers.TryGetValue(coordinate,out var buffer)) {
                // Keep the meshes drawable until their replacements can be submitted.
                if (solid) buffer.SolidDirtySince ??= TerrainClock.GetTimestamp();
                buffer.FluidDirty |= fluid;
            }
        } else {
            foreach (var buffer in view.Buffers.Values) Release(buffer,true,true);
            view.Buffers.Clear();
        }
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
        TerrainUploadPending = false;
        opaqueTerrain.Clear();
        visibleLiquids.Clear();
        shadowTerrain.Clear();
        foreach (var terrain in terrainViews.Keys.Where(t => !terrains.Contains(t) || t.FilePath.Length == 0).ToArray()) RemoveTerrainView(terrain);
        Matrix4x4 viewProjection = Camera.View * Camera.Projection;
        Vector3 eye = Camera.WorldPosition;
        int liquidBudget = LiquidUploadsPerFrame;
        long now = TerrainClock.GetTimestamp();
        if (terrains.Count == 0) return;
        int first = terrainRotation % terrains.Count;
        terrainRotation = (first + 1) % terrains.Count;
        for (int index = 0; index < terrains.Count; index++) {
            var terrain = terrains[(first + index) % terrains.Count];
            if (terrain.FilePath.Length == 0) continue;
            var view = GetTerrainView(terrain);
            if (view.Error != null) continue;
            try {
                PrepareTerrain(terrain,view,eye,viewProjection,ref liquidBudget,now);
            } catch (Exception error) when (error is IOException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException) {
                view.Error = error.Message;
                Console.Error.WriteLine($"Terrain '{terrain.Name}' ({terrain.FilePath}): {error.Message}");
            }
        }
    }

    private void PrepareTerrain(SmoothTerrain terrain, TerrainView view, Vector3 eye, Matrix4x4 viewProjection,
        ref int liquidBudget, long now) {
        Vector3 radius = new(100);
        VoxelBounds range = terrain.ChunkRange(eye-radius,eye+radius);
        bool rangeChanged = view.Range != range;
        if (view.SolidIndexDirty || rangeChanged) {
            view.SolidKeys = terrain.MeshCandidates(range,solid:true,fluid:false);
            view.SolidIndexDirty = false;
        }
        Vector3 down = terrain.FluidDown(workspace);
        bool liquidHalo = terrain.FluidGravityCenter.HasValue || down != Vector3.Zero;
        if (view.FluidIndexDirty || rangeChanged || view.LiquidHalo != liquidHalo) {
            view.FluidKeys = terrain.MeshCandidates(range,solid:false,fluid:true,liquidHalo:liquidHalo);
            view.LiquidHalo = liquidHalo;
            view.FluidIndexDirty = false;
        }
        view.Range = range;

        float scale = terrain.CellSize;
        float width = scale*TerrainChunk.Size;
        var selected = view.SolidKeys.Union(view.FluidKeys)
            .Select(key => {
                Vector3 position = terrain.ChunkOrigin(key);
                return (Key:key, Position:position, Visible:InFrustum(position-new Vector3(scale*0.5f),
                    position+new Vector3(width),viewProjection),
                    Distance:Vector3.DistanceSquared(eye,position+new Vector3(width*0.5f)));
            })
            .OrderByDescending(candidate => candidate.Visible)
            .ThenBy(candidate => candidate.Distance)
            .Take(TerrainGpuLimit).ToArray();
        var retained = selected.Select(candidate => candidate.Key).ToHashSet();
        foreach (var key in view.Buffers.Keys.Where(key => !retained.Contains(key)).ToArray()) {
            Release(view.Buffers[key],true,true);
            view.Buffers.Remove(key);
        }

        // Give new chunks and the longest-waiting visible meshes the first slots.
        var liquidRequests = selected.Where(candidate => candidate.Visible && view.FluidKeys.Contains(candidate.Key))
            .Select(candidate => (candidate.Key, Buffer: view.Buffers.GetValueOrDefault(candidate.Key)))
            .Where(item => item.Buffer is not { FluidReady: true } || (
                (item.Buffer.FluidDirty || item.Buffer.Down != down) &&
                TerrainClock.GetElapsedTime(item.Buffer.LastFluidUpload,now) >= LiquidRefreshInterval))
            .OrderBy(item => item.Buffer is { FluidReady: true } buffer ? buffer.LastFluidUpload : long.MinValue)
            .Take(LiquidMeshChecksPerFrame);
        var liquidUploads = new Dictionary<VoxelCoord,TerrainMesh>();
        foreach (var (key, existing) in liquidRequests) {
            if (liquidBudget == 0) break;
            bool slotsFilled = liquidUploads.Count == liquidBudget;
            if (slotsFilled && terrain.ReadChunk(key).GetFluidOccupancy().WetCells != 0) continue;
            TerrainMesh mesh = terrain.FluidMesh(key,down);
            if (mesh.Indices.Length != 0) {
                if (!slotsFilled) liquidUploads.Add(key,mesh);
                continue;
            }

            // Halo candidates can be empty. Resolving them doesn't use a GPU upload slot.
            var buffer = existing;
            if (buffer == null) view.Buffers.Add(key,buffer = new());
            Release(buffer,solid:false,fluid:true);
            buffer.FluidReady = true;
            buffer.FluidDirty = false;
            buffer.Down = down;
            buffer.LastFluidUpload = now;
        }
        int budget = TerrainUploadBudget;
        foreach (var candidate in selected
            .OrderByDescending(candidate => candidate.Visible)
            .ThenBy(candidate => view.Buffers.GetValueOrDefault(candidate.Key)?.SolidDirtySince ?? long.MinValue)) {
            var key = candidate.Key;
            bool hasSolid = view.SolidKeys.Contains(key);
            if (!view.Buffers.TryGetValue(key,out var buffer)) {
                if (budget == 0) {
                    TerrainUploadPending |= candidate.Visible;
                    continue;
                }
                if (!candidate.Visible && !hasSolid) continue;
                view.Buffers.Add(key,buffer = new());
            }
            Matrix4x4 transform = Matrix4x4.CreateScale(scale)*Matrix4x4.CreateTranslation(candidate.Position);
            bool far = candidate.Distance > 40f*40f;
            if (!hasSolid) {
                if (buffer.SolidReady) Release(buffer,solid:true,fluid:false);
            } else if (!buffer.SolidReady || buffer.SolidDirtySince.HasValue || buffer.Far != far) {
                if (budget == 0) {
                    TerrainUploadPending |= candidate.Visible;
                } else {
                    budget--;
                    // Solid generation and upload use the latest cells in this draw, without queued mesh snapshots.
                    if (TryUploadTerrain(terrain.SolidMesh(key,far),out var replacement)) {
                        var previous = buffer.Solid;
                        buffer.Solid = replacement;
                        buffer.SolidReady = true;
                        buffer.SolidDirtySince = null;
                        buffer.Far = far;
                        previous?.Release();
                    } else {
                        TerrainUploadPending |= candidate.Visible;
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

            bool fluidPending = !buffer.FluidReady || buffer.FluidDirty || buffer.Down != down;
            if (fluidPending) {
                if (budget > 0 && liquidUploads.TryGetValue(key,out var mesh)) {
                    liquidBudget--;
                    budget--;
                    if (TryUploadTerrain(mesh,out var replacement)) {
                        var previous = buffer.Liquid;
                        buffer.Liquid = replacement;
                        buffer.FluidReady = true;
                        buffer.FluidDirty = false;
                        buffer.Down = down;
                        buffer.LastFluidUpload = now;
                        LiquidMeshRefreshCount++;
                    } else {
                        TerrainUploadPending = true;
                    }
                } else {
                    TerrainUploadPending = true;
                }
            }
            if (buffer.Liquid is { } liquid) visibleLiquids.Add(new(liquid,transform,candidate.Distance));
        }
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
            replacement = new(vertex,index);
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
        var color = new Color4(1,1,1,transparent ? 0.65f : 1f);
        Graphics.SetUniform(colorUniform,&color,1);
        Graphics.SetState(SceneState(preserveAlpha,transparent),0);
        Graphics.Submit(SceneView,terrainProgram,0,255);
    }

    private void DrawTerrainShadows(ushort viewId, Matrix4x4 viewProjection) {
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
