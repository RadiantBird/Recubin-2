using System.Numerics;
using Recubin;

internal static class VectorForceChecks {
    internal static void Run() {
        var scene = new Application();
        var workspace = new Workspace { Name = "Workspace", Gravity = Vector3.Zero, Parent = scene };
        var folder = new Spatial { Name = "Offset", Position = new Vector3(0, 20, 0), Parent = workspace };
        var block = new BaseCube { Name = "Block", Parent = folder };
        var aimed = new Cube { Name = "Aimed", Position = new Vector3(0, 10, 0), Parent = workspace };
        var anchored = new Cube { Name = "Anchored", Anchored = true, Parent = workspace };
        var nested = new Workspace { Name = "Nested", Parent = workspace };
        var outside = new Cube { Name = "OutsideTarget", Position = new Vector3(0, -10, 0), Material = Material.PlasticBrick, Parent = nested };

        var direct = AddForce("Direct", block, new Vector3(120, 0, 0));
        var directed = AddForce("Directed", block, new Vector3(0, 0, 120));
        directed.Direction = new Vector3(0, 1e-25f, 0);
        var toward = AddForce("Toward", aimed, new Vector3(0, 0, 120));
        toward.Direction = -Vector3.UnitZ;
        toward.TargetPosition = new Vector3(20, 10, 0);
        AddForce("AtPosition", aimed, new Vector3(0, 0, 120)).TargetPosition = aimed.WorldPosition;
        AddForce("Fixed", anchored, new Vector3(0, 0, 120));
        AddForce("Outside", outside, new Vector3(0, 0, 120));

        using var physics = new PhysicsEngine(workspace);
        float dt = PhysicsEngine.StepDuration;
        float displacement = 120 * dt * dt / block.Mass;
        physics.Update(dt);
        Near(block.WorldPosition, new Vector3(displacement, 20 + displacement, 0));
        Near(aimed.WorldPosition, new Vector3(displacement, 10, 0));
        Near(anchored.WorldPosition, Vector3.Zero);
        Near(outside.WorldPosition, new Vector3(0, -10, 0));

        direct.Destroy();
        directed.Parent = nested;
        workspace.Children["AtPosition"].Destroy();
        toward.TargetPosition = new Vector3(aimed.WorldPosition.X, 30, 0);
        physics.Update(dt);
        Near(block.WorldPosition, new Vector3(2 * displacement, 20 + 2 * displacement, 0));
        Near(aimed.WorldPosition, new Vector3(2 * displacement, 10 + displacement, 0));

        string path = Path.Combine(Path.GetTempPath(), $"recubin-vector-force-{Guid.NewGuid():N}.rcbn");
        try {
            var files = new FileManager();
            files.Save(path, scene);
            var restored = files.Load(path).Children["Workspace"];
            var restoredForce = (VectorForce)restored.Children["Toward"];
            var restoredOutside = (Cube)((Workspace)restored.Children["Nested"]).Children["OutsideTarget"];
            if (restoredForce.Target != restored.Children["Aimed"] ||
                restoredForce.Force != toward.Force || restoredForce.Direction != toward.Direction ||
                restoredForce.TargetPosition != toward.TargetPosition ||
                restoredOutside.Material != Material.PlasticBrick ||
                !FileManager.CreatableInstanceTypes().Contains(typeof(VectorForce))) {
                throw new InvalidOperationException("VectorForce properties and references must survive scene round trips.");
            }
        }
        finally {
            File.Delete(path);
        }
        Console.WriteLine("VectorForce checks passed.");

        VectorForce AddForce(string name, BaseCube target, Vector3 force) =>
            new() { Name = name, Target = target, Force = force, Parent = workspace };
    }

    private static void Near(Vector3 actual, Vector3 expected) {
        if (!(Vector3.Distance(actual, expected) < 0.001f)) {
            throw new InvalidOperationException($"Expected position {expected}, got {actual}.");
        }
    }
}
