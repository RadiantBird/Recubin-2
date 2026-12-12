using Microsoft.Data.Sqlite;
using System.IO.Compression;

namespace Recubin;

internal sealed class TerrainStore : IDisposable {
    internal const int CacheLimit = 1024;
    private const int FormatVersion = 1;
    private const int ApplicationId = 1380144206;
    private const int CellBytes = 22;
    private readonly SqliteConnection connection;
    private readonly Dictionary<VoxelCoord, LinkedListNode<(VoxelCoord Key, TerrainChunk Chunk)>> cache = new();
    private readonly LinkedList<(VoxelCoord Key, TerrainChunk Chunk)> lru = new();
    private sealed record DirtyChunk(TerrainChunk Chunk, int Flags, bool Populated);
    private readonly Dictionary<VoxelCoord, DirtyChunk> dirtyChunks = new();
    private readonly List<KeyValuePair<VoxelCoord, DirtyChunk>> dirtyBeforeTransaction = new(CacheLimit);
    private Func<VoxelCoord, TerrainChunk>? generateChunk;
    private ITerrainChunkGenerator? chunkGenerator;
    private SqliteTransaction? transaction;
    private long revision;
    internal float CellSize { get; }
    internal VoxelBounds? FluidBounds { get; }
    internal int CachedChunks => cache.Count;
    internal bool Dirty => dirtyChunks.Count != 0 || (long)Scalar("SELECT EXISTS(SELECT 1 FROM edits) OR EXISTS(SELECT 1 FROM user_edits)")! != 0;

    private const string MainTables = """
        CREATE TABLE metadata (id INTEGER PRIMARY KEY CHECK (id=1), revision INTEGER NOT NULL,
            cell_size REAL NOT NULL, min_x INTEGER, min_y INTEGER, min_z INTEGER, max_x INTEGER, max_y INTEGER, max_z INTEGER);
        CREATE TABLE chunks (id INTEGER PRIMARY KEY, x INTEGER NOT NULL, y INTEGER NOT NULL, z INTEGER NOT NULL,
            flags INTEGER NOT NULL, data BLOB NOT NULL, UNIQUE(x,y,z));
        CREATE VIRTUAL TABLE chunk_bounds USING rtree_i32(id,min_x,max_x,min_y,max_y,min_z,max_z);
        CREATE TRIGGER index_chunk AFTER INSERT ON chunks BEGIN
            INSERT INTO chunk_bounds VALUES(new.id,new.x,new.x,new.y,new.y,new.z,new.z);
        END;
        CREATE TRIGGER unindex_chunk AFTER DELETE ON chunks BEGIN DELETE FROM chunk_bounds WHERE id=old.id; END;
        CREATE INDEX wet_chunks ON chunks(x,y,z) WHERE (flags & 2) != 0;
        CREATE TABLE user_data (x INTEGER, y INTEGER, z INTEGER, schema TEXT NOT NULL, json BLOB NOT NULL,
            PRIMARY KEY(x,y,z)) WITHOUT ROWID;
        """;

    private const string TempTables = """
        PRAGMA temp_store=FILE;
        CREATE TEMP TABLE edits (id INTEGER PRIMARY KEY, x INTEGER, y INTEGER, z INTEGER, flags INTEGER NOT NULL, data BLOB,
            UNIQUE(x,y,z));
        CREATE VIRTUAL TABLE temp.edit_bounds USING rtree_i32(id,min_x,max_x,min_y,max_y,min_z,max_z);
        CREATE TEMP TRIGGER index_edit AFTER INSERT ON edits BEGIN
            INSERT INTO edit_bounds VALUES(new.id,new.x,new.x,new.y,new.y,new.z,new.z);
        END;
        CREATE TEMP TRIGGER unindex_edit AFTER DELETE ON edits BEGIN DELETE FROM edit_bounds WHERE id=old.id; END;
        CREATE INDEX temp.wet_edits ON edits(x,y,z) WHERE (flags & 2) != 0;
        CREATE TEMP TABLE user_edits (x INTEGER, y INTEGER, z INTEGER, schema TEXT, json BLOB,
            PRIMARY KEY(x,y,z)) WITHOUT ROWID;
        """;

    internal static void Create(string path, float cellSize, VoxelBounds? bounds) {
        using (new FileStream(path, FileMode.CreateNew)) { }
        try {
            using var db = Open(path);
            using var tx = db.BeginTransaction();
            using var command = db.CreateCommand();
            command.Transaction = tx;
            command.CommandText = $"PRAGMA application_id={ApplicationId}; PRAGMA user_version={FormatVersion};\n" +
                MainTables + "\nINSERT INTO metadata VALUES(1,0,$size,$ax,$ay,$az,$bx,$by,$bz);";
            command.Parameters.AddWithValue("$size", cellSize);
            BindBounds(command, bounds);
            command.ExecuteNonQuery();
            tx.Commit();
        } catch {
            File.Delete(path);
            throw;
        }
    }

    internal TerrainStore(string path, ITerrainChunkGenerator? chunkGenerator = null,
        Func<VoxelCoord, TerrainChunk>? generateChunk = null) {
        this.chunkGenerator = chunkGenerator;
        this.generateChunk = generateChunk;
        using var timing = TerrainProfile.Measure("terrain_store_open");
        connection = Open(path);
        try {
            if ((long)Scalar("PRAGMA application_id")! != ApplicationId || (long)Scalar("PRAGMA user_version")! != FormatVersion) {
                throw new InvalidDataException("Unsupported .sterrain file format.");
            }
            using (var command = Command("SELECT * FROM metadata WHERE id=1"))
            using (var row = command.ExecuteReader()) {
                if (!row.Read()) throw new InvalidDataException("Terrain metadata is missing.");
                revision = row.GetInt64(1);
                CellSize = row.GetFloat(2);
                if (!float.IsFinite(CellSize) || CellSize <= 0) throw new InvalidDataException("Invalid terrain cell size.");
                if (!row.IsDBNull(3)) FluidBounds = new(new(row.GetInt32(3),row.GetInt32(4),row.GetInt32(5)),
                    new(row.GetInt32(6),row.GetInt32(7),row.GetInt32(8)));
            }
            Execute(TempTables);
        } catch {
            connection.Dispose();
            throw;
        }
    }

    private static SqliteConnection Open(string path) {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false, DefaultTimeout = 3
        }.ToString());
        try {
            db.Open();
            return db;
        } catch {
            db.Dispose();
            throw;
        }
    }

    private SqliteCommand Command(string sql) {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command;
    }

    private object? Scalar(string sql) {
        using var command = Command(sql);
        return command.ExecuteScalar();
    }

    private int Execute(string sql) {
        using var command = Command(sql);
        return command.ExecuteNonQuery();
    }

    private static void Bind(SqliteCommand command, VoxelCoord key) {
        command.Parameters.AddWithValue("$x", key.X);
        command.Parameters.AddWithValue("$y", key.Y);
        command.Parameters.AddWithValue("$z", key.Z);
    }

    private static void BindBounds(SqliteCommand command, VoxelBounds? bounds) {
        command.Parameters.AddWithValue("$ax", (object?)bounds?.Min.X ?? DBNull.Value);
        command.Parameters.AddWithValue("$ay", (object?)bounds?.Min.Y ?? DBNull.Value);
        command.Parameters.AddWithValue("$az", (object?)bounds?.Min.Z ?? DBNull.Value);
        command.Parameters.AddWithValue("$bx", (object?)bounds?.Max.X ?? DBNull.Value);
        command.Parameters.AddWithValue("$by", (object?)bounds?.Max.Y ?? DBNull.Value);
        command.Parameters.AddWithValue("$bz", (object?)bounds?.Max.Z ?? DBNull.Value);
    }

    private void CheckRevision() {
        if ((long)Scalar("SELECT revision FROM metadata WHERE id=1")! != revision) {
            throw new InvalidOperationException("The terrain file changed. Reopen it or explicitly discard the current edits before continuing.");
        }
    }

    internal TerrainChunk Read(VoxelCoord key) {
        if (cache.TryGetValue(key, out var node)) {
            lru.Remove(node);
            lru.AddFirst(node);
            return node.Value.Chunk;
        }
        byte[]? data;
        using (TerrainProfile.Measure("chunk_sql_lookup")) {
            using var command = Command("""
                SELECT revision,(
                    SELECT data FROM edits WHERE x=$x AND y=$y AND z=$z
                    UNION ALL SELECT data FROM chunks WHERE x=$x AND y=$y AND z=$z LIMIT 1
                ) FROM metadata WHERE id=1
                """);
            Bind(command, key);
            using var row = command.ExecuteReader();
            if (!row.Read() || row.GetInt64(0) != revision) {
                throw new InvalidOperationException("The terrain file changed. Reopen it or explicitly discard the current edits before continuing.");
            }
            data = row.IsDBNull(1) ? null : (byte[])row.GetValue(1);
        }
        var chunk = data == null ? generateChunk?.Invoke(key) ?? TerrainChunk.Empty : Decode(data);
        Remember(key, chunk);
        return chunk;
    }

    private void Remember(VoxelCoord key, TerrainChunk chunk) {
        if (cache.Remove(key, out var previous)) {
            lru.Remove(previous);
        } else if (cache.Count == CacheLimit) {
            VoxelCoord oldest = lru.Last!.Value.Key;
            if (dirtyChunks.TryGetValue(oldest, out var dirty)) {
                PersistStaged(oldest, dirty);
                dirtyChunks.Remove(oldest);
            }
            cache.Remove(oldest);
            lru.RemoveLast();
        }
        cache.Add(key, lru.AddFirst((key, chunk)));
    }

    internal void Stage(VoxelCoord key, TerrainChunk chunk) {
        chunk.InvalidateFluidOccupancy();
        bool populated = false;
        int flags = 0;
        foreach (TerrainCell cell in chunk.Cells) {
            populated = populated || cell != TerrainCell.Empty;
            if (cell.Density > 0) flags |= 1;
            if (cell.Amount != 0) flags |= 2;
            if (flags == 3) break;
        }
        Stage(key, chunk, flags, populated);
    }

    internal void StageFluid(VoxelCoord key, TerrainChunk chunk) {
        var occupancy = chunk.GetFluidOccupancy();
        int flags = (occupancy.Solid ? 1 : 0) | (occupancy.WetCells != 0 ? 2 : 0);
        Stage(key, chunk, flags, occupancy.HasDryData || occupancy.WetCells != 0);
    }

    private void Stage(VoxelCoord key, TerrainChunk chunk, int flags, bool populated) {
        // An empty generated chunk must remain an override so mined terrain does not reappear.
        var dirty = new DirtyChunk(chunk, flags, populated);
        Remember(key, dirty.Chunk);
        dirtyChunks[key] = dirty;
    }

    private void PersistStaged(VoxelCoord key, DirtyChunk dirty) {
        using var command = Command("""
            INSERT INTO edits(x,y,z,flags,data) VALUES($x,$y,$z,$flags,$data)
            ON CONFLICT(x,y,z) DO UPDATE SET flags=excluded.flags,data=excluded.data
            """);
        Bind(command, key);
        command.Parameters.AddWithValue("$flags", dirty.Flags);
        object data = !dirty.Populated && chunkGenerator == null ? DBNull.Value : Encode(dirty.Chunk);
        command.Parameters.AddWithValue("$data", data);
        using (TerrainProfile.Measure("chunk_temp_sql_write")) command.ExecuteNonQuery();
    }

    internal List<VoxelCoord> Find(VoxelBounds bounds, int flags, bool includeGenerated = true) {
        using var timing = TerrainProfile.Measure("chunk_index_query");
        CheckRevision();
        using var command = Command("""
            SELECT c.x,c.y,c.z FROM chunk_bounds b JOIN chunks c ON c.id=b.id
            WHERE b.min_x BETWEEN $ax AND $bx AND b.min_y BETWEEN $ay AND $by AND b.min_z BETWEEN $az AND $bz
                AND ($flags=0 OR (c.flags & $flags)!=0)
                AND NOT EXISTS(SELECT 1 FROM edits e WHERE (e.x,e.y,e.z)=(c.x,c.y,c.z))
            UNION ALL
            SELECT e.x,e.y,e.z FROM edit_bounds b JOIN edits e ON e.id=b.id
            WHERE b.min_x BETWEEN $ax AND $bx AND b.min_y BETWEEN $ay AND $by AND b.min_z BETWEEN $az AND $bz
                AND ($flags=0 OR (e.flags & $flags)!=0)
            """);
        BindBounds(command, bounds);
        command.Parameters.AddWithValue("$flags", flags);
        using var rows = command.ExecuteReader();
        var keys = new List<VoxelCoord>();
        var seen = new HashSet<VoxelCoord>();
        while (rows.Read()) {
            VoxelCoord key = new(rows.GetInt32(0), rows.GetInt32(1), rows.GetInt32(2));
            if (!dirtyChunks.ContainsKey(key) && seen.Add(key)) keys.Add(key);
        }
        foreach (var (key, dirty) in dirtyChunks) {
            if ((flags == 0 || (dirty.Flags & flags) != 0) && bounds.Contains(key) && seen.Add(key)) keys.Add(key);
        }
        if (includeGenerated && chunkGenerator is { } generator && ((flags & 1) != 0 || generator.MayGenerateFluid)) {
            foreach (var key in generator.EnumerateCandidateChunks(bounds)) {
                if (!bounds.Contains(key) || seen.Contains(key)) continue;
                if ((flags & 1) != 0) {
                    // Candidate enumeration already promises potentially non-empty chunks. Defer
                    // procedural generation until a selected chunk actually needs a mesh snapshot.
                    seen.Add(key);
                    keys.Add(key);
                } else if ((flags & 2) != 0 && generator.MayGenerateFluid) {
                    var occupancy = Read(key).GetFluidOccupancy();
                    if (occupancy.WetCells != 0 && seen.Add(key)) keys.Add(key);
                }
            }
        }
        return keys;
    }

    internal List<VoxelCoord> StoredChunkKeys() {
        CheckRevision();
        using var command = Command("SELECT x,y,z FROM chunks UNION SELECT x,y,z FROM edits");
        using var rows = command.ExecuteReader();
        var keys = new HashSet<VoxelCoord>();
        while (rows.Read()) keys.Add(new(rows.GetInt32(0), rows.GetInt32(1), rows.GetInt32(2)));
        foreach (var key in dirtyChunks.Keys) keys.Add(key);
        return keys.OrderBy(key => key.Z).ThenBy(key => key.Y).ThenBy(key => key.X).ToList();
    }

    internal List<VoxelCoord> NextWetChunks(VoxelCoord after, int count) {
        CheckRevision();
        using var command = Command("""
            SELECT x,y,z FROM (
                SELECT x,y,z FROM chunks c WHERE (flags & 2)!=0 AND (x,y,z)>($x,$y,$z)
                    AND NOT EXISTS(SELECT 1 FROM edits e WHERE (e.x,e.y,e.z)=(c.x,c.y,c.z))
                UNION ALL
                SELECT x,y,z FROM edits WHERE (flags & 2)!=0 AND (x,y,z)>($x,$y,$z)
            ) ORDER BY x,y,z LIMIT $count
            """);
        Bind(command, after);
        command.Parameters.AddWithValue("$count", count + dirtyChunks.Count);
        using var rows = command.ExecuteReader();
        var keys = new List<VoxelCoord>();
        while (rows.Read()) {
            VoxelCoord key = new(rows.GetInt32(0), rows.GetInt32(1), rows.GetInt32(2));
            if (!dirtyChunks.ContainsKey(key)) keys.Add(key);
        }
        foreach (var (key, dirty) in dirtyChunks) {
            if ((dirty.Flags & 2) != 0 && CompareKeys(key, after) > 0) keys.Add(key);
        }
        keys.Sort(CompareKeys);
        if (keys.Count > count) keys.RemoveRange(count, keys.Count - count);
        return keys;
    }

    private static int CompareKeys(VoxelCoord left, VoxelCoord right) {
        int x = left.X.CompareTo(right.X);
        if (x != 0) return x;
        int y = left.Y.CompareTo(right.Y);
        return y != 0 ? y : left.Z.CompareTo(right.Z);
    }

    internal (string Schema, byte[] Json)? ReadUser(VoxelCoord cell) {
        CheckRevision();
        using var command = Command("""
            SELECT schema,json FROM user_edits WHERE x=$x AND y=$y AND z=$z
            UNION ALL SELECT schema,json FROM user_data WHERE x=$x AND y=$y AND z=$z LIMIT 1
            """);
        Bind(command, cell);
        using var row = command.ExecuteReader();
        return row.Read() && !row.IsDBNull(0) ? (row.GetString(0), (byte[])row.GetValue(1)) : null;
    }

    internal void StageUser(VoxelCoord cell, string? schema, byte[]? json) {
        CheckRevision();
        using var command = Command("INSERT OR REPLACE INTO user_edits VALUES($x,$y,$z,$schema,$json)");
        Bind(command, cell);
        command.Parameters.AddWithValue("$schema", (object?)schema ?? DBNull.Value);
        command.Parameters.AddWithValue("$json", (object?)json ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    private readonly LinkedList<VoxelCoord> activeCells = new();
    private readonly LinkedList<VoxelCoord> frontCells = new();
    private readonly Dictionary<VoxelCoord, LinkedListNode<VoxelCoord>> queuedCells = new();
    private readonly List<(LinkedListNode<VoxelCoord> Node, LinkedList<VoxelCoord>? OldLane,
        LinkedListNode<VoxelCoord>? OldNext)> frontierUndo = new();

    internal int ActiveCellCount => queuedCells.Count;
    internal bool HasActiveCells => ActiveCellCount != 0;

    internal void ClearActiveCells() {
        activeCells.Clear();
        frontCells.Clear();
        queuedCells.Clear();
    }

    internal void Activate(VoxelCoord cell, bool priority = false) {
        if (queuedCells.TryGetValue(cell, out var node)) {
            if (!priority || node.List == frontCells) return;
            RecordFrontierChange(node);
            activeCells.Remove(node);
            frontCells.AddLast(node);
            return;
        }
        node = new LinkedListNode<VoxelCoord>(cell);
        RecordFrontierChange(node);
        (priority ? frontCells : activeCells).AddLast(node);
        queuedCells.Add(cell, node);
    }

    internal bool TryPopActiveCell(bool preferFront, out VoxelCoord cell) {
        var node = preferFront ? frontCells.First ?? activeCells.First : activeCells.First ?? frontCells.First;
        if (node == null) {
            cell = default;
            return false;
        }
        cell = node.Value;
        RecordFrontierChange(node);
        node.List!.Remove(node);
        queuedCells.Remove(cell);
        return true;
    }

    private void RecordFrontierChange(LinkedListNode<VoxelCoord> node) {
        if (transaction != null) frontierUndo.Add((node, node.List, node.Next));
    }

    internal void AtomicEdit(Action action) {
        try {
            InTransaction(deferred: true, () => {
                CheckRevision();
                action();
            });
        } catch {
            // Reverse frontier operations without copying the entire queue.
            for (int i = frontierUndo.Count - 1; i >= 0; i--) {
                var (node, oldLane, oldNext) = frontierUndo[i];
                node.List?.Remove(node);
                if (oldLane == null) {
                    queuedCells.Remove(node.Value);
                } else {
                    if (oldNext == null) oldLane.AddLast(node);
                    else oldLane.AddBefore(oldNext, node);
                    queuedCells[node.Value] = node;
                }
            }
            throw;
        } finally {
            frontierUndo.Clear();
        }
    }

    internal void Save() {
        bool changed = false;
        InTransaction(deferred: false, () => {
            CheckRevision();
            if (!Dirty) return;
            changed = true;
            foreach (var (key, dirty) in dirtyChunks) PersistStaged(key, dirty);
            Execute("""
                DELETE FROM chunks WHERE (x,y,z) IN (SELECT x,y,z FROM edits WHERE data IS NULL);
                INSERT INTO chunks(x,y,z,flags,data) SELECT x,y,z,flags,data FROM edits WHERE data IS NOT NULL
                    ON CONFLICT(x,y,z) DO UPDATE SET flags=excluded.flags,data=excluded.data;
                DELETE FROM user_data WHERE (x,y,z) IN (SELECT x,y,z FROM user_edits WHERE json IS NULL);
                INSERT OR REPLACE INTO user_data SELECT x,y,z,schema,json FROM user_edits WHERE json IS NOT NULL;
                UPDATE metadata SET revision=revision+1 WHERE id=1;
                DELETE FROM edits;
                DELETE FROM user_edits;
                """);
        });
        if (changed) {
            revision++;
            dirtyChunks.Clear();
        }
    }

    private void InTransaction(bool deferred, Action action) {
        using var tx = connection.BeginTransaction(deferred);
        transaction = tx;
        dirtyBeforeTransaction.AddRange(dirtyChunks);
        try {
            action();
            tx.Commit();
        } catch {
            dirtyChunks.Clear();
            foreach (var (key, before) in dirtyBeforeTransaction) dirtyChunks.Add(key, before);
            cache.Clear();
            lru.Clear();
            foreach (var (key, dirty) in dirtyChunks) cache.Add(key, lru.AddFirst((key, dirty.Chunk)));
            throw;
        } finally {
            dirtyBeforeTransaction.Clear();
            transaction = null;
        }
    }

    private static byte[] Encode(TerrainChunk chunk) {
        using var timing = TerrainProfile.Measure("chunk_encode");
        using var raw = new MemoryStream(CellBytes * TerrainChunk.CellCount);
        using (var writer = new BinaryWriter(raw, System.Text.Encoding.UTF8, leaveOpen: true)) {
            foreach (var cell in chunk.Cells) {
                writer.Write(cell.Density);
                writer.Write((ushort)cell.Material);
                writer.Write(cell.Color.R);
                writer.Write(cell.Color.G);
                writer.Write(cell.Color.B);
                writer.Write((ushort)cell.Fluid);
                writer.Write(cell.Amount);
            }
            if (chunk.Cells.Any(cell => cell.UserData != 0)) {
                foreach (var cell in chunk.Cells) writer.Write(cell.UserData);
            }
        }
        using var stream = new MemoryStream();
        using (var compressed = new BrotliStream(stream, CompressionLevel.Fastest, leaveOpen: true)) {
            compressed.Write(raw.GetBuffer().AsSpan(0, (int)raw.Length));
        }
        return stream.ToArray();
    }

    private static TerrainChunk Decode(byte[] data) {
        using var timing = TerrainProfile.Measure("chunk_decode");
        using var compressed = new BrotliStream(new MemoryStream(data, writable: false), CompressionMode.Decompress);
        var bytes = new byte[CellBytes * TerrainChunk.CellCount];
        compressed.ReadExactly(bytes);
        using var reader = new BinaryReader(new MemoryStream(bytes, writable: false));
        var chunk = new TerrainChunk();
        for (int i = 0; i < chunk.Cells.Length; i++) {
            chunk.Cells[i] = new(reader.ReadSingle(), (TerrainMaterial)reader.ReadUInt16(),
                new(reader.ReadSingle(),reader.ReadSingle(),reader.ReadSingle()),
                (FluidType)reader.ReadUInt16(),reader.ReadUInt16());
        }
        int first = compressed.ReadByte();
        if (first >= 0) {
            using var userData = new BinaryReader(compressed, System.Text.Encoding.UTF8, leaveOpen: true);
            chunk.Cells[0] = chunk.Cells[0] with { UserData = (ushort)(first | userData.ReadByte() << 8) };
            for (int i = 1; i < chunk.Cells.Length; i++)
                chunk.Cells[i] = chunk.Cells[i] with { UserData = userData.ReadUInt16() };
            if (compressed.ReadByte() >= 0) throw new InvalidDataException("Invalid terrain chunk size.");
        }
        return chunk;
    }

    public void Dispose() => connection.Dispose();
}
