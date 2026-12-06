using System.Numerics;

namespace Recubin;

public sealed partial class SmoothTerrain {
    private const int MeshCacheLimit = 96;
    private readonly Dictionary<VoxelCoord, MeshEntry> geometry = new();
    private readonly LinkedList<VoxelCoord> meshLru = new();

    private sealed class MeshEntry(LinkedListNode<VoxelCoord> node) {
        internal readonly LinkedListNode<VoxelCoord> Node = node;
        internal TerrainMesh? Solid, Far, Fluid;
        internal Vector3 Down;
    }

    internal event Action<VoxelCoord?, bool, bool>? GeometryChanged;
    internal TerrainChunk ReadChunk(VoxelCoord key) => Store.Read(key);
    internal Vector3 ChunkOrigin(VoxelCoord key) => Origin + TerrainChunk.Start(key).Vector * CellSize;

    internal VoxelBounds ChunkRange(Vector3 min, Vector3 max, double paddingInCells = 0) {
        float size = CellSize;
        VoxelCoord At(Vector3 position, double padding) => new(Axis(position.X, Origin.X, padding),
            Axis(position.Y, Origin.Y, padding), Axis(position.Z, Origin.Z, padding));
        int Axis(float position, float axisOrigin, double padding) =>
            (int)Math.Clamp(Math.Floor(((double)position - axisOrigin) / size + padding), int.MinValue, int.MaxValue);
        return new VoxelBounds(At(min, -paddingInCells), At(max, paddingInCells)).ChunkBounds;
    }

    internal HashSet<VoxelCoord> MeshCandidates(VoxelBounds keys, bool solid, bool fluid, bool liquidHalo = false) {
        var candidates = new HashSet<VoxelCoord>();
        if (solid) {
            var search = new VoxelBounds(keys.Min,new(keys.Max.X+1,keys.Max.Y+1,keys.Max.Z+1));
            foreach (var key in Store.Find(search,1)) {
                for (int z = -1; z <= 0; z++) for (int y = -1; y <= 0; y++) for (int x = -1; x <= 0; x++) {
                    var owner = new VoxelCoord(key.X+x,key.Y+y,key.Z+z);
                    if (keys.Contains(owner)) candidates.Add(owner);
                }
            }
        }
        if (fluid && !liquidHalo) candidates.UnionWith(Store.Find(keys, 2));
        if (fluid && liquidHalo) {
            var search = new VoxelBounds(new(keys.Min.X - 1, keys.Min.Y - 1, keys.Min.Z - 1),
                new(keys.Max.X + 1, keys.Max.Y + 1, keys.Max.Z + 1));
            foreach (var key in Store.Find(search,2)) {
                var halo = Store.Read(key).GetFluidOccupancy().Halo;
                int minX = halo.HasFlag(TerrainChunk.WetFaces.Left) ? -1 : 0;
                int maxX = halo.HasFlag(TerrainChunk.WetFaces.Right) ? 1 : 0;
                int minY = halo.HasFlag(TerrainChunk.WetFaces.Bottom) ? -1 : 0;
                int maxY = halo.HasFlag(TerrainChunk.WetFaces.Top) ? 1 : 0;
                int minZ = halo.HasFlag(TerrainChunk.WetFaces.Back) ? -1 : 0;
                int maxZ = halo.HasFlag(TerrainChunk.WetFaces.Front) ? 1 : 0;
                for (int z = minZ; z <= maxZ; z++) for (int y = minY; y <= maxY; y++) for (int x = minX; x <= maxX; x++) {
                    var owner = new VoxelCoord(key.X + x, key.Y + y, key.Z + z);
                    if (keys.Contains(owner)) candidates.Add(owner);
                }
            }
        }
        return candidates;
    }

    internal TerrainMesh SolidMesh(VoxelCoord key, bool far = false) {
        var entry = MeshAt(key);
        entry.Solid ??= TerrainMesher.Solid(this,key);
        return far ? entry.Far ??= TerrainMesher.Simplify(entry.Solid, 2f) : entry.Solid;
    }

    internal TerrainMesh FluidMesh(VoxelCoord key, Vector3 down) {
        var entry = MeshAt(key);
        if (entry.Fluid == null || entry.Down != down) {
            entry.Fluid = TerrainMesher.Fluid(this,key,down);
            entry.Down = down;
        }
        return entry.Fluid;
    }

    private MeshEntry MeshAt(VoxelCoord key) {
        if (!geometry.TryGetValue(key,out var entry)) {
            geometry.Add(key,entry = new(meshLru.AddFirst(key)));
            if (geometry.Count > MeshCacheLimit) {
                geometry.Remove(meshLru.Last!.Value);
                meshLru.RemoveLast();
            }
        } else {
            meshLru.Remove(entry.Node);
            meshLru.AddFirst(entry.Node);
        }
        return entry;
    }

    private void InvalidateMeshes(VoxelCoord key, bool solid, bool fluid) {
        if (!solid && !fluid) return;
        // The mesher's sample halo can reference up to one neighboring chunk on any axis.
        for (int z=-1;z<=1;z++) for (int y=-1;y<=1;y++) for (int x=-1;x<=1;x++) {
            var affected = new VoxelCoord(key.X+x,key.Y+y,key.Z+z);
            if (geometry.TryGetValue(affected,out var entry)) {
                if (solid) entry.Far = entry.Solid = null;
                if (fluid) entry.Fluid = null;
            }
            GeometryChanged?.Invoke(affected,solid,fluid);
        }
    }

    private void ResetGeometry() {
        geometry.Clear();
        meshLru.Clear();
        GeometryChanged?.Invoke(null,true,true);
    }
}
