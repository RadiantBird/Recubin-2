using SDL3;
using System.Numerics;

// "Unlock the Dreams"
// @RadiantBird presents
// Recubin 2

namespace Recubin;

internal static class Program {
    public static int Main(string[] args) {
        try {
            var (workspace, camera, user) = args.Length switch {
                0 => CreateDemo(),
                1 => LoadScene(args[0]),
                _ => throw new ArgumentException("Usage: Recubin-2 [scene.rcbn]")
            };

            using var physics = new PhysicsEngine(workspace);
            using var renderer = new RenderEngine(workspace, camera);
            renderer.init();

            ulong previousPhysicsTicks = SDL.GetTicks();
            while (renderer.pollEvents()) {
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
        catch (Exception ex) {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    private static (Workspace, Camera, User) LoadScene(string path) {
        var scene = new FileManager().Load(path);
        var workspaces = scene.Children.Values.OfType<Workspace>().ToArray();
        if (workspaces.Length != 1) {
            throw new InvalidDataException($"'{path}': Application must have exactly one Workspace for playback.");
        }

        var user = scene.Children.Values.OfType<User>().FirstOrDefault();
        var camera = user?.Camera ?? scene.Children.Values.OfType<Camera>().FirstOrDefault() ?? new Camera();
        user ??= new User(camera);
        user.Camera = camera;
        return (workspaces[0], camera, user);
    }

    private static (Workspace, Camera, User) CreateDemo() {
        var workspace = new Workspace();
        var tilt = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 4);
        var sceneTransform = new CFrame(Vector3.Zero, tilt);
        var tiltedUp = Vector3.Transform(Vector3.UnitY, tilt);
        workspace.Gravity = -tiltedUp * 196.2f;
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
