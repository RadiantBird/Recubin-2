using System.Numerics;

namespace Recubin;

internal readonly record struct TerrainVertex(Vector3 Position, Vector3 Normal, Vector3 Color);
internal sealed record TerrainMesh(TerrainVertex[] Vertices, int[] Indices) {
    internal static readonly TerrainMesh Empty = new([], []);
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

    internal static TerrainMesh Solid(SmoothTerrain terrain, VoxelCoord key) {
        using var timing = TerrainProfile.Measure("solid_mesh");
        var start = TerrainChunk.Start(key);
        var samples = new TerrainCell[SampleSize*SampleSize*SampleSize];
        // One extra sample on either side is needed for a centered gradient at shared edges.
        var chunks = new Dictionary<VoxelCoord,TerrainChunk>();
        foreach (var point in TerrainChunk.Keys(new(new(-1,-1,-1),new(17,17,17)))) {
            TerrainCell sample = TerrainCell.Empty;
            if (start.TryOffset(point, out var cell)) {
                var owner = TerrainChunk.Key(cell);
                if (!chunks.TryGetValue(owner, out var chunk)) chunks.Add(owner, chunk = terrain.ReadChunk(owner));
                sample = chunk.Cells[TerrainChunk.Index(cell)];
            }
            samples[SampleIndex(point)] = sample;
        }

        var vertices = new List<TerrainVertex>();
        var indices = new List<int>();
        var edges = new Dictionary<(int,int),int>();
        var corners = new VoxelCoord[8];
        Span<int> inside = stackalloc int[4], outside = stackalloc int[4];
        foreach (var cell in TerrainChunk.Keys(new(default,new(15,15,15)))) {
            int mask = 0;
            for (int i = 0; i < 8; i++) {
                cell.TryOffset(Corner(i), out corners[i]);
                if (Sample(corners[i]).Density > 0) mask |= 1 << i;
            }
            if (mask is 0 or 255) continue;

            foreach (int[] tetra in Tetrahedra) {
                int solidCount = 0, airCount = 0;
                foreach (int i in tetra) {
                    if ((mask & (1 << i)) != 0) inside[solidCount++] = i;
                    else outside[airCount++] = i;
                }
                if (solidCount is 0 or 4) continue;
                Vector3 towardAir = corners[outside[0]].Vector - corners[inside[0]].Vector;
                if (solidCount == 1) {
                    Triangle(Edge(inside[0],outside[0]), Edge(inside[0],outside[1]), Edge(inside[0],outside[2]), towardAir);
                } else if (solidCount == 3) {
                    Triangle(Edge(inside[0],outside[0]), Edge(inside[1],outside[0]), Edge(inside[2],outside[0]), towardAir);
                } else {
                    int a = Edge(inside[0],outside[0]), b = Edge(inside[0],outside[1]);
                    int c = Edge(inside[1],outside[1]), d = Edge(inside[1],outside[0]);
                    Triangle(a,b,c,towardAir);
                    Triangle(a,c,d,towardAir);
                }
            }
        }
        return indices.Count == 0 ? TerrainMesh.Empty : new(vertices.ToArray(),indices.ToArray());

        TerrainCell Sample(VoxelCoord point) => samples[SampleIndex(point)];

        Vector3 Gradient(int point) => new(
            samples[point-1].Density - samples[point+1].Density,
            samples[point-SampleSize].Density - samples[point+SampleSize].Density,
            samples[point-SampleSize*SampleSize].Density - samples[point+SampleSize*SampleSize].Density);

        int Edge(int inner, int outer) {
            VoxelCoord a = corners[inner], b = corners[outer];
            int ia = SampleIndex(a), ib = SampleIndex(b);
            var edge = ia < ib ? (ia,ib) : (ib,ia);
            // Edges ending at an exact zero sample share the same mesh vertex.
            if (samples[ib].Density == 0) edge = (ib,ib);
            if (edges.TryGetValue(edge,out int found)) return found;
            TerrainCell solid = samples[ia];
            float fraction = solid.Density / (solid.Density - samples[ib].Density);
            Vector3 location = Vector3.Lerp(a.Vector,b.Vector,fraction);
            Vector3 normal = Vector3.Lerp(Gradient(ia),Gradient(ib),fraction);
            if (normal.LengthSquared() < 1e-12f) normal = b.Vector-a.Vector;
            var color = new Vector3(solid.Color.R,solid.Color.G,solid.Color.B);
            edges.Add(edge,vertices.Count);
            vertices.Add(new(location,Vector3.Normalize(normal),color));
            return vertices.Count - 1;
        }

        void Triangle(int a, int b, int c, Vector3 towardAir) {
            Vector3 surface = Vector3.Cross(vertices[b].Position-vertices[a].Position,vertices[c].Position-vertices[a].Position);
            if (surface.LengthSquared() < 1e-14f) return;
            indices.Add(a);
            if (Vector3.Dot(surface,towardAir) >= 0) { indices.Add(b); indices.Add(c); }
            else { indices.Add(c); indices.Add(b); }
        }
    }

    // Reduce only manifold interior edges. Boundary triangles and their vertices are pinned
    // so that adjacent chunks can use different LODs without transition triangles.
    internal static TerrainMesh Simplify(TerrainMesh mesh, float maxLength) {
        using var timing = TerrainProfile.Measure("solid_mesh_simplify");
        if (mesh.Indices.Length == 0) return mesh;
        var vertices = (TerrainVertex[])mesh.Vertices.Clone();
        var indices = (int[])mesh.Indices.Clone();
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
        }
        return new(compact.ToArray(),output.ToArray());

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
            vertices[keep] = new(position,Vector3.Normalize(a.Normal+b.Normal),(a.Color+b.Color)*0.5f);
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
