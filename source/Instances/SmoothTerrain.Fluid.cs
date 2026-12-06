using System.Diagnostics;
using System.Numerics;

namespace Recubin;

internal readonly record struct FluidGravityPoint(double X, double Y, double Z) {
    internal double Distance(VoxelCoord cell) {
        double x = X - cell.X, y = Y - cell.Y, z = Z - cell.Z;
        return Math.Sqrt(x*x + y*y + z*z);
    }

    internal Vector3 Direction(VoxelCoord cell) {
        double length = Distance(cell);
        return length == 0 ? Vector3.Zero :
            new((float)((X - cell.X) / length), (float)((Y - cell.Y) / length), (float)((Z - cell.Z) / length));
    }
}

public sealed partial class SmoothTerrain {
    internal const int FluidUpdatesPerSecond = 30;
    internal const float FluidStep = 1f / FluidUpdatesPerSecond;

    private const int MinimumFluidTransfer = 164; // About 0.25% of a full cell.
    private const int BudgetCheckInterval = 8;
    private const int ParallelBatchSize = 2048;
    private const int ParallelThreshold = 512;
    private const int CellsPerWorker = 128;
    private const int ParallelSampleInterval = 64;
    private int eligibleSliceNumber;
    private double serialCostPerCell, parallelCostPerCell;
    private static readonly ParallelOptions FluidWorkers = new() {
        MaxDegreeOfParallelism = Environment.ProcessorCount,
        TaskScheduler = TaskScheduler.Default
    };
    private readonly record struct FluidTransfer(TerrainCell Source, VoxelCoord Destination, TerrainCell Target, int Amount);
    private FluidBatch? fluidBatch;

    private sealed class FluidBatch {
        internal readonly VoxelCoord[] Cells = new VoxelCoord[ParallelBatchSize];
        internal readonly int[] Order = new int[ParallelBatchSize], Scratch = new int[ParallelBatchSize];
        internal readonly FluidTransfer[] Transfers = new FluidTransfer[ParallelBatchSize];
        internal readonly Dictionary<VoxelCoord, TerrainChunk> Chunks = new();
    }
    internal static readonly VoxelCoord[] Neighbors =
        [new(1,0,0),new(-1,0,0),new(0,1,0),new(0,-1,0),new(0,0,1),new(0,0,-1)];
    private Vector3? lastGravity;
    private VoxelCoord? wetCursor;
    private bool seedWetChunks = true;
    private long pendingFluidVisits;
    private int fluidVisitTurn;

    internal long PendingFluidVisits => pendingFluidVisits;
    internal int ActiveFluidCells => Store.ActiveCellCount;

    internal bool HasScheduledFluidWork =>
        FluidGravityEnabled && (pendingFluidVisits != 0 || seedWetChunks);

    internal bool FluidActive => FilePath.Length != 0 && (seedWetChunks || Store.HasActiveCells);

    internal bool HasRunningFluid => FluidGravityEnabled && FluidActive;

    private bool FluidGravityEnabled => lastGravity is { } down && (down != Vector3.Zero || FluidGravityCenter.HasValue);

    internal Vector3 FluidDown(Workspace workspace) {
        if (FluidGravityCenter.HasValue) return Vector3.Zero;
        Vector3 gravity = FluidGravity ?? workspace.Gravity;
        float scale = MathF.Max(MathF.Abs(gravity.X),MathF.Max(MathF.Abs(gravity.Y),MathF.Abs(gravity.Z)));
        return scale > 0 && float.IsFinite(scale) ? Vector3.Normalize(gravity / scale) : Vector3.Zero;
    }

    private void ResetFluid() {
        lastGravity = null;
        wetCursor = null;
        seedWetChunks = true;
        pendingFluidVisits = 0;
        fluidVisitTurn = 0;
        eligibleSliceNumber = 0;
        serialCostPerCell = parallelCostPerCell = 0;
    }

    private void WakeNeighbors(VoxelCoord cell) {
        if (Store.FluidBounds is not { } bounds) return;
        Wake(cell);
        foreach (var direction in Neighbors) {
            if (cell.TryOffset(direction, out var neighbor)) Wake(neighbor);
        }

        void Wake(VoxelCoord position) {
            if (bounds.Contains(position) && ReadCell(position).Amount != 0) Store.Activate(position, priority: true);
        }
    }

    internal void StepFluid(Workspace workspace) {
        ScheduleFluidStep(workspace);
        ProcessFluidSlice(Stopwatch.GetTimestamp() + Stopwatch.Frequency * 9 / (10 * FluidUpdatesPerSecond));
    }

    internal void ScheduleFluidStep(Workspace workspace) {
        Vector3 down = FluidDown(workspace);
        var target = Store;
        if (target.FluidBounds == null) {
            seedWetChunks = false;
            return;
        }
        if (lastGravity != down) {
            target.ClearActiveCells();
            wetCursor = null;
            pendingFluidVisits = 0;
            fluidVisitTurn = 0;
            eligibleSliceNumber = 0;
            serialCostPerCell = parallelCostPerCell = 0;
            lastGravity = down;
            seedWetChunks = FluidGravityEnabled;
        }
        if (!FluidGravityEnabled) {
            if (target.HasActiveCells) target.ClearActiveCells();
            return;
        }
        // Grant one visit per currently active cell. Previously granted visits carry over.
        pendingFluidVisits += target.ActiveCellCount;
    }

    internal void ProcessFluidSlice(long deadline) {
        if (!HasScheduledFluidWork) return;
        using var timing = TerrainProfile.Measure("fluid_simulation_slice");
        var target = Store;
        Vector3 down = lastGravity!.Value;
        var center = FluidCenterInCells;
        VoxelBounds bounds = target.FluidBounds!.Value;
        long remaining = pendingFluidVisits;
        int turn = fluidVisitTurn;
        long started = Stopwatch.GetTimestamp();
        bool eligible = Environment.ProcessorCount > 1 && Math.Min(remaining, target.ActiveCellCount) >= ParallelThreshold &&
            deadline > started && deadline - started >= Stopwatch.Frequency / 500;
        bool parallelMode = false;
        if (eligible) {
            eligibleSliceNumber++;
            // Compare full slices so queueing, storage and mesh invalidation are part of the cost.
            bool parallelHasMargin = parallelCostPerCell * 1.15 < serialCostPerCell;
            parallelMode = serialCostPerCell > 0 && (parallelCostPerCell == 0 ||
                (eligibleSliceNumber % ParallelSampleInterval == 0 ? !parallelHasMargin : parallelHasMargin));
        }
        int processed = 0;
        var nextCursor = wetCursor;
        bool nextSeed = seedWetChunks;
        var edited = new Dictionary<VoxelCoord, TerrainChunk>();
        var batchEdits = new HashSet<VoxelCoord>();
        var readChunks = new Dictionary<VoxelCoord, TerrainChunk>();
        var readOwners = new HashSet<VoxelCoord>();
        int[] heads = Array.ConvertAll(Neighbors, direction =>
            (int)MathF.Round(Vector3.Dot(down, direction.Vector) * ushort.MaxValue));
        Func<VoxelCoord, TerrainCell> readCurrent = Get;
        target.AtomicEdit(() => {
            if (nextSeed) {
                int previouslyActive = target.ActiveCellCount;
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
                remaining += target.ActiveCellCount - previouslyActive;
            }

            do {
                int available = (int)Math.Min(remaining, target.ActiveCellCount);
                long now = Stopwatch.GetTimestamp();
                long slack = deadline > now ? deadline - now : 0;
                bool largeBatch = available >= ParallelThreshold && slack >= Stopwatch.Frequency / 500;
                int batchLimit = largeBatch
                    ? Math.Min(available, slack >= Stopwatch.Frequency / 300 ? ParallelBatchSize : ParallelBatchSize / 2)
                    : BudgetCheckInterval;
                if (parallelMode && largeBatch) {
                    ProcessParallel(batchLimit);
                } else {
                    for (int i = 0; i < batchLimit && TryTake(out var cell); i++) {
                        Apply(cell, Plan(cell, readCurrent));
                        if (largeBatch && (i + 1) % 64 == 0 && Stopwatch.GetTimestamp() >= deadline) break;
                    }
                }
                foreach (var key in batchEdits) target.StageFluid(key, edited[key]);
                batchEdits.Clear();

            } while (remaining > 0 && target.HasActiveCells && Stopwatch.GetTimestamp() < deadline);
        });
        wetCursor = nextCursor;
        seedWetChunks = nextSeed;
        pendingFluidVisits = target.HasActiveCells ? remaining : 0;
        fluidVisitTurn = turn;
        foreach (var key in edited.Keys) InvalidateMeshes(key,solidAffected:0,collisionAffected:0,fluid:true);
        if (eligible && processed > 0) {
            double cost = (Stopwatch.GetTimestamp() - started) / (double)processed;
            ref double average = ref (parallelMode ? ref parallelCostPerCell : ref serialCostPerCell);
            average = average == 0 ? cost : average * 0.875 + cost * 0.125;
        }

        bool TryTake(out VoxelCoord cell) {
            cell = default;
            if (remaining == 0 || !target.TryPopActiveCell(preferFront: turn != 3, out cell)) return false;
            turn = (turn + 1) % 4;
            remaining--;
            processed++;
            return true;
        }

        void ProcessParallel(int count) {
            var batch = fluidBatch ??= new();
            batch.Chunks.Clear();
            VoxelBounds chunkBounds = bounds.ChunkBounds;
            for (int i = 0; i < count; i++) {
                if (!TryTake(out batch.Cells[i])) throw new InvalidOperationException("The fluid queue shrank while selecting a batch.");
                var key = TerrainChunk.Key(batch.Cells[i]);
                if (!readOwners.Add(key)) continue;
                Snapshot(key);
                foreach (var direction in Neighbors) {
                    if (key.TryOffset(direction, out var neighbor) && chunkBounds.Contains(neighbor)) Snapshot(neighbor);
                }
            }
            readOwners.Clear();

            try {
                FluidOctree.Reorder(batch.Cells, count, batch.Order, batch.Scratch);
                int workers = Math.Min(Environment.ProcessorCount, count / CellsPerWorker);
                Func<VoxelCoord, TerrainCell> readSnapshot = point =>
                    batch.Chunks[TerrainChunk.Key(point)].Cells[TerrainChunk.Index(point)];
                Parallel.For(0, workers, FluidWorkers, worker => {
                    var (start, end) = FluidOctree.WorkerRange(count, worker, workers);
                    for (int i = start; i < end; i++) {
                        int index = batch.Order[i];
                        batch.Transfers[index] = Plan(batch.Cells[index], readSnapshot);
                    }
                });

                // Commit in FIFO order. Changes to a source or destination can invalidate a proposal.
                for (int i = 0; i < count; i++) {
                    var cell = batch.Cells[i];
                    var transfer = batch.Transfers[i];
                    if (transfer.Amount == 0) continue;
                    var source = Get(cell);
                    var destination = Get(transfer.Destination);
                    if (source.Amount != transfer.Source.Amount || source.Fluid != transfer.Source.Fluid ||
                        destination.Amount != transfer.Target.Amount || destination.Fluid != transfer.Target.Fluid) {
                        transfer = Plan(cell, readCurrent);
                    }
                    Apply(cell, transfer);
                }
            } finally {
                batch.Chunks.Clear();
            }

            void Snapshot(VoxelCoord key) {
                if (!batch.Chunks.ContainsKey(key)) batch.Chunks.Add(key, GetChunk(key));
            }
        }

        FluidTransfer Plan(VoxelCoord cell, Func<VoxelCoord, TerrainCell> read) {
            TerrainCell source = read(cell);
            if (source.Amount == 0) return default;
            VoxelCoord destination = default;
            TerrainCell targetCell = default;
            int best = 0;
            double radius = center?.Distance(cell) ?? 0;
            for (int i = 0; i < Neighbors.Length; i++) {
                if (!cell.TryOffset(Neighbors[i], out var neighbor) || !bounds.Contains(neighbor)) continue;
                TerrainCell candidate = read(neighbor);
                if (candidate.Density > 0 || (candidate.Amount != 0 && candidate.Fluid != source.Fluid)) continue;
                // Radial distance supplies the same head with the opposite sign on the reverse edge.
                int head = center is { } point ? (int)Math.Round((radius - point.Distance(neighbor)) * ushort.MaxValue) : heads[i];
                int capacity = ushort.MaxValue - candidate.Amount;
                int transfer = Math.Min(Math.Min(source.Amount, capacity),
                    (source.Amount - candidate.Amount + head) / 2);
                if (transfer <= best) continue;
                if (transfer < MinimumFluidTransfer) {
                    // A small amount can still drain under gravity. Only pause small equalization.
                    bool drainsDownhill = head > 0 &&
                        (candidate.Amount == 0 || transfer == source.Amount || transfer == capacity);
                    if (!drainsDownhill) continue;
                }
                best = transfer;
                destination = neighbor;
                targetCell = candidate;
            }
            return new(source, destination, targetCell, best);
        }

        void Apply(VoxelCoord cell, FluidTransfer transfer) {
            if (transfer.Amount == 0) return;
            var (source, destination, targetCell, amount) = transfer;
            ushort remaining = (ushort)(source.Amount - amount);
            var sourceChunk = Put(cell, source with { Amount = remaining, Fluid = remaining == 0 ? FluidType.None : source.Fluid });
            var destinationChunk = Put(destination, targetCell with { Amount = (ushort)(targetCell.Amount + amount), Fluid = source.Fluid });
            // Keep the first enqueue of each endpoint in the same order as the neighbor scan.
            if (remaining != 0) target.Activate(cell);
            WakeWetNeighbors(cell, sourceChunk, destination, includeOther: true);
            WakeWetNeighbors(destination, destinationChunk, cell, includeOther: false);
            if (targetCell.Amount == 0) target.Activate(destination, priority: true);
        }

        TerrainChunk GetChunk(VoxelCoord key) {
            if (edited.TryGetValue(key, out var changed)) return changed;
            if (!readChunks.TryGetValue(key, out var chunk)) readChunks.Add(key, chunk = target.Read(key));
            return chunk;
        }

        TerrainCell Get(VoxelCoord cell) => GetChunk(TerrainChunk.Key(cell)).Cells[TerrainChunk.Index(cell)];

        TerrainChunk Put(VoxelCoord cell, TerrainCell value) {
            VoxelCoord key = TerrainChunk.Key(cell);
            if (!edited.TryGetValue(key, out var chunk)) edited.Add(key, chunk = GetChunk(key).CopyForFluid());
            chunk.SetFluidCell(TerrainChunk.Index(cell), value);
            batchEdits.Add(key);
            return chunk;
        }

        void WakeWetNeighbors(VoxelCoord cell, TerrainChunk chunk, VoxelCoord other, bool includeOther) {
            VoxelCoord key = TerrainChunk.Key(cell);
            foreach (var direction in Neighbors) {
                if (!cell.TryOffset(direction, out var neighbor) || !bounds.Contains(neighbor)) continue;
                if (neighbor == other) {
                    if (includeOther) target.Activate(neighbor);
                    continue;
                }

                VoxelCoord neighborKey = TerrainChunk.Key(neighbor);
                var cells = neighborKey == key ? chunk.Cells : GetChunk(neighborKey).Cells;
                if (cells[TerrainChunk.Index(neighbor)].Amount != 0) target.Activate(neighbor);
            }
        }
    }
}
