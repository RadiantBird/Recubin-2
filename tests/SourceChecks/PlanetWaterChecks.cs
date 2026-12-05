using System.Numerics;
using Recubin;

internal static class PlanetWaterChecks {
    private static readonly VoxelBounds Domain = new(new(-22,-22,-22),new(22,22,22));
    private static readonly Voxel Drop = Voxel.Empty with { FluidType = FluidType.Water, FluidLevel = 1 };

    internal static void WriteFixture(string path) {
        var terrain = new SmoothTerrain { FilePath = path };
        try {
            terrain.CreateData(fluidBounds: Domain);
            var color = new Color3(0.53f,0.46f,0.39f);
            terrain.Fill(default(VoxelCoord),9.5f,TerrainMaterial.Rock,color);
            for (int z = -11; z <= 11; z++) {
                for (int y = -11; y <= 11; y++) {
                    for (int x = -11; x <= 11; x++) {
                        float radiusSquared = x*x + y*y + z*z;
                        if (radiusSquared <= 9.5f*9.5f || radiusSquared >= 11.5f*11.5f) continue;
                        terrain.SetVoxel(new(x,y,z),new(10.5f-MathF.Sqrt(radiusSquared),TerrainMaterial.Rock,color));
                    }
                }
            }
            // Release water from the faces, edges, and corners of a cube projected onto a sphere.
            for (int z = -1; z <= 1; z++) {
                for (int y = -1; y <= 1; y++) {
                    for (int x = -1; x <= 1; x++) {
                        if (x == 0 && y == 0 && z == 0) continue;
                        Vector3 position = Vector3.Normalize(new Vector3(x,y,z)) * 17;
                        var dropCenter = new VoxelCoord((int)MathF.Round(position.X),
                            (int)MathF.Round(position.Y), (int)MathF.Round(position.Z));
                        terrain.SetVoxels(dropCenter,2.4f,Drop);
                    }
                }
            }
            terrain.Save();
        } finally {
            terrain.DiscardChanges();
        }
    }

    internal static void Run(bool render) {
        var fixtures = Path.Combine(AppContext.BaseDirectory,"terrain-fixtures");
        var scene = new FileManager().Load(Path.Combine(fixtures,"examples","terrain","PlanetWater.rcbn"));
        var workspace = scene.Children.Values.OfType<Workspace>().Single();
        var camera = scene.Children.Values.OfType<Camera>().Single();
        var terrain = (SmoothTerrain)workspace.Children["RockPlanet"];
        Vector3 center = terrain.FluidGravityCenter ?? throw new InvalidOperationException("Scene gravity center was not loaded.");
        try {
            Require(workspace.Gravity == Vector3.Zero && center == Vector3.Zero,"the scene designates the planet center");
            BeginSource(scene, workspace);
            for (int step = 0; step < 8; step++) terrain.StepFluid(workspace);
            Require(terrain.GetVoxel(new(0,17,0)).FluidLevel == 1,"water stays suspended before release");

            // Use the same release path as the playable scene.
            PressSpace(scene);
            Require(terrain.FluidGravityCenter == center,"Space enables radial gravity");
            var initial = Measure();
            using var renderer = render ? new RenderEngine(workspace,camera) : null;
            renderer?.InitializeViewport();
            byte[]? before = renderer == null ? null : TerrainChecks.CaptureComplete(renderer);

            using var physics = new PhysicsEngine(workspace);
            for (int step = 0; step < 360; step++) {
                physics.Update(PhysicsEngine.StepDuration);
                while (physics.ProcessPendingFluid(0.006)) { }
            }

            var after = Measure();
            Require(after.Amount == initial.Amount,"total integer volume is conserved");
            Require(after.Radius < initial.Radius - 4,"water moves toward the center");
            Console.WriteLine($"Planet water: mean radius {initial.Radius:F2} -> {after.Radius:F2} studs; " +
                $"exact volume {after.Amount}; water covers {after.Coverage:P1} of exposed rock faces.");
            Require(initial.Coverage == 0 && after.Coverage >= 0.9,"water spreads over the planet's surface");
            Require(after.Radius < 12.5,"the water forms a shallow layer close to the rock");
            if (renderer != null) {
                Thread.Sleep(160); // Allow the liquid refresh interval to expire.
                var frame = TerrainChecks.CaptureComplete(renderer);
                Require(!before!.SequenceEqual(frame),"the rendered water moves with radial gravity");
            }
        } finally {
            scene.Scheduler.Stop();
            terrain.DiscardChanges();
        }

        (long Amount, double Radius, double Coverage) Measure() {
            long total = 0, exposed = 0, wet = 0;
            double weightedRadius = 0;
            foreach (var (cell, voxel) in terrain.GetVoxels(Domain)) {
                int amount = (int)MathF.Round(voxel.FluidLevel * ushort.MaxValue);
                if (amount != 0) {
                    total += amount;
                    weightedRadius += amount * cell.Vector.Length();
                }
                if (voxel.Density <= 0) continue;
                foreach (var direction in SmoothTerrain.Neighbors) {
                    if (!cell.TryOffset(direction,out var neighbor)) continue;
                    var outside = terrain.GetVoxel(neighbor);
                    if (outside.Density > 0) continue;
                    exposed++;
                    if (outside.FluidLevel >= 0.01f) wet++;
                }
            }
            return (total,weightedRadius / total,wet / (double)exposed);
        }
    }

    private static void BeginSource(Application scene, Workspace workspace) {
        scene.Scheduler.Begin();
        Recubin.Program.RunSources(scene,workspace,CancellationToken.None);
    }

    private static void PressSpace(Application scene) {
        const uint window = 42;
        scene.Input.Process(new SDL3.SDL.Event {
            Key = new SDL3.SDL.KeyboardEvent {
                Type = SDL3.SDL.EventType.KeyDown, WindowID = window, Scancode = SDL3.SDL.Scancode.Space
            }
        },window);
    }

    private static void Require(bool condition, string message) {
        if (!condition) throw new InvalidOperationException(message);
    }
}
