using System.Numerics;
using Recubin;

using var terrainProfile = TerrainProfile.Start();

if (args is ["--heartbeat-stall"]) return WatchmanChecks.RunChild(stall: true);
if (args is ["--heartbeat-healthy"]) return WatchmanChecks.RunChild(stall: false);
if (args is ["--write-planet-water-fixture", var planetAsset]) {
    PlanetWaterChecks.WriteFixture(Path.GetFullPath(planetAsset));
    return 0;
}
if (args is ["--planet-water"] or ["--planet-water-render"]) {
    PlanetWaterChecks.Run(render: args[0] == "--planet-water-render");
    return 0;
}
if (args is ["--write-dam-fixture", var assetPath]) {
    DamBenchmark.WriteFixture(Path.GetFullPath(assetPath));
    return 0;
}
if (args is ["--dam-benchmark"]) {
    DamBenchmark.Run();
    return 0;
}
if (args is ["--solid-mesh-benchmark"]) {
    SolidMeshBenchmark.Run();
    return 0;
}
if (args is ["--solid-mesh-benchmark", var fixturePath]) {
    SolidMeshBenchmark.Run(Path.GetFullPath(fixturePath));
    return 0;
}
if (args is ["--terrain"] or ["--terrain-render"]) {
    TerrainChecks.Run(render: args[0] == "--terrain-render");
    return 0;
}
if (args is ["--raycast"]) {
    RaycastChecks.Run();
    return 0;
}
if (args is ["--vector-force"]) {
    VectorForceChecks.Run();
    return 0;
}
if (args is ["--character-stop"]) {
    CharacterStopChecks.Run();
    return 0;
}
if (args is ["--radial-walk", var scenePath]) {
    RadialWalkChecks.Run(scenePath);
    return 0;
}
if (args is ["--write-terrain-fixtures", var directory]) {
    TerrainChecks.WriteFixtures(Path.GetFullPath(directory));
    return 0;
}
if (args is ["--gui-render"]) {
    GuiChecks.Render();
    return 0;
}
if (args is ["--gui"]) {
    GuiChecks.Run();
    return 0;
}
if (args is ["--audio-smoke"]) {
    AudioChecks.Run();
    return 0;
}
if (args is ["--audio-flac", var flacPath]) {
    AudioChecks.CheckFlac(flacPath);
    return 0;
}
if (args is ["--watchman"]) {
    WatchmanChecks.Run();
    return 0;
}

string originalDirectory = Directory.GetCurrentDirectory();
string temporaryDirectory = Directory.CreateTempSubdirectory("recubin-source-").FullName;
var originalError = Console.Error;
using var diagnostics = new StringWriter();
try {
    string sampleDirectory = Directory.CreateDirectory(Path.Combine(temporaryDirectory, "scene")).FullName;
    foreach (string sample in Directory.EnumerateFiles(Path.Combine(AppContext.BaseDirectory, "sample"))) {
        File.Copy(sample, Path.Combine(sampleDirectory, Path.GetFileName(sample)));
    }

    Directory.SetCurrentDirectory(temporaryDirectory);
    Console.SetError(TextWriter.Synchronized(diagnostics));
    var fileManager = new FileManager();
    SourceSqliteChecks.Run(temporaryDirectory);
    string invalidScene = Path.Combine(sampleDirectory, "InvalidMaterials.rcbn");
    File.WriteAllText(invalidScene, """
        recubin:
          type: scene
          version: 2
        Application:
          Children:
            - ClassName: Workspace
              Children:
                - ClassName: Cube
                  Name: First
                  Properties:
                    Material: Concrete
                    UnknownSetting: true
                - ClassName: Cube
                  Name: Second
                  Properties:
                    Material: Unknown
        """);
    try {
        fileManager.Load(invalidScene);
        throw new InvalidOperationException("Invalid scene materials must be rejected.");
    }
    catch (InvalidDataException ex) {
        Check(ex.Message.Contains("Unknown Material 'Concrete'", StringComparison.Ordinal) &&
            ex.Message.Contains("Unknown Material 'Unknown'", StringComparison.Ordinal) &&
            ex.Message.Contains("Unknown property 'UnknownSetting'", StringComparison.Ordinal),
            "Scene loading reports every invalid property and material value.");
    }
    var scene = fileManager.Load(Path.Combine(sampleDirectory, "SpawnCube.rcbn"));
    var workspace = (Workspace)scene.Children["Workspace"];
    var goodSource = (Source)workspace.Children["SpawnCube"];
    string sampleScript = Path.Combine(sampleDirectory, "SpawnCube.cs");
    Check(goodSource.FilePath == sampleScript, "Resolve FilePath relative to the scene.");
    var creatable = FileManager.CreatableInstanceTypes();
    foreach (var required in new[] { typeof(Cube), typeof(Model), typeof(PointLight), typeof(SpotLight), typeof(SmoothTerrain) }) {
        Check(creatable.Contains(required), $"Editor can create {required.Name}.");
    }
    Check(creatable.All(type => !type.IsAbstract && !typeof(Service).IsAssignableFrom(type)), "Editor excludes abstract and service types.");
    Check(creatable.Any(type => type.Name.Contains("spot", StringComparison.OrdinalIgnoreCase) && type == typeof(SpotLight)), "Search finds SpotLight.");
    Check(creatable.Any(type => type.Name.Contains("smooth", StringComparison.OrdinalIgnoreCase) && type == typeof(SmoothTerrain)), "Search finds SmoothTerrain.");
    var editorModel = (Instance)Activator.CreateInstance(creatable.Single(type => type == typeof(Model)), nonPublic: true)!;
    editorModel.Name = "EditorModel";
    editorModel.Parent = workspace;
    var editorLight = (Instance)Activator.CreateInstance(creatable.Single(type => type == typeof(PointLight)), nonPublic: true)!;
    editorLight.Name = "EditorLight";
    editorLight.Parent = editorModel;
    Check(editorLight.Parent == editorModel && editorModel.Children.ContainsKey("EditorLight"), "Editor-created instance can be parented under Model.");
    var resource = new Resource { Name = "Resource", FilePath = sampleScript, Parent = workspace };

    string saveDirectory = Directory.CreateDirectory(Path.Combine(temporaryDirectory, "save-as")).FullName;
    string savePath = Path.Combine(saveDirectory, "Moved.rcbn");
    fileManager.Save(savePath, scene);
    Check(File.ReadAllText(savePath).Contains("../scene/SpawnCube.cs"), "Save As writes a rebased relative path.");
    var moved = fileManager.Load(savePath);
    var movedWorkspace = (Workspace)moved.Children["Workspace"];
    Check(movedWorkspace.Children["EditorModel"].Children["EditorLight"] is PointLight, "Editor-created hierarchy survives Save As.");
    Check(((Resource)movedWorkspace.Children[resource.Name]).FilePath == sampleScript, "Resource survives Save As.");
    Check(((Source)movedWorkspace.Children[goodSource.Name]).FilePath == sampleScript, "Source survives Save As.");
    FileManager.EditResourcePath(savePath, (Resource)movedWorkspace.Children[resource.Name], "../scene/SpawnCube.cs");
    Check(((Resource)movedWorkspace.Children[resource.Name]).FilePath == sampleScript, "Edit resolves a scene-relative path.");
    Check(!workspace.Children.ContainsKey("ScriptCube"), "FileManager.Load leaves scripts unexecuted.");

    goodSource.Parent = null;
    AddSource(workspace, "Missing", Path.Combine(temporaryDirectory, "Missing.cs"));
    AddSource(workspace, "CompileError", WriteScript("CompileError", "public static class Source { invalid }"));
    AddSource(workspace, "BadEntry", WriteScript("BadEntry", "public static class Source { public static void Run() {} }"));
    AddSource(workspace, "RuntimeError", WriteScript("RuntimeError", """
        using System;
        using System.Threading;
        using Recubin;
        public static class Source {
            public static void Run(Workspace workspace, CancellationToken token) {
                throw new InvalidOperationException("source check runtime failure");
            }
        }
        """));
    goodSource.Parent = workspace;
    scene.Scheduler.Begin();
    Recubin.Program.RunSources(scene, workspace, CancellationToken.None);
    Check(workspace.Children.TryGetValue("ScriptCube", out var generated) && generated is Cube cube &&
        cube.Parent == workspace && cube.Position == new Vector3(0, 1, 0) &&
        cube.Size == new Vector3(2, 2, 2) && cube.Color.B == 0.95f && cube.Anchored,
        "A valid script after failures creates the expected Workspace child.");

    string errors = diagnostics.ToString();
    Check(errors.Contains("Source 'Missing'") && errors.Contains("Missing.cs"), "Report missing file and Source identity.");
    Check(errors.Contains("Source 'CompileError'") && errors.Contains("CompileError.cs(1,") && errors.Contains("error CS"),
        "Report compiler location and diagnostic ID.");
    Check(errors.Contains("Source 'BadEntry'") && errors.Contains("public static void Source.Run"), "Report invalid entry point.");
    Check(errors.Contains("Source 'RuntimeError'") && errors.Contains("source check runtime failure"), "Report runtime exception.");

    string stopScript = WriteScript("Cooperative", """
        using System.IO;
        using System.Threading;
        using Recubin;
        public static class Source {
            public static void Run(Workspace workspace, CancellationToken token) {
                File.WriteAllText("running", "");
                token.WaitHandle.WaitOne();
                token.ThrowIfCancellationRequested();
            }
        }
        """);
    var cooperative = new Source { Name = "Cooperative", FilePath = stopScript };
    using var stopDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    var stopped = Task.Run(async () => {
        while (!File.Exists("running")) await Task.Delay(10, stopDeadline.Token);
        cooperative.Stop();
    });
    cooperative.Start(scene, workspace, stopDeadline.Token);
    Check(stopped.Wait(TimeSpan.FromSeconds(10)), "Stop releases a cooperating synchronous script.");
    while (scene.Scheduler.HasExecutions) {
        scene.Scheduler.BeginFrame();
        scene.Scheduler.Resume();
    }

    generated!.Destroy();
    File.Copy(sampleScript, stopScript, overwrite: true);
    cooperative.Start(scene, workspace, CancellationToken.None);
    Check(workspace.Children["ScriptCube"] is Cube, "Start after Stop recompiles the changed file.");

    var destroying = AddSource(workspace, "DestroyMe", WriteScript("DestroyMe", """
        using System;
        using System.Threading;
        using Recubin;
        public static class Source {
            public static void Run(Workspace workspace, CancellationToken token) {
                workspace.Children["DestroyMe"].Destroy();
                if (!token.IsCancellationRequested) throw new Exception("Destroy did not request stop.");
                token.ThrowIfCancellationRequested();
            }
        }
        """));
    destroying.Start(scene, workspace, CancellationToken.None);
    Check(destroying.Parent == null && !workspace.Children.ContainsKey("DestroyMe"), "Destroy detaches the Source.");
    Check(diagnostics.ToString() == errors, "Cooperative stop and destroy leave diagnostics unchanged.");
    Console.WriteLine("Source checks passed.");
    SchedulerChecks.Run(temporaryDirectory);
    InputChecks.Run(temporaryDirectory);
}
catch (Exception ex) {
    originalError.WriteLine(diagnostics.ToString());
    originalError.WriteLine(ex);
    return 1;
}
finally {
    Console.SetError(originalError);
    Directory.SetCurrentDirectory(originalDirectory);
    Directory.Delete(temporaryDirectory, recursive: true);
}
return 0;

string WriteScript(string name, string code) {
    string path = Path.Combine(temporaryDirectory, name + ".cs");
    File.WriteAllText(path, code);
    return path;
}

static Source AddSource(Workspace workspace, string name, string path) =>
    new() { Name = name, FilePath = path, Parent = workspace };

static void Check(bool condition, string message) {
    if (!condition) throw new InvalidOperationException(message);
}
