using System.Numerics;

namespace Recubin;

public class Application : Service {
    internal SourceScheduler Scheduler { get; }
    internal ApplicationInput Input { get; } = new();
    internal AudioPlayer? AudioPlayer { get; set; }

    public bool IsKeyDown(Key key) => Input.IsKeyDown(key);
    public bool IsMouseButtonDown(MouseButton button) => Input.IsMouseButtonDown(button);

    public Vector2 MousePosition => Input.MousePosition;
    public bool IsPointerOverGui => Input.PointerOverGui;
    public Vector2 MouseDelta => Input.MouseDelta;
    public Vector2 MouseWheelDelta => Input.MouseWheelDelta;

    public event Action<Key> KeyPressed {
        add { if (value != null) Input.KeyPressed.Add(Scheduler.Current(), value); }
        remove { if (value != null) Input.KeyPressed.Remove(Scheduler.Current(), value); }
    }

    public event Action<Key> KeyReleased {
        add { if (value != null) Input.KeyReleased.Add(Scheduler.Current(), value); }
        remove { if (value != null) Input.KeyReleased.Remove(Scheduler.Current(), value); }
    }

    public event Action<MouseButton> MouseButtonPressed {
        add { if (value != null) Input.MouseButtonPressed.Add(Scheduler.Current(), value); }
        remove { if (value != null) Input.MouseButtonPressed.Remove(Scheduler.Current(), value); }
    }

    public event Action<MouseButton> MouseButtonReleased {
        add { if (value != null) Input.MouseButtonReleased.Add(Scheduler.Current(), value); }
        remove { if (value != null) Input.MouseButtonReleased.Remove(Scheduler.Current(), value); }
    }

    public Application() : this(TimeProvider.System) {
    }

    internal Application(TimeProvider timeProvider) {
        Scheduler = new SourceScheduler(timeProvider);
    }

    public bool IsRunning() => Scheduler.IsRunning;

    public Task Sleep(float time_s = 0.0f) => Scheduler.Sleep(time_s);

    public void StartTask(Func<Task> operation) {
        ArgumentNullException.ThrowIfNull(operation);
        Scheduler.Current().StartTask(operation);
    }
}
