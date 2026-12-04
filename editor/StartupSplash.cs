using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using SDL3;

namespace Recubin.Editor;

internal static class StartupSplash {
    internal const string ChildArgument = "--internal-startup-splash";
    private static string ImagePath => Path.Combine(AppContext.BaseDirectory, "Assets", "intro.png");

    internal static Process? Start() {
        if ((!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) ||
            !File.Exists(ImagePath) || Environment.ProcessPath is not { } executable) return null;

        var settings = new ProcessStartInfo(executable) {
            UseShellExecute = false,
            RedirectStandardInput = true,
            CreateNoWindow = true
        };
        if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase)) {
            settings.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        }
        settings.ArgumentList.Add(ChildArgument);
        try {
            return Process.Start(settings);
        }
        catch (Win32Exception ex) {
            Console.Error.WriteLine($"Could not start the splash screen: {ex.Message}");
            return null;
        }
    }

    internal static void Close(Process? child) {
        if (child == null) return;
        using (child) {
            try {
                child.StandardInput.Close();
            }
            catch (IOException) {
                // The splash may have already closed.
            }
        }
    }

    internal static unsafe int Show() {
        if (!Console.IsInputRedirected || !File.Exists(ImagePath)) return 0;
        // EOF also dismisses the splash if the editor exits before opening its window.
        var dismissed = Task.Run(() => {
            using var input = Console.OpenStandardInput();
            input.ReadByte();
        });

        if (OperatingSystem.IsLinux() && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"))) {
            // The editor uses X11/XWayland, whose windows can request a position.
            SDL.SetHint("SDL_VIDEO_DRIVER", "x11");
        }
        SDL.SetHint("SDL_FRAMEBUFFER_ACCELERATION", "0");
        if (dismissed.IsCompleted || !SDL.Init(SDL.InitFlags.Video)) return 0;

        IntPtr image = IntPtr.Zero, window = IntPtr.Zero;
        try {
            image = SDL.LoadPNG(ImagePath);
            if (image == IntPtr.Zero || dismissed.IsCompleted) return 0;
            var png = (SDL.Surface*)image;
            int center = (int)SDL.WindowPosCentered();
            int x = center, y = center;
            int width = png->Width, height = png->Height;
            if (SDL.GetDisplayUsableBounds(SDL.GetPrimaryDisplay(), out var desktop)) {
                double scale = Math.Min(1, Math.Min((double)desktop.W / width, (double)desktop.H / height));
                width = Math.Max(1, (int)(width * scale));
                height = Math.Max(1, (int)(height * scale));
                x = desktop.X + (desktop.W - width) / 2;
                y = desktop.Y + (desktop.H - height) / 2;
            }

            var flags = SDL.WindowFlags.Hidden | SDL.WindowFlags.Borderless | SDL.WindowFlags.NotFocusable;
            if (OperatingSystem.IsWindows()) flags |= SDL.WindowFlags.Utility;
            window = SDL.CreateWindow("Recubin 2 — Starting", width, height, flags);
            if (window == IntPtr.Zero || dismissed.IsCompleted) return 0;
            SDL.SetWindowPosition(window, x, y);
            if (!Paint(window, image) || dismissed.IsCompleted || !SDL.ShowWindow(window)) return 0;
            if (OperatingSystem.IsLinux()) SDL.SetWindowPosition(window, x, y);

            while (!dismissed.IsCompleted) {
                if (!SDL.WaitEventTimeout(out var evt, 25)) continue;
                if (evt.Type == (uint)SDL.EventType.Quit || evt.Type == (uint)SDL.EventType.WindowCloseRequested) break;
                if (evt.Type == (uint)SDL.EventType.WindowExposed || evt.Type == (uint)SDL.EventType.WindowPixelSizeChanged) {
                    Paint(window, image);
                }
            }
        }
        finally {
            if (window != IntPtr.Zero) SDL.DestroyWindow(window);
            if (image != IntPtr.Zero) SDL.DestroySurface(image);
            SDL.Quit();
        }
        return 0;
    }

    private static bool Paint(IntPtr window, IntPtr image) {
        IntPtr target = SDL.GetWindowSurface(window);
        return target != IntPtr.Zero
            && SDL.BlitSurfaceScaled(image, IntPtr.Zero, target, IntPtr.Zero, SDL.ScaleMode.Linear)
            && SDL.UpdateWindowSurface(window);
    }
}
