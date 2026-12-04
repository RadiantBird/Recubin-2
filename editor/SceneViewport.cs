using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;

namespace Recubin.Editor;

internal sealed class SceneViewport : Grid, IDisposable {
    private readonly Image image = new() { Stretch = Stretch.Uniform };
    private readonly TextBlock message = new() {
        Text = "Open a .rcbn scene to preview it.",
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center
    };
    private readonly DispatcherTimer timer;
    private GpuViewport? gpu;
    private RenderEngine? cpu;
    private WriteableBitmap? bitmap;
    private Workspace? workspace;
    private Camera? camera;
    private bool active = true;
    private bool useCpu;
    private bool needsFrame;
    private bool readbackPending;
    private bool gpuReady;
    private long gpuStarted;

    internal bool ForceCpu { get; set; }
    internal event Action<string>? StatusChanged;

    public SceneViewport() {
        Children.Add(image);
        Children.Add(message);
        timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
        timer.Tick += (_, _) => UpdateFrame();
        SizeChanged += (_, _) => RequestFrame();
    }

    internal void SetScene(Workspace? scene, Camera view) {
        workspace = scene;
        camera = view;
        if (scene == null) {
            StopRendering();
            message.Text = "No Workspace to preview.";
            message.IsVisible = true;
            StatusChanged?.Invoke("");
            return;
        }

        if (cpu == null && gpu == null && OperatingSystem.IsLinux() && !ForceCpu && !useCpu) {
            var gpuView = new GpuViewport { Active = active };
            gpuView.FrameReady += GpuFrameReady;
            gpuView.Failed += error => Dispatcher.UIThread.Post(() => {
                if (ReferenceEquals(gpu, gpuView)) UseCpu(error);
            });
            gpu = gpuView;
            Children.Insert(1, gpuView);
            gpuReady = false;
            gpuStarted = Stopwatch.GetTimestamp();
        }
        gpu?.SetScene(scene, view);
        cpu?.SetScene(scene, view);
        if (bitmap == null && !gpuReady) {
            message.Text = "Preparing viewport…";
            message.IsVisible = true;
        }
        RequestFrame();
    }

    internal void SetActive(bool value) {
        if (active == value) return;
        active = value;
        if (gpu != null) gpu.Active = value;
        if (value) {
            if (gpu != null && !gpuReady) gpuStarted = Stopwatch.GetTimestamp();
            RequestFrame();
        } else {
            timer.Stop();
        }
    }

    internal void RequestFrame() {
        if (workspace == null) return;
        needsFrame = true;
        if (!active) return;
        if (gpu != null) {
            gpu.RequestNextFrameRendering();
            if (!gpuReady) timer.Start();
        } else {
            timer.Start();
        }
    }

    private void GpuFrameReady() {
        if (gpuReady) return;
        gpuReady = true;
        message.IsVisible = false;
        timer.Stop();
        StatusChanged?.Invoke("GPU texture");
        Console.WriteLine("Viewport: GPU texture");
    }

    private void UseCpu(string reason) {
        if (gpu == null) return;
        useCpu = true;
        Children.Remove(gpu);
        gpu = null;
        gpuReady = false;
        Console.Error.WriteLine($"Viewport using CPU transfer: {reason}");
        RequestFrame();
    }

    private void UpdateFrame() {
        if (!active || workspace == null || camera == null) {
            timer.Stop();
            return;
        }

        if (gpu != null) {
            if (!gpuReady && Stopwatch.GetElapsedTime(gpuStarted) >= TimeSpan.FromSeconds(3)) {
                UseCpu("Avalonia did not provide a compatible OpenGL surface.");
            }
            return;
        }

        try {
            if (readbackPending) {
                if (cpu!.PollReadback() is not { } result) return;
                readbackPending = false;
                PublishBitmap(result.Pixels, result.Width, result.Height, result.Flip);
            }

            if (!needsFrame || Bounds.Width <= 0 || Bounds.Height <= 0) {
                timer.Stop();
                return;
            }
            double scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
            double scale = Math.Min(scaling, Math.Min(1600 / Bounds.Width, 1000 / Bounds.Height));
            int width = Math.Max(1, (int)(Bounds.Width * scale));
            int height = Math.Max(1, (int)(Bounds.Height * scale));
            if (cpu == null) {
                cpu = new RenderEngine(workspace, camera);
                cpu.InitializeViewport();
            }
            cpu.BeginReadback(width, height);
            readbackPending = true;
            needsFrame = false;
        }
        catch (Exception ex) {
            StopRendering();
            message.Text = "Viewport unavailable.";
            message.IsVisible = true;
            StatusChanged?.Invoke(ex.Message);
            Console.Error.WriteLine(ex);
        }
    }

    private unsafe void PublishBitmap(byte[] pixels, int width, int height, bool flip) {
        var size = new PixelSize(width, height);
        var old = bitmap;
        bool firstFrame = old == null;
        if (bitmap == null || bitmap.PixelSize != size) {
            bitmap = new WriteableBitmap(size, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
        }
        using (var buffer = bitmap.Lock()) {
            int stride = width * 4;
            fixed (byte* source = pixels) {
                for (int row = 0; row < height; row++) {
                    int sourceRow = flip ? height - 1 - row : row;
                    Buffer.MemoryCopy(source + sourceRow * stride,
                        (byte*)buffer.Address + row * buffer.RowBytes, buffer.RowBytes, stride);
                }
            }
        }
        image.Source = bitmap;
        image.InvalidateVisual();
        if (!ReferenceEquals(old, bitmap)) old?.Dispose();
        message.IsVisible = false;
        StatusChanged?.Invoke("CPU transfer");
        if (firstFrame) Console.WriteLine("Viewport: CPU transfer");
    }

    private void StopRendering() {
        timer.Stop();
        needsFrame = false;
        readbackPending = false;
        if (gpu != null) {
            Children.Remove(gpu);
            gpu = null;
        }
        gpuReady = false;
        cpu?.Dispose();
        cpu = null;
        image.Source = null;
        bitmap?.Dispose();
        bitmap = null;
    }

    public void Dispose() {
        workspace = null;
        StopRendering();
    }
}
