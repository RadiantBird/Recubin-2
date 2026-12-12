using System.Numerics;
using System.Diagnostics;
using Recubin;
using SDL3;

internal static class TerrainChecks {
    private static readonly Color3 RockColor = new(0.63f,0.43f,0.23f);
    private static readonly Color3 WallColor = new(0.54f,0.58f,0.61f);
    private const string Schema = "sample.terrain-marker/1";
    public sealed record Marker(string Label,int Count);

    internal static void Run(bool render) {
        var directory = Directory.CreateTempSubdirectory("recubin-terrain-");
        try {
            Storage(Path.Combine(directory.FullName,"storage.sterrain"));
            FrontierRollback(Path.Combine(directory.FullName,"frontier.sterrain"));
            DeferredChunks(Path.Combine(directory.FullName,"deferred.sterrain"));
            ProceduralChunks(Path.Combine(directory.FullName,"procedural.sterrain"));
            UndergroundCameraAndCandidates(Path.Combine(directory.FullName,"underground.sterrain"),render);
            MeshAndPhysics(Path.Combine(directory.FullName,"physics.sterrain"),render);
            if (render) SolidMiningReadback(Path.Combine(directory.FullName,"mining.sterrain"));
            if (render) NeonReadback(directory.FullName);
            foreach (Vector3? gravity in new Vector3?[]{null,new(1,-1,0),Vector3.Zero}) {
                Fluid(Path.Combine(directory.FullName,$"water-{Guid.NewGuid():N}.sterrain"),gravity);
            }
            CrossChunkFluid(Path.Combine(directory.FullName,"cross-chunk.sterrain"));
            SmallFluidTransfers(Path.Combine(directory.FullName,"small-fluid-transfers.sterrain"));
            GravityDrainsSmallVolumes(Path.Combine(directory.FullName,"fluid-gravity-drain.sterrain"), sideways: false);
            GravityDrainsSmallVolumes(Path.Combine(directory.FullName,"fluid-oblique-drain.sterrain"), sideways: true);
            FluidWorkCarryover(Path.Combine(directory.FullName,"fluid-carryover.sterrain"));
            FluidCadence(Path.Combine(directory.FullName,"fluid-cadence.sterrain"));
            WaterRenderThrottle(Path.Combine(directory.FullName,"fluid-render-throttle.sterrain"));
            ParallelFluid(Path.Combine(directory.FullName,"parallel-fluid.sterrain"));
            ContinuousWater(Path.Combine(directory.FullName,"continuous-water.sterrain"));
            SampleScenes(directory.FullName);
            Console.WriteLine(render ? "Terrain, water and GPU readback checks passed." : "Terrain and water checks passed.");
        } finally {
            directory.Delete(recursive:true);
        }
    }

    internal static void WriteFixtures(string directory) {
        Directory.CreateDirectory(directory);
        var terrain = Create(Path.Combine(directory,"SmoothTerrainTest.sterrain"));
        try {
            for (int z=-12;z<=12;z++) {
                for (int x=-13;x<=13;x++) {
                    float height = 2.4f*MathF.Exp(-(x*x+z*z)/55f) + 0.6f*MathF.Sin(x*0.3f);
                    for (int y=-2;y<=4;y++) {
                        float density = Math.Clamp(height-y,-1,1);
                        if (density == -1) continue;
                        terrain.SetVoxel(new(x,y,z),new(density,TerrainMaterial.Rock,RockColor));
                    }
                }
            }
            terrain.SetUserData(new(0,0,0),Schema,new Marker("Demo marker",7));
            terrain.Save();
        } finally {
            terrain.DiscardChanges();
        }

        var bounds = Box(-2,-2,-2,21,8,9);
        var tank = Create(Path.Combine(directory,"WaterTest.sterrain"),bounds);
        try {
            tank.Fill(Box(-2,-2,-2,21,-1,9),TerrainMaterial.Concrete,WallColor);
            tank.Fill(Box(-1,0,-1,19,0,8),TerrainMaterial.Concrete,WallColor);
            tank.Fill(Box(-1,1,-1,19,3,-1),TerrainMaterial.Concrete,WallColor);
            tank.Fill(Box(-1,1,8,19,3,8),TerrainMaterial.Concrete,WallColor);
            tank.Fill(Box(-1,4,-1,6,6,-1),TerrainMaterial.Concrete,WallColor);
            tank.Fill(Box(-1,4,8,6,6,8),TerrainMaterial.Concrete,WallColor);
            tank.Fill(Box(-1,1,0,-1,5,7),TerrainMaterial.Concrete,WallColor);
            tank.Fill(Box(19,1,0,19,5,7),TerrainMaterial.Concrete,WallColor);
            tank.Fill(Box(6,1,0,6,5,7),TerrainMaterial.Concrete,WallColor);
            tank.SetVoxels(Box(0,1,0,5,3,7),Water(1));
            tank.Save();
        } finally {
            tank.DiscardChanges();
        }
    }

    private static void FrontierRollback(string path) {
        TerrainStore.Create(path, 1, null);
        using var store = new TerrainStore(path);
        VoxelCoord left = new(-1, 0, 0), right = new(16, 0, 0), added = new(32, 0, 0);
        store.AtomicEdit(() => {
            store.Activate(left);
            store.Activate(right);
            store.Activate(left);
        });
        Throws<IOException>(() => store.AtomicEdit(() => {
            store.Activate(right, priority: true);
            Require(store.TryPopActiveCell(preferFront: true, out var first) && first == right, "promotion moves work to the front lane");
            store.Activate(right, priority: true);
            store.Activate(added, priority: true);
            Require(store.TryPopActiveCell(preferFront: false, out var next) && next == left, "regular work still receives a turn");
            throw new IOException("Simulated terrain edit failure.");
        }));
        store.AtomicEdit(() => {
            Require(store.TryPopActiveCell(preferFront: true, out var first) && first == left &&
                store.TryPopActiveCell(preferFront: true, out var next) && next == right,
                "rollback restores order and priority and removes new work");
        });
        Require(!store.HasActiveCells, "frontier drains across chunk boundaries");
    }

    private static void DeferredChunks(string path) {
        TerrainStore.Create(path, 1, null);
        VoxelCoord old = new(0, 0, 0), fresh = new(1, 0, 0);
        var wet = new TerrainChunk();
        wet.Cells[0] = TerrainCell.Empty with { Fluid = FluidType.Water, Amount = 123 };
        using (var store = new TerrainStore(path)) {
            store.AtomicEdit(() => store.Stage(old, wet));
            store.Save();

            store.AtomicEdit(() => {
                store.Stage(old, TerrainChunk.Empty);
                store.Stage(fresh, wet);
            });
            Require(store.Dirty, "resident edits are unsaved");
            Require(store.Find(Box(0,0,0,1,0,0), 2).SequenceEqual(new[] { fresh }), "resident edits replace indexed results");
            Require(store.NextWetChunks(new(-1,0,0), 1).SequenceEqual(new[] { fresh }), "a resident deletion masks a saved wet chunk");

            Throws<IOException>(() => store.AtomicEdit(() => {
                for (int i = 2; i <= TerrainStore.CacheLimit + 2; i++) store.Stage(new(i,0,0), wet);
                Require(store.Read(fresh).Cells[0].Amount == 123, "dirty eviction can be reloaded before save");
                throw new IOException("Simulated edit failure after spilling dirty chunks.");
            }));
            Require(store.Read(old).Cells[0].Amount == 0 && store.Read(fresh).Cells[0].Amount == 123,
                "rollback preserves earlier resident edits even after spilling");
            Require(store.Read(new(2,0,0)).Cells[0].Amount == 0, "rollback removes new spilled edits");
            store.Save();
        }
        using var reopened = new TerrainStore(path);
        Require(reopened.Read(old).Cells[0].Amount == 0 && reopened.Read(fresh).Cells[0].Amount == 123,
            "save flushes resident deletions and values");
    }

    private static void ProceduralChunks(string path) {
        TerrainStore.Create(path, 1, null);
        var generator = new TestChunkGenerator(seed: 17, radius: 14);
        var terrain = new SmoothTerrain { FilePath = path };
        terrain.SetChunkGenerator(generator);
        try {
            Voxel first = terrain.GetVoxel(new(-14,0,0));
            Require(first.Density > 0, "a missing chunk is generated from the provider");
            var generated = generator.GenerateChunk(new(-1,0,0));
            var regenerated = generator.GenerateChunk(new(-1,0,0));
            Require(generated.Cells.SequenceEqual(regenerated.Cells), "chunk generation is deterministic");
            Require(terrain.ExportChunkOverrides().Count == 0, "reading generated chunks does not persist them");
            Require(terrain.GetVoxel(new(64,0,0)) == Voxel.Empty, "finite generator bounds return empty terrain");
            Require(terrain.MeshCandidates(new VoxelBounds(new(-1,0,0),new(0,0,0)),true,false).Count > 0,
                "generated chunks are mesh candidates");

            terrain.Carve(new VoxelBounds(new(0,0,0),new(15,15,15)));
            var changed = terrain.ExportChunkOverrides();
            Require(changed.Any(chunk => chunk.ChunkCoordinate == default), "edited chunks can be exported");
            terrain.Save();
            terrain.DiscardChanges();

            var reopened = new SmoothTerrain { FilePath = path };
            reopened.SetChunkGenerator(generator);
            try {
                Require(reopened.GetVoxel(default).Density <= 0, "an empty override prevents mined terrain from regenerating");
                Require(reopened.GetVoxel(new(-9,0,0)).Density > 0, "an unmodified chunk regenerates after reload");
                var restored = reopened.ExportChunkOverrides();
                Require(restored.Any(chunk => chunk.ChunkCoordinate == default && chunk.Data.Cells.ToArray().All(cell => cell.Density <= 0)),
                    "empty chunk tombstones survive save and reload");
            } finally {
                reopened.DiscardChanges();
            }
        } finally {
            terrain.DiscardChanges();
        }
    }

    private static void UndergroundCameraAndCandidates(string path, bool render) {
        TerrainStore.Create(path, 1, null);
        var workspace = new Workspace();
        var terrain = new SmoothTerrain { FilePath = path, Parent = workspace };
        terrain.SetChunkGenerator(new SolidTestGenerator());
        try {
            var pocket = new VoxelCoord(0, -10, 0);
            var wall = new VoxelCoord(0, -10, -1);
            var range = new VoxelBounds(new(-2,-12,-2),new(2,-8,2));
            Require(terrain.MeshCandidates(range, solid: true, fluid: false).Count == 0,
                "unedited underground solid chunks do not need meshes");
            terrain.SetVoxels(new VoxelBounds(new(0,-160,0),new(15,-145,15)), Voxel.Empty);
            var candidates = terrain.MeshCandidates(range, solid: true, fluid: false);
            Require(candidates.Contains(pocket) && candidates.Contains(wall) && candidates.Count <= 8,
                "a fully empty override exposes walls in neighboring chunks");

            var character = new Model { Parent = workspace };
            var root = new Cube { Name = "Root", Parent = character, Position = new(8,-152,2) };
            var camera = new Camera { Mode = CameraMode.Character, Position = new(8,-152,-12) };
            var user = new User(camera) { Character = character };
            user.UpdateCamera(Vector3.Zero,Vector2.Zero,Vector2.Zero,0,0,workspace);
            Require(camera.WorldPosition.Z > -0.5f && camera.WorldPosition.Z < root.WorldPosition.Z,
                "the character camera stops before a wall between chunks");

            terrain.SetVoxels(new VoxelBounds(new(0,-160,-16),new(15,-145,-1)), Voxel.Empty);
            user.UpdateCamera(Vector3.Zero,Vector2.Zero,Vector2.Zero,0,0,workspace);
            Require(Vector3.Distance(camera.WorldPosition,new(8,-152,-12)) < 0.001f,
                "the character camera returns to its requested distance after clearing the wall");

            if (render) {
                _ = new Lighting { AmbientBrightness = 1, Parent = workspace };
                using var renderer = new RenderEngine(workspace,camera);
                renderer.InitializeViewport();
                byte[] pixels = CaptureComplete(renderer);
                Require(CountPixels(pixels,(r,g,b) => r>g+24 && r>b+30)>130000,
                    "the underground scene renders solid walls around the camera");
            }

            var overrides = terrain.ExportChunkOverrides();
            terrain.DiscardChanges();
            terrain.ImportChunkOverrides(overrides);
            Require(terrain.MeshCandidates(range, solid: true, fluid: false).Contains(wall),
                "reloaded empty overrides still contribute underground mesh candidates");
        } finally {
            terrain.DiscardChanges();
        }
    }

    private sealed class SolidTestGenerator : ITerrainChunkGenerator {
        public VoxelBounds? CellBounds => null;
        public bool MayGenerateFluid => false;
        public IEnumerable<VoxelCoord> EnumerateCandidateChunks(VoxelBounds bounds) =>
            throw new InvalidOperationException("Solid mesh lookup should use the density boundary candidates.");
        public IEnumerable<VoxelCoord> EnumerateSolidMeshCandidates(VoxelBounds bounds) => [];
        public TerrainChunkData GenerateChunk(VoxelCoord key) {
            var data = new TerrainChunkData();
            for (int z = 0; z < TerrainChunkData.Size; z++)
                for (int y = 0; y < TerrainChunkData.Size; y++)
                    for (int x = 0; x < TerrainChunkData.Size; x++)
                        data[x,y,z] = new(1,TerrainMaterial.Rock,RockColor);
            return data;
        }
    }

    private sealed class TestChunkGenerator(int seed, int radius) : ITerrainChunkGenerator {
        public VoxelBounds? CellBounds { get; } = new VoxelBounds(new(-32,-32,-32),new(32,32,32));

        public IEnumerable<VoxelCoord> EnumerateCandidateChunks(VoxelBounds chunkBounds) {
            for (int z = chunkBounds.Min.Z; z <= chunkBounds.Max.Z; z++)
                for (int y = chunkBounds.Min.Y; y <= chunkBounds.Max.Y; y++)
                    for (int x = chunkBounds.Min.X; x <= chunkBounds.Max.X; x++) {
                        int minX = x * TerrainChunk.Size, minY = y * TerrainChunk.Size, minZ = z * TerrainChunk.Size;
                        int dx = AxisDistance(0, minX, minX + TerrainChunk.Size - 1);
                        int dy = AxisDistance(0, minY, minY + TerrainChunk.Size - 1);
                        int dz = AxisDistance(0, minZ, minZ + TerrainChunk.Size - 1);
                        if (dx*dx + dy*dy + dz*dz <= radius*radius) yield return new(x,y,z);
                    }
        }

        public TerrainChunkData GenerateChunk(VoxelCoord chunkCoordinate) {
            var data = new TerrainChunkData();
            int startX = chunkCoordinate.X * TerrainChunk.Size;
            int startY = chunkCoordinate.Y * TerrainChunk.Size;
            int startZ = chunkCoordinate.Z * TerrainChunk.Size;
            var color = new Color3(0.3f + (seed & 7) * 0.01f,0.35f,0.4f);
            for (int z = 0; z < TerrainChunk.Size; z++)
                for (int y = 0; y < TerrainChunk.Size; y++)
                    for (int x = 0; x < TerrainChunk.Size; x++) {
                        int px = startX + x, py = startY + y, pz = startZ + z;
                        if (px*px + py*py + pz*pz <= radius*radius)
                            data[x,y,z] = new(1,TerrainMaterial.Rock,color);
                    }
            return data;
        }

        private static int AxisDistance(int origin, int min, int max) =>
            origin < min ? min - origin : origin > max ? origin - max : 0;
    }

    private static void Storage(string path) {
        var unassigned = new SmoothTerrain();
        Throws<InvalidOperationException>(() => unassigned.GetVoxel(default));
        Throws<InvalidOperationException>(() => unassigned.GetVoxels(Box(0,0,0,1,1,1)));
        Throws<InvalidOperationException>(unassigned.Save);
        var terrain = Create(path,Box(-2,-2,-2,3,3,3));
        var concurrent = new SmoothTerrain { FilePath = path };
        try {
            Throws<IOException>(() => terrain.CreateData());
            Require(terrain.GetVoxel(new(-1,0,0)) == Voxel.Empty,"missing cell defaults");
            terrain.Fill(Box(-17,1,0,16,1,0),TerrainMaterial.Rock,RockColor);
            Require(terrain.GetVoxels(Box(-17,1,0,16,1,0)).Count(p => p.Value.Density > 0)==34,"signed chunk boundaries");
            Require(terrain.GetVoxels(default(VoxelCoord),1).Count()==7,"sphere selection");
            terrain.SetMaterial(default(VoxelCoord),1,TerrainMaterial.Soil);
            Require(terrain.GetVoxel(new(0,1,0)).Material==TerrainMaterial.Soil,"sphere material edit");
            terrain.SetVoxel(new(1,0,0),Water(0.5f));
            Throws<InvalidOperationException>(() => terrain.Fill(Box(0,0,0,1,0,0),TerrainMaterial.Rock,RockColor));
            Require(terrain.GetVoxel(default).Density < 0,"failed multi-cell edit rolls back");
            Throws<InvalidOperationException>(() => terrain.SetVoxel(new(4,0,0),Water(1)));
            Throws<ArgumentOutOfRangeException>(() => terrain.SetVoxel(default,Voxel.Empty with { Density=float.NaN }));
            var marker = new Marker("Ridge",12);
            terrain.SetUserData(default,Schema,marker);
            Throws<InvalidDataException>(() => terrain.TryGetUserData<Marker>(default,"other/1",out _));
            Throws<NotSupportedException>(() => terrain.SetUserData(default,Schema,(Action)(() => { })));
            Require(terrain.TryGetUserData<Marker>(default,Schema,out var value) && value==marker,"prior value survives serialization failure");

            for (int i=0;i<TerrainStore.CacheLimit+10;i++) {
                terrain.SetVoxel(new(32+i*16,10,90),new Voxel(0.6f,TerrainMaterial.Rock,RockColor) { UserData = i == 0 ? (ushort)43210 : (ushort)0 });
            }
            Require(terrain.CachedChunks <= TerrainStore.CacheLimit,"bounded chunk cache");
            Require(terrain.GetVoxel(new(32,10,90)).Density==0.6f,"dirty eviction reloads from staging");
            Require(terrain.ExportChunkOverrideAt(new(32,10,90)).Data[0,10,10].UserData == 43210,
                "dirty eviction preserves voxel user data in exported overrides");
            Require(terrain.MeshCandidates(Box(0,0,0,0,0,0),true,false).SetEquals(new[]{default(VoxelCoord)}),"indexed local query");
            Throws<InvalidOperationException>(() => terrain.FilePath = path + ".other");
            terrain.Save();
            concurrent.SetUserData(new(2,0,0),Schema,new Marker("Winner",1));
            terrain.SetUserData(new(3,0,0),Schema,new Marker("Loser",1));
            concurrent.Save();
            Throws<InvalidOperationException>(terrain.Save);
            Require(terrain.HasUnsavedChanges,"save conflict retains edits");
            terrain.DiscardChanges();
            Require(terrain.TryGetUserData<Marker>(default,Schema,out value) && value==marker,"saved JSON reload");
            Require(terrain.GetVoxel(new(32,10,90)).Density==0.6f,"saved evicted chunk reload");
            Require(terrain.GetVoxel(new(32,10,90)).UserData == 43210, "saved voxel user data reloads");
            Require(terrain.RemoveUserData(default) && !terrain.RemoveUserData(default),"delete sparse data");
            terrain.Save();
            terrain.DiscardChanges();
            Require(!terrain.TryGetUserData<Marker>(default,Schema,out _),"deleted user data stays deleted");
        } finally {
            terrain.DiscardChanges();
            concurrent.DiscardChanges();
        }
    }

    private static void MeshAndPhysics(string path, bool render) {
        var root = new Application();
        var workspace = new Workspace { Name="Workspace",Parent=root };
        var terrain = Create(path,Box(-25,-4,-15,25,10,15));
        terrain.Parent = workspace;
        try {
            terrain.Fill(Box(-19,-2,-8,21,0,18),TerrainMaterial.Rock,RockColor);
            var left = terrain.SolidMesh(new(-1,0,0));
            var right = terrain.SolidMesh(default);
            var coarse = terrain.SolidMesh(default,far:true);
            Require(coarse.Indices.Length < right.Indices.Length,"far LOD reduces triangle count");
            HashSet<(Vector3,Vector3)> Boundary(TerrainMesh mesh,float x) => mesh.Vertices
                .Where(v => v.Position.X == x && v.Position.Z >= 1 && v.Position.Z <= 15)
                .Select(v => (v.Position with { X=0 },v.Normal)).ToHashSet();
            Require(Boundary(left,16).Count > 0 && Boundary(left,16).SetEquals(Boundary(right,0)),"shared chunk vertices and normals");
            Require(Boundary(left,16).SetEquals(Boundary(coarse,0)),"mixed LOD keeps seams");
            TerrainMesh neighbor = terrain.SolidMesh(new(1,0,0));
            terrain.Fill(Box(49,-2,1,54,0,5),TerrainMaterial.Rock,RockColor);
            TerrainMesh distant = terrain.SolidMesh(new(3,0,0));

            var solidEdits = new HashSet<VoxelCoord?>();
            var collisionEdits = new HashSet<VoxelCoord?>();
            terrain.GeometryChanged += (key,solid,_) => { if (solid) solidEdits.Add(key); };
            terrain.CollisionGeometryChanged += key => collisionEdits.Add(key);
            var seam = new VoxelCoord(15,0,5);
            var beforePaint = terrain.GetVoxel(seam);
            terrain.SetVoxel(seam,beforePaint with { Color = new Color3(0.9f,0.2f,0.1f) });
            Require(solidEdits.Contains(new VoxelCoord(1,0,0)) && collisionEdits.Count == 0,
                "painting a sampled boundary updates rendering only");
            terrain.SetVoxel(seam,beforePaint);
            left = terrain.SolidMesh(new(-1,0,0));
            right = terrain.SolidMesh(default);
            neighbor = terrain.SolidMesh(new(1,0,0));
            terrain.Fill(Box(6,4,6,8,6,8),TerrainMaterial.Rock,RockColor);
            solidEdits.Clear();
            terrain.Carve(Box(6,4,6,8,6,8));
            Require(solidEdits.SetEquals([default(VoxelCoord)]) && collisionEdits.SetEquals([default(VoxelCoord)]),
                "an interior density edit only invalidates its own solid mesh and collider");

            var floorTarget = new Cube { Name="Falling",Parent=workspace,Position=new(0,4,0),Size=Vector3.One };
            using (var physics = new PhysicsEngine(workspace)) {
                for (int i=0;i<160;i++) physics.Update(1f/60);
                Require(floorTarget.WorldPosition.Y is > 0.75f and < 1.3f,$"Bepu supports the Cube (Y={floorTarget.WorldPosition.Y})");
                terrain.Carve(Box(-2,-2,-2,2,0,2));
                Require(!ReferenceEquals(right,terrain.SolidMesh(default)) && !ReferenceEquals(left,terrain.SolidMesh(new(-1,0,0))),
                    "editing a seam invalidates both chunks sharing its samples");
                Require(ReferenceEquals(neighbor,terrain.SolidMesh(new(1,0,0))),"editing the opposite seam keeps this neighbor cached");
                Require(ReferenceEquals(distant,terrain.SolidMesh(new(3,0,0))),"unaffected mesh remains cached");
                for (int i=0;i<25;i++) physics.Update(1f/60);
                Require(floorTarget.WorldPosition.Y < -2,"carving drops a sleeping Cube");

                var probe = new Cube { Name="CacheProbe",Parent=workspace,Position=new(51,4,3),Size=Vector3.One };
                for (int i=0;i<90;i++) physics.Update(1f/60);
                Require(probe.WorldPosition.Y is > 0.75f and < 1.3f,"the distant floor supports the cache probe");
                probe.Position = new(100,4,3);
                physics.Update(1f/60);
                terrain.Carve(Box(50,-2,2,52,0,4));
                probe.Position = new(51,4,3);
                for (int i=0;i<30;i++) physics.Update(1f/60);
                Require(probe.WorldPosition.Y < -2,"editing an inactive chunk invalidates its cached collider");
                probe.Parent = null;
            }
            terrain.FluidGravity = Vector3.Zero;
            string scenePath = Path.ChangeExtension(path,"rcbn");
            new FileManager().Save(scenePath,root);
            var loadedRoot = new FileManager().Load(scenePath);
            var loaded = (SmoothTerrain)loadedRoot.Children["Workspace"].Children["SmoothTerrain"];
            Require(loaded.FilePath == path && loaded.FluidGravity == Vector3.Zero,"rcbn resource and nullable gravity round-trip");

            if (render) {
                floorTarget.Parent = null;
                terrain.Fill(Box(-10,-2,-8,10,0,8),TerrainMaterial.Rock,RockColor);
                var sun = new DirectionalLight { Direction = new(-1,-2,-1),Parent=workspace };
                sun.Source.Brightness = 0.65f;
                var camera = new Camera();
                Vector3 eye = new(5,9,14);
                Matrix4x4.Invert(Matrix4x4.CreateLookAt(eye,Vector3.Zero,Vector3.UnitY),out var cameraWorld);
                camera.CFrame = new(eye,Quaternion.CreateFromRotationMatrix(cameraWorld));
                var clock = new MeshClock();
                using var renderer = new RenderEngine(workspace,camera) { TerrainClock = clock };
                renderer.InitializeViewport();
                byte[] dryBaseline = CaptureComplete(renderer);
                terrain.SetVoxels(Box(2,1,0,6,2,3),Water(0.82f));
                byte[] image = CaptureComplete(renderer);
                Require(CountPixels(image,(r,g,b) => r>80 && r>g+24 && r>b+30)>2000,"visible solid terrain pixels");
                Require(!image.SequenceEqual(dryBaseline),"liquid changes the actual rendered frame");
                // Edit an interior region of one chunk twice during the cooldown.
                int refreshes = renderer.LiquidMeshRefreshCount;
                var surface = Box(2,2,1,6,2,2);
                terrain.SetVoxels(surface,Water(0.55f));
                Require(Capture(renderer).SequenceEqual(image) && renderer.TerrainUploadPending,
                    "the previous liquid mesh remains visible while refresh is pending");
                terrain.SetVoxels(surface,Water(0.25f));
                Capture(renderer);
                Require(renderer.LiquidMeshRefreshCount == refreshes,"two changes do not trigger intermediate uploads");
                clock.Milliseconds = 150;
                byte[] refreshed = CaptureComplete(renderer);
                Require(renderer.LiquidMeshRefreshCount == refreshes + 1 && !refreshed.SequenceEqual(image),
                    "only one upload reflects the latest liquid surface");
                terrain.SetVoxels(Box(2,1,0,6,2,3),Voxel.Empty);
                byte[] drained = CaptureComplete(renderer);
                Require(drained.SequenceEqual(dryBaseline),"a fully drained chunk returns to the dry reference image");

                terrain.Carve(Box(-3,-2,-3,1,0,3));
                byte[] carved = CaptureComplete(renderer);
                Require(!drained.SequenceEqual(carved),"GPU mesh updates after carving");
            }
        } finally {
            terrain.DiscardChanges();
        }
    }

    private static void NeonReadback(string directory) {
        string path = Path.Combine(directory, "neon.sterrain");
        var terrain = Create(path);
        try {
            var app = new Application();
            var workspace = new Workspace { Name = "Workspace", Parent = app };
            var camera = new Camera {
                Name = "Camera", Parent = app,
                CFrame = new(new(16,56,0), Quaternion.CreateFromAxisAngle(Vector3.UnitX,-MathF.PI/2))
            };
            _ = new Lighting { AmbientBrightness = 0, ShadowsEnabled = false, Parent = workspace };
            var white = new Color3(1,1,1);
            var red = new Color3(0.85f,0.09f,0.03f);
            var green = new Color3(0.04f,0.8f,0.12f);
            terrain.Fill(Box(-20,-2,-20,60,0,20),TerrainMaterial.Rock,white);
            terrain.Fill(Box(14,0,-2,17,0,2),TerrainMaterial.Neon,red);
            terrain.Save();
            terrain.DiscardChanges();
            Require(terrain.GetVoxel(new(16,0,0)).Material == TerrainMaterial.Neon, "terrain Neon persists in SQLite");
            terrain.Parent = workspace;
            var lamp = new Cube { Name = "Lamp", Parent = workspace, Position = new(0,3,0), Size = new(2),
                Anchored = true, Color = green, Material = Material.Neon, Transparency = 1 };
            string scenePath = Path.Combine(directory,"neon.rcbn");
            var files = new FileManager();
            files.Save(scenePath,app);
            var reloaded = (Cube)files.Load(scenePath).Children["Workspace"].Children["Lamp"];
            Require(reloaded.Material == Material.Neon && reloaded.Mass == 8 * PhysicalProperties.For(Material.Plastic).Density,
                "Cube Neon round-trips in scenes with the expected mass");
            using var renderer = new RenderEngine(workspace,camera);
            renderer.InitializeViewport();
            byte[] terrainFrame = CaptureComplete(renderer);
            var surface = Pixel(terrainFrame, new(16,0.5f,0));
            var nearby = Pixel(terrainFrame, new(16,0.5f,3));
            var distant = Pixel(terrainFrame, new(45,0.5f,0));
            Require(surface.R > 120 && surface.R > surface.G + 50, "Neon terrain emits in a dark scene");
            Require(nearby.R > 8 && nearby.R > nearby.G + 5 && distant.R == 0,
                "terrain Neon lights nearby rock across a chunk boundary and has finite range");
            var terrainMesh = TerrainMesher.Solid(TerrainMeshSource.Live(terrain),new(0,0,0),collectEmission:true);
            Require(terrainMesh.Emitters.Length is > 0 and <= 8, "terrain emitters are aggregated by region");
            // Fully enclose a patch to check that solid-to-solid boundaries do not emit.
            terrain.Fill(Box(34,-1,-2,37,-1,2),TerrainMaterial.Neon,red);
            Require(TerrainMesher.Solid(TerrainMeshSource.Live(terrain),new(2,0,0),collectEmission:true)
                .Emitters.Length == 0 &&
                TerrainMesher.Solid(TerrainMeshSource.Live(terrain),new(2,-1,0),collectEmission:true)
                .Emitters.Length == 0, "buried Neon produces no emitter");
            terrain.Carve(Box(34,0,-2,37,0,2));
            Require(Pixel(CaptureComplete(renderer),new(36,-0.5f,0)).R > 120, "carving rock exposes buried Neon");
            terrain.Fill(Box(34,-2,-2,37,0,2),TerrainMaterial.Rock,white);
            terrain.Carve(Box(14,0,-2,17,0,2));
            Require(Pixel(CaptureComplete(renderer),new(16,0.5f,3)).R == 0 && renderer.NeonLightCount == 0,
                "terrain light disappears when the source is mined");

            lamp.Transparency = 0;
            byte[] cubeFrame = CaptureComplete(renderer);
            Require(Pixel(cubeFrame,new(0,4,0)).G > 120 && Pixel(cubeFrame,new(3,0.5f,0)).G > 20 &&
                Pixel(cubeFrame,new(45,0.5f,0)).G == 0, "Neon Cube emits and lights nearby rock within range");
            lamp.Transparency = 0.5f;
            int halfBrightness = Pixel(CaptureComplete(renderer),new(3,0.5f,0)).G;
            Require(halfBrightness > 0 && halfBrightness < Pixel(cubeFrame,new(3,0.5f,0)).G, "opacity controls Cube lighting");
            lamp.Transparency = 0;
            lamp.Position = new(28,3,0);
            var moved = CaptureComplete(renderer);
            Require(Pixel(moved,new(3,0.5f,0)).G == 0 && Pixel(moved,new(31,0.5f,0)).G > 20, "Neon light follows its Cube");
            lamp.Material = Material.Plastic;
            Require(Pixel(CaptureComplete(renderer),new(31,0.5f,0)).G == 0, "changing the Cube material stops lighting");

            for (int i = 0; i < 8; i++) {
                var light = new DirectionalLight { Name = "Light" + i, Direction = -Vector3.UnitY, Parent = workspace };
                light.Source.Brightness = 0.01f;
                light.Source.Color = new(0,0,1);
            }
            terrain.SetMaterial(Box(-19,-2,-19,59,0,19),TerrainMaterial.Neon);
            var broad = CaptureComplete(renderer);
            var broadMesh = TerrainMesher.Solid(TerrainMeshSource.Live(terrain),new(0,0,0),collectEmission:true);
            Require(broadMesh.Emitters.Length is > 0 and <= 8 && renderer.NeonLightCount == RenderEngine.MaxNeonLights,
                "a large terrain surface stays within both emitter limits with eight regular lights present");
            Require(Pixel(broad,new(31,0.5f,0)).R > 120, "ordinary lights leave Neon emission visible");
            terrain.SetMaterial(Box(-19,-2,-19,59,0,19),TerrainMaterial.Rock);
            lamp.Material = Material.Neon;
            Require(Pixel(CaptureComplete(renderer),new(31,0.5f,0)).G > 20 && renderer.NeonLightCount == 1,
                "Neon lighting remains active when all regular light slots are occupied");
            lamp.Destroy();
            var removed = Pixel(CaptureComplete(renderer),new(31,0.5f,0));
            Require(removed.G == 0 && removed.B > 0 && renderer.NeonLightCount == 0,
                "removing the Cube leaves the ordinary lights in place");

            (int R, int G, int B) Pixel(byte[] image, Vector3 position) {
                var clip = Vector4.Transform(new Vector4(position,1), camera.View * camera.Projection);
                int x = (int)((clip.X / clip.W + 1) * 240);
                int y = (int)((1 - clip.Y / clip.W) * 160);
                int offset = (y * 480 + x) * 4;
                return (image[offset + 2],image[offset + 1],image[offset]);
            }
        } finally {
            terrain.DiscardChanges();
        }
    }

    private static void SolidMiningReadback(string path) {
        var workspace = new Workspace();
        var terrain = Create(path,null);
        try {
            terrain.Fill(Box(-36,-5,-36,35,-1,35),TerrainMaterial.Rock,RockColor);
            var sun = new DirectionalLight { Direction = new(-1,-2,-1),Parent=workspace };
            sun.Source.Brightness = 0.65f;
            var camera = new Camera {
                CFrame = new(new(0,65,0),Quaternion.CreateFromAxisAngle(Vector3.UnitX,-MathF.PI/2))
            };
            using var renderer = new RenderEngine(workspace,camera);
            renderer.InitializeViewport();
            byte[] empty = Capture(renderer);
            terrain.Parent = workspace;
            byte[] baseline = CaptureComplete(renderer);
            Require(CountPixels(baseline,(r,g,b) => r>g+24 && r>b+30)>10000,"visible solid mining test floor");

            for (int depth=1;depth<=3;depth++) {
                for (int z=-24;z<=24;z+=16) for (int x=-24;x<=24;x+=16) {
                    terrain.Carve(Box(x-1,-depth,z-1,x+1,-depth,z+1));
                }
                byte[] frame = Capture(renderer);
                Require(renderer.TerrainUploadPending,"mining exceeds the current frame's upload budget");
                Require(HasMatchingCoverage(baseline,frame,empty),"mining preserves terrain pixels while uploads are pending");
            }

            byte[] updated = CaptureComplete(renderer);
            Require(HasMatchingCoverage(baseline,updated,empty) && !baseline.SequenceEqual(updated),"visible shafts replace the original surface");
            terrain.Parent = null;
            Require(Capture(renderer).SequenceEqual(empty),"removing the terrain releases its buffers");
            terrain.Parent = workspace;
            Require(CaptureComplete(renderer).SequenceEqual(updated),"incremental uploads match a fresh render of the latest excavation");
            terrain.Carve(Box(-36,-5,-36,35,-1,35));
            Require(CaptureComplete(renderer).SequenceEqual(empty),"fully excavated chunks leave no obsolete geometry");
        } finally {
            terrain.DiscardChanges();
        }

        static bool HasMatchingCoverage(byte[] reference, byte[] frame, byte[] empty) {
            for (int i=0;i<reference.Length;i+=4) {
                var background = empty.AsSpan(i,3);
                if (!reference.AsSpan(i,3).SequenceEqual(background) && frame.AsSpan(i,3).SequenceEqual(background)) return false;
            }
            return true;
        }
    }

    private sealed class MeshClock : TimeProvider {
        internal long Milliseconds;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Milliseconds;
    }

    internal static byte[] CaptureComplete(RenderEngine renderer) {
        long deadline = Stopwatch.GetTimestamp() + 30 * Stopwatch.Frequency;
        for (int frame = 0; frame < 600 && Stopwatch.GetTimestamp() < deadline; frame++) {
            byte[] pixels = Capture(renderer);
            if (!renderer.TerrainUploadPending) return pixels;
            Thread.Sleep(1);
        }
        throw new InvalidOperationException("Visible terrain did not finish uploading within 30 seconds.");
    }

    private static byte[] Capture(RenderEngine renderer) {
        renderer.BeginReadback(480,320);
        var limit = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < limit) {
            if (renderer.PollReadback() is { } frame) return frame.Pixels;
            Thread.Sleep(1);
        }
        throw new TimeoutException("Terrain frame did not complete.");
    }

    private static int CountPixels(byte[] image, Func<int,int,int,bool> matches) {
        int count = 0;
        for (int i=0;i<image.Length;i+=4) if (matches(image[i+2],image[i+1],image[i])) count++;
        return count;
    }

    private static void Fluid(string path, Vector3? gravity) {
        var workspace = new Workspace();
        var region = Box(0,0,0,6,5,2);
        var terrain = Create(path,region);
        terrain.FluidGravity = gravity;
        terrain.Parent = workspace;
        try {
            terrain.Fill(region,TerrainMaterial.Concrete,WallColor);
            terrain.Carve(Box(1,1,1,1,4,1));
            terrain.Carve(Box(3,1,1,5,1,1));
            terrain.SetVoxels(Box(1,2,1,1,3,1),Water(1));
            Settle();
            int total = Amount(region);
            Require(total==2*ushort.MaxValue && Amount(Box(3,1,1,5,1,1))==0,"sealed basin conserves water");
            terrain.Carve(Box(2,1,1,2,1,1));
            Settle();
            if (gravity == Vector3.Zero) {
                Require(terrain.GetVoxel(new(1,3,1)).FluidLevel==1 && Amount(Box(2,1,1,5,1,1))==0,"zero gravity holds water");
            } else {
                Require(Amount(Box(2,1,1,5,1,1))>0,"water leaves opened gate");
                Require(terrain.GetVoxel(new(1,3,1)).FluidLevel<1,"water follows downward gravity");
                if (gravity != null) Require(terrain.GetVoxel(new(5,1,1)).FluidLevel>0.5f,"oblique gravity biases water toward destination");
            }
            Require(Amount(region)==total,"opening preserves exact integer volume");
            terrain.Save();
            terrain.DiscardChanges();
            Require(Amount(region)==total,"reloading preserves exact integer volume");
        } finally {
            terrain.DiscardChanges();
        }

        void Settle() {
            for (int i=0;i<250;i++) {
                terrain.StepFluid(workspace);
                if (!terrain.FluidActive) return;
            }
            throw new InvalidOperationException("Fluid frontier did not settle.");
        }

        int Amount(VoxelBounds bounds) => terrain.GetVoxels(bounds).Sum(item => (int)MathF.Round(item.Value.FluidLevel*ushort.MaxValue));
    }

    private static void ParallelFluid(string path) {
        const int jobs = 255, workers = 16;
        var cells = Enumerable.Range(0, jobs).Select(i => new VoxelCoord(i % 8, i / 8, 0)).ToArray();
        cells[20] = new(int.MinValue, int.MaxValue, int.MinValue);
        cells[200] = new(int.MaxValue, int.MinValue, int.MaxValue);
        var order = new int[jobs];
        FluidOctree.Reorder(cells, jobs, order, new int[jobs]);
        Require(order.Order().SequenceEqual(Enumerable.Range(0, jobs)), "octree order visits every cell once");
        int covered = 0;
        for (int worker = 0; worker < workers; worker++) {
            var (start, end) = FluidOctree.WorkerRange(jobs, worker, workers);
            Require(start == covered && end - start is 15 or 16, "worker ranges stay balanced for skewed octants");
            covered = end;
        }
        Require(covered == jobs, "worker ranges have no gaps");

        var workspace = new Workspace();
        var region = Box(0,0,0,63,0,31);
        var terrain = Create(path, region);
        try {
            // Adjacent sources compete for the same empty destinations on both sides of a chunk seam.
            terrain.ScheduleFluidStep(workspace);
            terrain.ProcessFluidSlice(long.MaxValue);
            for (int x = 0; x <= 62; x += 2) terrain.SetVoxels(Box(x,0,0,x,0,31), Water(1));
            for (int step = 0; step < 8; step++) {
                terrain.StepFluid(workspace);
                var samples = terrain.GetVoxels(region).ToArray();
                Require(samples.Sum(item => (long)MathF.Round(item.Value.FluidLevel * ushort.MaxValue)) == 1024L * ushort.MaxValue,
                    "conflicting parallel transfers conserve integer water volume");
                Require(samples.All(item => item.Value.FluidLevel is >= 0 and <= 1), "parallel commits stay within capacity");
            }
            Require(terrain.GetVoxel(new(15,0,7)).FluidLevel > 0, "parallel transfer fills empty seam cells");
        } finally {
            terrain.DiscardChanges();
        }
    }

    private static void FluidCadence(string path) {
        var workspace = new Workspace();
        var region = Box(0,0,0,7,0,7);
        var terrain = Create(path, region);
        terrain.Parent = workspace;
        try {
            terrain.ScheduleFluidStep(workspace);
            terrain.ProcessFluidSlice(long.MaxValue);
            terrain.SetVoxels(region, Water(1));
            using var physics = new PhysicsEngine(workspace);
            physics.Update(PhysicsEngine.StepDuration);
            Require(terrain.PendingFluidVisits == 0, "the first 60 Hz physics step does not grant water work");
            physics.Update(PhysicsEngine.StepDuration);
            Require(terrain.PendingFluidVisits == 64, "the second physics step grants one water period");
            for (int step = 2; step < 60; step++) physics.Update(PhysicsEngine.StepDuration);
            Require(terrain.PendingFluidVisits == 30L * 64, "one simulation second grants exactly 30 water periods");
            terrain.ProcessFluidSlice(long.MaxValue);
            Require(!terrain.FluidActive && terrain.GetVoxels(region).All(item => item.Value.FluidLevel == 1),
                "30 Hz grants preserve the water volume and clear after settling");
        } finally {
            terrain.DiscardChanges();
        }
    }

    private static void FluidWorkCarryover(string path) {
        var workspace = new Workspace();
        var region = Box(0,0,0,7,0,7);
        var terrain = Create(path, region);
        try {
            terrain.ScheduleFluidStep(workspace);
            terrain.ProcessFluidSlice(long.MaxValue); // Finish discovering the empty file.
            terrain.SetVoxels(region, Water(1));
            Require(!terrain.HasScheduledFluidWork, "new work is granted at the fluid period boundary");
            terrain.ScheduleFluidStep(workspace);
            Require(terrain.PendingFluidVisits == 64, "a period grants one visit per active cell");
            terrain.ProcessFluidSlice(long.MinValue);
            Require(terrain.PendingFluidVisits > 0 && terrain.PendingFluidVisits < 64, "a short slice retains unfinished work");
            long carried = terrain.PendingFluidVisits;
            int active = terrain.ActiveFluidCells;
            terrain.ScheduleFluidStep(workspace);
            Require(terrain.PendingFluidVisits == carried + active, "the next period adds work without dropping the backlog");
            terrain.ProcessFluidSlice(long.MaxValue);
            Require(!terrain.HasScheduledFluidWork && !terrain.FluidActive && terrain.PendingFluidVisits == 0,
                "stability clears the accumulated work");
            Require(terrain.GetVoxels(region).All(item => item.Value.FluidLevel == 1), "work slicing preserves the water volume");

            terrain.SetVoxel(default, Water(0.5f));
            terrain.ScheduleFluidStep(workspace);
            terrain.FluidGravity = Vector3.Zero;
            terrain.ScheduleFluidStep(workspace);
            Require(!terrain.HasScheduledFluidWork && terrain.PendingFluidVisits == 0, "zero gravity clears scheduled work");
        } finally {
            terrain.DiscardChanges();
        }
    }

    private static void WaterRenderThrottle(string path) {
        var block = new Cube();
        Require(MathF.Abs(block.Mass - 0.13125f) < 1e-6f, "plastic block mass uses density and box volume");
        block.Shape = Cube.CubeType.Ball;
        block.Size = new Vector3(2);
        Require(MathF.Abs(block.Mass - 0.13125f * (4 * MathF.PI / 3)) < 1e-5f,
            "ball mass uses ellipsoid volume");
        block.Material = Material.PlasticBrick;
        Require(MathF.Abs(block.Mass - 0.060125f * (4 * MathF.PI / 3)) < 1e-5f,
            "material changes recalculate mass");

        Require(Recubin.Program.ParseArguments([]) == (null, 1, false), "time scale defaults to normal speed");
        Require(Recubin.Program.ParseArguments(["--skip-water", "dam.rcbn", "--time-scale", "4"]) == ("dam.rcbn", 4, true),
            "water render skipping composes with the scene and time scale");
        Throws<ArgumentException>(() => Recubin.Program.ParseArguments(["--time-scale", "0"]));
        Throws<ArgumentException>(() => Recubin.Program.ParseArguments(["--time-scale", "NaN"]));
        Throws<ArgumentException>(() => Recubin.Program.ParseArguments(["--hz", "240"]));
        Throws<ArgumentException>(() => Recubin.Program.ParseArguments(["--skip-water", "--skip-water"]));

        var accumulator = new FixedStepAccumulator();
        Require(accumulator.Accumulate(PhysicsEngine.StepDuration / 2, 1) == 0 &&
            accumulator.Accumulate(PhysicsEngine.StepDuration / 2, 1) == 1,
            "fixed-step accumulator preserves fractional time");
        Require(accumulator.Accumulate(1, 1) == FixedStepAccumulator.MaximumStepsPerFrame &&
            accumulator.Remainder < PhysicsEngine.StepDuration,
            "fixed-step accumulator caps catch-up and drops excess whole steps");

        var world = new Workspace { Gravity = -Vector3.UnitY };
        var bounds = Box(0,0,0,15,15,15);
        var terrain = Create(path,bounds);
        terrain.Parent = world;
        try {
            terrain.SetVoxels(bounds,Water(1));
            using var physics = new PhysicsEngine(world);
            Require(!physics.ShouldThrottleWaterRendering(false), "no scheduled water starts at normal rendering speed");
            physics.Update(PhysicsEngine.StepDuration);
            physics.Update(PhysicsEngine.StepDuration);
            terrain.ProcessFluidSlice(deadline: 0);
            Require(physics.ShouldThrottleWaterRendering(false), "a large water backlog starts render throttling");

            // Give each slice a small, deterministic work budget to exercise the low-work tail.
            for (int slice = 0; slice < TerrainChunk.CellCount && physics.ShouldThrottleWaterRendering(false); slice++) {
                terrain.ProcessFluidSlice(deadline: 0);
            }
            Require(!physics.ShouldThrottleWaterRendering(false) && physics.ShouldThrottleWaterRendering(true),
                "an already throttled scene stays throttled below the entry threshold");
            for (int slice = 0; slice < TerrainChunk.CellCount && terrain.HasRunningFluid; slice++) {
                terrain.ProcessFluidSlice(deadline: 0);
            }
            Require(!terrain.HasRunningFluid && !physics.ShouldThrottleWaterRendering(true),
                "a settled reservoir restores normal rendering");
        } finally {
            terrain.DiscardChanges();
        }
    }

    private static void SmallFluidTransfers(string path) {
        var world = new Workspace { Gravity = -Vector3.UnitY };
        var region = Box(-1,0,0,1,0,0);
        var gate = Box(1,0,0,1,0,0);
        VoxelCoord left = new(-1,0,0), right = new(0,0,0);
        var terrain = Create(path,region);
        terrain.Parent = world;
        try {
            terrain.Fill(gate,TerrainMaterial.Concrete,WallColor);
            terrain.SetVoxel(left,Water(32768f / ushort.MaxValue));
            terrain.SetVoxel(right,Water(32442f / ushort.MaxValue));
            Settle();
            Require(Amount(terrain.GetVoxel(left)) == 32768 && Amount(terrain.GetVoxel(right)) == 32442,
                "a 163-unit transfer sleeps and retains both cell amounts");

            terrain.SetVoxel(left,Water(32770f / ushort.MaxValue));
            Settle();
            Require(Amount(terrain.GetVoxel(left)) == 32606 && Amount(terrain.GetVoxel(right)) == 32606,
                "a 164-unit transfer crosses the seam after a nearby liquid edit");

            terrain.Carve(gate);
            Settle();
            Require(terrain.GetVoxel(new(1,0,0)).FluidLevel > 0, "opening the gate wakes settled water");
            Require(terrain.GetVoxels(region).Sum(cell => Amount(cell.Value)) == 65212,
                "sleeping and resuming flow preserves exact integer volume");
        } finally {
            terrain.DiscardChanges();
        }

        void Settle() {
            for (int i = 0; i < 64 && terrain.FluidActive; i++) terrain.StepFluid(world);
            Require(!terrain.FluidActive && terrain.PendingFluidVisits == 0, "small transfers drain the active frontier");
        }

        static int Amount(Voxel voxel) => (int)MathF.Round(voxel.FluidLevel * ushort.MaxValue);
    }

    private static void GravityDrainsSmallVolumes(string path, bool sideways) {
        var world = new Workspace { Gravity = sideways ? new(1,-0.5f,0) : -Vector3.UnitY };
        VoxelCoord source = sideways ? new(-1,0,0) : new(0,0,0);
        VoxelCoord lower = sideways ? new(0,0,0) : new(0,-1,0);
        VoxelCoord end = sideways ? new(1,0,0) : new(0,-2,0);
        var region = sideways ? new VoxelBounds(source,end) : new VoxelBounds(end,source);
        var terrain = Create(path,region);
        terrain.Parent = world;
        try {
            terrain.Fill(region,TerrainMaterial.Concrete,WallColor);
            terrain.Carve(new VoxelBounds(source,source));
            terrain.SetVoxel(source,Water(1f / ushort.MaxValue));
            Settle();
            Require(Amount(source) == 1, "solid ground supports the small water volume");

            terrain.Carve(region);
            Settle();
            Require(Amount(source) == 0 && Amount(lower) == 0 && Amount(end) == 1,
                "one unit drains after removing its support, including across a chunk boundary");

            terrain.SetVoxel(end,Voxel.Empty);
            terrain.Fill(new VoxelBounds(end,end),TerrainMaterial.Concrete,WallColor);
            terrain.SetVoxel(lower,Water(32000f / ushort.MaxValue));
            terrain.SetVoxel(source,Water(3f / ushort.MaxValue));
            Settle();
            Require(Amount(source) == 0 && Amount(lower) == 32003,
                "a small volume drains completely into existing water");

            if (!sideways) {
                terrain.SetVoxel(lower,Water((ushort.MaxValue - 2f) / ushort.MaxValue));
                terrain.SetVoxel(source,Water(3f / ushort.MaxValue));
                Settle();
                Require(Amount(source) == 1 && Amount(lower) == ushort.MaxValue,
                    "a small amount can fill a downhill cell exactly, retaining excess above");
            }
        } finally {
            terrain.DiscardChanges();
        }

        void Settle() {
            for (int i = 0; i < 64 && terrain.FluidActive; i++) terrain.StepFluid(world);
            Require(!terrain.FluidActive, "gravity drainage settles");
        }

        int Amount(VoxelCoord cell) => (int)MathF.Round(terrain.GetVoxel(cell).FluidLevel * ushort.MaxValue);
    }

    private static void CrossChunkFluid(string path) {
        var world = new Workspace { Gravity = Vector3.UnitX };
        var terrain = Create(path,Box(14,0,0,18,0,0));
        terrain.Parent = world;
        try {
            var customLiquid = (FluidType)2;
            terrain.SetVoxel(new(18,0,0),Water(0.5f) with { FluidType=customLiquid });
            terrain.SetVoxel(new(15,0,0),Water(1));
            for (int i=0;i<40 && terrain.FluidActive;i++) terrain.StepFluid(world);
            Require(terrain.GetVoxel(new(17,0,0)).FluidLevel > 0.99f,"positive X flow crosses a chunk seam");
            Require(terrain.GetVoxel(new(18,0,0)).FluidType == customLiquid &&
                terrain.GetVoxel(new(18,0,0)).FluidLevel < 0.51f,"different fluids do not mix");
            Require(!terrain.FluidActive,"cross-chunk fluid settles");
        } finally {
            terrain.DiscardChanges();
        }
    }

    private static void SampleScenes(string directory) {
        string fixtures = Path.Combine(AppContext.BaseDirectory, "terrain-fixtures");
        foreach (string file in Directory.EnumerateFiles(fixtures, "*", SearchOption.AllDirectories)) {
            string destination = Path.Combine(directory, Path.GetRelativePath(fixtures, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination);
        }
        CheckSample("SmoothTerrain.rcbn", new(0,0,0));
        CheckSample("Water.rcbn", new(6,1,2));

        void CheckSample(string scene, VoxelCoord target) {
            var app = new FileManager().Load(Path.Combine(directory,"examples","terrain",scene));
            var workspace = app.Children.Values.OfType<Workspace>().Single();
            var terrains = workspace.Children.Values.OfType<SmoothTerrain>().ToArray();
            app.Scheduler.Begin();
            try {
                Require(terrains.All(terrain => terrain.GetVoxel(target).Density > 0), "sample begins with an intact surface");
                Recubin.Program.RunSources(app, workspace, CancellationToken.None);
                const uint window = 42;
                app.Input.Process(new SDL.Event {
                    Key = new SDL.KeyboardEvent { Type=SDL.EventType.KeyDown, WindowID=window, Scancode=SDL.Scancode.Space }
                }, window);
                Require(terrains.All(terrain => terrain.GetVoxel(target).Density < 0), "sample Space handler edits all expected chunks");
            } finally {
                app.Scheduler.Stop();
                foreach (var terrain in terrains) terrain.DiscardChanges();
            }
        }
    }

    private static void ContinuousWater(string path) {
        var workspace = new Workspace { Gravity = -Vector3.UnitY };
        var terrain = new SmoothTerrain { FilePath = path, Parent = workspace };
        var bounds = Box(-20, -20, -20, 35, 20, 20);
        terrain.CreateData(fluidBounds: bounds);
        try {
            terrain.Fill(Box(10, 0, -5, 26, 0, 5), TerrainMaterial.Rock, RockColor);
            terrain.SetVoxels(Box(12, 1, -3, 20, 1, 3), Water(1));
            terrain.SetVoxels(Box(12, 2, -3, 20, 2, 3), Water(0.6f));
            terrain.SetVoxels(Box(22, 1, -3, 26, 1, 3), Water(1));
            terrain.SetVoxels(Box(22, 2, -3, 26, 2, 3), Water(0.6f));
            foreach (float x in new[] { 14.75f, 15.49f, 15.5f, 15.51f, 16.25f }) {
                var origin = new Vector3(x, 5, 0);
                var hit = workspace.Raycast(origin, -6 * Vector3.UnitY);
                Require(hit is { IsLiquid: true } && MathF.Abs(hit.Value.Position.Y - 2.1f) < 0.02f &&
                    hit.Value.Normal.Y > 0.99f,"flat water stays level across the chunk boundary");
                var solid = workspace.Raycast(origin, -6 * Vector3.UnitY, new() { IgnoreLiquids = true });
                Require(solid is { IsLiquid: false } && solid.Value.Position.Y < 1,"the solid floor still wins when liquids are ignored");
            }
            Require(workspace.Raycast(new(21, 5, 0), -6 * Vector3.UnitY) is { IsLiquid: false },
                "a dry cell separates the pools");

            terrain.SetVoxels(Box(15, 4, 0, 16, 4, 0), Water(0.2f));
            Require(workspace.Raycast(new(15.5f, 6, 0), -6 * Vector3.UnitY) is { IsLiquid: true } sheet &&
                sheet.Position.Y > 3.5f && sheet.Position.Y < 4,"a thin airborne sheet remains visible across the boundary");
            terrain.SetVoxels(Box(15, 4, 0, 16, 4, 0), Voxel.Empty);

            var left = terrain.FluidMesh(new(0, 0, 0), -Vector3.UnitY);
            var right = terrain.FluidMesh(new(1, 0, 0), -Vector3.UnitY);
            var leftSeam = Seam(left, 15.5f, 0);
            var rightSeam = Seam(right, -0.5f, 16);
            Require(leftSeam.Length > 0 && rightSeam.Length > 0 &&
                leftSeam.All(a => rightSeam.Any(b => Close(a, b))) &&
                rightSeam.All(a => leftSeam.Any(b => Close(a, b))),"chunks share liquid boundary positions and normals");
            var floor = new VoxelCoord(16, 0, 0);
            terrain.SetVoxel(floor, terrain.GetVoxel(floor) with { Density = 0.7f });
            Require(!ReferenceEquals(left, terrain.FluidMesh(new(0, 0, 0), -Vector3.UnitY)),
                "a solid-density edit invalidates a neighboring liquid mesh");

            terrain.SetVoxels(Box(10, 0, -5, 26, 2, 5), Voxel.Empty);
            terrain.FluidGravityCenter = Vector3.Zero;
            terrain.Fill(default(VoxelCoord), 14, TerrainMaterial.Rock, RockColor);
            foreach (var (cell, voxel) in terrain.GetVoxels(default(VoxelCoord), 17.3f)) {
                if (voxel.Density > 0) continue;
                var point = new Vector3(cell.X, cell.Y, cell.Z);
                terrain.SetVoxel(cell, Water(Math.Clamp(17.3f - point.Length(), 0, 1)));
            }
            foreach (var raw in new Vector3[] { new(1,0,0), new(1,1,1), new(15.5f,5,4), new(-15.5f,5,-4) }) {
                Vector3 up = Vector3.Normalize(raw);
                var hit = workspace.Raycast(up * 20, -10 * up);
                Require(hit is { IsLiquid: true } && MathF.Abs(hit.Value.Position.Length() - 16.8f) < 0.12f &&
                    Vector3.Dot(hit.Value.Normal, up) > 0.95f,"radial water follows a smooth equipotential");
            }
        } finally {
            terrain.DiscardChanges();
        }

        static TerrainVertex[] Seam(TerrainMesh mesh, float x, float offset) =>
            mesh.Indices.Distinct().Select(i => mesh.Vertices[i]).Where(v => MathF.Abs(v.Position.X - x) < 1e-6f && v.Position.Y > 2 && v.Position.Z is > 0 and < 2)
                .Select(v => v with { Position = v.Position + new Vector3(offset, 0, 0) }).ToArray();
        static bool Close(TerrainVertex a, TerrainVertex b) =>
            Vector3.DistanceSquared(a.Position, b.Position) < 1e-10f && Vector3.DistanceSquared(a.Normal, b.Normal) < 1e-10f;
    }

    private static Voxel Water(float amount) => Voxel.Empty with { FluidType=FluidType.Water,FluidLevel=amount };
    private static VoxelBounds Box(int ax,int ay,int az,int bx,int by,int bz) => new(new(ax,ay,az),new(bx,by,bz));

    private static SmoothTerrain Create(string path,VoxelBounds? fluidBounds=null) {
        var terrain = new SmoothTerrain { FilePath=path };
        terrain.CreateData(fluidBounds:fluidBounds);
        return terrain;
    }

    private static void Throws<T>(Action action) where T:Exception {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static void Require(bool success,string message) {
        if (!success) throw new InvalidOperationException(message);
    }
}
