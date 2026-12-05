using System;
using System.Threading;
using Recubin;

public static class Source {
    public static void Run(Workspace workspace, CancellationToken cancellationToken) {
        string[] names = ["WorkspaceGravity", "ObliqueGravity", "ZeroGravity"];
        Console.WriteLine("Press Space to open all three gates. From far to near: Workspace, oblique, zero gravity.");
        var app = (Application)workspace.Parent!;
        app.KeyPressed += key => {
            if (key != Key.Space || cancellationToken.IsCancellationRequested) return;
            foreach (string name in names) {
                var terrain = (SmoothTerrain)workspace.Children[name];
                terrain.Carve(new VoxelBounds(new(6,1,2),new(6,3,5)));
            }
        };
    }
}
