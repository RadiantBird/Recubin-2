using System.Numerics;
using SDL3;

namespace Recubin;

internal sealed class ApplicationInput {
    private readonly HashSet<Key> keys = new();
    private readonly HashSet<MouseButton> buttons = new();
    private Vector2 pendingRightDragDelta;
    private Vector2 pendingMouseWheelDelta;
    internal readonly Signal<Key> KeyPressed = new();
    internal readonly Signal<Key> KeyReleased = new();
    internal readonly Signal<MouseButton> MouseButtonPressed = new();
    internal readonly Signal<MouseButton> MouseButtonReleased = new();

    internal Vector2 MousePosition { get; set; }
    internal bool PointerOverGui { get; set; }
    internal Vector2 MouseDelta { get; private set; }
    internal Vector2 MouseWheelDelta { get; private set; }

    internal bool IsKeyDown(Key key) => keys.Contains(key);
    internal bool IsMouseButtonDown(MouseButton button) => buttons.Contains(button);

    internal Vector2 TakeRightDragDelta() {
        Vector2 delta = pendingRightDragDelta;
        pendingRightDragDelta = Vector2.Zero;
        return delta;
    }

    internal Vector2 TakeMouseWheelDelta() {
        Vector2 delta = pendingMouseWheelDelta;
        pendingMouseWheelDelta = Vector2.Zero;
        return delta;
    }

    internal void ConsumeMouseWheelDelta(Vector2 delta) => pendingMouseWheelDelta -= delta;

    internal void BeginFrame() {
        MouseDelta = Vector2.Zero;
        MouseWheelDelta = Vector2.Zero;
    }

    internal void Process(SDL.Event input, uint windowId) {
        switch ((SDL.EventType)input.Type) {
            case SDL.EventType.KeyDown or SDL.EventType.KeyUp when input.Key.WindowID == windowId:
                if (input.Key.Repeat || MapKey(input.Key.Scancode) is not { } key) break;
                if (input.Type == (uint)SDL.EventType.KeyDown) {
                    if (keys.Add(key)) {
                        if (TerrainProfile.Enabled) TerrainProfile.Record($"key_down/{key}");
                        using var timing = key == Key.R ? TerrainProfile.Measure("input_r_dispatch") : default;
                        KeyPressed.Dispatch(key);
                    }
                } else if (keys.Remove(key)) {
                    if (TerrainProfile.Enabled) TerrainProfile.Record($"key_up/{key}");
                    KeyReleased.Dispatch(key);
                }
                break;
            case SDL.EventType.MouseButtonDown or SDL.EventType.MouseButtonUp when input.Button.WindowID == windowId:
                MousePosition = new Vector2(input.Button.X, input.Button.Y);
                if (MapButton(input.Button.Button) is not { } button) break;
                if (input.Type == (uint)SDL.EventType.MouseButtonDown) {
                    if (buttons.Add(button)) MouseButtonPressed.Dispatch(button);
                } else if (buttons.Remove(button)) MouseButtonReleased.Dispatch(button);
                break;
            case SDL.EventType.MouseMotion when input.Motion.WindowID == windowId:
                MousePosition = new Vector2(input.Motion.X, input.Motion.Y);
                var motion = new Vector2(input.Motion.XRel, input.Motion.YRel);
                MouseDelta += motion;
                if (buttons.Contains(MouseButton.Right)) pendingRightDragDelta += motion;
                break;
            case SDL.EventType.MouseWheel when input.Wheel.WindowID == windowId:
                MousePosition = new Vector2(input.Wheel.MouseX, input.Wheel.MouseY);
                var wheel = new Vector2(input.Wheel.X, input.Wheel.Y);
                if (input.Wheel.Direction == SDL.MouseWheelDirection.Flipped) wheel = -wheel;
                MouseWheelDelta += wheel;
                pendingMouseWheelDelta += wheel;
                break;
            case SDL.EventType.WindowFocusLost when input.Window.WindowID == windowId:
                var releasedKeys = keys.ToArray();
                var releasedButtons = buttons.ToArray();
                keys.Clear();
                buttons.Clear();
                pendingRightDragDelta = Vector2.Zero;
                pendingMouseWheelDelta = Vector2.Zero;
                foreach (var released in releasedKeys) KeyReleased.Dispatch(released);
                foreach (var released in releasedButtons) MouseButtonReleased.Dispatch(released);
                break;
        }
    }

    internal bool HasSubscriptions(SourceExecution source) =>
        KeyPressed.Contains(source) || KeyReleased.Contains(source) ||
        MouseButtonPressed.Contains(source) || MouseButtonReleased.Contains(source);

    internal void Unsubscribe(SourceExecution source) {
        KeyPressed.RemoveAll(source);
        KeyReleased.RemoveAll(source);
        MouseButtonPressed.RemoveAll(source);
        MouseButtonReleased.RemoveAll(source);
    }

    private static Key? MapKey(SDL.Scancode code) => code switch {
        >= SDL.Scancode.A and <= SDL.Scancode.Z => Key.A + (code - SDL.Scancode.A),
        >= SDL.Scancode.Alpha1 and <= SDL.Scancode.Alpha0 => Key.Digit1 + (code - SDL.Scancode.Alpha1),
        >= SDL.Scancode.F1 and <= SDL.Scancode.F12 => Key.F1 + (code - SDL.Scancode.F1),
        SDL.Scancode.Return => Key.Enter,
        SDL.Scancode.LShift => Key.LeftShift,
        SDL.Scancode.RShift => Key.RightShift,
        SDL.Scancode.LCtrl => Key.LeftControl,
        SDL.Scancode.RCtrl => Key.RightControl,
        SDL.Scancode.LAlt => Key.LeftAlt,
        SDL.Scancode.RAlt => Key.RightAlt,
        SDL.Scancode.LGUI => Key.LeftSuper,
        SDL.Scancode.RGUI => Key.RightSuper,
        SDL.Scancode.Pageup => Key.PageUp,
        SDL.Scancode.Pagedown => Key.PageDown,
        SDL.Scancode.Capslock => Key.CapsLock,
        SDL.Scancode.NumLockClear => Key.NumLock,
        SDL.Scancode.Scrolllock => Key.ScrollLock,
        SDL.Scancode.Printscreen => Key.PrintScreen,
        SDL.Scancode.Leftbracket => Key.LeftBracket,
        SDL.Scancode.Rightbracket => Key.RightBracket,
        SDL.Scancode.Escape => Key.Escape,
        SDL.Scancode.Backspace => Key.Backspace,
        SDL.Scancode.Tab => Key.Tab,
        SDL.Scancode.Space => Key.Space,
        SDL.Scancode.Left => Key.Left,
        SDL.Scancode.Right => Key.Right,
        SDL.Scancode.Up => Key.Up,
        SDL.Scancode.Down => Key.Down,
        SDL.Scancode.Insert => Key.Insert,
        SDL.Scancode.Delete => Key.Delete,
        SDL.Scancode.Home => Key.Home,
        SDL.Scancode.End => Key.End,
        SDL.Scancode.Pause => Key.Pause,
        SDL.Scancode.Minus => Key.Minus,
        SDL.Scancode.Equals => Key.Equals,
        SDL.Scancode.Backslash => Key.Backslash,
        SDL.Scancode.Semicolon => Key.Semicolon,
        SDL.Scancode.Apostrophe => Key.Apostrophe,
        SDL.Scancode.Grave => Key.Grave,
        SDL.Scancode.Comma => Key.Comma,
        SDL.Scancode.Period => Key.Period,
        SDL.Scancode.Slash => Key.Slash,
        _ => null
    };

    private static MouseButton? MapButton(byte button) => button switch {
        1 => MouseButton.Left,
        2 => MouseButton.Middle,
        3 => MouseButton.Right,
        4 => MouseButton.X1,
        5 => MouseButton.X2,
        _ => null
    };

    internal sealed class Signal<T> {
        private readonly List<(SourceExecution Source, Action<T> Handler)> subscriptions = new();

        internal void Add(SourceExecution source, Action<T> handler) {
            source.Token.ThrowIfCancellationRequested();
            subscriptions.Add((source, handler));
        }

        internal void Remove(SourceExecution source, Action<T> handler) {
            int index = subscriptions.LastIndexOf((source, handler));
            if (index >= 0) subscriptions.RemoveAt(index);
        }

        internal bool Contains(SourceExecution source) => subscriptions.Exists(item => item.Source == source);
        internal void RemoveAll(SourceExecution source) => subscriptions.RemoveAll(item => item.Source == source);

        internal void Dispatch(T value) {
            if (subscriptions.Count == 0) return;
            foreach (var (source, handler) in subscriptions.ToArray()) {
                if (!source.Token.IsCancellationRequested) source.Invoke(() => handler(value));
            }
        }
    }
}
