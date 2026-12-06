using Bgfx.Net;
using Graphics = Bgfx.Net.Bgfx;
using SDL3;

namespace Recubin;

internal unsafe partial class RenderEngine {
    private FrameBufferHandle editorTarget = new(ushort.MaxValue);
    private TextureHandle readback = new(ushort.MaxValue);
    private TextureHandle editorColor;
    private byte[]? pendingPixels;
    private uint frame, readyFrame;
    private ushort targetWidth, targetHeight;
    private nuint targetTexture;
    private bool flipReadback;

    internal void SetScene(Workspace scene, Camera camera) {
        workspace = scene;
        Camera = camera;
        cacheDirty = true;
        ResetGuiScene();
        motionHistoryValid = false;
    }

    internal void InitializeViewport(IntPtr externalContext = default) {
        var settings = default(Init);
        Graphics.InitCtor(&settings);
        settings.Type = OperatingSystem.IsWindows()
            ? (externalContext != IntPtr.Zero ? RendererType.Direct3D11 : RendererType.Direct3D12)
            : RendererType.OpenGL;
        settings.Fallback = 0;
        settings.PlatformData.Context = (void*)externalContext;
        settings.SwapChain.Width = 1;
        settings.SwapChain.Height = 1;
        if (externalContext == IntPtr.Zero) {
            InitializeSdlWindow(SDL.WindowFlags.Hidden);
            ConfigureNativeWindow(ref settings);
            if (OperatingSystem.IsLinux()) {
                // EGL can render to a pbuffer with the SDL display; D3D12 needs an HWND.
                settings.SwapChain.Nwh = null;
            }
        }

        // Submit inline when using an external GPU context or device.
        if (externalContext != IntPtr.Zero) Graphics.RenderFrame(0);
        InitializeGraphics(settings, 0x292f38ff);
        flipReadback = Graphics.GetCaps()->OriginBottomLeft != 0;
    }

    internal void RenderToSharedTexture(nuint texture, int width, int height) {
        PrepareEditorTarget(width, height, texture);
        DrawScene(targetWidth, targetHeight, preserveAlpha: true);
        DrawGui(targetWidth, targetHeight);
        Graphics.Frame(0);
    }

    internal void BeginReadback(int width, int height) {
        if (pendingPixels != null) throw new InvalidOperationException("A viewport readback is already pending.");
        PrepareEditorTarget(width, height, 0);
        pendingPixels = GC.AllocateUninitializedArray<byte>(checked(width * height * 4), pinned: true);
        DrawScene(targetWidth, targetHeight, preserveAlpha: true);
        DrawGui(targetWidth, targetHeight);

        var source = new TextureRegion {
            Handle = editorColor, Width = targetWidth, Height = targetHeight, Depth = 1
        };
        var destination = source;
        destination.Handle = readback;
        Graphics.Blit(GuiView + 1, &destination, &source);
        fixed (byte* pixels = pendingPixels) {
            readyFrame = Graphics.ReadTexture(&destination, pixels);
        }
        frame = Graphics.Frame(0);
    }

    internal (byte[] Pixels, int Width, int Height, bool Flip)? PollReadback() {
        if (pendingPixels == null) return null;
        if (unchecked((int)(frame - readyFrame)) < 0) {
            frame = Graphics.Frame(0);
            return null;
        }
        var pixels = pendingPixels;
        pendingPixels = null;
        return (pixels, targetWidth, targetHeight, flipReadback);
    }

    private void PrepareEditorTarget(int width, int height, nuint texture) {
        uint maximum = Math.Min(Graphics.GetCaps()->limits.MaxTextureSize, ushort.MaxValue);
        if (width < 1 || height < 1 || width > maximum || height > maximum) {
            throw new ArgumentOutOfRangeException(nameof(width), $"Invalid viewport size {width}×{height}.");
        }
        if (editorTarget.Valid && targetWidth == width && targetHeight == height && targetTexture == texture) return;
        ReleaseEditorTarget();
        targetWidth = (ushort)width;
        targetHeight = (ushort)height;
        targetTexture = texture;
        TextureFormat format = texture == 0 ? TextureFormat.BGRA8 : TextureFormat.RGBA8;
        var attachments = stackalloc TextureHandle[2];
        attachments[0] = Graphics.CreateTexture2d(targetWidth, targetHeight, false, 1,
            format, (ulong)TextureFlags.Rt, null, texture);
        attachments[1] = Graphics.CreateTexture2d(targetWidth, targetHeight, false, 1,
            TextureFormat.D24S8, (ulong)TextureFlags.RtWriteOnly, null, 0);
        if (attachments[0].Valid && attachments[1].Valid) {
            editorTarget = Graphics.CreateFrameBufferFromHandles(2, attachments, true);
        }
        if (!editorTarget.Valid) {
            if (attachments[0].Valid) Graphics.DestroyTexture(attachments[0]);
            if (attachments[1].Valid) Graphics.DestroyTexture(attachments[1]);
            throw new InvalidOperationException("Could not create the viewport framebuffer.");
        }
        editorColor = attachments[0];
        Graphics.SetViewFrameBuffer(SceneView, editorTarget);
        Graphics.SetViewFrameBuffer(GuiView, editorTarget);

        if (texture == 0) {
            readback = Graphics.CreateTexture2d(targetWidth, targetHeight, false, 1, format,
                (ulong)(TextureFlags.BlitDst | TextureFlags.ReadBack), null, 0);
            if (!readback.Valid) throw new InvalidOperationException("Could not create the viewport readback texture.");
        }
    }

    private void ReleaseEditorTarget() {
        if (editorTarget.Valid) {
            Graphics.SetViewFrameBuffer(SceneView, new FrameBufferHandle(ushort.MaxValue));
            Graphics.SetViewFrameBuffer(GuiView, new FrameBufferHandle(ushort.MaxValue));
            Graphics.DestroyFrameBuffer(editorTarget);
            editorTarget = new FrameBufferHandle(ushort.MaxValue);
        }
        if (readback.Valid) {
            Graphics.DestroyTexture(readback);
            readback = new TextureHandle(ushort.MaxValue);
        }
    }
}
