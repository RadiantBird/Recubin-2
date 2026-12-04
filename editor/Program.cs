using System.Diagnostics;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.OpenGL;

namespace Recubin.Editor;

internal static class Program {
    private static Process? splash;

    [STAThread]
    public static int Main(string[] args) {
        if (args is [StartupSplash.ChildArgument]) return StartupSplash.Show();
        splash = StartupSplash.Start();
        try {
            return RunEditor(args);
        }
        finally {
            CloseStartupSplash();
        }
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
