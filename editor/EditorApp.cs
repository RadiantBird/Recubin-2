using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;

namespace Recubin.Editor;

internal sealed class EditorApp : Avalonia.Application {
    public override void Initialize() {
        RequestedThemeVariant = ThemeVariant.Dark;
        Styles.Add(new FluentTheme());
    }

    public override void OnFrameworkInitializationCompleted() {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) {
            var args = desktop.Args ?? [];
            var window = new EditorWindow(args.FirstOrDefault(arg => arg != "--cpu-viewport"),
                args.Contains("--cpu-viewport"));
            window.Opened += (_, _) => Dispatcher.UIThread.Post(Program.CloseStartupSplash, DispatcherPriority.Background);
            desktop.MainWindow = window;
        }
        base.OnFrameworkInitializationCompleted();
    }
}
