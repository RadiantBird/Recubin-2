using System.Numerics;

namespace Recubin;

public sealed partial class SmoothTerrain {
    internal const float FluidStep = 0.1f;
    private const int CellsPerStep = 512;
    internal static readonly VoxelCoord[] Neighbors =
        [new(1,0,0),new(-1,0,0),new(0,1,0),new(0,-1,0),new(0,0,1),new(0,0,-1)];
    private Vector3? lastGravity;
    private VoxelCoord? wetCursor;
    private bool seedWetChunks = true;

    internal bool FluidActive => FilePath.Length != 0 && (seedWetChunks || Store.HasActiveCells);

    internal Vector3 FluidDown(Workspace workspace) {
        Vector3 gravity = FluidGravity ?? workspace.Gravity;
        float scale = MathF.Max(MathF.Abs(gravity.X),MathF.Max(MathF.Abs(gravity.Y),MathF.Abs(gravity.Z)));
        return scale > 0 && float.IsFinite(scale) ? Vector3.Normalize(gravity / scale) : Vector3.Zero;
    }

    private void ResetFluid() {
        lastGravity = null;
        wetCursor = null;
        seedWetChunks = true;
    }

    private void WakeNeighbors(VoxelCoord cell) {
        if (Store.FluidBounds is not { } bounds) return;
        Wake(cell);
        foreach (var direction in Neighbors) {
            if (cell.TryOffset(direction, out var neighbor)) Wake(neighbor);
        }

        void Wake(VoxelCoord position) {
            if (bounds.Contains(position) && ReadCell(position).Amount != 0) Store.Activate(position);
        }
    }

    internal void StepFluid(Workspace workspace) {
        Vector3 down = FluidDown(workspace);
        var target = Store;
        if (target.FluidBounds is not { } bounds) {
            seedWetChunks = false;
            return;
        }
        if (lastGravity != down) {
            target.ClearActiveCells();
            wetCursor = null;
            seedWetChunks = down != Vector3.Zero;
            lastGravity = down;
        }
        if (down == Vector3.Zero) {
            if (target.HasActiveCells) target.ClearActiveCells();
            return;
        }
        if (!seedWetChunks && !target.HasActiveCells) return;

        // Work on at most one batch. Changes and the frontier roll back together on failure.
        var nextCursor = wetCursor;
        bool nextSeed = seedWetChunks;
        var edited = new Dictionary<VoxelCoord, TerrainChunk>();
        target.AtomicEdit(() => {
            if (nextSeed && !target.HasActiveCells) {
                var keys = target.NextWetChunks(nextCursor ?? new(int.MinValue,int.MinValue,int.MinValue), 1);
                if (keys.Count == 0) nextSeed = false;
                else {
                    nextCursor = keys[0];
                    var first = TerrainChunk.Start(keys[0]);
                    var cells = target.Read(keys[0]).Cells;
                    for (int i = 0; i < cells.Length; i++) {
                        if (cells[i].Amount != 0) target.Activate(TerrainChunk.CellAt(first, i));
                    }
                }
            }

            var batch = target.PopActiveCells(CellsPerStep);
            foreach (var cell in batch) {
                TerrainCell source = Get(cell);
                if (source.Amount == 0) continue;
                VoxelCoord destination = default;
                TerrainCell targetCell = default;
                int best = 0;
                foreach (var direction in Neighbors) {
                    if (!cell.TryOffset(direction, out var neighbor) || !bounds.Contains(neighbor)) continue;
                    TerrainCell candidate = Get(neighbor);
                    if (candidate.Density > 0 || (candidate.Amount != 0 && candidate.Fluid != source.Fluid)) continue;
                    int head = (int)MathF.Round(Vector3.Dot(down, direction.Vector) * ushort.MaxValue);
                    int transfer = Math.Min(Math.Min(source.Amount, ushort.MaxValue - candidate.Amount),
                        (source.Amount - candidate.Amount + head) / 2);
                    if (transfer <= best) continue;
                    best = transfer;
                    destination = neighbor;
                    targetCell = candidate;
                }
                if (best == 0) continue;
                ushort remaining = (ushort)(source.Amount - best);
                Put(cell, source with { Amount = remaining, Fluid = remaining == 0 ? FluidType.None : source.Fluid });
                Put(destination, targetCell with { Amount = (ushort)(targetCell.Amount + best), Fluid = source.Fluid });
                WakeWetAround(cell);
                WakeWetAround(destination);
            }
            foreach (var (key, chunk) in edited) target.Stage(key, chunk);
        });
        wetCursor = nextCursor;
        seedWetChunks = nextSeed;
        foreach (var key in edited.Keys) InvalidateMeshes(key, solid: false, fluid: true);

        TerrainCell Get(VoxelCoord cell) {
            VoxelCoord key = TerrainChunk.Key(cell);
            return (edited.TryGetValue(key, out var chunk) ? chunk : target.Read(key)).Cells[TerrainChunk.Index(cell)];
        }

        void Put(VoxelCoord cell, TerrainCell value) {
            VoxelCoord key = TerrainChunk.Key(cell);
            if (!edited.TryGetValue(key, out var chunk)) edited.Add(key, chunk = target.Read(key).Copy());
            chunk.Cells[TerrainChunk.Index(cell)] = value;
        }

        void WakeWetAround(VoxelCoord cell) {
            if (Get(cell).Amount != 0) target.Activate(cell);
            foreach (var direction in Neighbors) {
                if (cell.TryOffset(direction, out var neighbor) && bounds.Contains(neighbor) && Get(neighbor).Amount != 0) {
                    target.Activate(neighbor);
                }
            }
        }
    }
}
