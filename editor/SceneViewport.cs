using System.Diagnostics;
using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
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
    private readonly DispatcherTimer inputTimer;
    private readonly HashSet<PhysicalKey> heldKeys = new();
    private long inputTick;
    private User? cameraUser;
    private GpuViewport? gpu;
    private D3DViewport? d3d;
    private bool HasGpu => gpu != null || d3d != null;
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
        Focusable = true;
        Background = Brushes.Transparent;
        Children.Add(image);
        Children.Add(message);
        timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
        timer.Tick += (_, _) => UpdateFrame();
        inputTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        inputTimer.Tick += (_, _) => UpdateCameraInput();
        SizeChanged += (_, _) => RequestFrame();
    }

    internal void SetScene(Workspace? scene, User user) {
        ClearInput();
        workspace = scene;
        cameraUser = user;
        camera = user.Camera;
        if (scene == null || camera is not { } view) {
            StopRendering();
            message.Text = "No Workspace to preview.";
            message.IsVisible = true;
            StatusChanged?.Invoke("");
            return;
        }

        if (cpu == null && !HasGpu && OperatingSystem.IsLinux() && !ForceCpu && !useCpu) {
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
        if (cpu == null && !HasGpu && OperatingSystem.IsWindows() && !ForceCpu && !useCpu) {
            var d3dView = new D3DViewport { Active = active };
            d3dView.FrameReady += GpuFrameReady;
            d3dView.Failed += error => Dispatcher.UIThread.Post(() => {
                if (ReferenceEquals(d3d, d3dView)) UseCpu(error);
            });
            d3d = d3dView;
            Children.Insert(1, d3dView);
            gpuReady = false;
            gpuStarted = Stopwatch.GetTimestamp();
        }
        gpu?.SetScene(scene, view);
        d3d?.SetScene(scene, view);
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
        if (d3d != null) d3d.Active = value;
        if (value) {
            if (HasGpu && !gpuReady) gpuStarted = Stopwatch.GetTimestamp();
            RequestFrame();
        } else {
            ClearInput();
            timer.Stop();
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e) {
        base.OnPointerPressed(e);
        if (active && workspace != null) Focus();
    }

    protected override void OnKeyDown(KeyEventArgs e) {
        base.OnKeyDown(e);
        if (!active || !IsFocused || workspace == null || camera is null or { Mode: CameraMode.Programmable } ||
            (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta)) != 0 ||
            !IsCameraKey(e.PhysicalKey)) return;

        e.Handled = true;
        if (heldKeys.Add(e.PhysicalKey) && heldKeys.Count == 1) {
            inputTick = Stopwatch.GetTimestamp();
            inputTimer.Start();
        }
    }

    protected override void OnKeyUp(KeyEventArgs e) {
        base.OnKeyUp(e);
        if (heldKeys.Remove(e.PhysicalKey)) {
            e.Handled = true;
            if (heldKeys.Count == 0) inputTimer.Stop();
        }
    }

    protected override void OnLostFocus(FocusChangedEventArgs e) {
        base.OnLostFocus(e);
        ClearInput();
    }

    internal void ClearInput() {
        heldKeys.Clear();
        inputTimer.Stop();
    }

    private static bool IsCameraKey(PhysicalKey key) => key is
        PhysicalKey.W or PhysicalKey.A or PhysicalKey.S or PhysicalKey.D or PhysicalKey.Q or PhysicalKey.E or
        PhysicalKey.ArrowLeft or PhysicalKey.ArrowRight or PhysicalKey.ArrowUp or PhysicalKey.ArrowDown;

    private float Axis(PhysicalKey positive, PhysicalKey negative) =>
        (heldKeys.Contains(positive) ? 1 : 0) - (heldKeys.Contains(negative) ? 1 : 0);

    private void UpdateCameraInput() {
        if (!active || !IsFocused || camera == null || cameraUser == null || heldKeys.Count == 0) {
            ClearInput();
            return;
        }

        long now = Stopwatch.GetTimestamp();
        float delta = (float)Math.Min(0.1, Stopwatch.GetElapsedTime(inputTick, now).TotalSeconds);
        inputTick = now;
        var before = camera.CFrame;
        cameraUser.UpdateCamera(new Vector3(
            Axis(PhysicalKey.D, PhysicalKey.A), Axis(PhysicalKey.E, PhysicalKey.Q), Axis(PhysicalKey.S, PhysicalKey.W)),
            new Vector2(Axis(PhysicalKey.ArrowLeft, PhysicalKey.ArrowRight), Axis(PhysicalKey.ArrowUp, PhysicalKey.ArrowDown)), delta);
        if (camera.CFrame.Position != before.Position || camera.CFrame.Rotation != before.Rotation) RequestFrame();
    }

    internal void RequestFrame() {
        if (workspace == null) return;
        needsFrame = true;
        if (!active) return;
        if (HasGpu) {
            gpu?.RequestNextFrameRendering();
            d3d?.RequestNextFrameRendering();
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
        StatusChanged?.Invoke(d3d != null ? "GPU texture (D3D11)" : "GPU texture");
        Console.WriteLine(d3d != null ? "Viewport: GPU texture (D3D11)" : "Viewport: GPU texture");
    }

    private void UseCpu(string reason) {
        if (!HasGpu) return;
        useCpu = true;
        RemoveGpuViews();
        Console.Error.WriteLine($"Viewport using CPU transfer: {reason}");
        RequestFrame();
    }

    private void UpdateFrame() {
        if (!active || workspace == null || camera == null) {
            timer.Stop();
            return;
        }

        if (HasGpu) {
            if (!gpuReady && Stopwatch.GetElapsedTime(gpuStarted) >= TimeSpan.FromSeconds(3)) {
                UseCpu("Avalonia did not provide a compatible GPU surface in time.");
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
            bitmap = new WriteableBitmap(size, new Avalonia.Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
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

    private void RemoveGpuViews() {
        if (gpu is { } glView) {
            gpu = null;
            Children.Remove(glView);
        }
        if (d3d is { } d3dView) {
            d3d = null;
            d3dView.Dispose();
            Children.Remove(d3dView);
        }
        gpuReady = false;
    }

    private void StopRendering() {
        timer.Stop();
        needsFrame = false;
        readbackPending = false;
        RemoveGpuViews();
        cpu?.Dispose();
        cpu = null;
        image.Source = null;
        bitmap?.Dispose();
        bitmap = null;
    }

    public void Dispose() {
        ClearInput();
        cameraUser = null;
        workspace = null;
        StopRendering();
    }
}
