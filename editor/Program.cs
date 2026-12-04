using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.OpenGL;

namespace Recubin.Editor;

internal static class Program {
    internal const string PlaybackChildArgument = "--internal-scene-playback";
    private static Process? splash;

    [STAThread]
    public static int Main(string[] args) {
        if (args is [StartupSplash.ChildArgument]) return StartupSplash.Show();
        if (args is [PlaybackChildArgument, var path]) return RunPlayback(path);
        splash = StartupSplash.Start();
        try {
            return RunEditor(args);
        }
        finally {
            CloseStartupSplash();
        }
    }

    internal static ProcessStartInfo CreateChildStartInfo(string childArgument) {
        string executable = Environment.ProcessPath ?? throw new InvalidOperationException("Editor executable path is unavailable.");
        var settings = new ProcessStartInfo(executable) {
            UseShellExecute = false,
            RedirectStandardInput = true,
            CreateNoWindow = true
        };
        if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase)) {
            settings.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        }
        settings.ArgumentList.Add(childArgument);
        return settings;
    }

    private static int RunPlayback(string path) {
        var stop = new CancellationTokenSource();
        if (Console.IsInputRedirected) {
            // The pipe and token source live until this child process exits.
            _ = Task.Run(() => {
                using var input = Console.OpenStandardInput();
                try {
                    input.ReadByte();
                }
                catch (IOException) {
                    // A disconnected editor also requests a stop.
                }
                stop.Cancel();
            });
        }
        return Recubin.Program.Run([path], stop.Token);
    }

    internal static void CloseStartupSplash() => StartupSplash.Close(Interlocked.Exchange(ref splash, null));

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunEditor(string[] args) {
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() {
        return AppBuilder.Configure<EditorApp>().UsePlatformDetect().With(new X11PlatformOptions {
            RenderingMode = [X11RenderingMode.Egl, X11RenderingMode.Software],
            GlProfiles = [new GlVersion(GlProfileType.OpenGL, 4, 0), new GlVersion(GlProfileType.OpenGL, 3, 3)]
        });
    }
}
