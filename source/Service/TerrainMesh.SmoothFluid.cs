using System.Buffers;
using System.Numerics;

namespace Recubin;

internal static partial class TerrainMesher {
    private static TerrainMesh SmoothFluid(TerrainMeshSource source, VoxelCoord key, Vector3 down, FluidGravityPoint? center) {
        using var samples = new FluidSamples(source, key, down, center);
        var regions = samples.SurfaceCells();
        if (regions.Count == 0) return TerrainMesh.Empty;

        var vertices = new List<TerrainVertex>();
        var triangles = new List<int>();
        var state = new SamplePoint[8];
        Span<int> positive = stackalloc int[4], negative = stackalloc int[4];
        foreach (var (type, region) in regions) {
            samples.BeginType();
            var edges = new Dictionary<(int, int), SurfacePoint>();
            Vector3 tint = FluidTint(type);
            foreach (var cell in region.Cells) {
                for (int z = 0; z < 2; z++) for (int y = 0; y < 2; y++) for (int x = 0; x < 2; x++) {
                    var anchor = new VoxelCoord(2 * cell.X + x - 1, 2 * cell.Y + y - 1, 2 * cell.Z + z - 1);
                    int mask = 0;
                    for (int i = 0; i < 8; i++) {
                        var point = Add(anchor, Corner(i));
                        float value = samples.Field(point, type);
                        state[i] = new(FluidSamples.GridIndex(point), point, value, 0);
                        if (value > 0) mask |= 1 << i;
                    }
                    if (mask is 0 or 255) continue;
                    int solid = 0;
                    for (int i = 0; i < 8; i++) {
                        var sample = state[i];
                        float density = samples.Density(sample.Grid);
                        if (density > 0) solid++;
                        state[i] = sample with { Density = density };
                    }
                    if (solid == 8) continue;
                    if (solid == 0 && center == null && IsInterior(anchor) && EmitFlatFace(mask)) continue;

                    foreach (int[] tetra in Tetrahedra) {
                        int inside = 0, outside = 0;
                        foreach (int corner in tetra) {
                            if (state[corner].Value > 0) positive[inside++] = corner;
                            else negative[outside++] = corner;
                        }
                        if (inside == 0 || outside == 0) continue;
                        Vector3 outward = state[negative[0]].Grid.Vector - state[positive[0]].Grid.Vector;
                        if (inside == 1) {
                            Emit(Edge(positive[0], negative[0]), Edge(positive[0], negative[1]), Edge(positive[0], negative[2]), outward);
                        } else if (outside == 1) {
                            Emit(Edge(positive[0], negative[0]), Edge(positive[1], negative[0]), Edge(positive[2], negative[0]), outward);
                        } else {
                            var a = Edge(positive[0], negative[0]);
                            var b = Edge(positive[0], negative[1]);
                            var c = Edge(positive[1], negative[0]);
                            var d = Edge(positive[1], negative[1]);
                            Emit(a, b, c, outward);
                            Emit(b, d, c, outward);
                        }
                    }
                }
            }

            bool EmitFlatFace(int mask) {
                int face = mask switch { 0xaa => 0, 0x55 => 1, 0xcc => 2, 0x33 => 3, 0xf0 => 4, 0x0f => 5, _ => -1 };
                if (face < 0) return false;
                int[] corners = LiquidFaces[face];
                int axis = CubeEdgeBits[face / 2];
                float water = state[corners[0]].Value;
                float air = state[corners[0] ^ axis].Value;
                foreach (int corner in corners) {
                    if (state[corner].Value != water || state[corner ^ axis].Value != air) return false;
                }
                // Equal values on each face make the tetrahedra coplanar and allow one quad.
                var a = Edge(corners[0], corners[0] ^ axis);
                var b = Edge(corners[1], corners[1] ^ axis);
                var c = Edge(corners[2], corners[2] ^ axis);
                var d = Edge(corners[3], corners[3] ^ axis);
                Vector3 outward = -SmoothTerrain.Neighbors[face].Vector;
                AddTriangle(a.Index, b.Index, c.Index, outward);
                AddTriangle(a.Index, c.Index, d.Index, outward);
                return true;
            }

            SurfacePoint Edge(int from, int to) {
                var a = state[from];
                var b = state[to];
                // A zero sample belongs to the same vertex whichever edge reaches it.
                var key = b.Value == 0 ? (b.Id, b.Id) : a.Id < b.Id ? (a.Id, b.Id) : (b.Id, a.Id);
                if (edges.TryGetValue(key, out var point)) return point;
                float t = a.Value / (a.Value - b.Value);
                Vector3 position = 0.5f * Vector3.Lerp(a.Grid.Vector, b.Grid.Vector, t);
                Vector3 normal = Vector3.Lerp(samples.Outward(a.Grid, type), samples.Outward(b.Grid, type), t);
                if (normal.LengthSquared() < 1e-12f) normal = b.Grid.Vector - a.Grid.Vector;
                point = new(position, Vector3.Normalize(normal), float.Lerp(a.Density, b.Density, t), vertices.Count);
                vertices.Add(new(position, point.Normal, tint));
                edges.Add(key, point);
                return point;
            }

            void Emit(SurfacePoint a, SurfacePoint b, SurfacePoint c, Vector3 outward) {
                if (a.Density <= 0 && b.Density <= 0 && c.Density <= 0) {
                    AddTriangle(a.Index, b.Index, c.Index, outward);
                    return;
                }
                if (a.Density > 0 && b.Density > 0 && c.Density > 0) return;
                Span<SurfacePoint> polygon = stackalloc SurfacePoint[4];
                int count = 0;
                ClipEdge(c, a, polygon, ref count);
                ClipEdge(a, b, polygon, ref count);
                ClipEdge(b, c, polygon, ref count);
                for (int i = 1; i + 1 < count; i++) {
                    AddTriangle(polygon[0].Index, polygon[i].Index, polygon[i + 1].Index, outward);
                }

                void ClipEdge(SurfacePoint previous, SurfacePoint next, Span<SurfacePoint> polygon, ref int count) {
                    if ((previous.Density > 0) != (next.Density > 0)) {
                        float t = previous.Density / (previous.Density - next.Density);
                        Vector3 position = Vector3.Lerp(previous.Position, next.Position, t);
                        Vector3 normal = Vector3.Lerp(previous.Normal, next.Normal, t);
                        normal = normal.LengthSquared() < 1e-12f ? next.Normal : Vector3.Normalize(normal);
                        polygon[count++] = new(position, normal, 0, vertices.Count);
                        vertices.Add(new(position, normal, tint));
                    }
                    if (next.Density <= 0) polygon[count++] = next;
                }
            }
        }
        return triangles.Count == 0 ? TerrainMesh.Empty : new(vertices.ToArray(), triangles.ToArray());

        void AddTriangle(int a, int b, int c, Vector3 outward) {
            Vector3 cross = Vector3.Cross(vertices[b].Position - vertices[a].Position, vertices[c].Position - vertices[a].Position);
            if (cross.LengthSquared() < 1e-14f) return;
            triangles.Add(a);
            if (Vector3.Dot(cross, outward) >= 0) {
                triangles.Add(b);
                triangles.Add(c);
            } else {
                triangles.Add(c);
                triangles.Add(b);
            }
        }
    }

    private static bool IsInterior(VoxelCoord anchor) {
        int last = 2 * TerrainChunk.Size - 2;
        return anchor.X >= 0 && anchor.Y >= 0 && anchor.Z >= 0 &&
            anchor.X < last && anchor.Y < last && anchor.Z < last;
    }

    private readonly record struct SamplePoint(int Id, VoxelCoord Grid, float Value, float Density);
    private readonly record struct SurfacePoint(Vector3 Position, Vector3 Normal, float Density, int Index);

    private sealed class SurfaceRegion {
        private readonly bool[] marked = new bool[TerrainChunk.CellCount];
        internal List<VoxelCoord> Cells { get; } = new();

        internal void Add(VoxelCoord cell) {
            int index = TerrainChunk.Index(cell);
            if (marked[index]) return;
            marked[index] = true;
            Cells.Add(cell);
        }
    }

    private sealed class FluidSamples(TerrainMeshSource source, VoxelCoord key, Vector3 down, FluidGravityPoint? center) : IDisposable {
        // Gradients add one half-cell to the generated grid on either side.
        private const int GridSize = 2 * TerrainChunk.Size + 3;
        private const int SampleSize = TerrainChunk.Size + 4;
        private readonly VoxelCoord start = TerrainChunk.Start(key);
        private readonly TerrainChunk?[] chunks = new TerrainChunk?[27];
        private readonly WetSample[] liquid = ArrayPool<WetSample>.Shared.Rent(SampleSize * SampleSize * SampleSize);
        private readonly bool[] liquidReady = RentCleared<bool>(SampleSize * SampleSize * SampleSize);
        private readonly float[] field = ArrayPool<float>.Shared.Rent(GridSize * GridSize * GridSize);
        private readonly float[] density = RentCleared<float>(GridSize * GridSize * GridSize);
        private readonly record struct WetSample(FluidType Type, ushort Amount, double Head);

        private static T[] RentCleared<T>(int count) {
            var array = ArrayPool<T>.Shared.Rent(count);
            Array.Clear(array, 0, count);
            return array;
        }

        public void Dispose() {
            ArrayPool<WetSample>.Shared.Return(liquid);
            ArrayPool<bool>.Shared.Return(liquidReady);
            ArrayPool<float>.Shared.Return(field);
            ArrayPool<float>.Shared.Return(density);
        }

        internal Dictionary<FluidType, SurfaceRegion> SurfaceCells() {
            int last = TerrainChunk.Size - 1;
            var result = new Dictionary<FluidType, SurfaceRegion>();
            foreach (var point in TerrainChunk.Keys(new(new(-1, -1, -1), new(last + 1, last + 1, last + 1)))) {
                var cell = Read(point);
                if (cell.Amount == 0 || (cell.Amount == ushort.MaxValue && AllNeighborsFull(point, cell.Fluid))) continue;
                if (WetAt(point).Type == FluidType.None) continue;
                if (!result.TryGetValue(cell.Fluid, out var region)) result[cell.Fluid] = region = new();
                for (int z = Math.Max(0, point.Z - 1); z <= Math.Min(last, point.Z + 1); z++)
                for (int y = Math.Max(0, point.Y - 1); y <= Math.Min(last, point.Y + 1); y++)
                for (int x = Math.Max(0, point.X - 1); x <= Math.Min(last, point.X + 1); x++) {
                    region.Add(new(x, y, z));
                }
            }
            return result;
        }

        private bool AllNeighborsFull(VoxelCoord point, FluidType type) {
            foreach (var offset in SmoothTerrain.Neighbors) {
                var next = Read(Add(point, offset));
                if (next.Fluid != type || next.Amount != ushort.MaxValue) return false;
            }
            return true;
        }

        internal void BeginType() {
            Array.Clear(field, 0, GridSize * GridSize * GridSize);
        }

        internal static int GridIndex(VoxelCoord point) =>
            (point.X + 2) + GridSize * ((point.Y + 2) + GridSize * (point.Z + 2));

        internal float Field(VoxelCoord point, FluidType type) {
            int index = GridIndex(point);
            float stored = field[index];
            if (stored != 0) return stored - 2;
            float value = Evaluate(point, type);
            return (field[index] = value + 2) - 2;
        }

        private float Evaluate(VoxelCoord point, FluidType type) {
            VoxelCoord lo = new(point.X >> 1, point.Y >> 1, point.Z >> 1);
            VoxelCoord hi = new((point.X + 1) >> 1, (point.Y + 1) >> 1, (point.Z + 1) >> 1);
            int count = (hi.X - lo.X + 1) * (hi.Y - lo.Y + 1) * (hi.Z - lo.Z + 1);
            int supporters = 0, partial = 0;
            bool otherLiquid = false;
            double head = 0, fullHead = double.NegativeInfinity;
            for (int z = lo.Z; z <= hi.Z; z++)
            for (int y = lo.Y; y <= hi.Y; y++)
            for (int x = lo.X; x <= hi.X; x++) {
                var wet = WetAt(new(x, y, z));
                if (wet.Type != type) {
                    otherLiquid |= wet.Type != FluidType.None;
                    continue;
                }
                supporters++;
                if (wet.Amount == ushort.MaxValue) {
                    fullHead = Math.Max(fullHead, wet.Head);
                } else {
                    head += wet.Head;
                    partial++;
                }
            }
            float support = (float)supporters / count - 0.5f;
            if (supporters == 0) return support;
            // At a face against air, a thin unsupported sheet still reaches the edge of its cell.
            // A shared face between different liquids remains at zero coverage for both.
            if (support == 0 && !otherLiquid) support = 1f / 1024;
            // At equilibrium this is constant across a pool, including on a sphere.
            double water = Math.Max(fullHead, partial != 0 ? head / partial : double.NegativeInfinity);
            double height = Potential(point.Vector * 0.5f);
            return float.Min(support, (float)Math.Clamp(water - height, -1, 1));
        }

        internal float Density(VoxelCoord point) {
            int index = GridIndex(point);
            float stored = density[index];
            if (stored != 0) return stored - 2;
            VoxelCoord lo = new(point.X >> 1, point.Y >> 1, point.Z >> 1);
            VoxelCoord hi = new((point.X + 1) >> 1, (point.Y + 1) >> 1, (point.Z + 1) >> 1);
            // Half-grid points lie at integer samples or midpoints of the solid tetrahedra's edges.
            float value = 0.5f * (Read(lo).Density + Read(hi).Density);
            return (density[index] = value + 2) - 2;
        }

        internal Vector3 Outward(VoxelCoord point, FluidType type) => new(
            Field(Add(point, new(-1, 0, 0)), type) - Field(Add(point, new(1, 0, 0)), type),
            Field(Add(point, new(0, -1, 0)), type) - Field(Add(point, new(0, 1, 0)), type),
            Field(Add(point, new(0, 0, -1)), type) - Field(Add(point, new(0, 0, 1)), type));

        private WetSample WetAt(VoxelCoord point) {
            int index = (point.X + 2) + SampleSize * ((point.Y + 2) + SampleSize * (point.Z + 2));
            if (liquidReady[index]) return liquid[index];
            WetSample result = default;
            var cell = Read(point);
            if (cell.Amount != 0) {
                if (Connected(point, cell.Fluid)) result = ToWetSample(point, cell);
            } else if (cell.Density > 0) {
                // Carry the pool up to the actual solid surface before clipping the mesh there.
                foreach (var offset in SmoothTerrain.Neighbors) {
                    var next = Add(point, offset);
                    var candidate = Read(next);
                    if (candidate.Amount > result.Amount && Connected(next, candidate.Fluid)) {
                        result = ToWetSample(next, candidate);
                    }
                }
            }
            liquidReady[index] = true;
            liquid[index] = result;
            return result;
        }

        private bool Connected(VoxelCoord point, FluidType type) {
            foreach (var offset in SmoothTerrain.Neighbors) {
                var neighbor = Read(Add(point, offset));
                if (neighbor.Fluid == type && neighbor.Amount != 0) return true;
            }
            return false;
        }

        private WetSample ToWetSample(VoxelCoord point, TerrainCell cell) =>
            new(cell.Fluid, cell.Amount, Potential(point.Vector) + cell.Amount / (double)ushort.MaxValue - 0.5);

        private double Potential(Vector3 point) {
            if (center is not { } radial) {
                return -(start.X + (double)point.X) * down.X - (start.Y + (double)point.Y) * down.Y -
                    (start.Z + (double)point.Z) * down.Z;
            }
            double x = start.X + (double)point.X - radial.X;
            double y = start.Y + (double)point.Y - radial.Y;
            double z = start.Z + (double)point.Z - radial.Z;
            return Math.Sqrt(x * x + y * y + z * z);
        }

        private TerrainCell Read(VoxelCoord point) {
            if (!start.TryOffset(point, out var cell)) return TerrainCell.Empty;
            int slot = ((point.X >> 4) + 1) + 3 * (((point.Y >> 4) + 1) + 3 * ((point.Z >> 4) + 1));
            var chunk = chunks[slot] ??= source.ReadChunk(TerrainChunk.Key(cell));
            return chunk.Cells[TerrainChunk.Index(cell)];
        }
    }

    private static VoxelCoord Add(VoxelCoord a, VoxelCoord b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
}
