using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Recubin;

public sealed class Source : Resource {
    private static readonly Lazy<MetadataReference[]> references = new(CreateReferences);
    private volatile SourceExecution? activeRun;

    internal void Start(Application app, Workspace workspace, CancellationToken cancellationToken) {
        if (activeRun != null) return;
        string path = FilePath;
        var run = new SourceExecution(app.Scheduler, this, path, cancellationToken);
        activeRun = run;
        app.Scheduler.Run(run, () => Execute(path, workspace, run));
    }

    internal void Finished(SourceExecution run) {
        if (activeRun == run) activeRun = null;
    }

    public void Stop() => activeRun?.Stop();

    public override void Destroy() {
        Stop();
        base.Destroy();
    }

    private void Execute(string path, Workspace workspace, SourceExecution run) {
        var cancellationToken = run.Token;
        cancellationToken.ThrowIfCancellationRequested();
        if (!string.Equals(Path.GetExtension(path), ".cs", StringComparison.OrdinalIgnoreCase)) {
            throw new InvalidDataException("Source FilePath must reference a .cs file.");
        }

        var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(path), path: path, cancellationToken: cancellationToken);
        var compilation = CSharpCompilation.Create($"Recubin.Source.{Guid.NewGuid():N}", [tree], references.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var assemblyImage = new MemoryStream();
        var result = compilation.Emit(assemblyImage, cancellationToken: cancellationToken);
        if (!result.Success) {
            foreach (var diagnostic in result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)) {
                Report(path, diagnostic.ToString());
            }
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        assemblyImage.Position = 0;
        var context = new AssemblyLoadContext(compilation.AssemblyName, isCollectible: true);
        run.LoadContext = context;
        var assembly = context.LoadFromStream(assemblyImage);
        var entry = assembly.GetType("Source")?.GetMethod("Run", 0,
            BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly,
            binder: null, types: [typeof(Workspace), typeof(CancellationToken)], modifiers: null);
        if (entry == null || entry.ReturnType != typeof(void) || entry.IsDefined(typeof(AsyncStateMachineAttribute))) {
            throw new InvalidDataException("Expected a synchronous public static void Source.Run(Workspace, CancellationToken).");
        }

        var invoke = entry.CreateDelegate<Action<Workspace, CancellationToken>>();
        cancellationToken.ThrowIfCancellationRequested();
        invoke(workspace, cancellationToken);
    }

    internal void Report(string path, string message) =>
        Console.Error.WriteLine($"Source '{Name}' ({(path.Length == 0 ? "<unset>" : path)}): {message}");

    private static MetadataReference[] CreateReferences() {
        string runtimeDirectory = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") is not string platformAssemblies) {
            throw new InvalidOperationException("The .NET host did not provide platform assemblies.");
        }

        return platformAssemblies.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(path => string.Equals(Path.GetDirectoryName(path), runtimeDirectory, comparison))
            .Append(typeof(Instance).Assembly.Location)
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
            .ToArray();
    }
}
