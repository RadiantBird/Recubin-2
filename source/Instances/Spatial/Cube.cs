using System.Collections.Concurrent;
using System.Numerics;

namespace Recubin;

public class Cube : BaseCube {
    public enum CubeType {
        Block,
        Ball,
        Cylinder,
        Wedge,
        CornerWedge
    }
    private CubeType shape;
    public CubeType Shape {
        get => shape;
        set {
            if (shape == value) return;
            if (!Enum.IsDefined(value)) throw new ArgumentOutOfRangeException(nameof(value));
            shape = value;
            Model.UpdateAncestorCenters(Parent, null);
        }
    }

    internal override float Volume {
        get {
            float boxVolume = base.Volume;
            return Shape switch {
                CubeType.Ball => boxVolume * (MathF.PI / 6f),
                CubeType.Cylinder => boxVolume * (MathF.PI / 4f),
                CubeType.Wedge => boxVolume * 0.5f,
                CubeType.CornerWedge => boxVolume / 3f,
                _ => boxVolume
            };
        }
    }

    internal readonly record struct Vertex(Vector3 Position, Vector3 Normal, Vector2 UV);
    internal readonly record struct MeshData(Vertex[] Vertices, int[] Indices);
    private static readonly ConcurrentDictionary<CubeType, MeshData> meshes = new();

    internal static MeshData GetMesh(CubeType type) => meshes.GetOrAdd(type, GenerateMesh);

    private static MeshData GenerateMesh(CubeType type) {
        var vertices = new List<Vertex>();
        var indices = new List<int>();

        void AddFace(params Vector3[] points) {
            Vector3 normal = Vector3.Normalize(Vector3.Cross(points[1] - points[0], points[2] - points[0]));
            int start = vertices.Count;
            Vector2[] uv = points.Length == 3
                ? [new(0, 1), new(1, 1), new(0, 0)]
                : [new(0, 1), new(1, 1), new(1, 0), new(0, 0)];
            for (int i = 0; i < points.Length; i++) {
                vertices.Add(new Vertex(points[i], normal, uv[i]));
            }
            for (int i = 1; i < points.Length - 1; i++) {
                indices.Add(start);
                indices.Add(start + i);
                indices.Add(start + i + 1);
            }
        }

        void Triangle(int a, int b, int c) {
            indices.Add(a);
            indices.Add(b);
            indices.Add(c);
        }

        Vector3 a = new(-0.5f, -0.5f, -0.5f);
        Vector3 b = new( 0.5f, -0.5f, -0.5f);
        Vector3 c = new( 0.5f, -0.5f,  0.5f);
        Vector3 d = new(-0.5f, -0.5f,  0.5f);
        Vector3 e = new(-0.5f,  0.5f,  0.5f);
        Vector3 f = new( 0.5f,  0.5f,  0.5f);
        Vector3 g = new(-0.5f,  0.5f, -0.5f);
        Vector3 h = new( 0.5f,  0.5f, -0.5f);

        switch (type) {
            case CubeType.Block:
                AddFace(a, b, c, d);
                AddFace(g, e, f, h);
                AddFace(a, g, h, b);
                AddFace(d, c, f, e);
                AddFace(a, d, e, g);
                AddFace(b, h, f, c);
                break;
            case CubeType.Wedge:
                AddFace(a, b, c, d);
                AddFace(d, c, f, e);
                AddFace(a, e, f, b);
                AddFace(a, d, e);
                AddFace(b, f, c);
                break;
            case CubeType.CornerWedge:
                AddFace(a, b, c, d);
                AddFace(a, d, e);
                AddFace(d, c, e);
                AddFace(a, e, b);
                AddFace(b, e, c);
                break;
            case CubeType.Ball: {
                const int segments = 32;
                const int stacks = 16;
                for (int j = 0; j < segments; j++) {
                    float u = (j + 0.5f) / segments;
                    vertices.Add(new Vertex(new Vector3(0, 0.5f, 0), Vector3.UnitY, new Vector2(u, 0)));
                }
                for (int i = 1; i < stacks; i++) {
                    float v = (float)i / stacks;
                    float theta = MathF.PI * v;
                    for (int j = 0; j <= segments; j++) {
                        float u = (float)j / segments;
                        float phi = 2 * MathF.PI * u;
                        Vector3 normal = new(MathF.Sin(theta) * MathF.Cos(phi), MathF.Cos(theta), MathF.Sin(theta) * MathF.Sin(phi));
                        vertices.Add(new Vertex(normal * 0.5f, normal, new Vector2(u, v)));
                    }
                }
                int bottom = vertices.Count;
                for (int j = 0; j < segments; j++) {
                    float u = (j + 0.5f) / segments;
                    vertices.Add(new Vertex(new Vector3(0, -0.5f, 0), -Vector3.UnitY, new Vector2(u, 1)));
                }
                int firstRing = segments;
                for (int j = 0; j < segments; j++) {
                    Triangle(j, firstRing + j + 1, firstRing + j);
                }
                for (int i = 0; i < stacks - 2; i++) {
                    int upper = firstRing + i * (segments + 1);
                    int lower = upper + segments + 1;
                    for (int j = 0; j < segments; j++) {
                        Triangle(upper + j, upper + j + 1, lower + j);
                        Triangle(upper + j + 1, lower + j + 1, lower + j);
                    }
                }
                int lastRing = firstRing + (stacks - 2) * (segments + 1);
                for (int j = 0; j < segments; j++) {
                    Triangle(bottom + j, lastRing + j, lastRing + j + 1);
                }
                break;
            }
            case CubeType.Cylinder: {
                const int segments = 32;
                for (int j = 0; j <= segments; j++) {
                    float u = (float)j / segments;
                    float phi = 2 * MathF.PI * u;
                    Vector3 normal = new(MathF.Cos(phi), 0, MathF.Sin(phi));
                    vertices.Add(new Vertex(new Vector3(normal.X * 0.5f, -0.5f, normal.Z * 0.5f), normal, new Vector2(u, 1)));
                    vertices.Add(new Vertex(new Vector3(normal.X * 0.5f,  0.5f, normal.Z * 0.5f), normal, new Vector2(u, 0)));
                }
                for (int j = 0; j < segments; j++) {
                    int side = j * 2;
                    Triangle(side, side + 1, side + 3);
                    Triangle(side, side + 3, side + 2);
                }
                for (int cap = 0; cap < 2; cap++) {
                    float y = cap == 0 ? -0.5f : 0.5f;
                    Vector3 normal = cap == 0 ? -Vector3.UnitY : Vector3.UnitY;
                    int center = vertices.Count;
                    vertices.Add(new Vertex(new Vector3(0, y, 0), normal, new Vector2(0.5f, 0.5f)));
                    for (int j = 0; j < segments; j++) {
                        float phi = 2 * MathF.PI * j / segments;
                        float x = MathF.Cos(phi) * 0.5f;
                        float z = MathF.Sin(phi) * 0.5f;
                        vertices.Add(new Vertex(new Vector3(x, y, z), normal, new Vector2(x + 0.5f, z + 0.5f)));
                    }
                    for (int j = 0; j < segments; j++) {
                        int current = center + 1 + j;
                        int next = center + 1 + (j + 1) % segments;
                        if (cap == 0) Triangle(center, current, next);
                        else Triangle(center, next, current);
                    }
                }
                break;
            }
            default:
                Console.Error.WriteLine($"Unknown CubeType: {type}");
                goto case CubeType.Block;
        }
        return new MeshData(vertices.ToArray(), indices.ToArray());
    }
}
