using System.Numerics;
using Recubin;

internal static class RadialWalkChecks {
    internal static void Run(string path) {
        var files = new FileManager();
        var scene = files.Load(path);
        var workspace = (Workspace)scene.Children["Workspace"];
        var user = (User)scene.Children["User"];
        var root = user.Root ?? throw new InvalidOperationException("Missing character root.");
        var humanoid = (Humanoid)root.Parent!.Children["Humanoid"];
        var crates = workspace.Children.Values.OfType<Cube>().Where(cube => !cube.Anchored).ToArray();
        if (user.GravityCenter is not { } center || workspace.Gravity != Vector3.Zero || crates.Length < 3) {
            throw new InvalidOperationException("Expected radial gravity and several falling cubes.");
        }

        string copy = Path.Combine(Path.GetTempPath(), $"recubin-radial-walk-{Guid.NewGuid():N}.rcbn");
        try {
            files.Save(copy, scene);
            if (((User)files.Load(copy).Children["User"]).GravityCenter != center) {
                throw new InvalidOperationException("GravityCenter did not survive a scene round trip.");
            }
        }
        finally {
            File.Delete(copy);
        }

        using var physics = new PhysicsEngine(workspace);
        float dt = PhysicsEngine.StepDuration;
        float[] initialRadii = crates.Select(cube => Vector3.Distance(cube.WorldPosition, center)).ToArray();
        for (int i = 0; i < 12; i++) physics.Update(dt);
        for (int i = 0; i < crates.Length; i++) {
            if (Vector3.Distance(crates[i].WorldPosition, center) >= initialRadii[i] - 0.5f) {
                throw new InvalidOperationException($"{crates[i].Name} did not fall toward the center.");
            }
        }

        var camera = user.Camera ?? throw new InvalidOperationException("Missing character camera.");
        if (user.UpdateCamera(Vector3.Zero, Vector2.Zero, Vector2.Zero, 0, dt) is not { } initialOrbit) {
            throw new InvalidOperationException("Could not initialize the character camera.");
        }
        float orbitPitch = Vector3.Dot(Vector3.Normalize(camera.WorldPosition - root.WorldPosition), initialOrbit.Up);
        float walkedAngle = 0;
        Vector3 previousUp = initialOrbit.Up;
        for (int i = 0; i < 1200; i++) {
            user.UpdateCharacter(physics);
            physics.Update(dt);
            if (user.UpdateCamera(Vector3.Zero, Vector2.Zero, Vector2.Zero, 0, dt) is not { } orbit) {
                throw new InvalidOperationException("Lost the character camera.");
            }
            Vector3 characterUp = Vector3.Transform(Vector3.UnitY, root.WorldCFrame.Rotation);
            float radius = Vector3.Distance(root.WorldPosition, center);
            float pitch = Vector3.Dot(Vector3.Normalize(camera.WorldPosition - root.WorldPosition), orbit.Up);
            if (!(radius is > 17 and < 19 && Vector3.Dot(characterUp, orbit.Up) > 0.97f &&
                MathF.Abs(pitch - orbitPitch) < 0.01f)) {
                throw new InvalidOperationException($"Unstable walk at step {i}: radius {radius}, up {orbit.Up}, pitch {pitch}.");
            }
            Vector3 forward = camera.Direction - characterUp * Vector3.Dot(camera.Direction, characterUp);
            forward = Vector3.Normalize(forward);
            humanoid.FaceCamera(root, camera.Direction);
            humanoid.Move(physics, root, forward, characterUp, dt);
            Vector3 step = orbit.Up - previousUp;
            walkedAngle += MathF.CopySign(step.Length(), Vector3.Dot(step, forward));
            previousUp = orbit.Up;
        }
        if (walkedAngle < 2 * MathF.PI) {
            throw new InvalidOperationException($"Expected a full lap; walked {walkedAngle:F2} radians.");
        }

        float beforeJump = Vector3.Distance(root.WorldPosition, center);
        humanoid.Jump(physics, root, previousUp);
        physics.Update(dt);
        if (Vector3.Distance(root.WorldPosition, center) < beforeJump + 0.5f) {
            throw new InvalidOperationException("The character did not jump away from the center.");
        }
        Console.WriteLine($"Radial walk passed ({walkedAngle / (2 * MathF.PI):F2} laps).");
    }
}
