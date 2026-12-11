using System.Numerics;

namespace Recubin;

public partial class Workspace {
    public RaycastResult? Raycast(Vector3 origin, Vector3 direction, RaycastParams? @params = null) {
        if (!IsFinite(origin)) throw new ArgumentException("Ray origin must be finite.", nameof(origin));
        Vector3 endpoint = origin + direction;
        if (!IsFinite(direction) || !IsFinite(endpoint)) {
            throw new ArgumentException("Ray direction and endpoint must be finite.", nameof(direction));
        }
        if (direction == Vector3.Zero || @params?.Include is { Count: 0 }) return null;

        HashSet<Instance>? include = @params?.Include is { } included ? new(included, ReferenceEqualityComparer.Instance) : null;
        HashSet<Instance>? exclude = @params?.Exclude is { } excluded ? new(excluded, ReferenceEqualityComparer.Instance) : null;
        bool ignoreLiquids = @params?.IgnoreLiquids == true;
        double length = Math.Sqrt(Dot(direction, direction));
        double closest = 1;
        RaycastResult? result = null;
        Visit(this, include == null);
        return result;

        void Visit(Instance node, bool allowed) {
            if ((node is Workspace && node != this) || exclude?.Contains(node) == true) return;
            allowed |= include?.Contains(node) == true;
            if (allowed) {
                if (node is BaseCube cube) TestCube(cube);
                else if (node is SmoothTerrain terrain && terrain.FilePath.Length != 0) TestTerrain(terrain);
            }
            foreach (Instance child in node.Children.Values) Visit(child, allowed);
        }

        void TestCube(BaseCube cube) {
            if (@params?.IgnoreNonCollidable == true && !cube.CanCollide) return;
            Vector3 size = cube.Size;
            if (!IsFinite(size) || size.X == 0 || size.Y == 0 || size.Z == 0) return;
            CFrame frame = cube.WorldCFrame;
            if (!IsFinite(frame.Position)) return;
            Matrix4x4 rotation = Matrix4x4.CreateFromQuaternion(frame.Rotation);
            var local = new RaySegment(ToLocal(origin, frame.Position, size, rotation),
                ToLocal(direction, Vector3.Zero, size, rotation));
            Vector3 half = new(0.5f);
            if (!local.IntersectsBox(-half, half, closest)) return;

            var mesh = Cube.GetMesh(cube is Cube shaped ? shaped.Shape : Cube.CubeType.Block);
            for (int i = 0; i < mesh.Indices.Length; i += 3) {
                if (local.TryHitTriangle(mesh.Vertices[mesh.Indices[i]].Position, mesh.Vertices[mesh.Indices[i + 1]].Position,
                    mesh.Vertices[mesh.Indices[i + 2]].Position, closest, out double fraction, out Vector3 normal)) {
                    // A non-uniform scale transforms normals by the inverse transpose.
                    Vector3 worldNormal = Vector3.Transform(ScaledNormal(normal, size), frame.Rotation);
                    Record(cube, fraction, worldNormal, isLiquid: false);
                }
            }
        }

        void TestTerrain(SmoothTerrain terrain) {
            float scale = terrain.CellSize;
            Vector3 end = PointAt(closest);
            // Solid chunks share their boundary; fluid cells extend a half cell beyond their centers.
            var range = terrain.ChunkRange(Vector3.Min(origin, end), Vector3.Max(origin, end), paddingInCells: 0.5);
            TestTerrainMeshes(terrain, range, scale, isLiquid: false);
            if (!ignoreLiquids) TestTerrainMeshes(terrain, range, scale, isLiquid: true);
        }

        void TestTerrainMeshes(SmoothTerrain terrain, VoxelBounds range, float scale, bool isLiquid) {
            Vector3 down = isLiquid ? terrain.FluidDown(this) : default;
            Vector3 lower = isLiquid ? new(-0.5f) : Vector3.Zero;
            Vector3 upper = new(isLiquid ? TerrainChunk.Size - 0.5f : TerrainChunk.Size);
            RayCoordinates delta = ToLocal(direction, Vector3.Zero, new(scale), Matrix4x4.Identity);
            bool liquidHalo = isLiquid && (terrain.FluidGravityCenter.HasValue || down != Vector3.Zero);
            foreach (VoxelCoord key in terrain.MeshCandidates(range, solid: !isLiquid, fluid: isLiquid, liquidHalo: liquidHalo)) {
                Vector3 chunkOrigin = terrain.ChunkOrigin(key);
                if (!IsFinite(chunkOrigin)) continue;
                var local = new RaySegment(ToLocal(origin, chunkOrigin, new(scale), Matrix4x4.Identity), delta);
                if (!local.IntersectsBox(lower, upper, closest)) continue;
                TerrainMesh mesh = isLiquid ? terrain.FluidMesh(key, down) : terrain.SolidMesh(key);
                for (int i = 0; i < mesh.Indices.Length; i += 3) {
                    if (local.TryHitTriangle(mesh.Vertices[mesh.Indices[i]].Position, mesh.Vertices[mesh.Indices[i + 1]].Position,
                        mesh.Vertices[mesh.Indices[i + 2]].Position, closest, out double fraction, out Vector3 normal)) {
                        Record(terrain, fraction, Vector3.Normalize(normal), isLiquid);
                    }
                }
            }
        }

        void Record(Instance instance, double fraction, Vector3 normal, bool isLiquid) {
            if (fraction == closest && result is { } previous && (isLiquid || !previous.IsLiquid)) return;
            closest = fraction;
            result = new(instance, PointAt(fraction), normal, length * fraction, isLiquid);
        }

        Vector3 PointAt(double t) => new((float)(origin.X + direction.X * t),
            (float)(origin.Y + direction.Y * t), (float)(origin.Z + direction.Z * t));
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    private static double Dot(Vector3 a, Vector3 b) =>
        (double)a.X * b.X + (double)a.Y * b.Y + (double)a.Z * b.Z;

    private static double DotDifference(Vector3 a, Vector3 b, Vector3 normal) =>
        ((double)a.X - b.X) * normal.X + ((double)a.Y - b.Y) * normal.Y + ((double)a.Z - b.Z) * normal.Z;

    private static RayCoordinates ToLocal(Vector3 value, Vector3 offset, Vector3 size, Matrix4x4 rotation) => new(
        DotDifference(value, offset, new(rotation.M11, rotation.M12, rotation.M13)) / size.X,
        DotDifference(value, offset, new(rotation.M21, rotation.M22, rotation.M23)) / size.Y,
        DotDifference(value, offset, new(rotation.M31, rotation.M32, rotation.M33)) / size.Z);

    private static Vector3 ScaledNormal(Vector3 normal, Vector3 size) {
        double x = (double)normal.X / size.X, y = (double)normal.Y / size.Y, z = (double)normal.Z / size.Z;
        double length = Math.Sqrt(x * x + y * y + z * z);
        return new((float)(x / length), (float)(y / length), (float)(z / length));
    }

    private readonly record struct RayCoordinates(double X, double Y, double Z) {
        internal double Dot(Vector3 vector) => X * vector.X + Y * vector.Y + Z * vector.Z;
        internal double DotDifference(Vector3 point, Vector3 vector) =>
            (X - point.X) * vector.X + (Y - point.Y) * vector.Y + (Z - point.Z) * vector.Z;
    }

    private readonly record struct RaySegment(RayCoordinates Origin, RayCoordinates Direction) {
        internal bool IntersectsBox(Vector3 min, Vector3 max, double last) {
            double first = 0;
            return ClipAxis(Origin.X, Direction.X, min.X, max.X, ref first, ref last) &&
                ClipAxis(Origin.Y, Direction.Y, min.Y, max.Y, ref first, ref last) &&
                ClipAxis(Origin.Z, Direction.Z, min.Z, max.Z, ref first, ref last);
        }

        internal bool TryHitTriangle(Vector3 a, Vector3 b, Vector3 c, double last,
            out double fraction, out Vector3 normal) {
            normal = Vector3.Cross(b - a, c - a);
            fraction = 0;
            if (normal == Vector3.Zero) return false;
            double offset = Origin.DotDifference(a, normal);
            double speed = Direction.Dot(normal);
            if (speed != 0) {
                fraction = -offset / speed;
                if (fraction < 0 || fraction > last) return false;
                last = fraction;
            }
            else if (offset != 0) return false;

            // Clip in the triangle plane; a coplanar segment can enter through an edge.
            return ClipEdge(a, b, normal, ref fraction, ref last) &&
                ClipEdge(b, c, normal, ref fraction, ref last) &&
                ClipEdge(c, a, normal, ref fraction, ref last);
        }

        private bool ClipEdge(Vector3 start, Vector3 end, Vector3 normal, ref double first, ref double last) {
            Vector3 inward = Vector3.Cross(normal, end - start);
            double tolerance = Math.Sqrt(Dot(inward, inward)) * 1e-6;
            return Clip(Origin.DotDifference(start, inward) + tolerance, Direction.Dot(inward), ref first, ref last);
        }

        private static bool ClipAxis(double origin, double speed, float min, float max, ref double first, ref double last) =>
            Clip(origin - min, speed, ref first, ref last) && Clip(max - origin, -speed, ref first, ref last);

        private static bool Clip(double offset, double speed, ref double first, ref double last) {
            // In this half-space, offset + speed * t is nonnegative.
            if (speed > 0) first = Math.Max(first, -offset / speed);
            else if (speed < 0) last = Math.Min(last, -offset / speed);
            else if (offset < 0) return false;
            return first <= last;
        }
    }
}
