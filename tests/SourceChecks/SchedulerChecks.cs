using System.Diagnostics;
using Recubin;

internal static class SchedulerChecks {
    internal static void Run(string directory) {
        var clock = new ManualClock();
        var app = new Application(clock);
        var workspace = new Workspace { Name = "Workspace", Parent = app };
        Require(!app.IsRunning(), "Loading a scene leaves the app stopped.");
        app.Scheduler.Begin();

        RunSource("Async", """
            using System;
            using System.Runtime.Loader;
            using System.Threading;
            using System.Threading.Tasks;
            using Recubin;
            public static class Source {
                public static void Run(Workspace workspace, CancellationToken token) {
                    var app = (Application)workspace.Parent!;
                    int gameThread = Environment.CurrentManagedThreadId;
                    AssemblyLoadContext.GetLoadContext(typeof(Source).Assembly)!.Unloading +=
                        _ => AppContext.SetData("Recubin.SourceChecks.Unloaded", true);
                    void Mark(string name) {
                        if (Environment.CurrentManagedThreadId != gameThread) throw new Exception("Wrong game thread.");
                        _ = new Cube { Name = name, Parent = workspace };
                    }
                    app.StartTask(async () => {
                        Mark("First starting");
                        await app.Sleep();
                        Mark("First frame");
                        await app.Sleep(0);
                        Mark("Second frame");
                    });
                    app.StartTask(async () => {
                        Mark("Second starting");
                        await app.Sleep(1);
                        Mark("One second");
                    });
                    app.StartTask(async () => {
                        await Task.Yield();
                        await Task.Delay(15, token);
                        Mark("Standard await");
                    });
                }
            }
            """);
        Require(app.IsRunning() && Has("First starting") && Has("Second starting") && !Has("First frame"),
            "Parallel tasks start without blocking Run.");
        Require(AppContext.GetData("Recubin.SourceChecks.Unloaded") == null, "An active task keeps its load context.");
        AdvanceFrame();
        Require(Has("First frame") && !Has("Second frame") && !Has("One second"),
            "Sleep(0) resumes once per frame and timed Sleep is pending.");
        clock.Now = 999;
        AdvanceFrame();
        Require(Has("Second frame") && !Has("One second"), "Timed Sleep waits for a full second.");
        clock.Now = 1000;
        AdvanceFrame();
        Require(Has("One second"), "Timed Sleep resumes at one engine second.");
        PumpUntil(() => Has("Standard await") && !app.Scheduler.HasExecutions);
        Require(AppContext.GetData("Recubin.SourceChecks.Unloaded") is true, "Completed tasks release their load context.");
        AppContext.SetData("Recubin.SourceChecks.Unloaded", null);

        var previousError = Console.Error;
        using var errors = new StringWriter();
        Console.SetError(errors);
        try {
            var canceled = RunSource("Canceled", """
                using System.Threading;
                using Recubin;
                public static class Source {
                    public static void Run(Workspace workspace, CancellationToken token) {
                        var app = (Application)workspace.Parent!;
                        app.StartTask(async () => {
                            try { await app.Sleep(60); }
                            finally {
                                if (token.IsCancellationRequested) _ = new Cube { Name = "Canceled", Parent = workspace };
                            }
                        });
                    }
                }
                """);
            var faulted = RunSource("Faulted", """
                using System;
                using System.Threading;
                using Recubin;
                public static class Source {
                    public static void Run(Workspace workspace, CancellationToken token) {
                        var app = (Application)workspace.Parent!;
                        app.StartTask(async () => {
                            await app.Sleep();
                            throw new InvalidOperationException("async source failure");
                        });
                    }
                }
                """);
            canceled.Stop();
            PumpUntil(() => Has("Canceled") && !app.Scheduler.HasExecutions);
            Require(errors.ToString().Contains($"Source '{faulted.Name}'") && errors.ToString().Contains("async source failure"),
                "An async failure is reported with its Source identity.");
            Require(!errors.ToString().Contains("Source 'Canceled'"), "Cooperative cancellation stays quiet.");
        }
        finally {
            Console.SetError(previousError);
            app.Scheduler.Stop();
        }
        Require(!app.IsRunning(), "Application reports the end of playback.");
        Console.WriteLine("Scheduler checks passed.");

        Source RunSource(string name, string code) {
            string path = Path.Combine(directory, name + ".cs");
            File.WriteAllText(path, code);
            var source = new Source { Name = name, FilePath = path, Parent = workspace };
            source.Start(app, workspace, CancellationToken.None);
            return source;
        }

        void AdvanceFrame() {
            app.Scheduler.BeginFrame();
            app.Scheduler.Resume();
        }

        bool Has(string name) => workspace.Children.ContainsKey(name);

        void PumpUntil(Func<bool> condition) {
            long start = Stopwatch.GetTimestamp();
            while (!condition() && Stopwatch.GetElapsedTime(start).TotalSeconds < 5) {
                AdvanceFrame();
                if (!condition()) Thread.Sleep(5);
            }
            Require(condition(), "Expected game-thread continuation did not complete.");
        }
    }

    private static void Require(bool condition, string message) {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class ManualClock : TimeProvider {
        internal long Now { get; set; }
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Now;
    }
}
