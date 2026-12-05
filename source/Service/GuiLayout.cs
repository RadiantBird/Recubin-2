using System.Numerics;

namespace Recubin;

// Shared pixel layout for rendering, hit testing and editor manipulation.
internal sealed class GuiLayout : IDisposable {
    internal readonly record struct Rect(Vector2 Position, Vector2 Size) {
        internal bool Contains(Vector2 point) =>
            point.X >= Position.X && point.Y >= Position.Y &&
            point.X < Position.X + Size.X && point.Y < Position.Y + Size.Y;
    }

    internal readonly record struct Item(GuiObject Object, Rect Bounds);

    private readonly Instance root;
    private readonly List<Item> items = new();
    private bool treeDirty = true;
    private long version = -1;
    private Vector2 viewport;

    internal GuiLayout(Instance root) {
        this.root = root;
        Instance.TreeChanged += OnTreeChanged;
    }

    private void OnTreeChanged(Instance? oldParent, Instance? newParent) {
        if (IsInside(oldParent) || IsInside(newParent)) treeDirty = true;
    }

    private bool IsInside(Instance? node) {
        for (; node != null; node = node.Parent) if (node == root) return true;
        return false;
    }

    internal IReadOnlyList<Item> GetItems(Vector2 size) {
        if (size.X < 0 || size.Y < 0 || !float.IsFinite(size.X) || !float.IsFinite(size.Y))
            throw new ArgumentException("Viewport size must be finite and nonnegative.", nameof(size));
        if (treeDirty || version != GuiObject.LayoutVersion || viewport != size) {
            items.Clear();
            traversalViewport = size;
            Collect(root, new Rect(Vector2.Zero, size), false, true);
            viewport = size;
            version = GuiObject.LayoutVersion;
            treeDirty = false;
        }
        return items;
    }

    private void Collect(Instance node, Rect parent, bool inScreen, bool visible) {
        if (node is ScreenGui screen) {
            inScreen = true;
            visible = visible && screen.Enabled;
            parent = new Rect(Vector2.Zero, traversalViewport);
        } else if (node is GuiObject gui && inScreen) {
            visible = visible && gui.Visible;
            var bounds = new Rect(parent.Position + parent.Size * gui.Position, parent.Size * gui.Size);
            parent = bounds;
            if (visible) items.Add(new Item(gui, bounds));
        }
        if (!visible) return;
        foreach (var child in node.Children.Values) Collect(child, parent, inScreen, visible);
    }

    private Vector2 traversalViewport;

    public void Dispose() => Instance.TreeChanged -= OnTreeChanged;
}