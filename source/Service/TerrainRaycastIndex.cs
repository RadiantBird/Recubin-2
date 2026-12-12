using System.Numerics;

namespace Recubin;

// Bounds belong to the immutable mesh and disappear with its cache entry.
internal sealed class TerrainRaycastIndex {
    internal readonly record struct Node(Vector3 Min, Vector3 Max, int Start, int Count);
    private readonly record struct TriangleBounds(Vector3 Min, Vector3 Max, int Offset) {
        internal Vector3 Center => (Min + Max) * 0.5f;
    }

    internal readonly Node[] Nodes;
    internal readonly int[] Triangles;

    internal TerrainRaycastIndex(TerrainVertex[] vertices, int[] indices) {
        var bounds = new TriangleBounds[indices.Length / 3];
        for (int i = 0; i < bounds.Length; i++) {
            int offset = i * 3;
            Vector3 a = vertices[indices[offset]].Position, b = vertices[indices[offset + 1]].Position,
                c = vertices[indices[offset + 2]].Position;
            bounds[i] = new(Vector3.Min(a, Vector3.Min(b, c)), Vector3.Max(a, Vector3.Max(b, c)), offset);
        }
        var nodes = new List<Node> { default };
        if (bounds.Length != 0) Build(0, 0, bounds.Length);
        Nodes = nodes.ToArray();
        Triangles = Array.ConvertAll(bounds, triangle => triangle.Offset);

        void Build(int node, int start, int count) {
            var minimum = new Vector3(float.PositiveInfinity);
            var maximum = new Vector3(float.NegativeInfinity);
            for (int i = start; i < start + count; i++) {
                minimum = Vector3.Min(minimum, bounds[i].Min);
                maximum = Vector3.Max(maximum, bounds[i].Max);
            }
            var margin = new Vector3(0.0001f);
            if (count <= 12) {
                nodes[node] = new(minimum - margin, maximum + margin, start, count);
                return;
            }
            Vector3 extent = maximum - minimum;
            var axis = extent.X >= extent.Y && extent.X >= extent.Z ? Vector3.UnitX
                : extent.Y >= extent.Z ? Vector3.UnitY : Vector3.UnitZ;
            float middle = Vector3.Dot((minimum + maximum) * 0.5f, axis);
            int split = start;
            for (int i = start; i < start + count; i++) {
                if (Vector3.Dot(bounds[i].Center, axis) >= middle) continue;
                (bounds[split], bounds[i]) = (bounds[i], bounds[split]);
                split++;
            }
            int children = nodes.Count;
            nodes.Add(default);
            nodes.Add(default);
            nodes[node] = new(minimum - margin, maximum + margin, children, 0);
            int left = split - start;
            // Degenerate or very uneven partitions still shrink on every level.
            if (left < count / 8 || left > count - count / 8 || left == 0 || left == count) left = count / 2;
            Build(children, start, left);
            Build(children + 1, start + left, count - left);
        }
    }
}
