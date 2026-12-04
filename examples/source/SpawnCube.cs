using System.Numerics;
using System.Threading;
using Recubin;

public static class Source {
    public static void Run(Workspace workspace, CancellationToken cancellationToken) {
        cancellationToken.ThrowIfCancellationRequested();
        _ = new Cube {
            Name = "ScriptCube",
            Position = new Vector3(0, 1, 0),
            Size = new Vector3(2, 2, 2),
            Color = new Color3(0.15f, 0.65f, 0.95f),
            Anchored = true,
            Parent = workspace
        };
    }
}
