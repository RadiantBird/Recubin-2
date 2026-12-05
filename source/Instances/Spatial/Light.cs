using System.Numerics;

namespace Recubin;

public abstract class Light : Spatial {
    public LightSource Source { get; } = new();
}

public sealed class PointLight : Light {
    public float Range { get; set; } = 20f;

    public PointLight() => Name = nameof(PointLight);
}

public abstract class AimedLight : Light {
    private Vector3 direction = -Vector3.UnitZ;

    // Local direction of emitted light. Parent and CFrame rotations are applied by the renderer.
    public Vector3 Direction {
        get => direction;
        set {
            float scale = MathF.Max(MathF.Abs(value.X), MathF.Max(MathF.Abs(value.Y), MathF.Abs(value.Z)));
            if (!float.IsFinite(scale) || scale == 0) {
                throw new ArgumentOutOfRangeException(nameof(value), "Direction must be finite and nonzero.");
            }
            direction = Vector3.Normalize(value / scale);
        }
    }

    // X is yaw about +Y, Y is pitch about +X, both in degrees.
    public Vector2 Rotation {
        get => new(MathF.Atan2(-direction.X, -direction.Z) * (180f / MathF.PI),
            MathF.Atan2(direction.Y, MathF.Sqrt(direction.X * direction.X + direction.Z * direction.Z)) * (180f / MathF.PI));
        set {
            if (!float.IsFinite(value.X) || !float.IsFinite(value.Y)) {
                throw new ArgumentOutOfRangeException(nameof(value), "Rotation must be finite.");
            }
            Direction = Vector3.Transform(-Vector3.UnitZ, Quaternion.CreateFromYawPitchRoll(
                (value.X % 360f) * (MathF.PI / 180f), (value.Y % 360f) * (MathF.PI / 180f), 0));
        }
    }

    internal Vector3 WorldDirection => Vector3.Transform(Direction, WorldCFrame.Rotation);
}

public sealed class SpotLight : AimedLight {
    public float Range { get; set; } = 20f;
    public float ConeAngle { get; set; } = 45f;

    public SpotLight() => Name = nameof(SpotLight);
}

public sealed class DirectionalLight : AimedLight {
    public DirectionalLight() => Name = nameof(DirectionalLight);
}

public sealed class Planet : Spatial {
    public Color3 Color { get; set; } = new(1, 1, 1);
    public float AngularDiameter { get; set; } = 2f;
    public LightSource Source { get; } = new() { Enabled = false };

    // Position specifies the direction from the sky origin to the body.
    internal Vector3 SkyDirection {
        get {
            Vector3 position = WorldPosition;
            float scale = MathF.Max(MathF.Abs(position.X), MathF.Max(MathF.Abs(position.Y), MathF.Abs(position.Z)));
            return float.IsFinite(scale) && scale > 0 ? Vector3.Normalize(position / scale) : -Vector3.UnitZ;
        }
    }

    public Planet() => Name = nameof(Planet);
}
