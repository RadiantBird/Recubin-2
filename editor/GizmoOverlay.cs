using System.Globalization;
using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Vector = Avalonia.Vector;

namespace Recubin.Editor;

internal sealed class GizmoOverlay : Control {
    private const double HandleReach = 55;
    private const double HitRadius = 9;
    private const int RingSteps = 72;
    private static readonly IBrush[] AxisBrushes = [
        new ImmutableSolidColorBrush(Color.Parse("#5B97EB")),
        new ImmutableSolidColorBrush(Color.Parse("#EEF3F9")),
        new ImmutableSolidColorBrush(Color.Parse("#67D9E8"))
    ];
    private static readonly IBrush Face = new ImmutableSolidColorBrush(Color.Parse("#292F38"));
    private static readonly IBrush Highlight = new ImmutableSolidColorBrush(Color.Parse("#EEF3F9"));
    private static readonly string[] AxisNames = ["X", "Y", "Z"];

    private Handle? hovered;
    private Drag? drag;
    private Spatial[] targets = [];
    internal Spatial? Target { get; set; }
    internal Spatial[] Targets => targets;
    internal SpatialTransformSnapshot? StartSnapshot => drag?.Before;
    internal Camera? Camera { get; set; }
    internal GizmoSettings Settings { get; set; } = new(GizmoMode.Move, false, 1);
    internal bool IsDragging => drag != null;
    internal bool HasTransformChange => drag?.HasChanges == true;

    private readonly record struct Handle(int Axis, int Sign);
    private readonly record struct Segment(Handle Handle, Point From, Point To, bool Tip);

    internal void SetTargets(IEnumerable<Spatial> values, Spatial? primary) {
        targets = values.Distinct().ToArray();
        Target = primary;
        CancelDrag();
        ClearHover();
    }

    public override void Render(DrawingContext context) {
        base.Render(context);
        if (!TryProjection(out var projection)) return;

        var segments = Geometry(projection);
        foreach (var segment in segments) {
            if (segment.Handle == (drag?.Handle ?? hovered)) continue;
            DrawSegment(context, segment, active: false);
        }

        foreach (var segment in segments) {
            if (segment.Handle == (drag?.Handle ?? hovered)) DrawSegment(context, segment, active: true);
        }
    }

    private void DrawSegment(DrawingContext context, Segment segment, bool active) {
        var brush = AxisBrushes[segment.Handle.Axis];
        if (active) context.DrawLine(new Pen(Highlight, 6), segment.From, segment.To);
        context.DrawLine(new Pen(brush, active ? 3.5 : 2), segment.From, segment.To);
        if (!segment.Tip) return;

        var name = AxisNames[segment.Handle.Axis];
        if (Settings.Mode == GizmoMode.Move) {
            name += segment.Handle.Sign > 0 ? "+" : "−";
            var edge = Difference(segment.To, segment.From);
            var direction = edge * (1 / edge.Length);
            var side = new Vector(-direction.Y, direction.X) * 4.5;
            var tip = segment.To - direction * 10;
            var rear = tip - direction * 8;
            context.DrawGeometry(brush, null, new PolylineGeometry([tip, rear + side, rear - side], true));
        }
        var label = new FormattedText(name, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Typeface.Default, 11, brush);
        var position = new Point(segment.To.X - label.Width / 2, segment.To.Y - label.Height / 2);
        var outline = new Pen(active ? Highlight : brush, active ? 2 : 1);
        if (Settings.Mode == GizmoMode.Resize) {
            context.DrawRectangle(Face, outline, new Rect(position.X - 3, position.Y - 1, label.Width + 6, label.Height + 2));
        } else {
            context.DrawEllipse(Face, outline, segment.To, label.Width / 2 + 3, 9);
        }
        context.DrawText(label, position);
    }

    internal void Hover(Point point) {
        if (drag != null) return;
        Handle? hit = TryProjection(out var projection) ? Hit(point, Geometry(projection))?.Handle : null;
        if (hovered == hit) return;
        hovered = hit;
        InvalidateVisual();
    }

    internal void ClearHover() {
        hovered = null;
        InvalidateVisual();
    }

    internal bool Begin(Point point) {
        if (drag != null || Target is not { } target || !TryProjection(out var projection)) return false;
        if (Hit(point, Geometry(projection)) is not { } segment) return false;
        drag = new Drag(target, targets, Settings, segment, projection, point, Pivot(targets, target));
        hovered = null;
        InvalidateVisual();
        return true;
    }

    internal bool UpdateDrag(Point point) => drag?.Update(point) == true;

    internal bool End(bool cancel) {
        if (drag is not { } previous) return false;
        drag = null;
        if (cancel) previous.Restore();
        ClearHover();
        return true;
    }

    private void CancelDrag() {
        if (drag == null) return;
        End(cancel: true);
    }

    private bool TryProjection(out Projection projection) {
        projection = default;
        if (Target == null || Camera == null || Bounds.Width < 1 || Bounds.Height < 1) return false;
        if (Settings.Mode == GizmoMode.Resize && !targets.Any(GizmoTransform.CanResize)) return false;
        Camera.UpdateMatrices((float)(Bounds.Width / Bounds.Height));
        var viewProjection = Camera.View * Camera.Projection;
        if (!Matrix4x4.Invert(viewProjection, out var inverse)) return false;
        projection = new Projection(viewProjection, inverse, Bounds.Size, Camera.Projection.M22);
        return true;
    }

    private List<Segment> Geometry(Projection projection) {
        var segments = new List<Segment>();
        var pose = Target!.WorldCFrame;
        var pivot = Pivot(targets, Target);
        if (!projection.Project(pivot, out var center, out float depth)) return segments;
        float reach = projection.WorldLength(depth, HandleReach);
        for (int i = 0; i < 3; i++) {
            var direction = GizmoTransform.Direction(pose, i, Settings.LocalAxes);
            if (Settings.Mode == GizmoMode.Rotate) {
                var u = GizmoTransform.Direction(pose, (i + 1) % 3, Settings.LocalAxes);
                var v = Vector3.Cross(direction, u);
                for (int j = 0; j < RingSteps; j++) {
                    float a = j * (MathF.Tau / RingSteps), b = (j + 1) * (MathF.Tau / RingSteps);
                    if (projection.Project(pivot + reach * (u * MathF.Cos(a) + v * MathF.Sin(a)), out var from, out _) &&
                        projection.Project(pivot + reach * (u * MathF.Cos(b) + v * MathF.Sin(b)), out var to, out _)) {
                        segments.Add(new Segment(new Handle(i, 1), from, to, j == 12 + i * 17));
                    }
                }
                continue;
            }

            float offset = reach;
            if (Settings.Mode == GizmoMode.Resize) {
                AxisBounds(targets, pivot, direction, out float minimum, out float maximum);
                offset = MathF.Max(MathF.Abs(minimum), MathF.Abs(maximum)) + projection.WorldLength(depth, 10);
            }
            for (int sign = -1; sign <= 1; sign += 2) {
                if (!projection.Project(pivot + direction * (offset * sign), out var tip, out _)) continue;
                var line = Difference(tip, center);
                if (line.Length < 20) {
                    // A head-on axis has no useful screen projection; separate its two handles.
                    tip = center + new Vector(0.66, 0.75) * (25 * sign);
                }
                segments.Add(new Segment(new Handle(i, sign), center, tip, true));
            }
        }
        return segments;
    }

    private static Vector3 Pivot(IEnumerable<Spatial> targets, Spatial fallback) {
        Spatial[] values = targets.ToArray();
        return values.Length == 0 ? fallback.WorldPosition : values.Aggregate(Vector3.Zero, (sum, item) => sum + item.WorldPosition) / values.Length;
    }

    private static void AxisBounds(IEnumerable<Spatial> targets, Vector3 pivot, Vector3 axis, out float minimum, out float maximum) {
        minimum = float.PositiveInfinity;
        maximum = float.NegativeInfinity;
        foreach (var target in targets) {
            float center = Vector3.Dot(target.WorldPosition - pivot, axis);
            float extent = 0;
            if (target is BaseCube cube) {
                Vector3 axes = Vector3.Abs(Vector3.Transform(axis, Quaternion.Conjugate(target.WorldCFrame.Rotation)));
                extent = Vector3.Dot(cube.Size, axes) * 0.5f;
            }
            minimum = MathF.Min(minimum, center - extent);
            maximum = MathF.Max(maximum, center + extent);
        }
        if (!float.IsFinite(minimum)) minimum = maximum = 0;
    }

    private static Vector Difference(Point a, Point b) => new(a.X - b.X, a.Y - b.Y);

    private Segment? Hit(Point point, List<Segment> segments) {
        double nearest = HitRadius;
        Segment? hit = null;
        foreach (var segment in segments) {
            var line = Difference(segment.To, segment.From);
            double lengthSquared = line.X * line.X + line.Y * line.Y;
            if (lengthSquared < 0.1) continue;
            var offset = Difference(point, segment.From);
            double start = Settings.Mode == GizmoMode.Rotate ? 0 : Math.Min(0.75, 12 / Math.Sqrt(lengthSquared));
            double t = Math.Clamp((offset.X * line.X + offset.Y * line.Y) / lengthSquared, start, 1);
            double distance = Difference(point, segment.From + line * t).Length;
            if (distance >= nearest) continue;
            nearest = distance;
            hit = segment;
        }
        return hit;
    }

    private readonly record struct Projection(Matrix4x4 ViewProjection, Matrix4x4 Inverse, Size Size, float FocalLength) {
        internal bool Project(Vector3 world, out Point screen, out float depth) {
            var clip = Vector4.Transform(new Vector4(world, 1), ViewProjection);
            depth = clip.W;
            screen = default;
            if (!float.IsFinite(depth) || depth <= 0 || clip.Z < 0 || clip.Z > depth) return false;
            screen = new Point((clip.X / depth + 1) * Size.Width / 2, (1 - clip.Y / depth) * Size.Height / 2);
            return double.IsFinite(screen.X) && double.IsFinite(screen.Y);
        }

        internal float WorldLength(float depth, double pixels) => (float)(2 * depth * pixels / (Size.Height * FocalLength));

        internal (Vector3 Origin, Vector3 Direction) Ray(Point point) {
            float x = (float)(2 * point.X / Size.Width - 1);
            float y = (float)(1 - 2 * point.Y / Size.Height);
            var near = Vector4.Transform(new Vector4(x, y, 0, 1), Inverse);
            var far = Vector4.Transform(new Vector4(x, y, 1, 1), Inverse);
            var origin = new Vector3(near.X, near.Y, near.Z) / near.W;
            var end = new Vector3(far.X, far.Y, far.Z) / far.W;
            return (origin, Vector3.Normalize(end - origin));
        }
    }

    private sealed class Drag {
        private readonly Spatial primary;
        private readonly Spatial[] targets;
        private readonly GizmoSettings settings;
        private readonly Projection projection;
        private readonly Point startPoint;
        private readonly Vector screenDirection;
        private readonly float screenSensitivity;
        private readonly Vector3 axisDirection;
        private readonly Vector3 pivot;
        private readonly bool useRay;
        private readonly float startAxisDistance;
        private Vector3 lastRadial;
        private float accumulatedAngle;

        internal Handle Handle { get; }
        internal SpatialTransformSnapshot Before { get; }

        internal bool HasChanges => !Before.Matches(SpatialTransformSnapshot.Capture(targets));

        internal Drag(Spatial primary, Spatial[] targets, GizmoSettings settings, Segment segment, Projection projection, Point point, Vector3 pivot) {
            this.primary = primary;
            this.targets = targets.Length == 0 ? [primary] : targets;
            this.settings = settings;
            this.projection = projection;
            this.pivot = pivot;
            Handle = segment.Handle;
            startPoint = point;
            Before = SpatialTransformSnapshot.Capture(this.targets);
            axisDirection = GizmoTransform.Direction(primary.WorldCFrame, Handle.Axis, settings.LocalAxes);
            var edge = Difference(segment.To, segment.From);
            screenDirection = edge * (1 / edge.Length);
            projection.Project(pivot, out _, out float depth);
            if (settings.Mode == GizmoMode.Rotate) {
                screenSensitivity = (float)(360 / (RingSteps * Math.Max(1, edge.Length)));
                useRay = TryRadial(point, out lastRadial);
            } else {
                screenSensitivity = projection.WorldLength(depth, 1);
                useRay = TryAxisDistance(point, out startAxisDistance);
            }
        }

        internal bool Update(Point point) {
            float delta;
            if (!useRay) {
                var displacement = Difference(point, startPoint);
                delta = (float)(displacement.X * screenDirection.X + displacement.Y * screenDirection.Y) * screenSensitivity;
            } else if (settings.Mode == GizmoMode.Rotate) {
                if (!TryRadial(point, out var current)) return false;
                float sin = Vector3.Dot(axisDirection, Vector3.Cross(lastRadial, current));
                float cos = Vector3.Dot(lastRadial, current);
                accumulatedAngle += MathF.Atan2(sin, cos);
                lastRadial = current;
                delta = accumulatedAngle * (180f / MathF.PI);
            } else {
                if (!TryAxisDistance(point, out float distance)) return false;
                delta = distance - startAxisDistance;
            }

            if (!float.IsFinite(delta)) return false;
            switch (settings.Mode) {
                case GizmoMode.Move: {
                    float distance = GizmoTransform.Snap(delta, settings.SnapStep) * Handle.Sign;
                    Vector3 offset = axisDirection * distance;
                    foreach (var state in Before.States) {
                        var frame = state.WorldCFrame;
                        frame.Position += offset;
                        state.Target.WorldCFrame = frame;
                    }
                    return true;
                }
                case GizmoMode.Rotate: {
                    float degrees = GizmoTransform.Snap(delta, settings.SnapStep);
                    float radians = (degrees % 360f) * (MathF.PI / 180f);
                    var rotation = Quaternion.CreateFromAxisAngle(axisDirection, radians);
                    foreach (var state in Before.States) {
                        var frame = state.WorldCFrame;
                        frame.Position = pivot + Vector3.Transform(frame.Position - pivot, rotation);
                        frame.Rotation = rotation * frame.Rotation;
                        state.Target.WorldCFrame = frame;
                    }
                    return true;
                }
                case GizmoMode.Resize:
                    return Resize(delta);
                default:
                    return false;
            }
        }

        internal void Restore() {
            Before.Apply();
        }

        private bool Resize(float rawDelta) {
            float delta = GizmoTransform.Snap(rawDelta, settings.SnapStep);
            AxisBounds(targets, pivot, axisDirection, out float minimum, out float maximum);
            float span = maximum - minimum;
            if (!float.IsFinite(span) || span < GizmoTransform.MinimumSize) return false;
            float resizedSpan = MathF.Max(GizmoTransform.MinimumSize, span + delta);
            float factor = resizedSpan / span;
            if (!float.IsFinite(factor) || factor <= 0) return false;
            float anchor = Handle.Sign > 0 ? minimum : maximum;

            var sizes = new List<(BaseCube Cube, Vector3 Size)>();
            foreach (var state in Before.States) {
                if (state.Target is not BaseCube cube || state.Size is not { } startSize) continue;
                Vector3 weights;
                if (settings.LocalAxes) {
                    weights = Handle.Axis switch {
                        0 => Vector3.UnitX,
                        1 => Vector3.UnitY,
                        _ => Vector3.UnitZ
                    };
                } else {
                    Vector3 aligned = Vector3.Abs(Vector3.Transform(axisDirection, Quaternion.Conjugate(state.WorldCFrame.Rotation)));
                    float total = aligned.X + aligned.Y + aligned.Z;
                    weights = total > 1e-6f ? aligned / total : Vector3.Zero;
                }
                var size = startSize * (Vector3.One + weights * (factor - 1));
                if (!float.IsFinite(size.X) || !float.IsFinite(size.Y) || !float.IsFinite(size.Z)) return false;
                size = Vector3.Max(size, new Vector3(GizmoTransform.MinimumSize));
                sizes.Add((cube, size));
            }
            if (sizes.Count == 0) return false;

            foreach (var (cube, size) in sizes) cube.Size = size;
            foreach (var state in Before.States) {
                var frame = state.WorldCFrame;
                float coordinate = Vector3.Dot(frame.Position - pivot, axisDirection);
                float scaledCoordinate = anchor + (coordinate - anchor) * factor;
                frame.Position += axisDirection * (scaledCoordinate - coordinate);
                state.Target.WorldCFrame = frame;
            }
            return true;
        }

        private bool TryAxisDistance(Point point, out float distance) {
            var ray = projection.Ray(point);
            var direction = axisDirection * Handle.Sign;
            float alignment = Vector3.Dot(direction, ray.Direction);
            float denominator = 1 - alignment * alignment;
            var offset = ray.Origin - pivot;
            distance = (Vector3.Dot(direction, offset) - alignment * Vector3.Dot(ray.Direction, offset)) / denominator;
            return denominator >= 0.025f && float.IsFinite(distance);
        }

        private bool TryRadial(Point point, out Vector3 radial) {
            var ray = projection.Ray(point);
            float angle = Vector3.Dot(ray.Direction, axisDirection);
            float t = Vector3.Dot(pivot - ray.Origin, axisDirection) / angle;
            var offset = ray.Origin + ray.Direction * t - pivot;
            radial = Vector3.Normalize(offset);
            return MathF.Abs(angle) >= 0.12f && t > 0 && offset.LengthSquared() > 1e-9f && float.IsFinite(radial.X);
        }
    }
}
