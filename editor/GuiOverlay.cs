using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Recubin.Editor;

internal sealed class GuiOverlay : Control, IDisposable {
    private const double HandleRadius = 5;
    private const double SnapDistance = 6;
    private readonly IBrush fill = Brushes.White;
    private readonly Pen outline = new(Brushes.DeepSkyBlue, 1.5);
    private readonly Pen guide = new(Brushes.Orange, 1);
    private GuiLayout? layout;
    private GuiObject? target;
    private DragState? drag;
    private double? guideX, guideY;

    private sealed record DragState(GuiObject Target, Point Start, Vector2 Position, Vector2 Size,
        GuiLayout.Rect Parent, GuiLayout.Rect Bounds, int Horizontal, int Vertical);

    internal GuiObject? Target => target;
    internal bool IsDragging => drag != null;
    internal bool HasChanges => drag is { } d && (d.Position != d.Target.Position || d.Size != d.Target.Size);

    internal void SetScene(Instance? root) {
        Cancel();
        layout?.Dispose();
        layout = root == null ? null : new GuiLayout(root);
        target = null;
        InvalidateVisual();
    }

    internal void SetTarget(GuiObject? value) {
        if (target == value) return;
        Cancel();
        target = value;
        InvalidateVisual();
    }

    private Vector2 Viewport => new((float)Bounds.Width, (float)Bounds.Height);
    private IReadOnlyList<GuiLayout.Item> Items => layout?.GetItems(Viewport) ?? Array.Empty<GuiLayout.Item>();

    private bool FindBounds(GuiObject gui, out GuiLayout.Rect bounds) {
        foreach (var item in Items) {
            if (item.Object == gui) { bounds = item.Bounds; return true; }
        }
        bounds = default;
        return false;
    }

    private GuiLayout.Rect ParentBounds(GuiObject gui) {
        for (var node = gui.Parent; node != null; node = node.Parent) {
            if (node is ScreenGui) break;
            if (node is GuiObject parent && FindBounds(parent, out var bounds)) return bounds;
        }
        return new GuiLayout.Rect(Vector2.Zero, Viewport);
    }

    internal GuiObject? Hit(Point point) {
        var items = Items;
        var p = new Vector2((float)point.X, (float)point.Y);
        for (int i = items.Count - 1; i >= 0; i--) {
            if (items[i].Bounds.Contains(p)) return items[i].Object;
        }
        return null;
    }

    internal bool Begin(Point point, bool handlesOnly = false) {
        if (target == null || !FindBounds(target, out var rect)) return false;
        var parent = ParentBounds(target);
        if (parent.Size.X <= 0 || parent.Size.Y <= 0) return false;
        int h = 0, v = 0;
        foreach (var (handle, x, y) in Handles(rect)) {
            if (Math.Abs(point.X - handle.X) <= HandleRadius + 2 && Math.Abs(point.Y - handle.Y) <= HandleRadius + 2) {
                h = x; v = y; break;
            }
        }
        if (h == 0 && v == 0 && (handlesOnly || !rect.Contains(new Vector2((float)point.X, (float)point.Y)))) return false;
        drag = new DragState(target, point, target.Position, target.Size, parent, rect, h, v);
        return true;
    }

    internal bool UpdateDrag(Point point) {
        if (drag is not { } d) return false;
        double left = d.Bounds.Position.X, top = d.Bounds.Position.Y;
        double right = left + d.Bounds.Size.X, bottom = top + d.Bounds.Size.Y;
        double dx = point.X - d.Start.X, dy = point.Y - d.Start.Y;
        if (dx == 0 && dy == 0) {
            bool restored = d.Target.Position != d.Position || d.Target.Size != d.Size;
            d.Target.Position = d.Position;
            d.Target.Size = d.Size;
            guideX = guideY = null;
            InvalidateVisual();
            return restored;
        }
        bool moving = d.Horizontal == 0 && d.Vertical == 0;
        if (moving || d.Horizontal < 0) left += dx;
        if (moving || d.Horizontal > 0) right += dx;
        if (moving || d.Vertical < 0) top += dy;
        if (moving || d.Vertical > 0) bottom += dy;
        if (!moving) {
            if (d.Horizontal < 0) left = Math.Min(left, right - 1);
            if (d.Horizontal > 0) right = Math.Max(right, left + 1);
            if (d.Vertical < 0) top = Math.Min(top, bottom - 1);
            if (d.Vertical > 0) bottom = Math.Max(bottom, top + 1);
        }
        guideX = guideY = null;
        if (moving || d.Horizontal != 0) {
            double[] edges = moving ? [left, (left + right) / 2, right] : [d.Horizontal < 0 ? left : right];
            var (offset, line) = Snap(edges, horizontal: true, d.Target);
            if (line.HasValue) {
                if (moving || d.Horizontal < 0) left += offset;
                if (moving || d.Horizontal > 0) right += offset;
                guideX = line;
            }
        }
        if (moving || d.Vertical != 0) {
            double[] edges = moving ? [top, (top + bottom) / 2, bottom] : [d.Vertical < 0 ? top : bottom];
            var (offset, line) = Snap(edges, horizontal: false, d.Target);
            if (line.HasValue) {
                if (moving || d.Vertical < 0) top += offset;
                if (moving || d.Vertical > 0) bottom += offset;
                guideY = line;
            }
        }
        if (!moving) {
            if (d.Horizontal < 0) left = Math.Min(left, right - 1);
            if (d.Horizontal > 0) right = Math.Max(right, left + 1);
            if (d.Vertical < 0) top = Math.Min(top, bottom - 1);
            if (d.Vertical > 0) bottom = Math.Max(bottom, top + 1);
        }
        var position = new Vector2((float)((left - d.Parent.Position.X) / d.Parent.Size.X), (float)((top - d.Parent.Position.Y) / d.Parent.Size.Y));
        var size = new Vector2((float)((right - left) / d.Parent.Size.X), (float)((bottom - top) / d.Parent.Size.Y));
        bool changed = d.Target.Position != position || d.Target.Size != size;
        d.Target.Position = position;
        d.Target.Size = size;
        InvalidateVisual();
        return changed;
    }

    private (double Offset, double? Line) Snap(double[] edges, bool horizontal, GuiObject selected) {
        double length = horizontal ? Bounds.Width : Bounds.Height;
        var lines = new List<double> { 0, length / 2, length };
        foreach (var item in Items) {
            if (item.Object == selected || IsDescendant(item.Object, selected)) continue;
            double start = horizontal ? item.Bounds.Position.X : item.Bounds.Position.Y;
            double size = horizontal ? item.Bounds.Size.X : item.Bounds.Size.Y;
            lines.Add(start); lines.Add(start + size / 2); lines.Add(start + size);
        }
        double best = SnapDistance + 1, offset = 0;
        double? line = null;
        foreach (double edge in edges) foreach (double candidate in lines) {
            double delta = candidate - edge;
            if (Math.Abs(delta) <= SnapDistance && Math.Abs(delta) < best) {
                best = Math.Abs(delta); offset = delta; line = candidate;
            }
        }
        return (offset, line);
    }

    private static bool IsDescendant(Instance node, Instance ancestor) {
        for (var parent = node.Parent; parent != null; parent = parent.Parent) if (parent == ancestor) return true;
        return false;
    }

    internal void End(bool cancel) {
        if (drag is { } d && cancel) { d.Target.Position = d.Position; d.Target.Size = d.Size; }
        drag = null;
        guideX = guideY = null;
        InvalidateVisual();
    }

    internal void Cancel() => End(true);

    private static IEnumerable<(Point Point, int Horizontal, int Vertical)> Handles(GuiLayout.Rect rect) {
        double x = rect.Position.X, y = rect.Position.Y, w = rect.Size.X, h = rect.Size.Y;
        for (int iy = -1; iy <= 1; iy++) for (int ix = -1; ix <= 1; ix++) {
            if (ix == 0 && iy == 0) continue;
            yield return (new Point(x + (ix + 1) * w / 2, y + (iy + 1) * h / 2), ix, iy);
        }
    }

    public override void Render(DrawingContext context) {
        base.Render(context);
        if (guideX is { } x) context.DrawLine(guide, new Point(x, 0), new Point(x, Bounds.Height));
        if (guideY is { } y) context.DrawLine(guide, new Point(0, y), new Point(Bounds.Width, y));
        if (target == null || !FindBounds(target, out var rect)) return;
        context.DrawRectangle(null, outline, new Rect(rect.Position.X, rect.Position.Y, rect.Size.X, rect.Size.Y));
        foreach (var (point, _, _) in Handles(rect)) {
            context.DrawRectangle(fill, outline, new Rect(point.X - HandleRadius, point.Y - HandleRadius, HandleRadius * 2, HandleRadius * 2));
        }
    }

    public void Dispose() { layout?.Dispose(); layout = null; }
}