using System.Numerics;

namespace Recubin;

// Position and size are fractions of the nearest GUI parent's rectangle.
public class ScreenGui : Instance {
    private bool enabled = true;
    public bool Enabled { get => enabled; set { if (enabled != value) { enabled = value; GuiObject.InvalidateLayout(); } } }
}

public abstract class GuiObject : Instance {
    internal static long LayoutVersion;
    internal static void InvalidateLayout() => LayoutVersion++;

    private Vector2 position;
    private Vector2 size = new(0.25f, 0.15f);
    private float transparency;

    public Vector2 Position {
        get => position;
        set {
            if (!float.IsFinite(value.X) || !float.IsFinite(value.Y)) throw new ArgumentException("Position must be finite.");
            if (position != value) { position = value; InvalidateLayout(); }
        }
    }

    public Vector2 Size {
        get => size;
        set {
            if (!float.IsFinite(value.X) || !float.IsFinite(value.Y) || value.X < 0 || value.Y < 0)
                throw new ArgumentException("Size must be finite and nonnegative.");
            if (size != value) { size = value; InvalidateLayout(); }
        }
    }

    public Color3 BackgroundColor { get; set; } = new(1, 1, 1);
    public float BackgroundTransparency {
        get => transparency;
        set {
            if (!float.IsFinite(value)) throw new ArgumentException("Transparency must be finite.");
            transparency = Math.Clamp(value, 0, 1);
        }
    }
    private bool visible = true;
    public bool Visible { get => visible; set { if (visible != value) { visible = value; InvalidateLayout(); } } }
}

public class Frame : GuiObject {
}

public abstract class GuiText : GuiObject {
    private float textSize = 24;

    public string Text { get; set; } = "";
    public Color3 TextColor { get; set; } = new(0, 0, 0);
    public float TextSize {
        get => textSize;
        set {
            if (!float.IsFinite(value) || value <= 0) throw new ArgumentException("TextSize must be positive and finite.");
            textSize = value;
        }
    }
}

public class TextLabel : GuiText {
}

public class TextButton : GuiText {
    private readonly List<(SourceExecution? Source, Action Handler)> handlers = new();

    public event Action Clicked {
        add {
            ArgumentNullException.ThrowIfNull(value);
            var source = SynchronizationContext.Current as SourceExecution;
            source?.Token.ThrowIfCancellationRequested();
            handlers.Add((source, value));
            source?.TrackButton(this);
        }
        remove {
            var source = SynchronizationContext.Current as SourceExecution;
            int index = handlers.FindLastIndex(item => item.Source == source && item.Handler == value);
            if (index < 0) return;
            handlers.RemoveAt(index);
            if (source != null && !handlers.Exists(item => item.Source == source)) source.UntrackButton(this);
        }
    }

    internal void RemoveHandlers(SourceExecution source) => handlers.RemoveAll(item => item.Source == source);

    internal void Activate() {
        foreach (var (source, handler) in handlers.ToArray()) {
            if (source == null) {
                try { handler(); }
                catch (Exception ex) { Console.Error.WriteLine(ex); }
            } else if (!source.Token.IsCancellationRequested) {
                source.Invoke(handler);
            }
        }
    }
}