using System.Numerics;

namespace Recubin;

public class Camera : Spatial {
    private float farPlane = 100f;
    public float FarPlane {
        get => farPlane;
        set {
            if (!float.IsFinite(value) || value <= 0.1f) throw new ArgumentOutOfRangeException(nameof(value));
            farPlane = value;
        }
    }
    public CameraMode Mode { get; set; } = CameraMode.Free;
    public float MoveSpeed { get; set; } = 3f;
    public float RotationSpeed { get; set; } = 1.5f;
    public LocalRotationOption LocalRotationOption = new() { X = true, Y = true, Z = true };

    public void Rotate(Vector3 angles) {
        Quaternion rotation = CFrame.Rotation;
        if (angles.Y != 0) {
            Quaternion step = Quaternion.CreateFromAxisAngle(Vector3.UnitY, angles.Y);
            rotation = LocalRotationOption.Y ? rotation * step : step * rotation;
        }
        if (angles.X != 0) {
            Quaternion step = Quaternion.CreateFromAxisAngle(Vector3.UnitX, angles.X);
            rotation = LocalRotationOption.X ? rotation * step : step * rotation;
        }
        if (angles.Z != 0) {
            Quaternion step = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, angles.Z);
            rotation = LocalRotationOption.Z ? rotation * step : step * rotation;
        }
        var transform = CFrame;
        transform.Rotation = rotation;
        CFrame = transform;
    }
    public Vector3 Direction => Vector3.Transform(-Vector3.UnitZ, WorldCFrame.Rotation);
    public Matrix4x4 View { get; private set; }
    public Matrix4x4 Projection { get; private set; }

    public Camera() {
        Position = new Vector3(2.5f, 2, 4);
        var view = Matrix4x4.CreateLookAt(Position, Vector3.Zero, Vector3.UnitY);
        Matrix4x4.Invert(view, out Matrix4x4 world);
        var transform = CFrame;
        transform.Rotation = Quaternion.CreateFromRotationMatrix(world);
        CFrame = transform;
    }

    public void UpdateMatrices(float aspectRatio) {
        var transform = WorldCFrame;
        var world = Matrix4x4.CreateFromQuaternion(transform.Rotation) * Matrix4x4.CreateTranslation(transform.Position);
        Matrix4x4.Invert(world, out Matrix4x4 view);
        View = view;
        Projection = Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3, aspectRatio, 0.1f, farPlane);
    }
}
