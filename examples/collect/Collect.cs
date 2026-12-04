using System;
using System.Diagnostics;
using System.Numerics;
using System.Threading;
using Recubin;

public static class Source {
    private const float BoardHalfSize = 14f;
    private const float MoveSpeed = 11f;
    private static readonly Color3 Gold = new(1f, 0.74f, 0.17f);
    private static readonly Color3 Spent = new(0.20f, 0.27f, 0.35f);
    private static readonly Color3 Blue = new(0.16f, 0.66f, 0.98f);
    private static readonly Color3 Green = new(0.24f, 0.92f, 0.53f);

    public static void Run(Workspace workspace, CancellationToken cancellationToken) {
        var app = (Application)workspace.Parent!;
        MakeCube(workspace, "Board", new Vector3(0, -0.3f, 0),
            new Vector3(BoardHalfSize * 2, 0.4f, BoardHalfSize * 2), new Color3(0.11f, 0.17f, 0.23f));
        var start = new Vector3(0, 0.65f, 0);
        var player = MakeCube(workspace, "Player", start, new Vector3(1.25f), Blue);
        Vector2[] positions = [new(-9, -8), new(7, -9), new(10, 1), new(5, 9), new(-8, 8), new(-3, 2)];
        var gems = new Cube[positions.Length];
        var scoreLights = new Cube[positions.Length];
        for (int i = 0; i < positions.Length; i++) {
            gems[i] = MakeCube(workspace, $"Gem{i}", new Vector3(positions[i].X, 0.55f, positions[i].Y),
                new Vector3(0.9f), Gold, Cube.CubeType.Ball);
            scoreLights[i] = MakeCube(workspace, $"Score{i}", new Vector3((i - 2.5f) * 1.25f, 0.1f, -16f),
                new Vector3(0.85f, 0.2f, 0.65f), Spent);
        }

        var loadLights = new Cube[4];
        for (int i = 0; i < loadLights.Length; i++) {
            loadLights[i] = MakeCube(workspace, $"Load{i}", new Vector3((i - 1.5f) * 1.25f, 0.1f, 16f),
                new Vector3(0.85f, 0.2f, 0.65f), i == 0 ? Blue : Spent);
        }

        int collected = 0;
        int tier = 0;
        Instance? tiles = null;
        app.KeyPressed += key => {
            switch (key) {
                case Key.R:
                    player.Position = start;
                    player.Color = Blue;
                    collected = 0;
                    for (int i = 0; i < gems.Length; i++) {
                        gems[i].Parent = workspace;
                        scoreLights[i].Color = Spent;
                    }
                    break;
                case Key.Digit1: SetLoad(0); break;
                case Key.Digit2: SetLoad(1); break;
                case Key.Digit3: SetLoad(2); break;
                case Key.Digit4: SetLoad(3); break;
            }
        };

        app.StartTask(async () => {
            long previous = Stopwatch.GetTimestamp();
            while (app.IsRunning() && !cancellationToken.IsCancellationRequested) {
                await app.Sleep();
                long now = Stopwatch.GetTimestamp();
                float dt = (float)Math.Min(Stopwatch.GetElapsedTime(previous, now).TotalSeconds, 0.05);
                previous = now;
                var direction = new Vector3(
                    Axis(Key.D, Key.Right) - Axis(Key.A, Key.Left), 0,
                    Axis(Key.S, Key.Down) - Axis(Key.W, Key.Up));
                if (direction == Vector3.Zero) continue;

                var next = player.Position + Vector3.Normalize(direction) * (MoveSpeed * dt);
                float limit = BoardHalfSize - player.Size.X / 2;
                next.X = Math.Clamp(next.X, -limit, limit);
                next.Z = Math.Clamp(next.Z, -limit, limit);
                player.Position = next;

                foreach (var gem in gems) {
                    if (gem.Parent == null) continue;
                    var offset = next - gem.Position;
                    if (offset.X * offset.X + offset.Z * offset.Z > 1.1f * 1.1f) continue;
                    gem.Parent = null;
                    scoreLights[collected++].Color = Gold;
                    if (collected == gems.Length) player.Color = Green;
                }
            }
        });

        int Axis(Key primary, Key alternate) => app.IsKeyDown(primary) || app.IsKeyDown(alternate) ? 1 : 0;

        void SetLoad(int nextTier) {
            if (tier == nextTier) return;
            var previous = tiles;
            tiles = nextTier == 0 ? null : CreateTiles(8 << nextTier);
            if (previous != null) previous.Parent = null;
            if (tiles != null) tiles.Parent = workspace;
            tier = nextTier;
            for (int i = 0; i < loadLights.Length; i++) loadLights[i].Color = i == tier ? Blue : Spent;
        }
    }

    private static Instance CreateTiles(int side) {
        var group = new Instance { Name = "LoadTiles" };
        float spacing = BoardHalfSize * 2 / side;
        var size = new Vector3(0.32f, 0.22f, 0.32f);
        var light = new Color3(0.28f, 0.39f, 0.46f);
        var dark = new Color3(0.20f, 0.30f, 0.37f);
        for (int z = 0; z < side; z++) {
            for (int x = 0; x < side; x++) {
                var position = new Vector3((x + 0.5f) * spacing - BoardHalfSize, 0.04f,
                    (z + 0.5f) * spacing - BoardHalfSize);
                MakeCube(group, $"Tile{z * side + x}", position, size, ((x + z) & 1) == 0 ? light : dark);
            }
        }
        return group;
    }

    private static Cube MakeCube(Instance parent, string name, Vector3 position, Vector3 size, Color3 color,
        Cube.CubeType shape = Cube.CubeType.Block) => new() {
        Name = name,
        Position = position,
        Size = size,
        Color = color,
        Shape = shape,
        Anchored = true,
        CanCollide = false,
        CanTouch = false,
        Parent = parent
    };
}
