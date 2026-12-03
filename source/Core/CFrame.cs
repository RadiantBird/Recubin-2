using System.Numerics;

namespace Recubin;

public struct CFrame {
    private Quaternion rotation;

    public Vector3 Position { get; set; }
    public Quaternion Rotation {
        get => rotation == default ? Quaternion.Identity : rotation;
        set {
            float lengthSquared = value.LengthSquared();
            if (!float.IsFinite(lengthSquared) || lengthSquared <= 0) {
                throw new ArgumentException("Rotation must be a finite, nonzero quaternion.", nameof(value));
            }
            rotation = Quaternion.Normalize(value);
        }
    }
    public static CFrame Identity => new(Vector3.Zero, Quaternion.Identity);

    public CFrame(Vector3 position, Quaternion rotation) {
        Position = position;
        Rotation = rotation;
    }

    public static CFrame operator *(CFrame a, CFrame b) {
        return new CFrame(a * b.Position, a.Rotation * b.Rotation);
    }

    public static Vector3 operator *(CFrame transform, Vector3 point) {
        return Vector3.Transform(point, transform.Rotation) + transform.Position;
    }

    public CFrame Inverse() {
        Quaternion inverseRotation = Quaternion.Inverse(Rotation);
        return new CFrame(Vector3.Transform(-Position, inverseRotation), inverseRotation);
    }

    public CFrame ToWorldSpace(CFrame other) {
        return this * other;
    }

    public CFrame ToObjectSpace(CFrame other) {
        return Inverse() * other;
    }
}
