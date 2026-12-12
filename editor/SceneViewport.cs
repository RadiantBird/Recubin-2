using System.Diagnostics;
using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;

namespace Recubin.Editor;

internal sealed class SceneViewport : Grid, IDisposable {
    private readonly Image image = new() { Stretch = Stretch.Uniform };
    private readonly GizmoOverlay gizmo = new() { IsHitTestVisible = false, ClipToBounds = true };
    private readonly GuiOverlay gui = new() { IsHitTestVisible = false, ClipToBounds = true };
    private IPointer? guiPointer;
    private IPointer? gizmoPointer;
    private readonly TextBlock message = new() {
        Text = "Open a .rcbn scene to preview it.",
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center
    };
    private readonly HyperlinkButton templateLink = new() {
        Content = "or make a template scene",
        HorizontalAlignment = HorizontalAlignment.Center
    };
    private readonly DispatcherTimer timer;
    private readonly DispatcherTimer inputTimer;
    private readonly DispatcherTimer fpsTimer;
    private long fpsStart;
    private int completedFrames;
    private readonly HashSet<PhysicalKey> heldKeys = new();
    private readonly HashSet<PhysicalKey> rollKeys = new();
    private Instance[] selection = [];
    private SelectionMove? selectionMove;
    private IPointer? selectionMovePointer;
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
    internal event Action<string>? FpsChanged;
    internal event Action? TransformCommitted;
    internal event Action<SpatialTransformSnapshot, SpatialTransformSnapshot>? SpatialTransformCommitted;
    internal event Action<GuiObject>? GuiSelected;
    internal event Action<Instance, KeyModifiers>? InstanceSelected;
    internal event Action<Instance, KeyModifiers>? InstanceRightClicked;
    internal event Action<KeyModifiers>? SelectionCleared;
    internal event Action? TemplateRequested;

    private sealed class SelectionMove(Spatial[] targets, Vector3 startPoint, Vector3 planePoint, Vector3 planeNormal) {
        internal Spatial[] Targets { get; } = targets;
        internal SpatialTransformSnapshot Before { get; } = SpatialTransformSnapshot.Capture(targets);
        internal CFrame[] StartFrames { get; } = targets.Select(target => target.WorldCFrame).ToArray();
        internal Vector3 StartPoint { get; } = startPoint;
        internal Vector3 PlanePoint { get; } = planePoint;
        internal Vector3 PlaneNormal { get; } = planeNormal;
        internal void Update(Vector3 position) {
            Vector3 delta = position - StartPoint;
            for (int index = 0; index < Targets.Length; index++) {
                var frame = StartFrames[index];
                frame.Position += delta;
                Targets[index].WorldCFrame = frame;
            }
        }

        internal void Restore() {
            for (int index = 0; index < Targets.Length; index++) Targets[index].WorldCFrame = StartFrames[index];
        }
    }

    public SceneViewport() {
        Focusable = true;
        Background = Brushes.Transparent;
        Children.Add(image);
        templateLink[!HyperlinkButton.ForegroundProperty] = new DynamicResourceExtension("Cyan");
        templateLink.Click += (_, _) => TemplateRequested?.Invoke();
        Children.Add(new StackPanel {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { message, templateLink }
        });
        Children.Add(gizmo);
        Children.Add(gui);
        timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
        timer.Tick += (_, _) => UpdateFrame();
        inputTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        inputTimer.Tick += (_, _) => UpdateCameraInput();
        fpsTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        fpsTimer.Tick += (_, _) => {
            long now = Stopwatch.GetTimestamp();
            double elapsed = Stopwatch.GetElapsedTime(fpsStart, now).TotalSeconds;
            FpsChanged?.Invoke(completedFrames == 0 ? "Viewport: idle" : $"Viewport: {completedFrames / elapsed:F1} FPS");
            completedFrames = 0;
            fpsStart = now;
        };
        SizeChanged += (_, _) => {
            CancelGizmo();
            RequestFrame();
        };
    }

    internal void SetScene(Workspace? scene, User user) {
        templateLink.IsVisible = false;
        SetGizmoTarget(null);
        ClearInput();
        workspace = scene;
        completedFrames = 0;
        fpsStart = Stopwatch.GetTimestamp();
        if (scene == null) { fpsTimer.Stop(); FpsChanged?.Invoke("Viewport: —"); }
        else fpsTimer.Start();
        gui.SetScene(scene?.Parent ?? scene);
        cameraUser = user;
        camera = user.Camera;
        gizmo.Camera = scene != null ? camera : null;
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
            d3dView.FrameSubmitting += gizmo.InvalidateVisual;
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
            CancelGizmo();
            ClearInput();
            timer.Stop();
        }
    }

    internal void SetGizmoTarget(Spatial? target) {
        if (ReferenceEquals(gizmo.Target, target) && (target == null ? gizmo.Targets.Length == 0 : gizmo.Targets.Length == 1)) return;
        CancelGizmo();
        gizmo.SetTargets(target == null ? [] : [target], target);
        gizmo.ClearHover();
    }

    internal void SetSelection(IEnumerable<Instance> instances, Instance? primary) {
        selection = instances.Distinct().ToArray();
        CancelGizmo();
        Spatial[] spatialTargets = selection.OfType<Spatial>().ToArray();
        gizmo.SetTargets(spatialTargets, primary as Spatial ?? spatialTargets.LastOrDefault());
        RequestFrame();
    }

    internal void SetGuiTarget(GuiObject? target) => gui.SetTarget(target);

    internal void SetGizmoSettings(GizmoSettings settings) {
        if (gizmo.Settings == settings) return;
        CancelGizmo();
        gizmo.Settings = settings;
        gizmo.ClearHover();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e) {
        base.OnPointerPressed(e);
        if (!active || workspace == null) return;
        Focus();
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) {
            var point = e.GetPosition(this);
            if (!gui.Begin(point, handlesOnly: true) && gui.Hit(point) is { } hit) {
                if (hit != gui.Target) GuiSelected?.Invoke(hit);
                gui.Begin(point);
            }
            if (gui.IsDragging) {
                ClearInput();
                guiPointer = e.Pointer;
                e.Pointer.Capture(this);
                e.Handled = true;
                return;
            }
        }
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && gizmo.Begin(e.GetPosition(this))) {
            ClearInput();
            gizmoPointer = e.Pointer;
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) {
            var point = e.GetPosition(this);
            var hit = PickInstance(point);
            bool modified = (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Shift)) != 0;
            if (hit != null) {
                bool alreadySelected = selection.Any(item => Contains(item, hit));
                if (!alreadySelected || modified) InstanceSelected?.Invoke(hit, e.KeyModifiers);
                if (!modified && BeginSelectionMove(hit, point)) {
                    selectionMovePointer = e.Pointer;
                    e.Pointer.Capture(this);
                }
                e.Handled = true;
            } else if (!modified) {
                SelectionCleared?.Invoke(e.KeyModifiers);
                e.Handled = true;
            }
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e) {
        base.OnPointerMoved(e);
        if (guiPointer == e.Pointer) {
            if (gui.UpdateDrag(e.GetPosition(this))) RequestFrame();
            e.Handled = true;
        } else if (gizmoPointer == e.Pointer) {
            if (gizmo.UpdateDrag(e.GetPosition(this))) RequestFrame();
            e.Handled = true;
        } else if (selectionMovePointer == e.Pointer) {
            if (UpdateSelectionMove(e.GetPosition(this))) RequestFrame();
            e.Handled = true;
        } else {
            gizmo.Hover(e.GetPosition(this));
        }
    }

    protected override void OnPointerExited(PointerEventArgs e) {
        base.OnPointerExited(e);
        gizmo.ClearHover();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e) {
        base.OnPointerReleased(e);
        if (active && workspace != null && e.InitialPressMouseButton == Avalonia.Input.MouseButton.Right) {
            if (PickInstance(e.GetPosition(this)) is { } rightClicked)
                InstanceRightClicked?.Invoke(rightClicked, e.KeyModifiers);
            e.Handled = true;
            return;
        }
        if (guiPointer == e.Pointer && e.InitialPressMouseButton == Avalonia.Input.MouseButton.Left) {
            gui.UpdateDrag(e.GetPosition(this));
            bool guiChanged = gui.HasChanges;
            FinishGui(cancel: false);
            if (guiChanged) TransformCommitted?.Invoke();
            e.Handled = true;
            return;
        }
        if (selectionMovePointer == e.Pointer && e.InitialPressMouseButton == Avalonia.Input.MouseButton.Left) {
            UpdateSelectionMove(e.GetPosition(this));
            var before = selectionMove?.Before;
            var after = selectionMove == null ? null : SpatialTransformSnapshot.Capture(selectionMove.Targets);
            FinishSelectionMove(cancel: false);
            if (before != null && after != null && !before.Matches(after)) {
                SpatialTransformCommitted?.Invoke(before, after);
                TransformCommitted?.Invoke();
            }
            e.Handled = true;
            return;
        }
        if (gizmoPointer != e.Pointer || e.InitialPressMouseButton != Avalonia.Input.MouseButton.Left) return;
        gizmo.UpdateDrag(e.GetPosition(this));
        bool changed = gizmo.HasTransformChange;
        var gizmoBefore = gizmo.StartSnapshot;
        var gizmoAfter = gizmoBefore == null ? null : SpatialTransformSnapshot.Capture(gizmoBefore.Targets);
        FinishGizmo(cancel: false);
        if (changed) {
            if (gizmoBefore != null && gizmoAfter != null) SpatialTransformCommitted?.Invoke(gizmoBefore, gizmoAfter);
            TransformCommitted?.Invoke();
        }
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e) {
        base.OnPointerCaptureLost(e);
        if (gizmoPointer == e.Pointer || guiPointer == e.Pointer || selectionMovePointer == e.Pointer) CancelGizmo();
    }

    internal void CancelGizmo() {
        FinishGui(cancel: true);
        FinishGizmo(cancel: true);
        FinishSelectionMove(cancel: true);
    }

    private void FinishGui(bool cancel) {
        if (!gui.IsDragging) return;
        gui.End(cancel);
        var pointer = guiPointer;
        guiPointer = null;
        if (pointer?.Captured == this) pointer.Capture(null);
        RequestFrame();
    }

    private void FinishGizmo(bool cancel) {
        if (!gizmo.End(cancel)) return;
        var pointer = gizmoPointer;
        gizmoPointer = null;
        if (pointer?.Captured == this) pointer.Capture(null);
        RequestFrame();
    }

    private bool BeginSelectionMove(Instance hit, Point point) {
        if (camera == null || workspace == null || !TryGetRay(point, out var origin, out var direction) ||
            workspace.Raycast(origin, direction * 100, CubeRaycastParams()) is not { } result) return false;
        Spatial[] selectedSpatial = selection.OfType<Spatial>().ToArray();
        Spatial[] targets = selectedSpatial
            .Where(target => !selectedSpatial.Any(parent => parent != target && Contains(parent, target)))
            .ToArray();
        if (targets.Length == 0 || !targets.Any(target => Contains(target, hit))) return false;
        Vector3 normal = camera.Direction;
        if (!IsFinite(normal) || normal.LengthSquared() < 1e-8f) return false;
        normal = Vector3.Normalize(normal);
        selectionMove = new SelectionMove(targets, result.Position, result.Position, normal);
        return true;
    }

    private bool UpdateSelectionMove(Point point) {
        if (selectionMove is not { } drag || !TryGetRay(point, out var origin, out var direction)) return false;
        float denominator = Vector3.Dot(direction, drag.PlaneNormal);
        if (MathF.Abs(denominator) < 1e-6f) return false;
        float distance = Vector3.Dot(drag.PlanePoint - origin, drag.PlaneNormal) / denominator;
        if (!float.IsFinite(distance) || distance < 0) return false;
        drag.Update(origin + direction * distance);
        return true;
    }

    private void FinishSelectionMove(bool cancel) {
        if (selectionMove == null) return;
        if (cancel) selectionMove.Restore();
        selectionMove = null;
        var pointer = selectionMovePointer;
        selectionMovePointer = null;
        if (pointer?.Captured == this) pointer.Capture(null);
        RequestFrame();
    }

    private Instance? PickInstance(Point point) {
        if (workspace == null || !TryGetRay(point, out var origin, out var direction)) return null;
        return workspace.Raycast(origin, direction * 100, CubeRaycastParams())?.Instance;
    }

    private RaycastParams CubeRaycastParams() {
        var cubes = new List<Instance>();
        void Collect(Instance node) {
            if (node is BaseCube cube && cube.Transparency < 1) cubes.Add(cube);
            foreach (Instance child in node.Children.Values) Collect(child);
        }
        if (workspace != null) Collect(workspace);
        return new RaycastParams { Include = cubes, IgnoreLiquids = true };
    }

    private bool TryGetRay(Point point, out Vector3 origin, out Vector3 direction) {
        origin = direction = default;
        if (camera == null || Bounds.Width < 1 || Bounds.Height < 1) return false;
        camera.UpdateMatrices((float)(Bounds.Width / Bounds.Height));
        if (!Matrix4x4.Invert(camera.View * camera.Projection, out var inverse)) return false;
        float x = (float)(2 * point.X / Bounds.Width - 1);
        float y = (float)(1 - 2 * point.Y / Bounds.Height);
        Vector4 near = Vector4.Transform(new Vector4(x, y, 0, 1), inverse);
        Vector4 far = Vector4.Transform(new Vector4(x, y, 1, 1), inverse);
        if (!float.IsFinite(near.W) || !float.IsFinite(far.W) || MathF.Abs(near.W) < 1e-7f || MathF.Abs(far.W) < 1e-7f) return false;
        Vector3 nearPoint = new(near.X / near.W, near.Y / near.W, near.Z / near.W);
        Vector3 farPoint = new(far.X / far.W, far.Y / far.W, far.Z / far.W);
        Vector3 delta = farPoint - nearPoint;
        if (!IsFinite(delta) || delta.LengthSquared() < 1e-8f) return false;
        origin = camera.WorldPosition;
        direction = Vector3.Normalize(delta);
        return IsFinite(origin);
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    private static bool Contains(Instance ancestor, Instance instance) {
        for (Instance? node = instance; node != null; node = node.Parent) if (node == ancestor) return true;
        return false;
    }

    protected override void OnKeyDown(KeyEventArgs e) {
        base.OnKeyDown(e);
        if (gizmo.IsDragging || gui.IsDragging || selectionMove != null) {
            if (e.Key == Avalonia.Input.Key.Escape) CancelGizmo();
            e.Handled = true;
            return;
        }
        bool control = (e.KeyModifiers & KeyModifiers.Control) != 0;
        bool otherModifier = (e.KeyModifiers & (KeyModifiers.Alt | KeyModifiers.Meta)) != 0;
        bool horizontalArrow = e.PhysicalKey is PhysicalKey.ArrowLeft or PhysicalKey.ArrowRight;
        if (!active || !IsFocused || workspace == null || camera is null or { Mode: CameraMode.Programmable } ||
            otherModifier || (control && !horizontalArrow) || !IsCameraKey(e.PhysicalKey)) return;

        e.Handled = true;
        if (horizontalArrow) {
            if (control) rollKeys.Add(e.PhysicalKey);
            else rollKeys.Remove(e.PhysicalKey);
        }
        if (heldKeys.Add(e.PhysicalKey) && heldKeys.Count == 1) {
            inputTick = Stopwatch.GetTimestamp();
            inputTimer.Start();
        }
    }

    protected override void OnKeyUp(KeyEventArgs e) {
        base.OnKeyUp(e);
        if (heldKeys.Remove(e.PhysicalKey)) {
            rollKeys.Remove(e.PhysicalKey);
            e.Handled = true;
            if (heldKeys.Count == 0) inputTimer.Stop();
        }
    }

    protected override void OnLostFocus(FocusChangedEventArgs e) {
        base.OnLostFocus(e);
        CancelGizmo();
        ClearInput();
    }

    internal void ClearInput() {
        heldKeys.Clear();
        rollKeys.Clear();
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
        float horizontalLook = Axis(PhysicalKey.ArrowLeft, PhysicalKey.ArrowRight) -
            ((rollKeys.Contains(PhysicalKey.ArrowLeft) ? 1 : 0) - (rollKeys.Contains(PhysicalKey.ArrowRight) ? 1 : 0));
        cameraUser.UpdateCamera(new Vector3(
            Axis(PhysicalKey.D, PhysicalKey.A), Axis(PhysicalKey.E, PhysicalKey.Q), Axis(PhysicalKey.S, PhysicalKey.W)),
            new Vector2(horizontalLook, Axis(PhysicalKey.ArrowUp, PhysicalKey.ArrowDown)), Vector2.Zero, 0, delta);
        float roll = (rollKeys.Contains(PhysicalKey.ArrowLeft) ? 1 : 0) -
            (rollKeys.Contains(PhysicalKey.ArrowRight) ? 1 : 0);
        if (roll != 0) camera.Rotate(new Vector3(0, 0, roll * camera.RotationSpeed * delta));
        if (camera.CFrame.Position != before.Position || camera.CFrame.Rotation != before.Rotation) RequestFrame();
    }

    internal void RequestFrame() {
        gui.InvalidateVisual();
        if (d3d == null) gizmo.InvalidateVisual();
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
        completedFrames++;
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
                needsFrame |= cpu.TerrainUploadPending;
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
        completedFrames++;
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
        CancelGizmo();
        ClearInput();
        fpsTimer.Stop();
        cameraUser = null;
        workspace = null;
        StopRendering();
        gui.Dispose();
    }
}
