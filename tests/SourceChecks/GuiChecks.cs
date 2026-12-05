using System.Numerics;
using Recubin;

internal static class GuiChecks {
    internal static void Run() {
        var app = new Application();
        var workspace = new Workspace { Name = "Workspace", Parent = app };
        var screen = new ScreenGui { Name = "Screen", Parent = workspace };
        var frame = new Frame { Name = "Panel", Parent = screen, Position = new(0.1f, 0.2f), Size = new(0.5f, 0.5f) };
        var label = new TextLabel { Name = "Label", Parent = frame, Position = new(0.2f, 0.1f), Size = new(0.5f, 0.4f), Text = "Hello" };
        var button = new TextButton { Name = "Button", Parent = frame, Text = "Go" };
        using var layout = new GuiLayout(app);

        var items = layout.GetItems(new(1000, 500));
        Require(items.Count == 3, "Hierarchy is laid out.");
        Require(items[0].Bounds.Position == new Vector2(100, 100) && items[0].Bounds.Size == new Vector2(500, 250), "Frame uses viewport fractions.");
        Require(items[1].Bounds.Position == new Vector2(200, 125) && items[1].Bounds.Size == new Vector2(250, 100), "Child uses parent fractions.");
        Require(items[1].Bounds.Contains(new(201, 126)) && !items[1].Bounds.Contains(new(450, 225)), "Bounds use half-open hit testing.");
        items = layout.GetItems(new(2000, 1000));
        Require(items[1].Bounds.Position == new Vector2(400, 250) && items[1].Bounds.Size == new Vector2(500, 200), "Resize scales layout.");
        frame.Visible = false;
        Require(layout.GetItems(new(2000, 1000)).Count == 0, "Invisible parent hides descendants.");
        frame.Visible = true;
        label.Parent = screen;
        Require(layout.GetItems(new(1000, 500))[2].Bounds.Position == new Vector2(200, 50), "Reparenting invalidates layout.");

        using (var input = new GuiInput(app)) {
            int clicks = 0;
            button.Clicked += () => clicks++;
            Vector2 size = new(1000, 500);
            Vector2 inside = new(110, 110);
            input.PointerButton(true, inside, size);
            input.PointerButton(false, inside, size);
            Require(clicks == 1, "Press and release on button clicks.");
            input.PointerButton(true, inside, size);
            input.PointerButton(false, new(800, 400), size);
            Require(clicks == 1, "Release outside does not click.");
            input.PointerButton(true, inside, size);
            input.Cancel();
            input.PointerButton(false, inside, size);
            Require(clicks == 1, "Focus cancellation does not click.");
            var cover = new Frame { Name = "Cover", Parent = screen, Position = new(0.1f, 0.2f), Size = new(0.1f, 0.1f) };
            input.PointerButton(true, inside, size);
            input.PointerButton(false, inside, size);
            Require(clicks == 1, "Topmost object blocks the button.");
            cover.Parent = null;

            app.Scheduler.Begin();
            var execution = new SourceExecution(app, new Source(), "", CancellationToken.None);
            int sourceClicks = 0;
            app.Scheduler.Run(execution, () => button.Clicked += () => sourceClicks++);
            Require(app.Scheduler.HasExecutions, "A button subscription keeps Source alive.");
            input.PointerButton(true, inside, size);
            input.PointerButton(false, inside, size);
            Require(sourceClicks == 1, "Source handler receives click.");
            execution.Stop();
            app.Scheduler.BeginFrame();
            app.Scheduler.Resume();
            input.PointerButton(true, inside, size);
            input.PointerButton(false, inside, size);
            Require(sourceClicks == 1, "Stopped Source does not receive clicks.");
        }

        string directory = Directory.CreateTempSubdirectory("recubin-gui-").FullName;
        try {
            string path = Path.Combine(directory, "scene.rcbn");
            var files = new FileManager();
            files.Save(path, app);
            var loaded = files.Load(path);
            var loadedScreen = (ScreenGui)loaded.Children["Workspace"].Children["Screen"];
            var loadedFrame = (Frame)loadedScreen.Children["Panel"];
            var loadedLabel = (TextLabel)loadedScreen.Children["Label"];
            Require(loadedFrame.Position == frame.Position && loadedFrame.Size == frame.Size && loadedLabel.Text == "Hello", "Properties and hierarchy survive saving.");
            Require(loadedFrame.Children["Button"] is TextButton, "Button survives loading.");
            Require(FileManager.CreatableInstanceTypes().Contains(typeof(ScreenGui)) && FileManager.CreatableInstanceTypes().Contains(typeof(TextButton)), "Explorer can create GUI classes.");
        } finally {
            Directory.Delete(directory, recursive: true);
        }
        var demo = new FileManager().Load(Path.Combine(AppContext.BaseDirectory, "gui-sample", "GuiDemo.rcbn"));
        var demoWorkspace = (Workspace)demo.Children["Workspace"];
        var demoSource = (Source)demoWorkspace.Children["GuiDemo"];
        var counter = (TextLabel)demo.Children["HUD"].Children["Panel"].Children["Counter"];
        demo.Scheduler.Begin();
        demoSource.Start(demo, demoWorkspace, CancellationToken.None);
        using (var demoInput = new GuiInput(demo)) {
            demoInput.PointerButton(true, new Vector2(80, 110), new Vector2(1000, 500));
            demoInput.PointerButton(false, new Vector2(80, 110), new Vector2(1000, 500));
        }
        Require(counter.Text == "Clicks: 1", "The sample Source updates the label when clicked.");
        demoSource.Stop();
        demo.Scheduler.BeginFrame();
        demo.Scheduler.Resume();
        Console.WriteLine("GUI layout, input, Source and serialization checks passed.");
    }

    internal static void Render() {
        var app = new Application();
        var workspace = new Workspace { Name = "Workspace", Parent = app };
        var screen = new ScreenGui { Name = "Screen", Parent = app };
        var panel = new Frame { Name = "Panel", Parent = screen, Position = new(0.25f, 0.25f), Size = new(0.5f, 0.5f), BackgroundColor = new Color3(1, 0, 0) };
        var label = new TextLabel { Name = "Label", Parent = panel, Position = new(0.1f, 0.1f), Size = new(0.8f, 0.8f), BackgroundTransparency = 1, Text = "TEST", TextColor = new Color3(1, 1, 1), TextSize = 72 };
        var front = new Frame { Name = "Front", Parent = screen, Position = new(0.45f, 0.45f), Size = new(0.1f, 0.1f), BackgroundColor = new Color3(0, 0, 1) };
        using var renderer = new RenderEngine(workspace, new Camera());
        renderer.InitializeViewport();
        foreach (int size in new[] { 160, 320 }) {
            renderer.BeginReadback(size, size);
            (byte[] Pixels, int Width, int Height, bool Flip)? result = null;
            for (int i = 0; i < 100 && result == null; i++) result = renderer.PollReadback();
            Require(result != null, "GUI frame readback completed.");
            var pixels = result!.Value.Pixels;
            int red = 0, white = 0;
            for (int i = 0; i < pixels.Length; i += 4) {
                if (pixels[i + 2] > 200 && pixels[i + 1] < 40 && pixels[i] < 40) red++;
                if (pixels[i + 2] > 200 && pixels[i + 1] > 200 && pixels[i] > 200) white++;
            }
            Require(red > size * size / 8, "GUI panel is rendered in its relative rectangle.");
            Require(white > 0, "GUI text is rendered.");
            int center = ((size / 2) * size + size / 2) * 4;
            Require(pixels[center] > 200 && pixels[center + 2] < 40, "Later GUI elements render above earlier elements.");
        }
        front.Parent = null;
        var button = new TextButton { Name = "Button", Parent = panel, Size = Vector2.One, BackgroundTransparency = 1 };
        int clicks = 0;
        button.Clicked += () => clicks++;
        using (var input = new GuiInput(app)) {
            uint window = SDL3.SDL.GetWindowID(renderer.Window);
            void Send(SDL3.SDL.EventType type) {
                var evt = new SDL3.SDL.Event {
                    Button = new SDL3.SDL.MouseButtonEvent { Type = type, WindowID = window, Button = 1, X = 400, Y = 250 }
                };
                Require(SDL3.SDL.PushEvent(ref evt), "Synthetic SDL event is queued.");
            }
            Send(SDL3.SDL.EventType.MouseButtonDown);
            Send(SDL3.SDL.EventType.MouseButtonUp);
            Require(renderer.pollEvents(app.Input, input), "Renderer handles SDL input.");
            Require(clicks == 1, "SDL press and release reach the GUI button.");
            Send(SDL3.SDL.EventType.MouseButtonDown);
            var lost = new SDL3.SDL.Event { Window = new SDL3.SDL.WindowEvent { Type = SDL3.SDL.EventType.WindowFocusLost, WindowID = window } };
            Require(SDL3.SDL.PushEvent(ref lost), "Synthetic focus event is queued.");
            Send(SDL3.SDL.EventType.MouseButtonUp);
            Require(renderer.pollEvents(app.Input, input), "Renderer handles focus loss.");
            Require(clicks == 1, "SDL focus loss cancels GUI press.");
        }
        Console.WriteLine("GUI render and SDL integration checks passed.");
    }
    private static void Require(bool condition, string message) {
        if (!condition) throw new Exception(message);
    }
}