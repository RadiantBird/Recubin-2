using System;
using System.Threading;
using Recubin;

public static class Source {
    public static void Run(Workspace workspace, CancellationToken cancellationToken) {
        var terrain = (SmoothTerrain)workspace.Children["RockPlanet"];
        var center = terrain.FluidGravityCenter;
        terrain.FluidGravityCenter = null;
        var app = (Application)workspace.Parent!;
        Console.WriteLine("Press Space to drop water toward the planet.");
        app.KeyPressed += key => {
            if (key == Key.Space && !cancellationToken.IsCancellationRequested) terrain.FluidGravityCenter = center;
        };
    }
}
