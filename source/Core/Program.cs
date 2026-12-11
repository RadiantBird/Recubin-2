using SDL3;
using System.Diagnostics;
using System.Numerics;

// "Unlock the Dreams"
// @RadiantBird presents
// Recubin 2

namespace Recubin;

internal static class Program {
    public static int Main(string[] args) => Run(args, CancellationToken.None);

    internal static int Run(string[] args, CancellationToken cancellationToken) {
        try {
            using var profile = TerrainProfile.Start();
            var (path, timeScale, skipWater) = ParseArguments(args);
            Application scene;
            using (TerrainProfile.Measure("scene_load")) {
                scene = path == null ? new Application() : new FileManager().Load(path);
            }

            cancellationToken.ThrowIfCancellationRequested();
            using var heartbeat = new Heartbeat();
            heartbeat.Pulse();
            using var audio = new AudioPlayer();
            scene.AudioPlayer = audio;
            scene.Scheduler.UseSimulationTime();
            scene.Scheduler.Begin();
            try {
                (Workspace workspace, Camera camera, User user) started;
                using (TerrainProfile.Measure("scene_start")) {
                    started = path == null ? CreateDemo() : StartScene(scene, path, cancellationToken, heartbeat);
                }
                var (workspace, camera, user) = started;
                cancellationToken.ThrowIfCancellationRequested();
                using var physics = new PhysicsEngine(workspace);
                using var renderer = new RenderEngine(workspace, camera, user);
                using var guiInput = new GuiInput(scene);
                using (TerrainProfile.Measure("renderer_init")) renderer.init(vsync: false);
                if (SDL.GetMouseFocus() == renderer.Window) {
                    SDL.GetMouseState(out float x, out float y);
                    scene.Input.MousePosition = new Vector2(x, y);
                }

                double updateInterval = PhysicsEngine.StepDuration / timeScale;
                const double drawInterval = 1.0 / 60;
                const double slowDrawInterval = 1;
                var clock = Stopwatch.StartNew();
                double nextUpdate = 0, nextDraw = 0, lastDraw = double.NegativeInfinity;
                double lastUpdate = 0;
                var updateAccumulator = new FixedStepAccumulator();
                bool skippingWater = false;
                while (!cancellationToken.IsCancellationRequested) {
                    heartbeat.Pulse();
                    double now = clock.Elapsed.TotalSeconds;
                    if (!renderer.pollEvents(scene.Input, guiInput)) break;
                    int steps = updateAccumulator.Accumulate(now - lastUpdate, timeScale);
                    lastUpdate = now;
                    if (now >= nextUpdate) {
                        nextUpdate = now + updateInterval;
                    }
                    for (int step = 0; step < steps; step++) {
                        scene.Scheduler.BeginFrame();
                        scene.Scheduler.AdvanceSimulationTime(PhysicsEngine.StepDuration);
                        using (TerrainProfile.Measure("source_update")) scene.Scheduler.Resume();
                        user.UpdateCharacter(physics);
                        using (TerrainProfile.Measure("physics_update")) physics.Update(PhysicsEngine.StepDuration);
                        if (profile != null && user.Root is { } root) {
                            Vector3 position = root.WorldPosition;
                            TerrainProfile.Record("character_x_stud", position.X);
                            TerrainProfile.Record("character_z_stud", position.Z);
                            TerrainProfile.Record("character_height_stud", user.GravityCenter is { } center
                                ? Vector3.Distance(position, center) : position.Y);
                        }
                        user.receiveContol(renderer.Window, workspace, physics, scene.Input, PhysicsEngine.StepDuration);
                        if (user.Camera != null) renderer.Camera = user.Camera;
                        audio.Update(user.Camera);
                    }

                    now = clock.Elapsed.TotalSeconds;
                    if (skipWater) {
                        bool throttle = physics.ShouldThrottleWaterRendering(skippingWater);
                        if (throttle != skippingWater) {
                            nextDraw = throttle ? Math.Max(nextDraw, lastDraw + slowDrawInterval) : now;
                            skippingWater = throttle;
                        }
                    }
                    if (now >= nextDraw) {
                        // Skip missed presentations instead of drawing several frames back to back.
                        lastDraw = now;
                        nextDraw = skippingWater ? now + slowDrawInterval :
                            nextDraw + (Math.Floor((now - nextDraw) / drawInterval) + 1) * drawInterval;
                        renderer.draw();
                    }
                    now = clock.Elapsed.TotalSeconds;
                    double updateSlack = nextUpdate - now;
                    double drawSlack = nextDraw - now;
                    // One update can wait behind a water slice when the simulation is on schedule.
                    double fluidSlack = Math.Min(drawSlack, updateSlack);
                    if (physics.ProcessPendingFluid(fluidSlack)) continue;
                    double delay = Math.Min(updateSlack, drawSlack);
                    if (delay >= 0.002 && physics.TryStartTerrainPrefetch()) continue;
                    if (delay > 0) SDL.DelayPrecise((ulong)(delay * 1_000_000_000));
                }
                return 0;
            }
            finally {
                StopSources(scene.Scheduler, heartbeat);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
            return 0;
        }
        catch (Exception ex) {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    internal static (string? Path, double TimeScale, bool SkipWater) ParseArguments(string[] args) {
        const string usage = "Usage: Recubin-2 [scene.rcbn] [--time-scale <positive number>] [--skip-water]";
        string? path = null;
        double? timeScale = null;
        bool skipWater = false;
        for (int i = 0; i < args.Length; i++) {
            if (args[i] == "--time-scale") {
                if (timeScale != null || ++i >= args.Length ||
                    !double.TryParse(args[i], System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out double value) || !double.IsFinite(value) || value <= 0) {
                    throw new ArgumentException(usage);
                }
                timeScale = value;
            } else if (args[i] == "--skip-water" && !skipWater) {
                skipWater = true;
            } else if (path == null && !args[i].StartsWith("--", StringComparison.Ordinal)) {
                path = args[i];
            } else {
                throw new ArgumentException(usage);
            }
        }
        return (path, timeScale ?? 1, skipWater);
    }

    private static void StopSources(SourceScheduler scheduler, Heartbeat heartbeat) {
        scheduler.Stop();
        long shutdown = Stopwatch.GetTimestamp();
        while (scheduler.HasExecutions && Stopwatch.GetElapsedTime(shutdown).TotalSeconds < 1) {
            heartbeat.Pulse();
            scheduler.BeginFrame();
            scheduler.Resume();
            if (scheduler.HasExecutions) Thread.Sleep(10);
        }
        if (scheduler.HasExecutions) Console.Error.WriteLine("Source tasks still active at engine shutdown.");
    }

    private static (Workspace, Camera, User) StartScene(Application scene, string path,
        CancellationToken cancellationToken, Heartbeat heartbeat) {
        var workspaces = scene.Children.Values.OfType<Workspace>().ToArray();
        if (workspaces.Length != 1) {
            throw new InvalidDataException($"'{path}': Application must have exactly one Workspace for playback.");
        }

        RunSources(scene, workspaces[0], cancellationToken, heartbeat);

        var user = scene.Children.Values.OfType<User>().FirstOrDefault();
        var camera = user?.Camera ?? scene.Children.Values.OfType<Camera>().FirstOrDefault() ?? new Camera();
        user ??= new User(camera);
        user.Camera = camera;
        return (workspaces[0], camera, user);
    }

    internal static void RunSources(Application scene, Workspace workspace,
        CancellationToken cancellationToken, Heartbeat? heartbeat = null) {
        // Take a snapshot because a script can change the tree while it runs.
        foreach (var source in FindSources(scene).ToArray()) {
            cancellationToken.ThrowIfCancellationRequested();
            Instance root = source;
            while (root.Parent is { } parent) root = parent;
            if (root == scene) {
                heartbeat?.Pulse();
                source.Start(scene, workspace, cancellationToken);
            }
        }
    }

    private static IEnumerable<Source> FindSources(Instance instance) {
        if (instance is Source source) yield return source;
        foreach (var child in instance.Children.Values) {
            foreach (var nested in FindSources(child)) yield return nested;
        }
    }

    private static (Workspace, Camera, User) CreateDemo() {
        var workspace = new Workspace();
        var tilt = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 4);
        var sceneTransform = new CFrame(Vector3.Zero, tilt);
        var tiltedUp = Vector3.Transform(Vector3.UnitY, tilt);
        workspace.Gravity = -tiltedUp * 196.2f;
        var sun = new DirectionalLight { Name = "Sun", Direction = new Vector3(-0.4f, -0.8f, -0.5f), Parent = workspace };
        sun.Source.Brightness = 0.75f;
        var floor = new Cube {
            Name = "Floor", Position = new Vector3(0, -1, 0), Size = new Vector3(40, 2, 30),
            Color = new Color3(0.45f, 0.5f, 0.45f), Anchored = true, Parent = workspace
        };
        var block = new Cube {
            Name = "Block", Position = new Vector3(-8, 10, 0), Size = new Vector3(3, 3, 3),
            Color = new Color3(0.9f, 0.25f, 0.2f), Parent = workspace
        };
        var ball = new Cube {
            Name = "Ball", Shape = Cube.CubeType.Ball, Position = new Vector3(-4, 14, 0), Size = new Vector3(3, 3, 3),
            Color = new Color3(0.2f, 0.5f, 0.95f), Parent = workspace
        };
        var cylinder = new Cube {
            Name = "Cylinder", Shape = Cube.CubeType.Cylinder, Position = new Vector3(0, 18, 0), Size = new Vector3(3, 4, 3),
            Color = new Color3(0.95f, 0.75f, 0.2f), Parent = workspace
        };
        var wedge = new Cube {
            Name = "Wedge", Shape = Cube.CubeType.Wedge, Position = new Vector3(4, 12, 0), Size = new Vector3(3, 3, 3),
            Color = new Color3(0.8f, 0.35f, 0.85f), Parent = workspace
        };
        var corner = new Cube {
            Name = "CornerWedge", Shape = Cube.CubeType.CornerWedge, Position = new Vector3(8, 16, 0), Size = new Vector3(3, 3, 3),
            Color = new Color3(0.25f, 0.85f, 0.55f), Parent = workspace
        };
        var camera = new Camera();
        camera.Position = Vector3.Transform(new Vector3(18, 17, 32), tilt);
        var initialView = Matrix4x4.CreateLookAt(camera.Position, Vector3.Transform(new Vector3(0, 6, 0), tilt), tiltedUp);
        Matrix4x4.Invert(initialView, out Matrix4x4 cameraWorld);
        var cameraTransform = camera.CFrame;
        cameraTransform.Rotation = Quaternion.CreateFromRotationMatrix(cameraWorld);
        camera.CFrame = cameraTransform;
        camera.LocalRotationOption.Y = false;
        var character = new Model { Name = "Character", Parent = workspace };
        var root = new Cube {
            Name = "Root", Position = new Vector3(0, 4, 8), Size = new Vector3(2, 4, 2),
            Color = new Color3(0.95f, 0.55f, 0.15f), Parent = character
        };
        character.PrimaryCube = root;
        var humanoid = new Humanoid { Name = "Humanoid", Parent = character };
        foreach (var cube in new[] { floor, block, ball, cylinder, wedge, corner }) {
            cube.WorldCFrame = sceneTransform * cube.WorldCFrame;
        }
        character.WorldCFrame = sceneTransform * character.WorldCFrame;
        camera.Mode = CameraMode.Character;
        var user = new User(camera) { Character = character, UpVector = tiltedUp };
        return (workspace, camera, user);
    }
}
