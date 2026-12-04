using Avalonia;

namespace Recubin;

internal static class Program {
    [STAThread]
    public static int Main(string[] args) {
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() {
        return AppBuilder.Configure<EditorApp>().UsePlatformDetect();
    }
}
