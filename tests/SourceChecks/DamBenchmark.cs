using System.Diagnostics;
using System.Globalization;
using Recubin;
using SDL3;

internal static class DamBenchmark {
    private static readonly VoxelBounds Domain = Box(-48,-10,-24,79,18,23);
    private static readonly VoxelBounds Outlet = Box(2,-10,-23,79,18,22);
    private static readonly VoxelBounds Basin = Box(35,-10,-23,78,0,22);
    private static readonly VoxelBounds HighGround = Box(18,8,4,43,18,18);
    private const int SettlingLimit = 1200;
    private const int BenchmarkFrames = 60;
    private const int FramesPerFluidPeriod = 60 / SmoothTerrain.FluidUpdatesPerSecond;

    internal static void WriteFixture(string path) {
        var terrain = new SmoothTerrain { FilePath = path };
        try {
            terrain.CreateData(fluidBounds: Domain);
            var rock = new Color3(0.45f,0.36f,0.25f);
            var concrete = new Color3(0.58f,0.61f,0.64f);
            terrain.Fill(Box(-48,-10,-24,79,-9,23),TerrainMaterial.Rock,rock);
            terrain.Fill(Box(-48,-8,-24,14,0,23),TerrainMaterial.Rock,rock);
            terrain.Fill(Box(15,-8,-24,34,-4,23),TerrainMaterial.Rock,rock);
            terrain.Fill(Box(18,-3,4,43,7,18),TerrainMaterial.Soil,new(0.45f,0.56f,0.27f));
            terrain.Fill(Box(-48,-8,-24,-48,14,23),TerrainMaterial.Rock,rock);
            terrain.Fill(Box(-48,-8,-24,79,14,-24),TerrainMaterial.Rock,rock);
            terrain.Fill(Box(-48,-8,23,79,14,23),TerrainMaterial.Rock,rock);
            terrain.Fill(Box(79,-8,-24,79,4,23),TerrainMaterial.Rock,rock);
            terrain.Fill(Box(-1,1,-23,1,14,22),TerrainMaterial.Concrete,concrete);
            terrain.SetVoxels(Box(-47,1,-23,-2,12,22),
                Voxel.Empty with { FluidType = FluidType.Water, FluidLevel = 1 });
            terrain.Save();
        } finally {
            terrain.DiscardChanges();
        }
    }

    internal static void Run() {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        string temporary = Directory.CreateTempSubdirectory("recubin-dam-").FullName;
        var fixtures = Path.Combine(AppContext.BaseDirectory,"terrain-fixtures");
        string sceneDirectory = Directory.CreateDirectory(Path.Combine(temporary,"examples","terrain")).FullName;
        string assetDirectory = Directory.CreateDirectory(Path.Combine(temporary,"Assets")).FullName;
        SmoothTerrain? terrain = null;
        Application? app = null;
        try {
            foreach (string name in new[] { "DamBreak.rcbn", "BreakDamOnSpace.cs" }) {
                File.Copy(Path.Combine(fixtures,"examples","terrain",name),Path.Combine(sceneDirectory,name));
            }
            File.Copy(Path.Combine(fixtures,"Assets","DamBreak.sterrain"),Path.Combine(assetDirectory,"DamBreak.sterrain"));
            app = new FileManager().Load(Path.Combine(sceneDirectory,"DamBreak.rcbn"));
            var workspace = app.Children.Values.OfType<Workspace>().Single();
            var camera = app.Children.Values.OfType<Camera>().Single();
            terrain = (SmoothTerrain)workspace.Children["DamTerrain"];

            long Amount(VoxelBounds bounds) => terrain.GetVoxels(bounds)
                .Sum(item => (long)MathF.Round(item.Value.FluidLevel*ushort.MaxValue));
            long initial = Amount(Domain);
            Require(Amount(Outlet) == 0, "The downstream valley must start dry.");
            Console.WriteLine($"Grid=128x29x48; initial filled cell equivalents={initial/(double)ushort.MaxValue:F0}.");
            int seeded = 0;
            var seedTime = Stopwatch.StartNew();
            while (terrain.FluidActive && seeded < 250) {
                terrain.StepFluid(workspace);
                seeded++;
            }
            Require(!terrain.FluidActive && Amount(Outlet) == 0, "The intact dam must retain its water.");
            Console.WriteLine($"Intact reservoir startup: {seeded} fluid ticks in {seedTime.Elapsed.TotalMilliseconds:F1} ms.");

            app.Scheduler.Begin();
            Recubin.Program.RunSources(app, workspace, CancellationToken.None);
            using var renderer = new RenderEngine(workspace,camera);
            renderer.init(vsync:false);
            for (int i = 0; i < 45; i++) Render();
            MeasureFrames("Intact");

            var edit = Stopwatch.StartNew();
            uint windowId = SDL.GetWindowID(renderer.Window);
            app.Input.Process(new SDL.Event {
                Key = new SDL.KeyboardEvent { Type = SDL.EventType.KeyDown, WindowID = windowId, Scancode = SDL.Scancode.Space }
            }, windowId);
            edit.Stop();
            Require(terrain.GetVoxel(new(0,2,0)).Density < 0, "Space opens the dam.");
            Console.WriteLine($"Breach edit={edit.Elapsed.TotalMilliseconds:F2} ms.");
            MeasureFrames("First 60 frames after breach");
            Require(Amount(Outlet) > 0, "Water must pass through the opening.");

            // Run the same fixed water tick independently of the display to reach the downstream valley sooner.
            var activeTicks = new List<double>();
            while (terrain.FluidActive && activeTicks.Count < SettlingLimit) {
                if (activeTicks.Count % 30 == 0) Require(renderer.pollEvents(app.Input), "Benchmark window was closed.");
                activeTicks.Add(Tick());
            }
            Report($"Flow-only ({activeTicks.Count + BenchmarkFrames / FramesPerFluidPeriod} ticks since breach)", activeTicks);
            bool settled = !terrain.FluidActive;
            Console.WriteLine($"Settled={settled}; outlet={Amount(Outlet)/(double)ushort.MaxValue:F2}; lowland={Amount(Basin)/(double)ushort.MaxValue:F2}; high ground={Amount(HighGround)/(double)ushort.MaxValue:F2} filled cell equivalents.");
            Require(Amount(Basin) > 0, "Water must enter the lowland beyond the high ground.");
            Require(Amount(Domain) == initial, "The breach must preserve exact total water volume.");
            Console.WriteLine("Water volume conserved exactly.");

            for (int i = 0; i < 10; i++) Render();
            MeasureFrames(settled ? "Settled" : "Late flow");

            double Tick() {
                long start = Stopwatch.GetTimestamp();
                terrain.StepFluid(workspace);
                return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }

            void Render() {
                Require(renderer.pollEvents(app.Input), "Benchmark window was closed.");
                renderer.draw();
            }

            void MeasureFrames(string name) {
                int initialRefreshes = renderer.LiquidMeshRefreshCount;
                var frames = new List<double>(BenchmarkFrames);
                var ticks = new List<double>();
                const double frameInterval = 1.0 / 60;
                var clock = Stopwatch.StartNew();
                double nextDraw = 0, fluidMilliseconds = 0;
                for (int frame = 0; frame < BenchmarkFrames; frame++) {
                    long start = Stopwatch.GetTimestamp();
                    if (frame % FramesPerFluidPeriod == 0) terrain.ScheduleFluidStep(workspace);
                    Render();
                    nextDraw += frameInterval;
                    double delay = nextDraw - clock.Elapsed.TotalSeconds;
                    while (delay > 0.00025 && terrain.HasScheduledFluidWork) {
                        long workStart = Stopwatch.GetTimestamp();
                        double slice = Math.Min(delay - 0.00025, 0.004);
                        terrain.ProcessFluidSlice(workStart + (long)(slice * Stopwatch.Frequency));
                        fluidMilliseconds += Stopwatch.GetElapsedTime(workStart).TotalMilliseconds;
                        delay = nextDraw - clock.Elapsed.TotalSeconds;
                    }
                    if (delay > 0) SDL.DelayPrecise((ulong)(delay * 1_000_000_000));
                    if (frame % FramesPerFluidPeriod == FramesPerFluidPeriod - 1) {
                        ticks.Add(fluidMilliseconds);
                        fluidMilliseconds = 0;
                    }
                    frames.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                }
                Report(name + " frame",frames);
                Report($"{name} fluid work per {SmoothTerrain.FluidUpdatesPerSecond} Hz period",ticks);
                Console.WriteLine($"{name}: {renderer.LiquidMeshRefreshCount-initialRefreshes} liquid mesh refreshes across {BenchmarkFrames} frames.");
                Console.WriteLine($"{name}: {1000/frames.Average():F1} FPS (software paced); active cells={terrain.ActiveFluidCells}; carried visits={terrain.PendingFluidVisits}.");
            }
        } finally {
            app?.Scheduler.Stop();
            terrain?.DiscardChanges();
            Directory.Delete(temporary,recursive:true);
        }
    }

    private static void Report(string label, List<double> samples) {
        if (samples.Count == 0) return;
        samples.Sort();
        double Percentile(double p) => samples[(int)Math.Ceiling(p * samples.Count)-1];
        Console.WriteLine($"{label} (n={samples.Count}): mean={samples.Average():F2} ms; p50={Percentile(0.5):F2} ms; p95={Percentile(0.95):F2} ms; max={samples[^1]:F2} ms.");
    }

    private static VoxelBounds Box(int ax,int ay,int az,int bx,int by,int bz) => new(new(ax,ay,az),new(bx,by,bz));

    private static void Require(bool condition,string message) {
        if (!condition) throw new InvalidOperationException(message);
    }
}
