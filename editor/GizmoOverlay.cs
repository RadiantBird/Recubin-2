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
    internal Spatial? Target { get; set; }
    internal Camera? Camera { get; set; }
    internal GizmoSettings Settings { get; set; } = new(GizmoMode.Move, false, 1);
    internal bool IsDragging => drag != null;
    internal bool HasTransformChange => drag?.HasChanges == true;

    private readonly record struct Handle(int Axis, int Sign);
    private readonly record struct Segment(Handle Handle, Point From, Point To, bool Tip);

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
        drag = new Drag(target, Settings, segment, projection, point);
        hovered = null;
        InvalidateVisual();
        return true;
    }

    internal bool UpdateDrag(Point point) {
        if (drag == null || !drag.Update(point)) return false;
        InvalidateVisual();
        return true;
    }

    internal bool End(bool cancel) {
        if (drag is not { } previous) return false;
        drag = null;
        if (cancel) previous.Restore();
        ClearHover();
        return true;
    }

    private bool TryProjection(out Projection projection) {
        projection = default;
        if (Target == null || Camera == null || Bounds.Width < 1 || Bounds.Height < 1) return false;
        if (Settings.Mode == GizmoMode.Resize && !GizmoTransform.CanResize(Target)) return false;
        Camera.UpdateMatrices((float)(Bounds.Width / Bounds.Height));
        var viewProjection = Camera.View * Camera.Projection;
        if (!Matrix4x4.Invert(viewProjection, out var inverse)) return false;
        projection = new Projection(viewProjection, inverse, Bounds.Size, Camera.Projection.M22);
        return true;
    }

    private List<Segment> Geometry(Projection projection) {
        var segments = new List<Segment>();
        var pose = Target!.WorldCFrame;
        var pivot = pose.Position;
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
                var size = ((BaseCube)Target).Size;
                var projections = Vector3.Abs(Vector3.Transform(direction, Quaternion.Conjugate(pose.Rotation)));
                offset = Vector3.Dot(size, projections) * 0.5f + projection.WorldLength(depth, 10);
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
        private readonly Spatial target;
        private readonly CFrame start;
        private readonly Vector3 startSize;
        private readonly GizmoSettings settings;
        private readonly Projection projection;
        private readonly Point startPoint;
        private readonly Vector screenDirection;
        private readonly float screenSensitivity;
        private readonly Vector3 direction;
        private readonly bool useRay;
        private readonly float startAxisDistance;
        private Vector3 lastRadial;
        private float accumulatedAngle;

        internal Handle Handle { get; }

        internal bool HasChanges {
            get {
                var pose = target.WorldCFrame;
                return pose.Position != start.Position || pose.Rotation != start.Rotation ||
                    (settings.Mode == GizmoMode.Resize && target is BaseCube cube && cube.Size != startSize);
            }
        }

        internal Drag(Spatial target, GizmoSettings settings, Segment segment, Projection projection, Point point) {
            this.target = target;
            this.settings = settings;
            this.projection = projection;
            Handle = segment.Handle;
            startPoint = point;
            start = target.WorldCFrame;
            startSize = target is BaseCube cube ? cube.Size : Vector3.Zero;
            direction = GizmoTransform.Direction(start, Handle.Axis, settings.LocalAxes) * Handle.Sign;
            var edge = Difference(segment.To, segment.From);
            screenDirection = edge * (1 / edge.Length);
            projection.Project(start.Position, out _, out float depth);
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
                float sin = Vector3.Dot(direction, Vector3.Cross(lastRadial, current));
                float cos = Vector3.Dot(lastRadial, current);
                accumulatedAngle += MathF.Atan2(sin, cos);
                lastRadial = current;
                delta = accumulatedAngle * (180f / MathF.PI);
            } else {
                if (!TryAxisDistance(point, out float distance)) return false;
                delta = distance - startAxisDistance;
            }

            var (pose, size) = GizmoTransform.Apply(start, startSize, settings, Handle.Axis, Handle.Sign, delta);
            if (!float.IsFinite(pose.Position.LengthSquared()) || !float.IsFinite(size.LengthSquared())) return false;
            if (settings.Mode == GizmoMode.Resize && target is BaseCube cube) cube.Size = size;
            target.WorldCFrame = pose;
            return true;
        }

        internal void Restore() {
            if (settings.Mode == GizmoMode.Resize && target is BaseCube cube) cube.Size = startSize;
            target.WorldCFrame = start;
        }

        private bool TryAxisDistance(Point point, out float distance) {
            var ray = projection.Ray(point);
            float alignment = Vector3.Dot(direction, ray.Direction);
            float denominator = 1 - alignment * alignment;
            var offset = ray.Origin - start.Position;
            distance = (Vector3.Dot(direction, offset) - alignment * Vector3.Dot(ray.Direction, offset)) / denominator;
            return denominator >= 0.025f && float.IsFinite(distance);
        }

        private bool TryRadial(Point point, out Vector3 radial) {
            var ray = projection.Ray(point);
            float angle = Vector3.Dot(ray.Direction, direction);
            float t = Vector3.Dot(start.Position - ray.Origin, direction) / angle;
            var offset = ray.Origin + ray.Direction * t - start.Position;
            radial = Vector3.Normalize(offset);
            return MathF.Abs(angle) >= 0.12f && t > 0 && offset.LengthSquared() > 1e-9f && float.IsFinite(radial.X);
        }
    }
}
