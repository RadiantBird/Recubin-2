using System.Numerics;

namespace Recubin;

internal static partial class TerrainMesher {
    private static readonly Vector3[] LiquidCorners = Enumerable.Range(0,8)
        .Select(i => Corner(i).Vector - new Vector3(0.5f)).ToArray();
    // Counterclockwise when viewed from outside.
    private static readonly int[] CubeEdgeBits = [1,2,4];
    private static readonly int[][] LiquidFaces = [[1,3,7,5],[0,4,6,2],[2,6,7,3],[0,1,5,4],[4,5,7,6],[0,2,3,1]];

    internal static TerrainMesh Fluid(SmoothTerrain terrain, VoxelCoord key, Vector3 down) {
        using var timing = TerrainProfile.Measure("fluid_mesh");
        var center = terrain.FluidCenterInCells;
        if (center == null && down == Vector3.Zero) return CellFluid(terrain, key, down, onlyIsolated: false);
        var smooth = SmoothFluid(terrain, key, down, center);
        var isolated = CellFluid(terrain, key, down, onlyIsolated: true);
        if (smooth.Indices.Length == 0) return isolated;
        if (isolated.Indices.Length == 0) return smooth;
        return new([..smooth.Vertices, ..isolated.Vertices],
            [..smooth.Indices, ..isolated.Indices.Select(i => i + smooth.Vertices.Length)]);
    }

    private static Vector3 FluidTint(FluidType type) =>
        type == FluidType.Water ? new(0.18f, 0.56f, 0.92f) : new(0.62f, 0.69f, 0.72f);

    private static TerrainMesh CellFluid(SmoothTerrain terrain, VoxelCoord key, Vector3 down, bool onlyIsolated) {
        const int maxWorkers = 4, cellsPerWorker = 256;
        var chunk = terrain.ReadChunk(key);
        int count = chunk.GetFluidOccupancy().WetCells;
        if (count == 0) return TerrainMesh.Empty;

        var wet = new int[count];
        int next = 0;
        int borderFaces = 0;
        int last = TerrainChunk.Size - 1;
        for (int index = 0; index < chunk.Cells.Length; index++) {
            if (chunk.Cells[index].Amount == 0) continue;
            wet[next++] = index;
            var local = TerrainChunk.CellAt(default,index);
            if (local.X == last) borderFaces |= 1 << 0;
            if (local.X == 0) borderFaces |= 1 << 1;
            if (local.Y == last) borderFaces |= 1 << 2;
            if (local.Y == 0) borderFaces |= 1 << 3;
            if (local.Z == last) borderFaces |= 1 << 4;
            if (local.Z == 0) borderFaces |= 1 << 5;
        }

        // Prefetch on the game thread. Workers only read cell arrays and finish before the next edit.
        var border = new TerrainCell[]?[SmoothTerrain.Neighbors.Length];
        var start = TerrainChunk.Start(key);
        for (int side = 0; side < border.Length; side++) {
            if ((borderFaces & (1 << side)) == 0) continue;
            var direction = SmoothTerrain.Neighbors[side];
            VoxelCoord edge = new(start.X + (direction.X > 0 ? last : 0),
                start.Y + (direction.Y > 0 ? last : 0), start.Z + (direction.Z > 0 ? last : 0));
            if (edge.TryOffset(direction,out var neighbor)) border[side] = terrain.ReadChunk(TerrainChunk.Key(neighbor)).Cells;
        }

        if (onlyIsolated) {
            wet = wet.Where(index => {
                var coordinate = TerrainChunk.CellAt(start,index);
                var cell = chunk.Cells[index];
                for (int side = 0; side < SmoothTerrain.Neighbors.Length; side++) {
                    if (!coordinate.TryOffset(SmoothTerrain.Neighbors[side], out var neighbor)) continue;
                    var cells = TerrainChunk.Key(neighbor) == key ? chunk.Cells : border[side]!;
                    var adjacent = cells[TerrainChunk.Index(neighbor)];
                    if (adjacent.Amount != 0 && adjacent.Fluid == cell.Fluid) return false;
                }
                return true;
            }).ToArray();
            count = wet.Length;
            if (count == 0) return TerrainMesh.Empty;
        }
        var gravityCenter = terrain.FluidCenterInCells;
        int workers = Math.Min(Math.Min(maxWorkers,Environment.ProcessorCount),count / cellsPerWorker);
        if (workers < 2 || (down == Vector3.Zero && gravityCenter == null))
            return BuildFluidMesh(key,down,gravityCenter,chunk.Cells,border,wet);

        var parts = new TerrainMesh[workers];
        Parallel.For(0,workers,worker => {
            int from = count * worker / workers;
            int to = count * (worker + 1) / workers;
            parts[worker] = BuildFluidMesh(key,down,gravityCenter,chunk.Cells,border,wet.AsSpan(from,to-from));
        });

        // Preserve the original cell order for transparent surfaces.
        var vertices = new TerrainVertex[parts.Sum(part => part.Vertices.Length)];
        var indices = new int[parts.Sum(part => part.Indices.Length)];
        int vertexOffset = 0, indexOffset = 0;
        foreach (var part in parts) {
            part.Vertices.CopyTo(vertices,vertexOffset);
            foreach (int index in part.Indices) indices[indexOffset++] = vertexOffset + index;
            vertexOffset += part.Vertices.Length;
        }
        return indices.Length == 0 ? TerrainMesh.Empty : new(vertices,indices);
    }

    private static TerrainMesh BuildFluidMesh(VoxelCoord key, Vector3 down, FluidGravityPoint? gravityCenter, TerrainCell[] cells,
        TerrainCell[]?[] border, ReadOnlySpan<int> wet) {
        var vertices = new List<TerrainVertex>();
        var indices = new List<int>();
        VoxelCoord start = TerrainChunk.Start(key);
        var planes = new Dictionary<ushort,float>();
        var polygon = new List<Vector3>(8);
        var scratch = new List<Vector3>(8);
        var cap = new List<Vector3>(6);

        foreach (int index in wet) {
            TerrainCell cell = cells[index];
            VoxelCoord coordinate = TerrainChunk.CellAt(start,index);
            Vector3 up = UpAt(coordinate);
            bool floating = up == Vector3.Zero;
            Vector3 offset = new(coordinate.X-start.X,coordinate.Y-start.Y,coordinate.Z-start.Z);
            float size = floating ? MathF.Cbrt(cell.Amount/(float)ushort.MaxValue) : 1;
            float level = floating ? 0 : Height(up,cell.Amount);
            Vector3 tint = FluidTint(cell.Fluid);

            for (int side=0;side<LiquidFaces.Length;side++) {
                Vector3 normal = SmoothTerrain.Neighbors[side].Vector;
                polygon.Clear();
                foreach (int corner in LiquidFaces[side]) polygon.Add(LiquidCorners[corner]*size);
                if (!floating && cell.Amount != ushort.MaxValue) Clip(polygon,scratch,up,level);
                if (polygon.Count < 3) continue;
                if (coordinate.TryOffset(SmoothTerrain.Neighbors[side],out var neighbor)) {
                    var neighborCells = TerrainChunk.Key(neighbor) == key ? cells : border[side]!;
                    TerrainCell other = neighborCells[TerrainChunk.Index(neighbor)];
                    if (other.Density > 0 && size == 1) continue;
                    if (size == 1 && cell.Fluid == other.Fluid && other.Amount != 0) {
                        if (other.Amount == ushort.MaxValue) continue;
                        Vector3 otherUp = UpAt(neighbor);
                        if (otherUp != Vector3.Zero) Clip(polygon,scratch,-otherUp,
                            -(Height(otherUp,other.Amount)+Vector3.Dot(otherUp,normal)));
                    }
                }
                Append(polygon,normal,offset,tint);
            }

            if (floating || cell.Amount == ushort.MaxValue) continue;
            cap.Clear();
            for (int i=0;i<8;i++) {
                foreach (int bit in CubeEdgeBits) {
                    if ((i & bit) != 0) continue;
                    Vector3 a = LiquidCorners[i], b = LiquidCorners[i|bit];
                    float da = Vector3.Dot(up,a)-level, db = Vector3.Dot(up,b)-level;
                    if (MathF.Abs(da) < 1e-6f) AddCap(a);
                    if (MathF.Abs(db) < 1e-6f) AddCap(b);
                    if (da*db < 0) AddCap(Vector3.Lerp(a,b,da/(da-db)));
                }
            }
            if (cap.Count < 3) continue;
            Vector3 center = Vector3.Zero;
            foreach (var point in cap) center += point;
            center /= cap.Count;
            Vector3 tangent = Vector3.Normalize(Vector3.Cross(MathF.Abs(up.X) < 0.75f ? Vector3.UnitX : Vector3.UnitY,up));
            Vector3 bitangent = Vector3.Cross(up,tangent);
            cap.Sort((a,b) => Angle(a).CompareTo(Angle(b)));
            Append(cap,up,offset,tint);

            float Angle(Vector3 point) {
                Vector3 v = point-center;
                return MathF.Atan2(Vector3.Dot(v,bitangent),Vector3.Dot(v,tangent));
            }
        }
        return indices.Count == 0 ? TerrainMesh.Empty : new(vertices.ToArray(),indices.ToArray());

        void AddCap(Vector3 point) {
            foreach (var existing in cap) if (Vector3.DistanceSquared(existing,point) < 1e-10f) return;
            cap.Add(point);
        }

        Vector3 UpAt(VoxelCoord cell) => gravityCenter is { } point ? -point.Direction(cell) : -down;

        float Height(Vector3 up, ushort amount) {
            if (gravityCenter.HasValue) return LiquidHeight(up,amount/(double)ushort.MaxValue);
            if (planes.TryGetValue(amount,out float existing)) return existing;
            float result = LiquidHeight(up,amount/(double)ushort.MaxValue);
            planes.Add(amount,result);
            return result;
        }

        void Append(List<Vector3> face, Vector3 normal, Vector3 offset, Vector3 tint) {
            if (face.Count < 3) return;
            int startVertex = vertices.Count;
            foreach (Vector3 p in face) vertices.Add(new(offset+p,normal,tint));
            for (int i=1;i+1<face.Count;i++) {
                Vector3 cross = Vector3.Cross(face[i]-face[0],face[i+1]-face[0]);
                if (cross.LengthSquared() < 1e-12f) continue;
                indices.Add(startVertex);
                indices.Add(startVertex+i);
                indices.Add(startVertex+i+1);
            }
        }
    }

    private static void Clip(List<Vector3> polygon, List<Vector3> scratch, Vector3 normal, float level) {
        if (polygon.Count == 0) return;
        scratch.Clear();
        Vector3 previous = polygon[^1];
        float prevDistance = Vector3.Dot(previous,normal)-level;
        foreach (Vector3 point in polygon) {
            float distance = Vector3.Dot(point,normal)-level;
            if ((prevDistance < 0) != (distance < 0)) scratch.Add(Vector3.Lerp(previous,point,prevDistance/(prevDistance-distance)));
            if (distance <= 0) scratch.Add(point);
            previous = point;
            prevDistance = distance;
        }
        polygon.Clear();
        polygon.AddRange(scratch);
    }

    // For a uniformly sampled unit cube, the projected coordinate is the sum
    // of up to three independent uniforms. Invert its CDF to preserve volume.
    internal static float LiquidHeight(Vector3 up, double fill) {
        Span<double> weights = stackalloc double[3];
        int n = 0;
        for (int axis=0;axis<3;axis++) {
            float weight = MathF.Abs(up[axis]);
            if (weight > 0.00001f) weights[n++] = weight;
        }
        double width = 0, divisor = n == 3 ? 6 : n == 2 ? 2 : 1;
        for (int i=0;i<n;i++) { width += weights[i]; divisor *= weights[i]; }
        double min = 0, max = width;
        if (fill >= 1) return (float)(width/2);
        for (int iteration=0;iteration<25;iteration++) {
            double t = (min+max)/2;
            double volume = 0;
            for (int mask=0;mask<(1<<n);mask++) {
                double x = t;
                int sign = 1;
                for (int i=0;i<n;i++) {
                    if ((mask & (1<<i)) == 0) continue;
                    x -= weights[i];
                    sign = -sign;
                }
                if (x > 0) volume += sign*Math.Pow(x,n);
            }
            if (volume/divisor < fill) min = t;
            else max = t;
        }
        return (float)((min+max-width)/2);
    }
}
