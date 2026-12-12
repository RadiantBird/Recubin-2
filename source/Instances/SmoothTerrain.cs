using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Recubin;

public sealed partial class SmoothTerrain : Resource {
    private TerrainStore? store;
    private ITerrainChunkGenerator? chunkGenerator;
    private Vector3 origin;
    private Vector3? fluidGravity;
    private Vector3? fluidGravityCenter;
    private float renderDistance = 100;
    /// <summary>Controls terrain rendering without affecting collision or voxel data.</summary>
    public bool RenderEnabled { get; set; } = true;

    public SmoothTerrain() => Name = nameof(SmoothTerrain);

    public Vector3 Origin {
        get => origin;
        set {
            ValidateVector(value);
            if (origin == value) return;
            origin = value;
            if (FluidGravityCenter.HasValue) ResetFluid();
            ResetGeometry();
        }
    }

    public Vector3? FluidGravity {
        get => fluidGravity;
        set {
            if (value is { } gravity) ValidateVector(gravity);
            fluidGravity = value;
        }
    }

    public Vector3? FluidGravityCenter {
        get => fluidGravityCenter;
        set {
            if (value is { } center) ValidateVector(center);
            if (fluidGravityCenter == value) return;
            fluidGravityCenter = value;
            ResetFluid();
            ResetGeometry();
        }
    }

    internal FluidGravityPoint? FluidCenterInCells {
        get {
            if (FluidGravityCenter is not { } center) return null;
            double size = CellSize;
            return new((center.X - (double)Origin.X) / size, (center.Y - (double)Origin.Y) / size,
                (center.Z - (double)Origin.Z) / size);
        }
    }

    public float CellSize => Store.CellSize;
    public float RenderDistance {
        get => renderDistance;
        set {
            if (!float.IsFinite(value) || value <= 0) throw new ArgumentOutOfRangeException(nameof(value));
            renderDistance = value;
            ResetGeometry();
        }
    }
    public VoxelBounds? FluidBounds => Store.FluidBounds;
    public bool HasUnsavedChanges => Store.Dirty;

    private string AssignedPath => FilePath.Length != 0 ? FilePath :
        throw new InvalidOperationException("Assign a FilePath before accessing terrain data.");
    private TerrainStore Store => store ??= new TerrainStore(AssignedPath, chunkGenerator, GenerateChunk);

    /// <summary>Registers deterministic terrain generation before this terrain is first read.</summary>
    public void SetChunkGenerator(ITerrainChunkGenerator? generator) {
        if (store != null) throw new InvalidOperationException("Register the chunk generator before reading terrain data.");
        chunkGenerator = generator;
        ResetGeometry();
    }

    public void CreateData(float cellSize = 1, VoxelBounds? fluidBounds = null) {
        string path = AssignedPath;
        if (!float.IsFinite(cellSize) || cellSize <= 0) throw new ArgumentOutOfRangeException(nameof(cellSize));
        TerrainStore.Create(path, cellSize, fluidBounds);
        ResetRuntime();
    }

    public void Save() => Store.Save();

    /// <summary>Returns persisted or pending full-chunk overrides, excluding generated base chunks.</summary>
    public IReadOnlyList<TerrainChunkSnapshot> ExportChunkOverrides() {
        var target = Store;
        var result = new List<TerrainChunkSnapshot>();
        foreach (var key in target.StoredChunkKeys()) {
            result.Add(ExportChunkOverride(target, key));
        }
        return result;
    }

    /// <summary>Exports one full chunk override without enumerating or copying other chunks.</summary>
    public TerrainChunkSnapshot ExportChunkOverride(VoxelCoord chunkCoordinate) => ExportChunkOverride(Store, chunkCoordinate);

    /// <summary>Exports the full chunk containing a voxel without enumerating or copying other chunks.</summary>
    public TerrainChunkSnapshot ExportChunkOverrideAt(VoxelCoord voxelCoordinate) =>
        ExportChunkOverride(Store, TerrainChunk.Key(voxelCoordinate));

    private static TerrainChunkSnapshot ExportChunkOverride(TerrainStore target, VoxelCoord key) {
        var source = target.Read(key);
        var data = new TerrainChunkData();
        var cells = source.Cells;
        VoxelCoord start = TerrainChunk.Start(key);
        for (int i = 0; i < TerrainChunk.CellCount; i++) {
            VoxelCoord coordinate = TerrainChunk.CellAt(start, i);
            Voxel voxel = cells[i].Value;
            data[coordinate.X - key.X * TerrainChunk.Size,
                coordinate.Y - key.Y * TerrainChunk.Size,
                coordinate.Z - key.Z * TerrainChunk.Size] = voxel;
        }
        return new(key, data);
    }

    /// <summary>Applies saved full-chunk overrides. Empty chunks are retained as mining tombstones.</summary>
    public void ImportChunkOverrides(IEnumerable<TerrainChunkSnapshot> snapshots) {
        ArgumentNullException.ThrowIfNull(snapshots);
        TerrainChunkSnapshot[] values = snapshots.ToArray();
        var target = Store;
        target.AtomicEdit(() => {
            foreach (var snapshot in values) {
                if (snapshot.Data == null) throw new ArgumentException("A chunk snapshot must contain data.", nameof(snapshots));
                var chunk = new TerrainChunk();
                VoxelCoord start = TerrainChunk.Start(snapshot.ChunkCoordinate);
                for (int i = 0; i < TerrainChunk.CellCount; i++) {
                    VoxelCoord coordinate = TerrainChunk.CellAt(start, i);
                    chunk.Cells[i] = ValidateCell(coordinate, snapshot.Data.Cells[i], target.FluidBounds);
                }
                target.Stage(snapshot.ChunkCoordinate, chunk);
            }
        });
        ResetGeometry();
    }

    public void DiscardChanges() {
        _ = AssignedPath;
        ResetRuntime();
    }

    protected override void OnFilePathChanging() {
        if (store?.Dirty == true) throw new InvalidOperationException("Save or discard terrain edits before changing FilePath.");
        ResetRuntime();
    }

    public override void Destroy() {
        // Keep unsaved edits on a detached Instance until the caller explicitly saves or discards them.
        if (store?.Dirty != true) ResetRuntime();
        base.Destroy();
    }

    private void ResetRuntime() {
        store?.Dispose();
        store = null;
        ResetFluid();
        ResetGeometry();
    }

    private TerrainChunk GenerateChunk(VoxelCoord key) {
        if (chunkGenerator is not { } generator) return TerrainChunk.Empty;
        VoxelCoord start = TerrainChunk.Start(key);
        var chunkBounds = new VoxelBounds(start,
            new(start.X + TerrainChunk.Size - 1, start.Y + TerrainChunk.Size - 1, start.Z + TerrainChunk.Size - 1));
        if (generator.CellBounds is { } bounds && !Intersects(bounds, chunkBounds)) return TerrainChunk.Empty;
        TerrainChunkData data = generator.GenerateChunk(key) ?? throw new InvalidDataException($"The terrain generator returned no data for {key}.");
        var chunk = new TerrainChunk();
        for (int i = 0; i < TerrainChunk.CellCount; i++) {
            VoxelCoord coordinate = TerrainChunk.CellAt(start, i);
            chunk.Cells[i] = ValidateCell(coordinate, data.Cells[i], Store.FluidBounds);
        }
        return chunk;
    }

    private static bool Intersects(VoxelBounds a, VoxelBounds b) =>
        a.Min.X <= b.Max.X && a.Max.X >= b.Min.X &&
        a.Min.Y <= b.Max.Y && a.Max.Y >= b.Min.Y &&
        a.Min.Z <= b.Max.Z && a.Max.Z >= b.Min.Z;

    public Voxel GetVoxel(VoxelCoord coordinate) => ReadCell(coordinate).Value;

    public void SetVoxel(VoxelCoord coordinate, Voxel value) => Edit(new(coordinate, coordinate), null, (_, _) => value);

    public IEnumerable<(VoxelCoord Coordinate, Voxel Value)> GetVoxels(VoxelBounds bounds) {
        _ = Store;
        return Enumerate(bounds, null);
    }

    public IEnumerable<(VoxelCoord Coordinate, Voxel Value)> GetVoxels(VoxelCoord center, float radius) {
        _ = Store;
        return Enumerate(SphereBounds(center, radius), (center, radius));
    }

    public void SetVoxels(VoxelBounds bounds, Voxel value) => Edit(bounds, null, (_, _) => value);
    public void SetVoxels(VoxelCoord center, float radius, Voxel value) =>
        Edit(CheckedSphere(center, radius), (center, radius), (_, _) => value);

    /// <summary>Updates a sphere in one edit, staging each changed chunk once.</summary>
    public void UpdateVoxels(VoxelCoord center, float radius, Func<VoxelCoord, Voxel, Voxel> update) {
        ArgumentNullException.ThrowIfNull(update);
        Edit(CheckedSphere(center, radius), (center, radius), update);
    }

    public void UpdateVoxels(VoxelBounds bounds, Func<VoxelCoord, Voxel, Voxel> update) {
        ArgumentNullException.ThrowIfNull(update);
        Edit(bounds, null, update);
    }

    public void Carve(VoxelBounds bounds) => Edit(bounds, null, (_, old) => old with { Density = -1 });
    public void Carve(VoxelCoord center, float radius) =>
        Edit(CheckedSphere(center, radius), (center, radius), (_, old) => old with { Density = -1 });

    public void Fill(VoxelBounds bounds, TerrainMaterial material, Color3 color) =>
        Edit(bounds, null, (_, old) => old with { Density = 1, Material = material, Color = color });
    public void Fill(VoxelCoord center, float radius, TerrainMaterial material, Color3 color) =>
        Edit(CheckedSphere(center, radius), (center, radius), (_, old) => old with { Density = 1, Material = material, Color = color });

    public void SetMaterial(VoxelBounds bounds, TerrainMaterial material) =>
        Edit(bounds, null, (_, old) => old with { Material = material });
    public void SetMaterial(VoxelCoord center, float radius, TerrainMaterial material) =>
        Edit(CheckedSphere(center, radius), (center, radius), (_, old) => old with { Material = material });

    public void SetUserData<T>(VoxelCoord cell, string schemaId, T value) {
        var target = Store;
        ArgumentException.ThrowIfNullOrWhiteSpace(schemaId);
        var options = JsonOptions();
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(value, options);
        T? restored = JsonSerializer.Deserialize<T>(json, options);
        using var document = JsonDocument.Parse(json);
        if (!JsonElement.DeepEquals(document.RootElement, JsonSerializer.SerializeToElement(restored, options))) {
            throw new InvalidDataException($"User data for '{schemaId}' cannot round-trip as {typeof(T).Name}.");
        }
        target.StageUser(cell, schemaId, json);
    }

    public bool TryGetUserData<T>(VoxelCoord cell, string schemaId, out T? value) {
        var target = Store;
        ArgumentException.ThrowIfNullOrWhiteSpace(schemaId);
        if (target.ReadUser(cell) is not { } entry) {
            value = default;
            return false;
        }
        if (!string.Equals(entry.Schema, schemaId, StringComparison.Ordinal)) {
            throw new InvalidDataException($"Expected user data schema '{schemaId}', found '{entry.Schema}'.");
        }
        value = JsonSerializer.Deserialize<T>(entry.Json, JsonOptions());
        return true;
    }

    public bool RemoveUserData(VoxelCoord cell) {
        if (Store.ReadUser(cell) == null) return false;
        Store.StageUser(cell, null, null);
        return true;
    }

    // A per-call resolver avoids keeping collectible Source types alive in the terrain.
    private static JsonSerializerOptions JsonOptions() => new() {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        IncludeFields = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private VoxelBounds CheckedSphere(VoxelCoord center, float radius) {
        _ = Store;
        return SphereBounds(center, radius);
    }

    private static VoxelBounds SphereBounds(VoxelCoord center, float radius) {
        if (!float.IsFinite(radius) || radius < 0) throw new ArgumentOutOfRangeException(nameof(radius));
        double r = Math.Floor(radius);
        int Lower(int c) => (int)Math.Max(int.MinValue, c-r);
        int Upper(int c) => (int)Math.Min(int.MaxValue, c+r);
        return new(new(Lower(center.X),Lower(center.Y),Lower(center.Z)), new(Upper(center.X),Upper(center.Y),Upper(center.Z)));
    }

    private static bool InSphere(VoxelCoord cell, (VoxelCoord Center, float Radius)? sphere) {
        if (sphere is not { } s) return true;
        double x = (double)cell.X-s.Center.X, y = (double)cell.Y-s.Center.Y, z = (double)cell.Z-s.Center.Z;
        return x*x + y*y + z*z <= (double)s.Radius*s.Radius;
    }

    private static IEnumerable<VoxelCoord> CellsInChunk(VoxelCoord key, VoxelBounds bounds,
        (VoxelCoord Center, float Radius)? sphere) {
        VoxelCoord start = TerrainChunk.Start(key);
        var clipped = new VoxelBounds(
            new(Math.Max(start.X,bounds.Min.X),Math.Max(start.Y,bounds.Min.Y),Math.Max(start.Z,bounds.Min.Z)),
            new(Math.Min(start.X+15,bounds.Max.X),Math.Min(start.Y+15,bounds.Max.Y),Math.Min(start.Z+15,bounds.Max.Z)));
        foreach (var cell in TerrainChunk.Keys(clipped)) {
            if (InSphere(cell, sphere)) yield return cell;
        }
    }

    private IEnumerable<(VoxelCoord, Voxel)> Enumerate(VoxelBounds bounds, (VoxelCoord, float)? sphere) {
        foreach (var key in TerrainChunk.Keys(bounds.ChunkBounds)) {
            var chunk = Store.Read(key);
            foreach (var cell in CellsInChunk(key, bounds, sphere)) yield return (cell, chunk.Cells[TerrainChunk.Index(cell)].Value);
        }
    }

    private void Edit(VoxelBounds bounds, (VoxelCoord, float)? sphere, Func<VoxelCoord, Voxel, Voxel> change) {
        var target = Store;
        target.AtomicEdit(() => {
            foreach (var key in TerrainChunk.Keys(bounds.ChunkBounds)) {
                TerrainChunk before = target.Read(key);
                TerrainChunk? after = null;
                uint solidAffected = 0, collisionAffected = 0;
                bool fluidChanged = false;
                foreach (var cell in CellsInChunk(key, bounds, sphere)) {
                    int index = TerrainChunk.Index(cell);
                    TerrainCell old = before.Cells[index];
                    TerrainCell next = ValidateCell(cell, change(cell, old.Value), target.FluidBounds);
                    if (old == next) continue;
                    (after ??= before.Copy()).Cells[index] = next;
                    bool densityChanged = old.Density != next.Density;
                    if (densityChanged || !old.Color.Equals(next.Color) || old.Material != next.Material) {
                        uint affected = SolidMeshDependents(index);
                        solidAffected |= affected;
                        if (densityChanged) collisionAffected |= affected;
                    }
                    fluidChanged |= densityChanged;
                    if (old.Fluid != next.Fluid || old.Amount != next.Amount || (old.Density > 0) != (next.Density > 0)) {
                        fluidChanged = true;
                        if (next.Amount != 0) target.Activate(cell, priority: true);
                        WakeNeighbors(cell);
                    }
                }
                if (after == null) continue;
                target.Stage(key, after);
                InvalidateMeshes(key,solidAffected,collisionAffected,fluidChanged);
            }
        });
    }

    private static TerrainCell ValidateCell(VoxelCoord coordinate, Voxel value, VoxelBounds? fluidBounds) {
        if (!float.IsFinite(value.Density) || value.Density < -1 || value.Density > 1 ||
            !float.IsFinite(value.FluidLevel) || value.FluidLevel < 0 || value.FluidLevel > 1 ||
            !Enum.IsDefined(value.Material)) {
            throw new ArgumentOutOfRangeException(nameof(value), "Invalid voxel density, material or fluid.");
        }
        ValidateVector(new(value.Color.R, value.Color.G, value.Color.B));
        ushort amount = (ushort)MathF.Round(value.FluidLevel * ushort.MaxValue);
        if (amount != 0 && (value.Density > 0 || value.FluidType == FluidType.None ||
            fluidBounds is not { } bounds || !bounds.Contains(coordinate))) {
            throw new InvalidOperationException("Liquid requires an empty cell inside the configured fluid bounds.");
        }
        return new(value.Density, value.Material, value.Color, amount == 0 ? FluidType.None : value.FluidType, amount, value.UserData);
    }

    private static void ValidateVector(Vector3 value) {
        if (!float.IsFinite(value.X) || !float.IsFinite(value.Y) || !float.IsFinite(value.Z)) {
            throw new ArgumentOutOfRangeException(nameof(value), "Components must be finite.");
        }
    }

    internal TerrainCell ReadCell(VoxelCoord cell) => Store.Read(TerrainChunk.Key(cell)).Cells[TerrainChunk.Index(cell)];
    internal int CachedChunks => Store.CachedChunks;

    internal bool IsInWorkspace(Workspace workspace) {
        for (var parent = Parent; parent != null; parent = parent.Parent) {
            if (parent is Workspace owner) return owner == workspace;
        }
        return false;
    }
}
