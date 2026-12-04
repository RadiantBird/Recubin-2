using System.Numerics;

namespace Recubin.Editor;

internal enum GizmoMode { Move, Rotate, Resize }

internal readonly record struct GizmoSettings(GizmoMode Mode, bool LocalAxes, float SnapStep);

internal static class GizmoTransform {
    internal const float MinimumSize = 0.01f;

    internal static Vector3 Axis(int index) => index switch {
        0 => Vector3.UnitX,
        1 => Vector3.UnitY,
        _ => Vector3.UnitZ
    };

    internal static Vector3 Direction(CFrame pose, int axis, bool local) =>
        local ? Vector3.Transform(Axis(axis), pose.Rotation) : Axis(axis);

    internal static Vector3 ResizeWeights(CFrame pose, int axis, bool local) {
        if (local) return Axis(axis);

        // Project each local size axis onto the World handle axis.
        var weights = Vector3.Abs(Vector3.Transform(Axis(axis), Quaternion.Conjugate(pose.Rotation)));
        if (weights.X < 1e-5f) weights.X = 0;
        if (weights.Y < 1e-5f) weights.Y = 0;
        if (weights.Z < 1e-5f) weights.Z = 0;
        return weights / weights.LengthSquared();
    }

    internal static bool CanResize(Spatial? target) =>
        target is BaseCube cube && float.IsFinite(cube.Size.X) && float.IsFinite(cube.Size.Y) && float.IsFinite(cube.Size.Z)
        && cube.Size.X > 0 && cube.Size.Y > 0 && cube.Size.Z > 0;

    internal static float Snap(float delta, float step) =>
        step > 0 ? (float)(Math.Round((double)delta / step, MidpointRounding.AwayFromZero) * step) : delta;

    internal static (CFrame Pose, Vector3 Size) Apply(
        CFrame start, Vector3 size, GizmoSettings settings, int axis, int sign, float rawDelta) {
        float delta = Snap(rawDelta, settings.SnapStep);
        if (!float.IsFinite(delta) || delta == 0) return (start, size);
        var direction = Direction(start, axis, settings.LocalAxes);
        switch (settings.Mode) {
            case GizmoMode.Move:
                start.Position += direction * (delta * sign);
                break;
            case GizmoMode.Rotate:
                float radians = (delta % 360f) * (MathF.PI / 180f);
                start.Rotation = Quaternion.CreateFromAxisAngle(direction, radians) * start.Rotation;
                break;
            case GizmoMode.Resize:
                var weights = ResizeWeights(start, axis, settings.LocalAxes);
                float lowerBound = float.NegativeInfinity;
                for (int i = 0; i < 3; i++) {
                    if (weights[i] > 0) {
                        float minimum = MathF.Min(MinimumSize, size[i]);
                        lowerBound = MathF.Max(lowerBound, (minimum - size[i]) / weights[i]);
                    }
                }
                if (delta < lowerBound) {
                    delta = settings.SnapStep > 0
                        ? (float)(Math.Ceiling((double)lowerBound / settings.SnapStep) * settings.SnapStep)
                        : lowerBound;
                }
                size += weights * delta;
                start.Position += direction * (delta * sign * 0.5f);
                break;
        }
        return (start, size);
    }
}
