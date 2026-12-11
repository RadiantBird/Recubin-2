namespace Recubin;

/// <summary>A dense, immutable-by-convention block of voxels for one terrain chunk.</summary>
public sealed class TerrainChunkData {
    public const int Size = 16;
    public const int CellCount = Size * Size * Size;
    private readonly Voxel[] cells;

    public TerrainChunkData() {
        cells = new Voxel[CellCount];
        Array.Fill(cells, Voxel.Empty);
    }

    public TerrainChunkData(ReadOnlySpan<Voxel> source) {
        if (source.Length != CellCount) throw new ArgumentException($"A terrain chunk requires exactly {CellCount} cells.", nameof(source));
        cells = source.ToArray();
    }

    public Voxel this[int x, int y, int z] {
        get => cells[Index(x, y, z)];
        set => cells[Index(x, y, z)] = value;
    }

    public ReadOnlySpan<Voxel> Cells => cells;

    internal Voxel[] CopyCells() => (Voxel[])cells.Clone();

    private static int Index(int x, int y, int z) {
        if ((uint)x >= Size || (uint)y >= Size || (uint)z >= Size) throw new ArgumentOutOfRangeException();
        return x | (y << 4) | (z << 8);
    }
}

/// <summary>
/// Supplies deterministic base terrain for finite or unbounded worlds. Coordinates passed to
/// GenerateChunk and EnumerateCandidateChunks are chunk coordinates, each covering 16 cells per axis.
/// Implementations may be called concurrently and must not depend on call order or mutable scene state.
/// </summary>
public interface ITerrainChunkGenerator {
    /// <summary>Optional finite bounds in voxel-cell coordinates. Chunks outside these bounds are empty.</summary>
    VoxelBounds? CellBounds { get; }

    /// <summary>Whether generated chunks may contain fluid. Defaults to true for compatibility.</summary>
    bool MayGenerateFluid => true;

    /// <summary>Enumerates potentially non-empty chunks intersecting the requested chunk-coordinate bounds.</summary>
    IEnumerable<VoxelCoord> EnumerateCandidateChunks(VoxelBounds chunkBounds);

    /// <summary>
    /// Optionally enumerates mesh owners where the unedited terrain may have a solid density boundary.
    /// Include owners whose cells cross a boundary at the positive edge of the chunk. The engine
    /// adds stored chunks and their affected neighbors separately. Null uses the general lookup.
    /// </summary>
    IEnumerable<VoxelCoord>? EnumerateSolidMeshCandidates(VoxelBounds chunkBounds) => null;

    /// <summary>Generates the base voxel data for the requested chunk. Empty cells must use <see cref="Voxel.Empty"/>.</summary>
    TerrainChunkData GenerateChunk(VoxelCoord chunkCoordinate);
}

/// <summary>A full replacement for one generated chunk, used by game-owned world saves.</summary>
public readonly record struct TerrainChunkSnapshot(VoxelCoord ChunkCoordinate, TerrainChunkData Data);
