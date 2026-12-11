using System.Numerics;
using Recubin;
using SDL3;

internal static class InputChecks {
    internal static void Run(string directory) {
        RadialFreeCamera();
        const uint window = 42;
        var app = new Application();
        var workspace = new Workspace { Parent = app };
        string path = Path.Combine(directory, "Input.cs");
        File.WriteAllText(path, """
            using System;
            using System.Threading;
            using Recubin;
            public static class Source {
                public static void Run(Workspace workspace, CancellationToken token) {
                    var app = (Application)workspace.Parent!;
                    int gameThread = Environment.CurrentManagedThreadId;
                    int presses = 0;
                    int releases = 0;
                    void Mark(string name, bool correct) {
                        if (!correct || gameThread != Environment.CurrentManagedThreadId) throw new Exception(name);
                        _ = new Cube { Name = name, Parent = workspace };
                    }
                    Action<Key> removed = _ => throw new Exception("removed callback ran");
                    app.KeyPressed += removed;
                    app.KeyPressed -= removed;
                    app.KeyPressed += _ => throw new Exception("isolated input failure");
                    app.KeyPressed += key => {
                        Mark("press" + ++presses, key == Key.A && app.IsKeyDown(key));
                        app.StartTask(async () => {
                            await app.Sleep();
                            Mark("next frame", true);
                        });
                    };
                    app.KeyReleased += key => Mark("release" + ++releases, key == Key.A && !app.IsKeyDown(key));
                    app.MouseButtonPressed += button => Mark("mouse pressed", button == MouseButton.Left && app.IsMouseButtonDown(button));
                    app.MouseButtonReleased += button => Mark("mouse released", button == MouseButton.Left && !app.IsMouseButtonDown(button));
                }
            }
            """);
        var source = new Source { Name = "Input", FilePath = path, Parent = workspace };
        var previousError = Console.Error;
        using var errors = new StringWriter();
        if (!SDL.Init(SDL.InitFlags.Events)) throw new InvalidOperationException(SDL.GetError());
        try {
            Console.SetError(errors);
            app.Scheduler.Begin();
            source.Start(app, workspace, CancellationToken.None);
            app.Scheduler.BeginFrame();
            KeyEvent(SDL.EventType.KeyDown, window + 1);
            KeyEvent(SDL.EventType.KeyDown, window, repeat: true);
            Require(!app.IsKeyDown(Key.A) && !Has("press1"), "Ignore unrelated windows and key repeats.");
            KeyEvent(SDL.EventType.KeyDown, window);
            KeyEvent(SDL.EventType.KeyDown, window);
            KeyEvent(SDL.EventType.KeyDown, window, repeat: true);
            Require(app.IsKeyDown(Key.A) && Has("press1") && !Has("press2"), "One press with the updated held state.");
            app.Scheduler.Resume();
            Require(!Has("next frame"), "An input handler's Sleep does not resume in the current frame.");

            app.Scheduler.BeginFrame();
            app.Input.BeginFrame();
            Require(app.IsKeyDown(Key.A), "The held key persists between frames.");
            KeyEvent(SDL.EventType.KeyUp, window);
            KeyEvent(SDL.EventType.KeyUp, window);
            Mouse(SDL.EventType.MouseButtonDown);
            Require(app.IsMouseButtonDown(MouseButton.Left) && Has("mouse pressed"), "Mouse button press and held state.");
            Mouse(SDL.EventType.MouseButtonUp);
            Require(!app.IsMouseButtonDown(MouseButton.Left) && Has("mouse released"), "Mouse button release and cleared state.");
            Require(!app.IsKeyDown(Key.A) && Has("release1") && !Has("release2"), "One release with the cleared held state.");
            Send(new SDL.Event { Motion = new SDL.MouseMotionEvent { Type = SDL.EventType.MouseMotion, WindowID = window, X = 13, Y = 18, XRel = 3, YRel = -2 } });
            Send(new SDL.Event { Motion = new SDL.MouseMotionEvent { Type = SDL.EventType.MouseMotion, WindowID = window, X = 14, Y = 20, XRel = 1, YRel = 2 } });
            Send(new SDL.Event { Wheel = new SDL.MouseWheelEvent { Type = SDL.EventType.MouseWheel, WindowID = window, MouseX = 14, MouseY = 20, X = 2, Y = 3 } });
            Send(new SDL.Event { Wheel = new SDL.MouseWheelEvent { Type = SDL.EventType.MouseWheel, WindowID = window, MouseX = 14, MouseY = 20, X = 1, Y = 1, Direction = SDL.MouseWheelDirection.Flipped } });
            Require(app.MousePosition == new Vector2(14, 20) && app.MouseDelta == new Vector2(4, 0) &&
                app.MouseWheelDelta == new Vector2(1, 2), "Position, motion and normalized wheel are accumulated.");
            app.Scheduler.Resume();
            Require(Has("next frame"), "An input task resumes the following frame.");
            app.Input.BeginFrame();
            Require(app.MousePosition == new Vector2(14, 20) && app.MouseDelta == Vector2.Zero &&
                app.MouseWheelDelta == Vector2.Zero, "Frame deltas reset while the position persists.");

            KeyEvent(SDL.EventType.KeyDown, window);
            Send(new SDL.Event { Window = new SDL.WindowEvent { Type = SDL.EventType.WindowFocusLost, WindowID = window } });
            Require(!app.IsKeyDown(Key.A) && Has("release2"), "Focus loss releases held inputs.");
            source.Stop();
            int faultsBefore = FaultCount();
            KeyEvent(SDL.EventType.KeyDown, window);
            KeyEvent(SDL.EventType.KeyUp, window);
            Require(FaultCount() == faultsBefore, "A stopped Source receives no further input.");
            app.Scheduler.BeginFrame();
            app.Scheduler.Resume();
            Require(!app.Scheduler.HasExecutions, "Stop removes subscriptions and releases the old execution.");
            foreach (var child in workspace.Children.Values.OfType<Cube>().ToArray()) child.Destroy();
            source.Start(app, workspace, CancellationToken.None);
            KeyEvent(SDL.EventType.KeyDown, window);
            Require(Has("press1") && !Has("press2") && FaultCount() == faultsBefore + 1, "Restart registers exactly one new callback.");
            Require(!errors.ToString().Contains("removed callback ran"), "Explicit unsubscribe removes the callback.");
            app.Scheduler.Stop();
            app.Scheduler.BeginFrame();
            app.Scheduler.Resume();
            Console.WriteLine("Input checks passed.");
        }
        finally {
            Console.SetError(previousError);
            SDL.Quit();
        }

        bool Has(string name) => workspace.Children.ContainsKey(name);
        int FaultCount() => errors.ToString().Split("isolated input failure").Length - 1;

        void KeyEvent(SDL.EventType type, uint id, bool repeat = false) =>
            Send(new SDL.Event { Key = new SDL.KeyboardEvent { Type = type, WindowID = id, Scancode = SDL.Scancode.A, Repeat = repeat } });

        void Mouse(SDL.EventType type) =>
            Send(new SDL.Event { Button = new SDL.MouseButtonEvent { Type = type, WindowID = window, Button = 1, X = 10, Y = 20 } });

        void Send(SDL.Event input) {
            Require(SDL.PushEvent(ref input), SDL.GetError());
            while (SDL.PollEvent(out var next)) app.Input.Process(next, window);
        }
    }

    private static void RadialFreeCamera() {
        var center = new Vector3(20, -30, 40);
        var camera = new Camera { Mode = CameraMode.Free, Position = center + new Vector3(100, 0, 0), MoveSpeed = 10 };
        var user = new User(camera) { GravityCenter = center };
        user.UpdateCamera(Vector3.Zero, Vector2.Zero, Vector2.Zero, 0, 1);
        Vector3 initial = camera.WorldPosition;
        user.UpdateCamera(Vector3.UnitY, Vector2.Zero, Vector2.Zero, 0, 1);
        Require(Vector3.Distance(camera.WorldPosition, initial + Vector3.UnitX * 10) < 0.001f,
            "free camera vertical movement follows radial up");
        for (int i = 0; i < 400; i++) {
            user.UpdateCamera(new Vector3(1, 0, 0), Vector2.Zero, new Vector2(0.5f, -0.2f), 0, 0.1f);
            Vector3 radial = Vector3.Normalize(camera.WorldPosition - center);
            Vector3 right = Vector3.Transform(Vector3.UnitX, camera.WorldCFrame.Rotation);
            Require(MathF.Abs(Vector3.Dot(right, radial)) < 0.001f && float.IsFinite(right.X),
                "free camera remains level while moving and rotating around gravity");
        }
        camera.WorldPosition = center;
        user.UpdateCamera(Vector3.Zero, Vector2.Zero, Vector2.Zero, 0, 1);
        Require(float.IsFinite(camera.WorldCFrame.Rotation.W), "free camera handles the gravity center");
    }

    private static void Require(bool condition, string message) {
        if (!condition) throw new InvalidOperationException(message);
    }
}
