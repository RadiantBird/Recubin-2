using System.Numerics;

namespace Recubin;

public sealed class VectorForce : Instance {
    public BaseCube? Target { get; set; }
    public Vector3 Force { get; set; }
    public Vector3? Direction { get; set; }
    public Vector3? TargetPosition { get; set; }

    internal Vector3 GetImpulse(Vector3 worldPosition, float scale) {
        if ((TargetPosition ?? Direction) is not { } toward) return Force * scale;
        Vector3 origin = TargetPosition.HasValue ? worldPosition : Vector3.Zero;
        double x = (double)toward.X - origin.X;
        double y = (double)toward.Y - origin.Y;
        double z = (double)toward.Z - origin.Z;
        double distance = Math.Sqrt(x * x + y * y + z * z);
        if (distance == 0) return Vector3.Zero;
        double magnitude = Math.Sqrt((double)Force.X * Force.X + (double)Force.Y * Force.Y + (double)Force.Z * Force.Z);
        double factor = magnitude * scale / distance;
        return new Vector3((float)(x * factor), (float)(y * factor), (float)(z * factor));
    }
}
