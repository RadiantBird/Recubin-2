using System.Diagnostics;
using System.Numerics;

namespace Recubin;

internal readonly record struct TerrainVertex(Vector3 Position, Vector3 Normal, Vector3 Color, float Emission = 0);
internal readonly record struct TerrainEmitter(Vector3 Center, Vector3 Normal, Vector3 Color, float Area);
internal sealed record TerrainMesh(TerrainVertex[] Vertices, int[] Indices, TerrainMaterial[]? TriangleMaterials = null) {
    internal static readonly TerrainMesh Empty = new([], [], []);
    internal TerrainEmitter[] Emitters { get; init; } = [];
    private TerrainRaycastIndex? raycastIndex;
    internal TerrainRaycastIndex RaycastIndex => raycastIndex ??= new(Vertices, Indices);
}

internal sealed class TerrainMeshSource {
    private readonly Func<VoxelCoord, TerrainChunk> readChunk;
    internal FluidGravityPoint? FluidCenterInCells { get; }

    private TerrainMeshSource(Func<VoxelCoord, TerrainChunk> readChunk, FluidGravityPoint? center) {
        this.readChunk = readChunk;
        FluidCenterInCells = center;
    }

    internal TerrainChunk ReadChunk(VoxelCoord key) => readChunk(key);

    internal static TerrainMeshSource Live(SmoothTerrain terrain) =>
        new(terrain.ReadChunk, terrain.FluidCenterInCells);

    internal static TerrainMeshSource Snapshot(SmoothTerrain terrain, VoxelCoord key) {
        var chunks = new Dictionary<VoxelCoord, TerrainChunk>();
        for (int z = -1; z <= 1; z++) for (int y = -1; y <= 1; y++) for (int x = -1; x <= 1; x++) {
            if (!key.TryOffset(new(x,y,z),out var neighbor)) continue;
            // Terrain edits publish replacement chunks, so captured cell arrays remain immutable.
            chunks.Add(neighbor,terrain.ReadChunk(neighbor));
        }
        return new(key => chunks.GetValueOrDefault(key,TerrainChunk.Empty),terrain.FluidCenterInCells);
    }
}

internal sealed class SolidMeshMetrics {
    // Inner-stage timers sample one operation in 256; operation counts remain exact.
    internal const int SampleStride = 256;
    private static long timerPairOverheadTicks;
    private readonly int timingOffset = (int)(Stopwatch.GetTimestamp() & (SampleStride - 1));
    private int cellSampleCounter, tetrahedronSampleCounter, edgeSampleCounter, gradientSampleCounter, triangleSampleCounter;
    private int cellSamples, tetrahedronSamples, edgeSamples, gradientSamples, triangleSamples;
    private long started, allocatedBefore;

    internal SolidMeshMetrics(bool timingsEnabled = true) => TimingsEnabled = timingsEnabled;

    internal bool TimingsEnabled { get; }
    internal int SamplesCollected, ChunkReadRequests, CellsVisited, MixedCells;
    internal int TetrahedraVisited, MixedTetrahedra, EdgeLookups, EdgeDictionaryHits, EdgeDictionaryMisses;
    internal int GradientCalls, VerticesAdded, TriangleCalls, TrianglesEmitted, DegenerateTriangles, VertexCount, IndexCount;
    internal long SampleCollectionTicks, CellClassificationTicks, TetrahedronClassificationTicks;
    internal long EdgeVertexTicks, GradientTicks, TriangleTicks, OutputArrayTicks, TotalTicks, AllocatedBytes;

    internal double SampleCollectionMs => Milliseconds(SampleCollectionTicks);
    internal double CellClassificationMs => Estimate(CellClassificationTicks, cellSamples, CellsVisited);
    internal double TetrahedronClassificationMs => Estimate(TetrahedronClassificationTicks, tetrahedronSamples, TetrahedraVisited);
    internal double EdgeVertexMs => Estimate(EdgeVertexTicks, edgeSamples, EdgeLookups);
    internal double GradientMs => Estimate(GradientTicks, gradientSamples, GradientCalls);
    internal double TriangleMs => Estimate(TriangleTicks, triangleSamples, TriangleCalls);
    internal double OutputArrayMs => Milliseconds(OutputArrayTicks);
    internal double TotalMs => Milliseconds(TotalTicks);
    internal int CellTimingSamples => cellSamples;
    internal int TetrahedronTimingSamples => tetrahedronSamples;
    internal int EdgeTimingSamples => edgeSamples;
    internal int GradientTimingSamples => gradientSamples;
    internal int TriangleTimingSamples => triangleSamples;
    internal static double TimerPairOverheadNanoseconds =>
        timerPairOverheadTicks * 1_000_000_000d / Stopwatch.Frequency;

    internal static void CalibrateTimerPair() {
        long minimum = long.MaxValue;
        for (int i = 0; i < 10_000; i++) {
            long start = Stopwatch.GetTimestamp();
            long end = Stopwatch.GetTimestamp();
            minimum = Math.Min(minimum,end-start);
        }
        timerPairOverheadTicks = minimum;
    }

    internal void Begin() {
        started = Stopwatch.GetTimestamp();
        allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
    }

    internal bool BeginCell() {
        CellsVisited++;
        return TimingsEnabled && ShouldSample(ref cellSampleCounter, ref cellSamples,timingOffset);
    }

    internal void EndSampleCollection(long start) => SampleCollectionTicks = Elapsed(start);
    internal void EndCell(long start) => CellClassificationTicks += Elapsed(start);

    internal void RecordMixedCell() => MixedCells++;

    internal bool BeginTetrahedron() {
        TetrahedraVisited++;
        return TimingsEnabled && ShouldSample(ref tetrahedronSampleCounter, ref tetrahedronSamples,timingOffset);
    }

    internal void EndTetrahedron(long start) =>
        TetrahedronClassificationTicks += Elapsed(start);

    internal void RecordMixedTetrahedron() => MixedTetrahedra++;

    internal bool BeginEdge() {
        EdgeLookups++;
        return TimingsEnabled && ShouldSample(ref edgeSampleCounter, ref edgeSamples,timingOffset);
    }

    internal void EndEdge(long start) => EdgeVertexTicks += Elapsed(start);
    internal void RecordEdgeHit() => EdgeDictionaryHits++;
    internal void RecordEdgeMiss() => EdgeDictionaryMisses++;
    internal void RecordChunkRead() => ChunkReadRequests++;
    internal void RecordSample() => SamplesCollected++;
    internal bool BeginGradient() {
        GradientCalls++;
        return TimingsEnabled && ShouldSample(ref gradientSampleCounter, ref gradientSamples,timingOffset);
    }

    internal void EndGradient(long start) => GradientTicks += Elapsed(start);

    internal bool BeginTriangle() {
        TriangleCalls++;
        return TimingsEnabled && ShouldSample(ref triangleSampleCounter, ref triangleSamples,timingOffset);
    }

    internal void EndTriangle(long start) => TriangleTicks += Elapsed(start);
    internal void RecordTriangleEmitted() => TrianglesEmitted++;
    internal void RecordDegenerateTriangle() => DegenerateTriangles++;
    internal void EndOutputArray(long start) => OutputArrayTicks = Elapsed(start);

    internal void Complete(TerrainMesh mesh) {
        TotalTicks = Stopwatch.GetTimestamp() - started;
        AllocatedBytes = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
        VertexCount = mesh.Vertices.Length;
        IndexCount = mesh.Indices.Length;
    }

    private static bool ShouldSample(ref int counter, ref int samples, int offset) {
        int operation = ++counter;
        if (operation != 1 && ((operation + offset) & (SampleStride - 1)) != 0) return false;
        samples++;
        return true;
    }

    private static long Elapsed(long start) =>
        Math.Max(0,Stopwatch.GetTimestamp()-start-timerPairOverheadTicks);

    private static double Estimate(long ticks, int samples, int operations) =>
        samples == 0 ? 0 : Milliseconds(ticks) * operations / samples;

    private static double Milliseconds(long ticks) => ticks * 1000d / Stopwatch.Frequency;
}

internal static partial class TerrainMesher {
    // The shared diagonal and tetrahedra induce the same triangulation on both sides of every face.
    private static readonly int[][] Tetrahedra = [
        [0,1,3,7],[0,3,2,7],[0,2,6,7],[0,6,4,7],[0,4,5,7],[0,5,1,7]
    ];
    private const int SampleSize = TerrainChunk.Size + 3;

    private static VoxelCoord Corner(int i) => new(i & 1, (i >> 1) & 1, (i >> 2) & 1);
    private static int SampleIndex(VoxelCoord point) =>
        point.X + 1 + (point.Y + 1)*SampleSize + (point.Z + 1)*SampleSize*SampleSize;

    internal static TerrainMesh Solid(TerrainMeshSource source, VoxelCoord key, SolidMeshMetrics? metrics = null,
        bool collectEmission = false) {
        using var timing = TerrainProfile.Measure("solid_mesh");
        metrics?.Begin();
        var start = TerrainChunk.Start(key);
        long sampleStarted = metrics?.TimingsEnabled == true ? Stopwatch.GetTimestamp() : 0;
        var samples = new TerrainCell[SampleSize*SampleSize*SampleSize];
        // One extra sample on either side is needed for a centered gradient at shared edges.
        var chunks = new Dictionary<VoxelCoord,TerrainChunk>();
        foreach (var point in TerrainChunk.Keys(new(new(-1,-1,-1),new(17,17,17)))) {
            TerrainCell sample = TerrainCell.Empty;
            if (start.TryOffset(point, out var cell)) {
                var owner = TerrainChunk.Key(cell);
                if (!chunks.TryGetValue(owner, out var chunk)) {
                    if (metrics != null) metrics.RecordChunkRead();
                    chunks.Add(owner, chunk = source.ReadChunk(owner));
                }
                sample = chunk.Cells[TerrainChunk.Index(cell)];
            }
            samples[SampleIndex(point)] = sample;
            metrics?.RecordSample();
        }
        if (metrics?.TimingsEnabled == true) metrics.EndSampleCollection(sampleStarted);

        var vertices = new List<TerrainVertex>();
        var indices = new List<int>();
        var triangleMaterials = new List<TerrainMaterial>();
        var edges = new Dictionary<(int,int),int>();
        var corners = new VoxelCoord[8];
        EmittingRegion[]? emittingRegions = null;
        Span<int> inside = stackalloc int[4], outside = stackalloc int[4];
        foreach (var cell in TerrainChunk.Keys(new(default,new(15,15,15)))) {
            int mask = 0;
            bool timedCell = metrics?.BeginCell() ?? false;
            long cellStarted = timedCell ? Stopwatch.GetTimestamp() : 0;
            for (int i = 0; i < 8; i++) {
                cell.TryOffset(Corner(i), out corners[i]);
                if (Sample(corners[i]).Density > 0) mask |= 1 << i;
            }
            if (timedCell) metrics!.EndCell(cellStarted);
            if (mask is 0 or 255) continue;
            if (metrics != null) metrics.RecordMixedCell();

            foreach (int[] tetra in Tetrahedra) {
                bool timedTetrahedron = metrics?.BeginTetrahedron() ?? false;
                long tetrahedronStarted = timedTetrahedron ? Stopwatch.GetTimestamp() : 0;
                int solidCount = 0, airCount = 0;
                foreach (int i in tetra) {
                    if ((mask & (1 << i)) != 0) inside[solidCount++] = i;
                    else outside[airCount++] = i;
                }
                if (timedTetrahedron) metrics!.EndTetrahedron(tetrahedronStarted);
                if (solidCount is 0 or 4) continue;
                if (metrics != null) metrics.RecordMixedTetrahedron();
                TerrainMaterial material = MaterialFor(tetra,mask);
                Vector3 towardAir = corners[outside[0]].Vector - corners[inside[0]].Vector;
                if (solidCount == 1) {
                    Triangle(Edge(inside[0],outside[0]), Edge(inside[0],outside[1]), Edge(inside[0],outside[2]), towardAir, material);
                } else if (solidCount == 3) {
                    Triangle(Edge(inside[0],outside[0]), Edge(inside[1],outside[0]), Edge(inside[2],outside[0]), towardAir, material);
                } else {
                    int a = Edge(inside[0],outside[0]), b = Edge(inside[0],outside[1]);
                    int c = Edge(inside[1],outside[1]), d = Edge(inside[1],outside[0]);
                    Triangle(a,b,c,towardAir,material);
                    Triangle(a,c,d,towardAir,material);
                }
            }
        }
        long outputStarted = metrics?.TimingsEnabled == true ? Stopwatch.GetTimestamp() : 0;
        TerrainMesh result = indices.Count == 0 ? TerrainMesh.Empty : new(vertices.ToArray(),indices.ToArray(),triangleMaterials.ToArray());
        if (emittingRegions != null) {
            result = result with { Emitters = emittingRegions.Where(region => region.Area > 0)
                .Select(region => new TerrainEmitter(region.Center, region.Normal, region.ColorSum / region.Area, region.Area))
                .ToArray() };
        }
        if (metrics != null) {
            if (metrics.TimingsEnabled) metrics.EndOutputArray(outputStarted);
            metrics.Complete(result);
        }
        return result;

        TerrainCell Sample(VoxelCoord point) => samples[SampleIndex(point)];

        TerrainMaterial MaterialFor(int[] tetra, int mask) {
            TerrainMaterial selected = TerrainMaterial.None;
            int selectedCount = 0;
            foreach (int candidateCorner in tetra) {
                if ((mask & (1 << candidateCorner)) == 0) continue;
                TerrainMaterial candidate = Sample(corners[candidateCorner]).Material;
                int count = 0;
                foreach (int corner in tetra) {
                    if ((mask & (1 << corner)) != 0 && Sample(corners[corner]).Material == candidate) count++;
                }
                if (count > selectedCount || (count == selectedCount && (ushort)candidate < (ushort)selected)) {
                    selected = candidate;
                    selectedCount = count;
                }
            }
            return selected;
        }

        Vector3 Gradient(int point) {
            bool timed = metrics?.BeginGradient() ?? false;
            long gradientStarted = timed ? Stopwatch.GetTimestamp() : 0;
            Vector3 result = new(
                samples[point-1].Density - samples[point+1].Density,
                samples[point-SampleSize].Density - samples[point+SampleSize].Density,
                samples[point-SampleSize*SampleSize].Density - samples[point+SampleSize*SampleSize].Density);
            if (timed) metrics!.EndGradient(gradientStarted);
            return result;
        }

        int Edge(int inner, int outer) {
            bool timed = metrics?.BeginEdge() ?? false;
            long edgeStarted = timed ? Stopwatch.GetTimestamp() : 0;
            VoxelCoord a = corners[inner], b = corners[outer];
            int ia = SampleIndex(a), ib = SampleIndex(b);
            TerrainCell solid = samples[ia];
            bool emits = solid.Material == TerrainMaterial.Neon;
            var edge = ia < ib ? (ia,ib) : (ib,ia);
            // Keep the color and emission from a Neon edge at a shared zero sample.
            if (samples[ib].Density == 0 && !emits) edge = (ib,ib);
            if (edges.TryGetValue(edge,out int found)) {
                if (metrics != null) metrics.RecordEdgeHit();
                if (timed) metrics!.EndEdge(edgeStarted);
                return found;
            }
            if (metrics != null) metrics.RecordEdgeMiss();
            float fraction = solid.Density / (solid.Density - samples[ib].Density);
            Vector3 location = Vector3.Lerp(a.Vector,b.Vector,fraction);
            Vector3 normal = Vector3.Lerp(Gradient(ia),Gradient(ib),fraction);
            if (normal.LengthSquared() < 1e-12f) normal = b.Vector-a.Vector;
            var color = new Vector3(solid.Color.R,solid.Color.G,solid.Color.B);
            edges.Add(edge,vertices.Count);
            vertices.Add(new(location,Vector3.Normalize(normal),color,emits ? 1f : 0f));
            if (metrics != null) metrics.VerticesAdded++;
            if (timed) metrics!.EndEdge(edgeStarted);
            return vertices.Count - 1;
        }

        void Triangle(int a, int b, int c, Vector3 towardAir, TerrainMaterial material) {
            bool timed = metrics?.BeginTriangle() ?? false;
            long triangleStarted = timed ? Stopwatch.GetTimestamp() : 0;
            Vector3 surface = Vector3.Cross(vertices[b].Position-vertices[a].Position,vertices[c].Position-vertices[a].Position);
            if (surface.LengthSquared() < 1e-14f) {
                if (metrics != null) metrics.RecordDegenerateTriangle();
                if (timed) metrics!.EndTriangle(triangleStarted);
                return;
            }
            indices.Add(a);
            if (Vector3.Dot(surface,towardAir) >= 0) { indices.Add(b); indices.Add(c); }
            else { indices.Add(c); indices.Add(b); surface = -surface; }
            triangleMaterials.Add(material);
            if (collectEmission) {
                var first = vertices[a];
                var second = vertices[b];
                var third = vertices[c];
                float emission = first.Emission + second.Emission + third.Emission;
                if (emission > 0) {
                    var color = (first.Color * first.Emission + second.Color * second.Emission + third.Color * third.Emission) / emission;
                    float area = surface.Length() * 0.5f * (emission / 3f);
                    Vector3 center = (first.Position + second.Position + third.Position) / 3f;
                    const int halfSize = TerrainChunk.Size / 2;
                    int regionIndex = (center.X >= halfSize ? 1 : 0) | (center.Y >= halfSize ? 2 : 0) |
                        (center.Z >= halfSize ? 4 : 0);
                    emittingRegions ??= new EmittingRegion[8];
                    ref var region = ref emittingRegions[regionIndex];
                    float contribution = area * MathF.Max(color.X, MathF.Max(color.Y, color.Z));
                    if (region.Area == 0 || contribution > region.RepresentativeContribution) {
                        region.RepresentativeContribution = contribution;
                        region.Center = center;
                        region.Normal = Vector3.Normalize(surface);
                    }
                    region.Area += area;
                    region.ColorSum += color * area;
                }
            }
            if (metrics != null) metrics.RecordTriangleEmitted();
            if (timed) metrics!.EndTriangle(triangleStarted);
        }
    }

    private struct EmittingRegion {
        internal Vector3 Center, Normal, ColorSum;
        internal float Area, RepresentativeContribution;
    }

    // Reduce only manifold interior edges. Boundary triangles and their vertices are pinned
    // so that adjacent chunks can use different LODs without transition triangles.
    internal static TerrainMesh Simplify(TerrainMesh mesh, float maxLength) {
        using var timing = TerrainProfile.Measure("solid_mesh_simplify");
        if (mesh.Indices.Length == 0) return mesh;
        var vertices = (TerrainVertex[])mesh.Vertices.Clone();
        var indices = (int[])mesh.Indices.Clone();
        var triangleMaterials = mesh.TriangleMaterials;
        var incident = new HashSet<int>[vertices.Length];
        var locked = new bool[vertices.Length];
        for (int i = 0; i < vertices.Length; i++) {
            incident[i] = new();
            Vector3 p = vertices[i].Position;
            const float edgeMargin = 0.00001f;
            locked[i] = p.X <= edgeMargin || p.Y <= edgeMargin || p.Z <= edgeMargin ||
                p.X >= TerrainChunk.Size-edgeMargin || p.Y >= TerrainChunk.Size-edgeMargin || p.Z >= TerrainChunk.Size-edgeMargin;
        }
        for (int t = 0; t < indices.Length; t += 3) {
            incident[indices[t]].Add(t);
            incident[indices[t+1]].Add(t);
            incident[indices[t+2]].Add(t);
        }
        var candidates = new HashSet<int>();
        var adjacent = new HashSet<int>();
        for (int keep = 0; keep < vertices.Length; keep++) {
            if (locked[keep]) continue;
            CollectNeighbors(keep,candidates);
            foreach (int remove in candidates.Order()) {
                if (locked[remove] || Vector3.DistanceSquared(vertices[keep].Position,vertices[remove].Position) > maxLength*maxLength) continue;
                CollectNeighbors(remove,adjacent);
                int shared = 0, common = 0;
                foreach (int neighbor in candidates) if (adjacent.Contains(neighbor)) common++;
                foreach (int t in incident[keep]) if (incident[remove].Contains(t)) shared++;
                if (shared != 2 || common != 2) continue;
                if (triangleMaterials is { Length: > 0 }) {
                    TerrainMaterial material = triangleMaterials[incident[keep].First() / 3];
                    if (incident[keep].Concat(incident[remove]).Any(t => triangleMaterials[t / 3] != material)) continue;
                }
                if (Vector3.Dot(vertices[keep].Normal,vertices[remove].Normal) < 0.7f) continue;
                Vector3 position = (vertices[keep].Position+vertices[remove].Position)*0.5f;
                if (incident[keep].Concat(incident[remove]).Any(t => Flips(t, keep, remove, position))) continue;
                Merge(keep,remove,position);
                locked[keep] = locked[remove] = true;
                break;
            }
        }

        // Compact both arrays so far LOD reduces vertex upload as well as triangle count.
        var compact = new List<TerrainVertex>();
        var output = new List<int>();
        var compactMaterials = triangleMaterials == null ? null : new List<TerrainMaterial>();
        var remap = new int[vertices.Length];
        Array.Fill(remap,-1);
        for (int t = 0; t < indices.Length; t += 3) {
            if (indices[t] < 0) continue;
            for (int j = 0; j < 3; j++) {
                int i = indices[t+j];
                if (remap[i] < 0) {
                    remap[i] = compact.Count;
                    compact.Add(vertices[i]);
                }
                output.Add(remap[i]);
            }
            compactMaterials?.Add(triangleMaterials![t / 3]);
        }
        return new(compact.ToArray(),output.ToArray(),compactMaterials?.ToArray());

        void CollectNeighbors(int vertex, HashSet<int> result) {
            result.Clear();
            foreach (int t in incident[vertex]) {
                for (int j=0;j<3;j++) if (indices[t+j] != vertex) result.Add(indices[t+j]);
            }
        }

        bool Flips(int t, int keep, int remove, Vector3 position) {
            int a = indices[t], b = indices[t+1], c = indices[t+2];
            if (incident[keep].Contains(t) && incident[remove].Contains(t)) return false;
            Vector3 old = Vector3.Cross(vertices[b].Position-vertices[a].Position,vertices[c].Position-vertices[a].Position);
            Vector3 next = Vector3.Cross(Point(b)-Point(a),Point(c)-Point(a));
            return Vector3.Dot(old,next) <= old.LengthSquared()*0.1f;

            Vector3 Point(int i) => i == keep || i == remove ? position : vertices[i].Position;
        }

        void Merge(int keep, int remove, Vector3 position) {
            var a = vertices[keep];
            var b = vertices[remove];
            vertices[keep] = new(position,Vector3.Normalize(a.Normal+b.Normal),(a.Color+b.Color)*0.5f,
                (a.Emission+b.Emission)*0.5f);
            foreach (int t in incident[remove].ToArray()) {
                if (incident[keep].Contains(t)) {
                    for (int j = 0; j < 3; j++) incident[indices[t+j]].Remove(t);
                    indices[t] = -1;
                } else {
                    for (int j = 0; j < 3; j++) if (indices[t+j] == remove) indices[t+j] = keep;
                    incident[keep].Add(t);
                }
            }
            incident[remove].Clear();
        }
    }
}
