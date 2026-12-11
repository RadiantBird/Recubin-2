using System.Numerics;
using Recubin;

internal static class CharacterStopChecks {
    internal static void Run() {
        Check(0);
        Check(0.2f);
    }

    private static void Check(float slope) {
        var workspace = new Workspace { Gravity = new Vector3(0, -65, 0) };
        var ground = new Cube {
            Name = "Ground", Parent = workspace, Anchored = true, Size = new Vector3(200, 2, 200),
            CFrame = new CFrame(new Vector3(0, -1, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, slope))
        };
        var model = new Model { Name = "Character", Parent = workspace };
        var root = new Cube { Name = "Root", Parent = model, Size = new Vector3(1.7f, 4.3f, 1.2f),
            Material = Material.Rubber, Position = new Vector3(0, 2.8f, 0) };
        model.PrimaryCube = root;
        using var physics = new PhysicsEngine(workspace);
        float dt = PhysicsEngine.StepDuration;
        for (int i = 0; i < 150; i++) {
            physics.Update(dt);
            physics.BrakeCharacterOnGround(root, Vector3.UnitY);
        }
        Vector3 start = root.WorldPosition;
        for (int i = 0; i < 300; i++) {
            physics.Update(dt);
            physics.BrakeCharacterOnGround(root, Vector3.UnitY);
        }
        Vector3 displacement = root.WorldPosition - start;
        float drift = new Vector2(displacement.X, displacement.Z).Length();
        if (drift > 0.02f) throw new InvalidOperationException($"Grounded drift on slope {slope}: {drift} studs.");
        for (int i = 0; i < 60; i++) {
            physics.Update(dt);
            physics.MoveCharacter(root, Vector3.UnitX, Vector3.UnitY, dt);
        }
        start = root.WorldPosition;
        for (int i = 0; i < 180; i++) {
            physics.Update(dt);
            physics.BrakeCharacterOnGround(root, Vector3.UnitY);
        }
        displacement = root.WorldPosition - start;
        drift = new Vector2(displacement.X, displacement.Z).Length();
        if (drift > 0.3f) throw new InvalidOperationException($"Stop drift on slope {slope}: {drift} studs.");
        float beforeJump = root.WorldPosition.Y;
        physics.JumpCharacter(root, Vector3.UnitY);
        float peak = beforeJump;
        for (int i = 0; i < 60; i++) {
            physics.Update(dt);
            physics.BrakeCharacterOnGround(root, Vector3.UnitY);
            peak = Math.Max(peak, root.WorldPosition.Y);
        }
        if (peak - beforeJump < 0.5f) throw new InvalidOperationException("Jump failed after stopping.");
        ground.Parent = null;
        float beforeFall = root.WorldPosition.Y;
        for (int i = 0; i < 60; i++) {
            physics.Update(dt);
            physics.BrakeCharacterOnGround(root, Vector3.UnitY);
        }
        if (root.WorldPosition.Y > beforeFall - 1) throw new InvalidOperationException("Character did not fall when support was removed.");
        Console.WriteLine($"Slope {slope}: stop drift {drift:F4} studs.");
    }
}
