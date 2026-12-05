using System.Numerics;
using Recubin;
using SDL3;

internal static class RaycastChecks {
    internal static void Run() {
        Cubes();
        TransformedShapes();
        var directory = Directory.CreateTempSubdirectory("recubin-raycast-");
        try {
            Terrain(Path.Combine(directory.FullName, "raycast.sterrain"));
        }
        finally {
            directory.Delete(recursive: true);
        }
        SampleScene();
        Console.WriteLine("Raycast checks passed.");
    }

    private static void Cubes() {
        var workspace = new Workspace { Name = "Outer" };
        var folder = new Folder { Name = "Targets", Parent = workspace };
        var far = new Cube { Name = "Far", Position = new(0, 0, -6), Parent = folder };
        var near = new Cube {
            Name = "Near", Position = new(0, 0, -3), CanCollide = false, CanTouch = false, Parent = folder
        };
        var inner = new Workspace { Name = "Inner", Parent = workspace };
        var independent = new BaseCube { Name = "Independent", Position = new(0, 0, -1), Parent = inner };
        _ = new SmoothTerrain { Parent = workspace };
        Vector3 forwards = -Vector3.UnitZ;

        var hit = Hit(workspace.Raycast(Vector3.Zero, forwards * 8), near, new(0, 0, -2.5f), Vector3.UnitZ);
        Require(Math.Abs(hit.Distance - 2.5) < 1e-6, "Distance is reported in studs.");
        Require(workspace.Raycast(Vector3.Zero, forwards * 2.49f) == null, "The ray has finite reach.");
        Hit(workspace.Raycast(Vector3.Zero, forwards * 2.5f), near, new(0, 0, -2.5f), Vector3.UnitZ);
        Hit(workspace.Raycast(new(0, 0, -2.5f), Vector3.UnitZ), near, new(0, 0, -2.5f), Vector3.UnitZ);
        Hit(workspace.Raycast(new(0, 0, -2.5f), Vector3.UnitX), near, new(0, 0, -2.5f), Vector3.UnitZ);
        Hit(workspace.Raycast(near.WorldPosition, forwards), near, new(0, 0, -3.5f), forwards);
        Hit(inner.Raycast(Vector3.Zero, forwards), independent, new(0, 0, -0.5f), Vector3.UnitZ);

        var filter = new RaycastParams { Include = [folder], Exclude = [near] };
        Hit(workspace.Raycast(Vector3.Zero, forwards * 8, filter), far, new(0, 0, -5.5f), Vector3.UnitZ);
        filter.Include = [near];
        filter.Exclude = [folder];
        Require(workspace.Raycast(Vector3.Zero, forwards * 8, filter) == null, "An excluded ancestor wins over direct inclusion.");
        filter.Include = [workspace];
        filter.Exclude = null;
        Hit(workspace.Raycast(Vector3.Zero, forwards * 8, filter), near, new(0, 0, -2.5f), Vector3.UnitZ);
        filter.Include = [];
        Require(workspace.Raycast(Vector3.Zero, forwards * 8, filter) == null, "Empty Include accepts no hits.");
        filter.Include = [inner];
        Require(workspace.Raycast(Vector3.Zero, forwards * 8, filter) == null, "Include cannot cross Workspace boundaries.");
        near.Parent = null;
        Hit(workspace.Raycast(Vector3.Zero, forwards * 8), far, new(0, 0, -5.5f), Vector3.UnitZ);

        Require(workspace.Raycast(Vector3.Zero, Vector3.Zero) == null, "Zero-length ray misses.");
        Invalid(new(float.NaN, 0, 0), forwards);
        Invalid(Vector3.Zero, new(0, float.PositiveInfinity, 0));
        Invalid(new(float.MaxValue, 0, 0), new(float.MaxValue, 0, 0));

        void Invalid(Vector3 origin, Vector3 direction) {
            try { workspace.Raycast(origin, direction); }
            catch (ArgumentException) { return; }
            throw new InvalidOperationException("Nonfinite ray inputs and endpoints must be rejected.");
        }
    }

    private static void TransformedShapes() {
        var workspace = new Workspace();
        var rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2);
        var parent = new Spatial { Name = "Pivot", CFrame = new(new(7, 2, 3), rotation), Parent = workspace };
        var folder = new Folder { Parent = parent };
        var cube = new Cube {
            Position = Vector3.UnitX, Size = new(3, 2, 4), Shape = Cube.CubeType.Wedge, Parent = folder
        };
        CFrame world = cube.WorldCFrame;
        Vector3 expectedNormal = Vector3.Transform(Vector3.Normalize(new(0, 0.5f, -0.25f)), rotation);
        Hit(workspace.Raycast(world * new Vector3(0, 3, 0), -6 * Vector3.UnitY), cube, world.Position, expectedNormal);
        Require(workspace.Raycast(world * new Vector3(-3, 0.8f, -1.6f), Vector3.Transform(new Vector3(6, 0, 0), rotation)) == null,
            "The empty half of a wedge does not hit its bounds.");

        foreach (var shape in Enum.GetValues<Cube.CubeType>()) {
            cube.Shape = shape;
            cube.WorldCFrame = CFrame.Identity;
            cube.Size = Vector3.One;
            var hit = workspace.Raycast(new(0, -2, 0), 3 * Vector3.UnitY);
            if (shape == Cube.CubeType.Ball) {
                Require(hit is { } ball && ReferenceEquals(ball.Instance, cube) && MathF.Abs(ball.Position.Y + 0.5f) < 0.0001f &&
                    ball.Normal.Y < -0.99f && MathF.Abs(ball.Normal.Length() - 1) < 0.0001f,
                    "The ball's bottom triangles have outward unit normals.");
            }
            else {
                Hit(hit, cube, new(0, -0.5f, 0), -Vector3.UnitY);
            }
        }
        cube.Shape = Cube.CubeType.Block;
        cube.Size = new(1e-39f, 1, 1);
        Hit(workspace.Raycast(-Vector3.UnitX, 2 * Vector3.UnitX), cube, Vector3.Zero, -Vector3.UnitX);
    }

    private static void Terrain(string path) {
        var workspace = new Workspace();
        var folder = new Folder { Parent = workspace };
        var terrain = new SmoothTerrain { FilePath = path, Origin = new(10, 5, -3), Parent = folder };
        var bounds = new VoxelBounds(new(12, -2, -3), new(20, 4, 3));
        terrain.CreateData(2, bounds);
        try {
            terrain.Fill(new VoxelBounds(new(12, 0, -3), new(20, 0, 3)), TerrainMaterial.Rock, new(1, 1, 1));
            terrain.SetVoxel(new(16, 2, 0), new(-1, TerrainMaterial.None, default, FluidType.Water, 0.5f));
            terrain.SetVoxel(new(18, 2, 0), new(-1, TerrainMaterial.None, default, (FluidType)42, 1));
            Vector3 origin = new(42, 13, -3), down = -12 * Vector3.UnitY;
            Hit(workspace.Raycast(origin, down), terrain, new(42, 9, -3), Vector3.UnitY, isLiquid: true);
            Hit(workspace.Raycast(new(41.5f, 13, -3), -4 * Vector3.UnitY), terrain,
                new(41.5f, 9.000015f, -3), Vector3.UnitY, isLiquid: true);
            Hit(workspace.Raycast(new(46, 13, -3), down), terrain, new(46, 10, -3), Vector3.UnitY, isLiquid: true);

            var through = new RaycastParams { IgnoreLiquids = true, Include = [folder] };
            Hit(workspace.Raycast(origin, down, through), terrain, new(42, 6, -3), Vector3.UnitY);
            Hit(workspace.Raycast(new(46, 13, -3), down, through), terrain, new(46, 6, -3), Vector3.UnitY);
            Hit(workspace.Raycast(new(41.5f, 13, -3), -7 * Vector3.UnitY, through), terrain,
                new(41.5f, 6, -3), Vector3.UnitY);
            terrain.Carve(new VoxelCoord(16, 0, 0), 1.5f);
            Require(workspace.Raycast(origin, down, through) == null, "A carve affects the next ray at the chunk seam.");
            through.Exclude = [folder];
            Require(workspace.Raycast(new(46, 13, -3), down, through) == null, "Terrain also respects filters.");
        }
        finally {
            terrain.DiscardChanges();
        }
    }

    private static RaycastResult Hit(RaycastResult? result, Instance instance, Vector3 position, Vector3 normal,
        bool isLiquid = false) {
        Require(result is { } hit && ReferenceEquals(hit.Instance, instance) && hit.IsLiquid == isLiquid &&
            Vector3.Distance(hit.Position, position) < 0.0001f && Vector3.Distance(hit.Normal, normal) < 0.0001f,
            $"Expected {instance.Name} at {position} with normal {normal} (liquid: {isLiquid}). Actual: {result}");
        return result!.Value;
    }

    private static void SampleScene() {
        var path = Path.Combine(AppContext.BaseDirectory, "terrain-fixtures", "examples", "raycast", "Raycast.rcbn");
        var scene = new FileManager().Load(path);
        var workspace = (Workspace)scene.Children["Workspace"];
        var camera = (Camera)scene.Children["Camera"];
        var terrain = (SmoothTerrain)workspace.Children["Hillside"];
        scene.Scheduler.Begin();
        try {
            Recubin.Program.RunSources(scene, workspace, CancellationToken.None);
            var near = (Cube)workspace.Children["Near"];
            var far = (Cube)workspace.Children["Far"];
            Color3 initialColor = far.Color;
            Click();
            Require(near.Color.R == 1 && near.Color.G == 0 && far.Color.Equals(initialColor),
                "The sample colors only the first cube along the click ray.");

            var down = Quaternion.CreateFromAxisAngle(Vector3.UnitX, -MathF.PI / 2);
            foreach (float x in new[] { -6f, 6f }) {
                camera.WorldCFrame = new(new(x, 10, 7), down);
                Vector3 direction = -12 * Vector3.UnitY;
                var before = workspace.Raycast(camera.WorldPosition, direction);
                Require(before is { } first && first.Instance == terrain, "The sample has two independent terrain targets.");
                Click();
                var after = workspace.Raycast(camera.WorldPosition, direction);
                Require(after == null || after.Value.Distance > before!.Value.Distance + 0.5,
                    "The sample click carves where the camera ray hit.");
            }

            camera.WorldCFrame = new(new(0, 30, 24), Quaternion.Identity);
            var outsideHoles = terrain.GetVoxel(new(0, 1, 0));
            Click();
            Require(terrain.GetVoxel(new(0, 1, 0)) == outsideHoles && far.Color.Equals(initialColor), "A sample miss changes no target.");
        }
        finally {
            scene.Scheduler.Stop();
            scene.Scheduler.BeginFrame();
            scene.Scheduler.Resume();
            terrain.DiscardChanges();
        }

        void Click() {
            const uint window = 1;
            foreach (var type in new[] { SDL.EventType.MouseButtonDown, SDL.EventType.MouseButtonUp }) {
                scene.Input.Process(new SDL.Event {
                    Button = new SDL.MouseButtonEvent { Type = type, WindowID = window, Button = 1 }
                }, window);
            }
        }
    }

    private static void Require(bool condition, string message) {
        if (!condition) throw new InvalidOperationException(message);
    }
}
