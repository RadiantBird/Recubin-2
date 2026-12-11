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

/// <summary>A clipped GUI viewport whose children are positioned in a scrollable canvas.</summary>
public sealed class ScrollingFrame : GuiObject {
    private Vector2 canvasSize = Vector2.One;
    private Vector2 canvasPosition;
    private float scrollBarThickness = 12;
    private bool horizontalScrollEnabled = true, verticalScrollEnabled = true;

    public Vector2 CanvasSize {
        get => canvasSize;
        set {
            if (!float.IsFinite(value.X) || !float.IsFinite(value.Y) || value.X < 1 || value.Y < 1)
                throw new ArgumentException("CanvasSize must contain finite multipliers of at least one.");
            if (canvasSize != value) { canvasSize = value; ClampCanvasPosition(); InvalidateLayout(); }
        }
    }
    /// <summary>Scroll offset in screen pixels, clamped to the canvas extent.</summary>
    public Vector2 CanvasPosition {
        get => canvasPosition;
        set {
            if (!float.IsFinite(value.X) || !float.IsFinite(value.Y)) throw new ArgumentException("CanvasPosition must be finite.");
            canvasPosition = Vector2.Max(Vector2.Zero, value);
            InvalidateLayout();
        }
    }
    public float ScrollBarThickness {
        get => scrollBarThickness;
        set { if (!float.IsFinite(value) || value < 0) throw new ArgumentOutOfRangeException(nameof(value)); scrollBarThickness = value; InvalidateLayout(); }
    }
    public bool HorizontalScrollEnabled { get => horizontalScrollEnabled; set { horizontalScrollEnabled = value; InvalidateLayout(); } }
    public bool VerticalScrollEnabled { get => verticalScrollEnabled; set { verticalScrollEnabled = value; InvalidateLayout(); } }

    internal void SetCanvasPosition(Vector2 value, Vector2 viewport) {
        Vector2 max = new(horizontalScrollEnabled ? MathF.Max(0, viewport.X * (canvasSize.X - 1)) : 0,
            verticalScrollEnabled ? MathF.Max(0, viewport.Y * (canvasSize.Y - 1)) : 0);
        Vector2 next = Vector2.Clamp(value, Vector2.Zero, max);
        if (canvasPosition != next) { canvasPosition = next; InvalidateLayout(); }
    }
    private void ClampCanvasPosition() => canvasPosition = Vector2.Max(Vector2.Zero, canvasPosition);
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
    private readonly List<(SourceExecution? Source, Action Handler)> enteredHandlers = new();
    private readonly List<(SourceExecution? Source, Action Handler)> leftHandlers = new();
    private bool hovered;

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

    public event Action MouseEntered {
        add => AddHandler(enteredHandlers, value);
        remove => RemoveHandler(enteredHandlers, value);
    }

    public event Action MouseLeft {
        add => AddHandler(leftHandlers, value);
        remove => RemoveHandler(leftHandlers, value);
    }

    private void AddHandler(List<(SourceExecution? Source, Action Handler)> target, Action handler) {
        ArgumentNullException.ThrowIfNull(handler);
        var source = SynchronizationContext.Current as SourceExecution;
        source?.Token.ThrowIfCancellationRequested();
        target.Add((source, handler));
        source?.TrackButton(this);
    }

    private static void RemoveHandler(List<(SourceExecution? Source, Action Handler)> target, Action handler) {
        var source = SynchronizationContext.Current as SourceExecution;
        int index = target.FindLastIndex(item => item.Source == source && item.Handler == handler);
        if (index >= 0) target.RemoveAt(index);
    }

    internal void RemoveHandlers(SourceExecution source) {
        handlers.RemoveAll(item => item.Source == source);
        enteredHandlers.RemoveAll(item => item.Source == source);
        leftHandlers.RemoveAll(item => item.Source == source);
    }

    internal void SetHovered(bool value) {
        if (hovered == value) return;
        hovered = value;
        foreach (var (source, handler) in (value ? enteredHandlers : leftHandlers).ToArray()) {
            if (source == null) {
                try { handler(); }
                catch (Exception ex) { Console.Error.WriteLine(ex); }
            } else if (!source.Token.IsCancellationRequested) {
                source.Invoke(handler);
            }
        }
    }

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
