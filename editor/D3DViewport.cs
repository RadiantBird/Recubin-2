using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Rendering.Composition;
using Avalonia.VisualTree;
using Vortice;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Recubin.Editor;

internal sealed class D3DViewport : Control, IDisposable {
    private const string SharedHandleType = KnownPlatformGraphicsExternalImageHandleTypes.D3D11TextureGlobalSharedHandle;
    private const uint RenderKey = 0;
    private const uint CompositionKey = 1;
    private Workspace? workspace;
    private Camera? camera;
    private RenderEngine? renderer;
    private Compositor? compositor;
    private CompositionDrawingSurface? surface;
    private CompositionSurfaceVisual? visual;
    private ICompositionGpuInterop? interop;
    private ID3D11Device? device;
    private ID3D11DeviceContext? context;
    private ID3D11Texture2D? texture;
    private IDXGIKeyedMutex? mutex;
    private ICompositionImportedGpuImage? imported;
    private PixelSize textureSize;
    private bool requested;
    private bool drawing;
    private bool disposed;
    private bool failed;

    internal bool Active { get; set; } = true;
    internal event Action? FrameSubmitting;
    internal event Action? FrameReady;
    internal event Action<string>? Failed;

    internal D3DViewport() {
        SizeChanged += (_, _) => RequestNextFrameRendering();
    }

    internal void SetScene(Workspace scene, Camera view) {
        workspace = scene;
        camera = view;
        renderer?.SetScene(scene, view);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) {
        base.OnAttachedToVisualTree(e);
        compositor = ElementComposition.GetElementVisual(this)?.Compositor;
        RequestNextFrameRendering();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) {
        Dispose();
        base.OnDetachedFromVisualTree(e);
    }

    internal void RequestNextFrameRendering() {
        requested = true;
        if (!drawing && Active && !disposed && !failed && workspace != null && camera != null &&
            Bounds.Width >= 1 && Bounds.Height >= 1 && this.IsAttachedToVisualTree()) {
            _ = DrawPendingAsync();
        }
    }

    private async Task DrawPendingAsync() {
        drawing = true;
        try {
            while (requested && Active && !disposed && Bounds.Width >= 1 && Bounds.Height >= 1) {
                requested = false;
                if (interop == null) await InitializeAsync();
                if (disposed || !Active) return;
                if (interop!.IsLost) throw new InvalidOperationException("The Avalonia GPU context was lost.");

                double scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
                var size = new PixelSize(Math.Max(1, (int)(Bounds.Width * scale)), Math.Max(1, (int)(Bounds.Height * scale)));
                visual!.Size = new Vector(Bounds.Width, Bounds.Height);
                if (texture == null || size != textureSize) await CreateTextureAsync(size);
                if (disposed || !Active) return;

                DrawFrame(size);
                var update = surface!.UpdateWithKeyedMutexAsync(imported!, CompositionKey, RenderKey);
                // Invalidate overlays before Avalonia commits this texture update.
                FrameSubmitting?.Invoke();
                await update;
                if (!disposed) {
                    requested |= renderer!.TerrainUploadPending;
                    FrameReady?.Invoke();
                }
            }
        }
        catch (Exception ex) {
            if (!disposed) {
                failed = true;
                Failed?.Invoke(ex.Message);
            }
        }
        finally {
            drawing = false;
            if (disposed) await ReleasePresentationAsync();
        }
    }

    private async Task InitializeAsync() {
        var owner = compositor ?? throw new InvalidOperationException("Avalonia did not provide a compositor.");
        var gpuInterop = await owner.TryGetCompositionGpuInterop();
        if (disposed) return;
        if (gpuInterop == null || !gpuInterop.SupportedImageHandleTypes.Contains(SharedHandleType) ||
            !gpuInterop.GetSynchronizationCapabilities(SharedHandleType)
                .HasFlag(CompositionGpuImportedImageSynchronizationCapabilities.KeyedMutex)) {
            throw new NotSupportedException("The Windows compositor does not support DXGI shared textures with keyed mutexes.");
        }

        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory4>();
        using var adapter = gpuInterop.DeviceLuid is { Length: 8 } luid
            ? factory.EnumAdapterByLuid<IDXGIAdapter>(MemoryMarshal.Read<Luid>(luid))
            : null;
        D3D11.D3D11CreateDevice(adapter, adapter == null ? DriverType.Hardware : DriverType.Unknown,
            DeviceCreationFlags.BgraSupport, [FeatureLevel.Level_11_0], out device!, out context!).CheckError();

        renderer = new RenderEngine(workspace!, camera!);
        renderer.InitializeViewport(device.NativePointer);
        surface = owner.CreateDrawingSurface();
        visual = owner.CreateSurfaceVisual();
        visual.Surface = surface;
        ElementComposition.SetElementChildVisual(this, visual);
        interop = gpuInterop;
    }

    private async Task CreateTextureAsync(PixelSize size) {
        await ReleaseTextureAsync();
        if (disposed) return;
        texture = device!.CreateTexture2D(new Texture2DDescription {
            Width = (uint)size.Width,
            Height = (uint)size.Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.R8G8B8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
            MiscFlags = ResourceOptionFlags.SharedKeyedMutex
        });
        mutex = texture.QueryInterface<IDXGIKeyedMutex>();
        using var resource = texture.QueryInterface<IDXGIResource>();
        imported = interop!.ImportImage(new PlatformHandle(resource.SharedHandle, SharedHandleType),
            new PlatformGraphicsExternalImageProperties {
                Width = size.Width,
                Height = size.Height,
                Format = PlatformGraphicsExternalImageFormat.R8G8B8A8UNorm,
                TopLeftOrigin = true
            });
        await imported.ImportCompleted;
        textureSize = size;
    }

    private unsafe void DrawFrame(PixelSize size) {
        // IDXGIKeyedMutex::AcquireSync is slot 8 after IDXGIDeviceSubObject.
        // Vortice's void wrapper does not expose WAIT_TIMEOUT or WAIT_ABANDONED.
        nint handle = mutex!.NativePointer;
        var acquireSync = (delegate* unmanaged[Stdcall]<nint, ulong, uint, int>)(*(nint**)handle)[8];
        int result = acquireSync(handle, RenderKey, 0);
        if (result != 0) {
            throw new InvalidOperationException($"Could not acquire the viewport texture (0x{result:X8}).");
        }
        bool rendered = false;
        try {
            renderer!.RenderToSharedTexture((nuint)texture!.NativePointer, size.Width, size.Height);
            context!.Flush();
            rendered = true;
        }
        finally {
            mutex.ReleaseSync(rendered ? CompositionKey : RenderKey);
        }
    }

    public void Dispose() {
        if (disposed) return;
        disposed = true;
        ElementComposition.SetElementChildVisual(this, null);
        // bgfx submits inline; only the compositor can still be using the texture.
        renderer?.Dispose();
        renderer = null;
        if (!drawing) _ = ReleasePresentationAsync();
    }

    private async Task ReleaseTextureAsync() {
        try {
            if (imported != null) await imported.DisposeAsync();
        }
        finally {
            imported = null;
            mutex?.Dispose();
            mutex = null;
            texture?.Dispose();
            texture = null;
        }
    }

    private async Task ReleasePresentationAsync() {
        try {
            await ReleaseTextureAsync();
        }
        catch (Exception ex) {
            Console.Error.WriteLine(ex);
        }
        finally {
            surface?.Dispose();
            context?.Dispose();
            device?.Dispose();
        }
    }
}
