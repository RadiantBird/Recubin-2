using System.Numerics;

namespace Recubin;

public readonly record struct VoxelCoord(int X, int Y, int Z) {
    internal Vector3 Vector => new(X, Y, Z);

    internal bool TryOffset(VoxelCoord delta, out VoxelCoord result) {
        long x = (long)X + delta.X, y = (long)Y + delta.Y, z = (long)Z + delta.Z;
        result = new((int)x, (int)y, (int)z);
        return x == result.X && y == result.Y && z == result.Z;
    }
}

public readonly record struct VoxelBounds {
    public VoxelCoord Min { get; }
    public VoxelCoord Max { get; }

    public VoxelBounds(VoxelCoord min, VoxelCoord max) {
        if (min.X > max.X || min.Y > max.Y || min.Z > max.Z) {
            throw new ArgumentException("The lower cell bound must precede the upper bound on every axis.");
        }
        Min = min;
        Max = max;
    }

    public bool Contains(VoxelCoord cell) =>
        Min.X <= cell.X && cell.X <= Max.X && Min.Y <= cell.Y && cell.Y <= Max.Y && Min.Z <= cell.Z && cell.Z <= Max.Z;

    internal VoxelBounds ChunkBounds => new(TerrainChunk.Key(Min), TerrainChunk.Key(Max));
}

public enum TerrainMaterial : ushort {
    None = 0, Rock = 1, Soil = 2, Concrete = 3,
    Neon = 14
}
public enum FluidType : ushort { None, Water }

public readonly record struct Voxel(float Density, TerrainMaterial Material, Color3 Color,
    FluidType FluidType = FluidType.None, float FluidLevel = 0) {
    public ushort UserData { get; init; }
    public static Voxel Empty { get; } = new(-1, TerrainMaterial.None, default);
}

internal readonly record struct TerrainCell(float Density, TerrainMaterial Material, Color3 Color,
    FluidType Fluid, ushort Amount, ushort UserData = 0) {
    internal static TerrainCell Empty { get; } = new(-1, TerrainMaterial.None, default, FluidType.None, 0);
    internal Voxel Value => new Voxel(Density, Material, Color, Fluid, Amount / (float)ushort.MaxValue) { UserData = UserData };
}

internal sealed class TerrainChunk {
    internal const int Size = 16;
    internal const int CellCount = Size * Size * Size;
    internal static readonly TerrainChunk Empty = new();

    internal TerrainCell[] Cells { get; }

    internal TerrainChunk() {
        Cells = new TerrainCell[CellCount];
        Array.Fill(Cells, TerrainCell.Empty);
    }

    private TerrainChunk(TerrainCell[] cells) => Cells = cells;
    internal TerrainChunk Copy() => new((TerrainCell[])Cells.Clone());

    internal readonly record struct FluidOccupancy(int WetCells, bool Solid, bool HasDryData, uint Halo);
    private FluidOccupancy? occupancy;
    private readonly object occupancyLock = new();

    internal FluidOccupancy GetFluidOccupancy() {
        lock (occupancyLock) {
            if (occupancy is { } existing) return existing;
            int wet = 0;
            bool solid = false, dryData = false;
            uint halo = 0;
            for (int i = 0; i < Cells.Length; i++) {
                var cell = Cells[i];
                if (cell.Amount > 0) {
                    wet++;
                    halo |= FluidHalo(i);
                }
                solid |= cell.Density > 0;
                dryData |= cell.Density != -1 || cell.Material != TerrainMaterial.None || cell.UserData != 0 ||
                    cell.Color.R != 0 || cell.Color.G != 0 || cell.Color.B != 0;
            }
            var value = new FluidOccupancy(wet, solid, dryData, halo);
            occupancy = value;
            return value;
        }
    }

    internal void InvalidateFluidOccupancy() {
        lock (occupancyLock) occupancy = null;
    }

    internal TerrainChunk CopyForFluid() => new((TerrainCell[])Cells.Clone()) { occupancy = GetFluidOccupancy() };

    internal void SetFluidCell(int index, TerrainCell value) {
        var current = GetFluidOccupancy();
        int delta = (value.Amount > 0 ? 1 : 0) - (Cells[index].Amount > 0 ? 1 : 0);
        Cells[index] = value;
        // A stale bit only adds a mesh candidate. Clear it when the chunk drains.
        int wet = current.WetCells + delta;
        uint halo = wet == 0 ? 0 : current.Halo;
        if (delta > 0) halo |= FluidHalo(index);
        occupancy = current with { WetCells = wet, Halo = halo };
    }

    private static uint FluidHalo(int index) {
        VoxelCoord local = CellAt(default, index);
        const int last = Size - 1;
        // Bit 13 is this chunk. SurfaceCells only starts from wet cells at most one cell outside it.
        uint halo = 1u << 13;
        halo |= local.X switch { 0 => halo >> 1, last => halo << 1, _ => 0u };
        halo |= local.Y switch { 0 => halo >> 3, last => halo << 3, _ => 0u };
        halo |= local.Z switch { 0 => halo >> 9, last => halo << 9, _ => 0u };
        return halo;
    }

    // Arithmetic shift performs floor division, including at negative chunk boundaries.
    internal static VoxelCoord Key(VoxelCoord cell) => new(cell.X >> 4, cell.Y >> 4, cell.Z >> 4);
    internal static VoxelCoord Start(VoxelCoord key) => new(key.X * Size, key.Y * Size, key.Z * Size);
    internal static int Index(VoxelCoord cell) => (cell.X & 15) | ((cell.Y & 15) << 4) | ((cell.Z & 15) << 8);
    internal static VoxelCoord CellAt(VoxelCoord start, int index) =>
        new(start.X + (index & 15), start.Y + ((index >> 4) & 15), start.Z + (index >> 8));

    internal static IEnumerable<VoxelCoord> Keys(VoxelBounds bounds) {
        for (long z = bounds.Min.Z; z <= bounds.Max.Z; z++) {
            for (long y = bounds.Min.Y; y <= bounds.Max.Y; y++) {
                for (long x = bounds.Min.X; x <= bounds.Max.X; x++) yield return new((int)x, (int)y, (int)z);
            }
        }
    }
}
