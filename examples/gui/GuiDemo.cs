using System.Threading;
using Recubin;

public static class Source {
    public static void Run(Workspace workspace, CancellationToken cancellationToken) {
        var app = (Application)workspace.Parent!;
        var panel = app.Children["HUD"].Children["Panel"];
        var counter = (TextLabel)panel.Children["Counter"];
        var button = (TextButton)panel.Children["Increment"];
        int clicks = 0;
        button.Clicked += () => counter.Text = $"Clicks: {++clicks}";
    }
}