using System;
using System.Numerics;
using System.Threading;
using Recubin;

public static class Source {
    public static void Run(Workspace workspace, CancellationToken cancellationToken) {
        var app = (Application)workspace.Parent!;
        var camera = (Spatial)app.Children["Camera"];
        Spawn("Near", new(0, 4.9f, 10), Cube.CubeType.Block);
        Spawn("Far", new(0, 3.1f, 5), Cube.CubeType.Block);
        Spawn("Left", new(-4, 3, 6), Cube.CubeType.Ball);
        Spawn("Right", new(4, 3, 6), Cube.CubeType.Wedge);

        Console.WriteLine("Left-click to cast through the center of the view. Use the arrow keys to aim.");
        app.MouseButtonPressed += button => {
            if (button != MouseButton.Left || cancellationToken.IsCancellationRequested) return;
            CFrame view = camera.WorldCFrame;
            Vector3 direction = Vector3.Transform(-Vector3.UnitZ, view.Rotation) * 70;
            if (workspace.Raycast(view.Position, direction) is not { } hit) {
                Console.WriteLine("Ray missed.");
                return;
            }
            if (hit.Instance is BaseCube cube) {
                cube.Color = new(1, 0, 0);
            }
            else if (hit.Instance is SmoothTerrain terrain && !hit.IsLiquid) {
                Vector3 cell = (hit.Position - terrain.Origin) / terrain.CellSize;
                var center = new VoxelCoord((int)MathF.Round(cell.X), (int)MathF.Round(cell.Y), (int)MathF.Round(cell.Z));
                terrain.Carve(center, 3 / terrain.CellSize);
            }
            Console.WriteLine($"Hit {hit.Instance.Name} at {hit.Position} ({hit.Distance:F2} studs).");
        };

        void Spawn(string name, Vector3 position, Cube.CubeType shape) {
            _ = new Cube {
                Name = name, Position = position, Shape = shape, Size = new(1.8f),
                Color = new(0.24f, 0.72f, 0.92f), Anchored = true, Parent = workspace
            };
        }
    }
}
