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

        var scrolling = new ScrollingFrame {
            Name = "Scroll", Parent = screen, Position = new(.1f, .1f), Size = new(.5f, .5f),
            CanvasSize = new(2, 2), ScrollBarThickness = 20,
            BackgroundColor = new Color3(.1f, .1f, .1f)
        };
        int scrolledClicks = 0;
        var offscreen = new TextButton { Name = "Offscreen", Parent = scrolling, Position = new(.1f, .75f), Size = new(.5f, .1f), Text = "Click" };
        offscreen.Clicked += () => scrolledClicks++;
        int horizontalClicks = 0;
        var horizontal = new TextButton { Name = "Horizontal", Parent = scrolling, Position = new(.65f, .1f), Size = new(.1f, .2f), Text = "Right" };
        horizontal.Clicked += () => horizontalClicks++;
        using (var scrollInput = new GuiInput(app)) {
            Vector2 size = new(1000, 500);
            var scrollItem = layout.GetItems(size).Single(item => ReferenceEquals(item.Object, offscreen));
            Require(scrollItem.Clip.Position == new Vector2(100, 50) && scrollItem.Clip.Size == new Vector2(500, 250), "Scroll content inherits the viewport clip.");
            scrollInput.PointerButton(true, new(200, 420), size);
            scrollInput.PointerButton(false, new(200, 420), size);
            Require(scrolledClicks == 0, "Content outside the viewport cannot receive clicks.");
            for (int i = 0; i < 7; i++) scrollInput.Wheel(new(0, -1), new(200, 100), size);
            Require(scrolling.CanvasPosition.Y == 250, "Mouse wheel scrolls and clamps the canvas.");
            scrollInput.PointerButton(true, new(200, 190), size);
            scrollInput.PointerButton(false, new(200, 190), size);
            Require(scrolledClicks == 1, "Scrolled content becomes clickable inside the viewport.");
            scrollInput.PointerButton(true, new(590, 290), size);
            scrollInput.PointerMove(new(590, 290), size);
            scrollInput.PointerButton(false, new(590, 290), size);
            Require(scrolling.CanvasPosition.Y == 250, "Scrollbar thumb drag reaches the canvas end.");
            scrollInput.PointerButton(true, new(650, 200), size);
            scrollInput.PointerButton(false, new(650, 200), size);
            Require(scrolledClicks == 1, "Content outside the viewport is not clickable.");
            scrolling.CanvasPosition = Vector2.Zero;
            for (int i = 0; i < 13; i++) scrollInput.Wheel(new(-1, 0), new(200, 100), size);
            Require(scrolling.CanvasPosition.X == 500, "Horizontal wheel scrolls the canvas.");
            scrollInput.PointerButton(true, new(260, 120), size);
            scrollInput.PointerButton(false, new(260, 120), size);
            Require(horizontalClicks == 1, "Horizontally scrolled content becomes clickable.");
            scrollInput.PointerButton(true, new(500, 295), size);
            scrollInput.PointerMove(new(579, 295), size);
            scrollInput.PointerButton(false, new(579, 295), size);
            Require(scrolling.CanvasPosition.X > 240, "Horizontal scrollbar drag moves the canvas.");
        }
        scrolling.Parent = screen;
        scrolling.Name = "SavedScroll";
        scrolling.CanvasSize = new Vector2(2, 3);
        scrolling.CanvasPosition = new Vector2(15, 22);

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
            var loadedScroll = (ScrollingFrame)loadedScreen.Children["SavedScroll"];
            Require(loadedScroll.CanvasSize == new Vector2(2, 3) && loadedScroll.CanvasPosition == new Vector2(15, 22) && loadedScroll.ScrollBarThickness == 20,
                "ScrollingFrame canvas settings survive saving and loading.");
            Require(FileManager.CreatableInstanceTypes().Contains(typeof(ScreenGui)) && FileManager.CreatableInstanceTypes().Contains(typeof(TextButton)) &&
                FileManager.CreatableInstanceTypes().Contains(typeof(ScrollingFrame)), "Explorer can create GUI classes.");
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
        panel.Parent = null;
        var scroll = new ScrollingFrame {
            Name = "ClipViewport", Parent = screen, Position = new(.25f, .25f), Size = new(.5f, .5f),
            CanvasSize = new(2, 2), BackgroundTransparency = 1
        };
        _ = new Frame {
            Name = "ClippedChild", Parent = scroll, Position = new(.4f, .1f), Size = new(.5f, .5f),
            BackgroundColor = new Color3(0, 1, 0)
        };
        renderer.BeginReadback(160, 160);
        (byte[] Pixels, int Width, int Height, bool Flip)? clipped = null;
        for (int i = 0; i < 100 && clipped == null; i++) clipped = renderer.PollReadback();
        Require(clipped != null, "Scrollable GUI frame readback completed.");
        var clippedFrame = clipped ?? throw new InvalidOperationException("Scrollable GUI frame readback was empty.");
        int visibleGreen = 0, leakedGreen = 0;
        for (int y = 0; y < 160; y++) for (int x = 0; x < 160; x++) {
            int index = (y * 160 + x) * 4;
            bool greenPixel = clippedFrame.Pixels[index + 1] > 200 && clippedFrame.Pixels[index] < 40 && clippedFrame.Pixels[index + 2] < 40;
            if (greenPixel && x >= 104 && x < 120 && y >= 56 && y < 120) visibleGreen++;
            if (greenPixel && x >= 120) leakedGreen++;
        }
        Require(visibleGreen > 0, "Scrolled content renders inside the viewport.");
        Require(leakedGreen == 0, "Scrolled content is clipped at the viewport edge.");
        Console.WriteLine("GUI render and SDL integration checks passed.");
    }
    private static void Require(bool condition, string message) {
        if (!condition) throw new Exception(message);
    }
}
