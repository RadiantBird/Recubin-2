using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;

namespace Recubin.Editor;

internal sealed class EditorApp : Avalonia.Application {
    public override void Initialize() {
        RequestedThemeVariant = ThemeVariant.Dark;
        Styles.Add(new FluentTheme());
    }

    public override void OnFrameworkInitializationCompleted() {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) {
            var args = desktop.Args ?? [];
            desktop.MainWindow = new EditorWindow(args.FirstOrDefault(arg => arg != "--cpu-viewport"),
                args.Contains("--cpu-viewport"));
        }
        base.OnFrameworkInitializationCompleted();
    }
}
