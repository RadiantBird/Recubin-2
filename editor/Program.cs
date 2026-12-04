using Avalonia;
using Avalonia.OpenGL;

namespace Recubin.Editor;

internal static class Program {
    [STAThread]
    public static int Main(string[] args) {
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() {
        return AppBuilder.Configure<EditorApp>().UsePlatformDetect().With(new X11PlatformOptions {
            RenderingMode = [X11RenderingMode.Egl, X11RenderingMode.Software],
            GlProfiles = [new GlVersion(GlProfileType.OpenGL, 4, 0), new GlVersion(GlProfileType.OpenGL, 3, 3)]
        });
    }
}
