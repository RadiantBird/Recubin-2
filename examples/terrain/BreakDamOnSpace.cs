using System;
using System.Threading;
using Recubin;

public static class Source {
    public static void Run(Workspace workspace, CancellationToken cancellationToken) {
        var terrain = (SmoothTerrain)workspace.Children["DamTerrain"];
        var app = (Application)workspace.Parent!;
        bool breached = false;
        Console.WriteLine("Press Space to breach the dam.");

        app.KeyPressed += key => {
            if (key != Key.Space || breached || cancellationToken.IsCancellationRequested) return;
            terrain.Carve(new VoxelBounds(new(-1,1,-16),new(1,10,15)));
            breached = true;
        };
    }
}
