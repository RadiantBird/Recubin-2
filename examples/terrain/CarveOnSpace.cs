using System;
using System.Threading;
using Recubin;

public sealed record Marker(string Label, int Count);

public static class Source {
    public static void Run(Workspace workspace, CancellationToken cancellationToken) {
        var terrain = (SmoothTerrain)workspace.Children["Hillside"];
        if (terrain.TryGetUserData<Marker>(default, "sample.terrain-marker/1", out var marker)) {
            Console.WriteLine($"Terrain marker: {marker.Label} ({marker.Count}). Press Space to carve under the Cube.");
        }
        var app = (Application)workspace.Parent!;
        app.KeyPressed += key => {
            if (key != Key.Space || cancellationToken.IsCancellationRequested) return;
            terrain.Carve(new VoxelBounds(new(-2,-2,-2),new(2,4,2)));
        };
    }
}
