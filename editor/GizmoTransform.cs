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

    internal static bool CanResize(Spatial? target) =>
        target is BaseCube cube && float.IsFinite(cube.Size.X) && float.IsFinite(cube.Size.Y) && float.IsFinite(cube.Size.Z)
        && cube.Size.X > 0 && cube.Size.Y > 0 && cube.Size.Z > 0;

    internal static float Snap(float delta, float step) =>
        step > 0 ? (float)(Math.Round((double)delta / step, MidpointRounding.AwayFromZero) * step) : delta;
}
