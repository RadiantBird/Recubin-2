using System.Collections.Concurrent;

namespace Recubin;

internal sealed class SourceScheduler(TimeProvider timeProvider) {
    private readonly List<SourceExecution> executions = new();
    private volatile bool running;
    private int gameThread;
    private long frame;
    private bool simulationTimeEnabled;
    private double simulationTime;

    internal bool IsRunning => running;
    internal bool HasExecutions => executions.Count != 0;
    internal long Timestamp => simulationTimeEnabled
        ? (long)(simulationTime * TimeSpan.TicksPerSecond)
        : timeProvider.GetTimestamp();

    internal void UseSimulationTime() {
        simulationTime = 0;
        simulationTimeEnabled = true;
    }

    internal void AdvanceSimulationTime(double seconds) {
        if (!simulationTimeEnabled) return;
        if (!double.IsFinite(seconds) || seconds < 0) throw new ArgumentOutOfRangeException(nameof(seconds));
        simulationTime += seconds;
    }

    internal void Begin() {
        gameThread = Environment.CurrentManagedThreadId;
        running = true;
    }

    internal void Run(SourceExecution execution, Action entry) {
        CheckGameThread();
        executions.Add(execution);
        execution.Invoke(entry);
        if (execution.TryFinish()) executions.Remove(execution);
    }

    internal void BeginFrame() {
        CheckGameThread();
        frame++;
    }

    internal void Resume() {
        CheckGameThread();
        long now = Timestamp;
        for (int i = 0; i < executions.Count;) {
            var execution = executions[i];
            execution.Advance(frame, now);
            if (execution.TryFinish()) executions.RemoveAt(i);
            else i++;
        }
    }

    internal void Stop() {
        CheckGameThread();
        running = false;
        foreach (var execution in executions) execution.Stop();
    }

    internal SourceExecution Current() {
        CheckGameThread();
        if (SynchronizationContext.Current is SourceExecution execution && execution.Scheduler == this) return execution;
        throw new InvalidOperationException("This operation requires a running Source.");
    }

    internal Task Sleep(float seconds) => Current().Sleep(frame, Timestamp, seconds);

    internal double ElapsedSeconds(long start, long end) => simulationTimeEnabled
        ? (end - start) / (double)TimeSpan.TicksPerSecond
        : timeProvider.GetElapsedTime(start, end).TotalSeconds;

    private void CheckGameThread() {
        if (Environment.CurrentManagedThreadId != gameThread) {
            throw new InvalidOperationException("Source scheduling requires the game thread.");
        }
    }
}

internal sealed class SourceExecution : SynchronizationContext {
    private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> posted = new();
    private readonly List<Task> tasks = new();
    private readonly List<SleepRequest> sleeps = new();
    private readonly HashSet<TextButton> buttons = new();
    private readonly CancellationTokenSource cancellation = new();
    private readonly CancellationTokenRegistration shutdown;
    private readonly object stopLock = new();
    private readonly Source source;
    private readonly ApplicationInput input;
    private readonly string path;
    private Task? stopping;
    private volatile bool finished;

    internal SourceExecution(Application app, Source source, string path, CancellationToken shutdownToken) {
        Scheduler = app.Scheduler;
        input = app.Input;
        this.source = source;
        this.path = path;
        shutdown = shutdownToken.UnsafeRegister(static state => ((SourceExecution)state!).Stop(), this);
    }

    internal SourceScheduler Scheduler { get; }
    internal CancellationToken Token => cancellation.Token;
    internal System.Runtime.Loader.AssemblyLoadContext? LoadContext { get; set; }

    public override void Post(SendOrPostCallback callback, object? state) {
        if (!finished) posted.Enqueue((callback, state));
    }

    internal void Stop() {
        lock (stopLock) {
            if (!finished) stopping ??= cancellation.CancelAsync();
        }
    }

    internal void Invoke(Action action) {
        var previous = Current;
        SetSynchronizationContext(this);
        try {
            action();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) {
        }
        catch (Exception ex) {
            source.Report(path, ex.ToString());
        }
        finally {
            SetSynchronizationContext(previous);
        }
    }

    internal void TrackButton(TextButton button) => buttons.Add(button);
    internal void UntrackButton(TextButton button) => buttons.Remove(button);

    internal void StartTask(Func<Task> operation) {
        Token.ThrowIfCancellationRequested();
        tasks.Add(operation() ?? throw new InvalidOperationException("A Source task must return a Task."));
    }

    internal Task Sleep(long frame, long now, float seconds) {
        if (!float.IsFinite(seconds) || seconds < 0) throw new ArgumentOutOfRangeException(nameof(seconds));
        if (Token.IsCancellationRequested) return Task.FromCanceled(Token);
        var completion = new TaskCompletionSource();
        sleeps.Add(new SleepRequest(frame, now, seconds, completion));
        return completion.Task;
    }

    internal void Advance(long frame, long now) {
        int postedCount = posted.Count;
        List<SleepRequest>? ready = null;
        sleeps.RemoveAll(sleep => {
            if (sleep.Frame >= frame || (!Token.IsCancellationRequested &&
                Scheduler.ElapsedSeconds(sleep.Start, now) < sleep.Seconds)) return false;
            (ready ??= new()).Add(sleep);
            return true;
        });

        if (postedCount == 0 && ready == null) return;
        Invoke(() => {
            if (ready != null) {
                foreach (var sleep in ready) {
                    if (Token.IsCancellationRequested) sleep.Completion.SetCanceled(Token);
                    else sleep.Completion.SetResult();
                }
            }
            for (int i = 0; i < postedCount && posted.TryDequeue(out var work); i++) {
                Invoke(() => work.Callback(work.State));
            }
        });
    }

    internal bool TryFinish() {
        tasks.RemoveAll(task => {
            if (task.Exception is { } error) source.Report(path, error.ToString());
            return task.IsCompleted;
        });
        if (cancellation.IsCancellationRequested) {
            input.Unsubscribe(this);
            foreach (var button in buttons) button.RemoveHandlers(this);
            buttons.Clear();
        }
        if (tasks.Count != 0 || input.HasSubscriptions(this) || buttons.Count != 0) return false;

        lock (stopLock) {
            if (stopping is { IsCompleted: false }) return false;
            finished = true;
        }

        if (stopping?.Exception is { } error) source.Report(path, error.ToString());
        shutdown.Dispose();
        cancellation.Dispose();
        sleeps.Clear();
        posted.Clear();
        LoadContext?.Unload();
        LoadContext = null;
        source.Finished(this);
        return true;
    }

    private sealed record SleepRequest(long Frame, long Start, float Seconds, TaskCompletionSource Completion);
}
