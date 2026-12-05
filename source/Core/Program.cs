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
            var scene = args.Length switch {
                0 => new Application(),
                1 => new FileManager().Load(args[0]),
                _ => throw new ArgumentException("Usage: Recubin-2 [scene.rcbn]")
            };

            cancellationToken.ThrowIfCancellationRequested();
            using var heartbeat = new Heartbeat();
            heartbeat.Pulse();
            scene.Scheduler.Begin();
            try {
                var (workspace, camera, user) = args.Length == 0
                    ? CreateDemo() : StartScene(scene, args[0], cancellationToken, heartbeat);
                cancellationToken.ThrowIfCancellationRequested();
                using var physics = new PhysicsEngine(workspace);
                using var renderer = new RenderEngine(workspace, camera);
                renderer.init();
                if (SDL.GetMouseFocus() == renderer.Window) {
                    SDL.GetMouseState(out float x, out float y);
                    scene.Input.MousePosition = new Vector2(x, y);
                }

                ulong previousPhysicsTicks = SDL.GetTicks();
                while (!cancellationToken.IsCancellationRequested) {
                    heartbeat.Pulse();
                    scene.Scheduler.BeginFrame();
                    if (!renderer.pollEvents(scene.Input)) break;
                    scene.Scheduler.Resume();
                    ulong physicsTicks = SDL.GetTicks();
                    user.UpdateCharacter(physics);
                    physics.Update(MathF.Min((physicsTicks - previousPhysicsTicks) / 1000f, 0.1f));
                    previousPhysicsTicks = physicsTicks;
                    user.receiveContol(renderer.Window, physics);
                    if (user.Camera != null) renderer.Camera = user.Camera;
                    renderer.draw();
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
