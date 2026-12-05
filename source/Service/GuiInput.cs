using System.Numerics;

namespace Recubin;

// A click requires both press and release on the same topmost visible object.
internal sealed class GuiInput : IDisposable {
    private readonly GuiLayout layout;
    private TextButton? pressed;

    internal GuiInput(Instance root) => layout = new GuiLayout(root);

    internal void PointerButton(bool down, Vector2 position, Vector2 viewport) {
        var items = layout.GetItems(viewport);
        GuiObject? hit = null;
        for (int i = items.Count - 1; i >= 0; i--) {
            if (items[i].Bounds.Contains(position)) {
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

    internal void Cancel() => pressed = null;

    public void Dispose() => layout.Dispose();
}