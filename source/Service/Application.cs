namespace Recubin;

public class Application : Service {
    internal SourceScheduler Scheduler { get; }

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
