using System.Numerics;

namespace Recubin;

public sealed partial class SmoothTerrain {
    private const int MeshCacheLimit = 96;
    private readonly Dictionary<VoxelCoord, MeshEntry> geometry = new();
    private readonly LinkedList<VoxelCoord> meshLru = new();
    private readonly Dictionary<VoxelBounds, HashSet<VoxelCoord>> raycastSolidCandidates = new();

    private sealed class MeshEntry(LinkedListNode<VoxelCoord> node) {
        internal readonly LinkedListNode<VoxelCoord> Node = node;
        internal TerrainMesh? Solid, Far, Fluid;
        internal Vector3 Down;
    }

    internal event Action<VoxelCoord?, bool, bool>? GeometryChanged;
    internal event Action<VoxelCoord?>? CollisionGeometryChanged;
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
        using var timing = TerrainProfile.Measure(solid ? "solid_candidate_query" : "fluid_candidate_query");
        var candidates = new HashSet<VoxelCoord>();
        if (solid) {
            var generated = chunkGenerator?.EnumerateSolidMeshCandidates(keys);
            if (generated != null) candidates.UnionWith(generated.Where(keys.Contains));
            var search = new VoxelBounds(keys.Min,new(keys.Max.X+1,keys.Max.Y+1,keys.Max.Z+1));
            // Empty overrides can expose the solid faces of unedited neighbors.
            foreach (var key in Store.Find(search,generated == null ? 1 : 0,includeGenerated:generated == null)) {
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
                uint halo = Store.Read(key).GetFluidOccupancy().Halo;
                for (; halo != 0; halo &= halo - 1) {
                    int bit = BitOperations.TrailingZeroCount(halo);
                    var owner = new VoxelCoord(key.X + bit % 3 - 1, key.Y + bit / 3 % 3 - 1, key.Z + bit / 9 - 1);
                    if (keys.Contains(owner)) candidates.Add(owner);
                }
            }
        }
        return candidates;
    }

    internal HashSet<VoxelCoord> RaycastSolidCandidates(VoxelBounds keys) {
        if (chunkGenerator == null) return MeshCandidates(keys, solid: true, fluid: false);
        if (raycastSolidCandidates.TryGetValue(keys, out var result)) return result;
        result = MeshCandidates(keys, solid: true, fluid: false);
        if (raycastSolidCandidates.Count >= 1024) raycastSolidCandidates.Clear();
        raycastSolidCandidates.Add(keys, result);
        return result;
    }

    internal bool HasSolidMeshCandidate(VoxelCoord key) {
        for (int z = 0; z <= 1; z++) for (int y = 0; y <= 1; y++) for (int x = 0; x <= 1; x++) {
            if (!key.TryOffset(new(x,y,z),out var source)) continue;
            bool solid = Store.Read(source).GetFluidOccupancy().Solid;
            if (solid) return true;
        }
        return false;
    }

    internal bool HasFluidMeshCandidate(VoxelCoord key, bool liquidHalo) {
        if (!liquidHalo) return Store.Read(key).GetFluidOccupancy().WetCells != 0;
        for (int z = -1; z <= 1; z++) for (int y = -1; y <= 1; y++) for (int x = -1; x <= 1; x++) {
            if (!key.TryOffset(new(x,y,z),out var source)) continue;
            int bit = -x + 1 + (-y + 1)*3 + (-z + 1)*9;
            if ((Store.Read(source).GetFluidOccupancy().Halo & (1u << bit)) != 0) return true;
        }
        return false;
    }

    internal TerrainMesh SolidMesh(VoxelCoord key, bool far = false, SolidMeshMetrics? metrics = null) {
        var entry = MeshAt(key);
        entry.Solid ??= TerrainMesher.Solid(TerrainMeshSource.Live(this),key,metrics);
        return far ? entry.Far ??= TerrainMesher.Simplify(entry.Solid, 2f) : entry.Solid;
    }

    internal TerrainMesh FluidMesh(VoxelCoord key, Vector3 down) {
        var entry = MeshAt(key);
        if (entry.Fluid == null || entry.Down != down) {
            entry.Fluid = TerrainMesher.Fluid(TerrainMeshSource.Live(this),key,down);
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

    private static uint SolidMeshDependents(int index) {
        var local = TerrainChunk.CellAt(default,index);
        uint affected = 1u << 13;
        // The solid mesher samples -1 through Size + 1 on each axis for shared normals.
        affected |= NeighborsOnAxis(local.X,affected,1);
        affected |= NeighborsOnAxis(local.Y,affected,3);
        affected |= NeighborsOnAxis(local.Z,affected,9);
        return affected;

        static uint NeighborsOnAxis(int coordinate, uint current, int stride) =>
            coordinate <= 1 ? current >> stride :
            coordinate == TerrainChunk.Size - 1 ? current << stride : 0;
    }

    private void InvalidateMeshes(VoxelCoord key, uint solidAffected, uint collisionAffected, bool fluid) {
        if (solidAffected != 0) raycastSolidCandidates.Clear();
        // Liquid surface samples may depend on neighboring chunks even when their own cells are dry.
        uint affected = fluid ? (1u << 27) - 1 : solidAffected;
        for (; affected != 0; affected &= affected - 1) {
            int bit = BitOperations.TrailingZeroCount(affected);
            uint mask = 1u << bit;
            var owner = new VoxelCoord(key.X+bit%3-1,key.Y+bit/3%3-1,key.Z+bit/9-1);
            bool solid = (solidAffected & mask) != 0;
            if (geometry.TryGetValue(owner,out var entry)) {
                if (solid) entry.Far = entry.Solid = null;
                if (fluid) entry.Fluid = null;
            }
            GeometryChanged?.Invoke(owner,solid,fluid);
            if ((collisionAffected & mask) != 0) CollisionGeometryChanged?.Invoke(owner);
        }
    }

    private void ResetGeometry() {
        raycastSolidCandidates.Clear();
        geometry.Clear();
        meshLru.Clear();
        GeometryChanged?.Invoke(null,true,true);
        CollisionGeometryChanged?.Invoke(null);
    }
}
