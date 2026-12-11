using System.Numerics;

namespace Recubin;

// A click requires both press and release on the same topmost visible object.
internal sealed class GuiInput : IDisposable {
    private readonly GuiLayout layout;
    private TextButton? pressed;
    private TextButton? hovered;
    internal bool PointerOverGui { get; private set; }
    private ScrollingFrame? dragging;
    private bool draggingVertical;

    internal GuiInput(Instance root) => layout = new GuiLayout(root);

    internal void PointerButton(bool down, Vector2 position, Vector2 viewport) {
        UpdateHover(position, viewport);
        var items = layout.GetItems(viewport);
        if (down) {
            for (int i = items.Count - 1; i >= 0; i--) {
                if (items[i].Object is ScrollingFrame frame && items[i].Clip.Contains(position) &&
                    ScrollBarHit(frame, items[i].Bounds, position, out bool vertical, out bool corner)) {
                    pressed = null;
                    if (!corner) {
                        dragging = frame;
                        draggingVertical = vertical;
                        DragTo(frame, position, items[i].Bounds, vertical);
                    }
                    return;
                }
            }
        } else if (dragging != null) {
            dragging = null;
            pressed = null;
            return;
        }
        GuiObject? hit = null;
        for (int i = items.Count - 1; i >= 0; i--) {
            if (items[i].Clip.Contains(position) && items[i].Bounds.Contains(position)) {
                hit = items[i].Object;
                break;
            }
        }
        if (down) {
            pressed = hit as TextButton;
        } else {
            var target = pressed;
            pressed = null;
            if (target != null && ReferenceEquals(target, hit)) target.Activate();
        }
    }

    internal void PointerMove(Vector2 position, Vector2 viewport) {
        UpdateHover(position, viewport);
        if (dragging == null) return;
        foreach (var item in layout.GetItems(viewport)) {
            if (ReferenceEquals(item.Object, dragging)) {
                DragTo(dragging, position, item.Bounds, draggingVertical);
                break;
            }
        }
    }

    private void UpdateHover(Vector2 position, Vector2 viewport) {
        var items = layout.GetItems(viewport);
        TextButton? next = null;
        for (int i = items.Count - 1; i >= 0; i--) {
            if (!items[i].Clip.Contains(position) || !items[i].Bounds.Contains(position)) continue;
            next = items[i].Object as TextButton;
            break;
        }
        PointerOverGui = next != null;
        if (ReferenceEquals(hovered, next)) return;
        hovered?.SetHovered(false);
        hovered = next;
        hovered?.SetHovered(true);
    }

    internal bool Wheel(Vector2 delta, Vector2 position, Vector2 viewport, bool shift = false) {
        var items = layout.GetItems(viewport);
        for (int i = items.Count - 1; i >= 0; i--) {
            if (items[i].Object is not ScrollingFrame frame || !items[i].Clip.Contains(position) || !items[i].Bounds.Contains(position)) continue;
            bool redirect = frame.HorizontalScrollEnabled && (shift || !frame.VerticalScrollEnabled);
            float horizontal = delta.X != 0 || !redirect ? delta.X : delta.Y;
            Vector2 movement = new(frame.HorizontalScrollEnabled ? -horizontal * 40 : 0,
                frame.VerticalScrollEnabled && !redirect ? -delta.Y * 40 : 0);
            frame.SetCanvasPosition(frame.CanvasPosition + movement, items[i].Bounds.Size);
            return true;
        }
        return false;
    }

    private static bool ScrollBarHit(ScrollingFrame frame, GuiLayout.Rect bounds, Vector2 point, out bool vertical, out bool corner) {
        float thickness = frame.ScrollBarThickness;
        corner = false;
        if (!bounds.Contains(point)) { vertical = false; return false; }
        vertical = frame.VerticalScrollEnabled && frame.CanvasSize.Y > 1 && point.X >= bounds.Position.X + bounds.Size.X - thickness;
        bool horizontal = frame.HorizontalScrollEnabled && frame.CanvasSize.X > 1 && point.Y >= bounds.Position.Y + bounds.Size.Y - thickness;
        corner = vertical && horizontal;
        return vertical || horizontal;
    }

    private static void DragTo(ScrollingFrame frame, Vector2 point, GuiLayout.Rect bounds, bool vertical) {
        Vector2 offset = frame.CanvasPosition;
        Vector2 viewport = bounds.Size;
        if (vertical) {
            float corner = frame.HorizontalScrollEnabled && frame.CanvasSize.X > 1 ? frame.ScrollBarThickness : 0;
            float track = MathF.Max(1, bounds.Size.Y - corner);
            float max = bounds.Size.Y * (frame.CanvasSize.Y - 1);
            offset.Y = Math.Clamp((point.Y - bounds.Position.Y) / track, 0, 1) * max;
        } else {
            float corner = frame.VerticalScrollEnabled && frame.CanvasSize.Y > 1 ? frame.ScrollBarThickness : 0;
            float track = MathF.Max(1, bounds.Size.X - corner);
            float max = bounds.Size.X * (frame.CanvasSize.X - 1);
            offset.X = Math.Clamp((point.X - bounds.Position.X) / track, 0, 1) * max;
        }
        frame.SetCanvasPosition(offset, viewport);
    }

    internal void Cancel() {
        pressed = null;
        dragging = null;
        hovered?.SetHovered(false);
        hovered = null;
    }

    public void Dispose() => layout.Dispose();
}
