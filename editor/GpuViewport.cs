using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.OpenGL;
using Avalonia.OpenGL.Controls;

namespace Recubin.Editor;

internal sealed unsafe class GpuViewport : OpenGlControlBase {
    private const uint Framebuffer = 0x8D40;
    private const uint ColorAttachment0 = 0x8CE0;
    private const uint AttachmentObjectType = 0x8CD0;
    private const uint AttachmentObjectName = 0x8CD1;
    private const int Texture = 0x1702;
    private delegate* unmanaged<uint, uint, uint, int*, void> getAttachment;
    private Workspace? workspace;
    private Camera? camera;
    private RenderEngine? renderer;
    private bool failed;

    internal bool Active { get; set; } = true;
    internal event Action? FrameReady;
    internal event Action<string>? Failed;

    [DllImport("libEGL.so.1", EntryPoint = "eglGetCurrentContext")]
    private static extern IntPtr GetCurrentEglContext();

    internal void SetScene(Workspace scene, Camera view) {
        workspace = scene;
        camera = view;
        renderer?.SetScene(scene, view);
    }

    protected override void OnOpenGlInit(GlInterface gl) {
        getAttachment = (delegate* unmanaged<uint, uint, uint, int*, void>)
            gl.GetProcAddress("glGetFramebufferAttachmentParameteriv");
        if (getAttachment == null) Fail("OpenGL framebuffer texture access is unavailable.");
    }

    protected override void OnOpenGlRender(GlInterface gl, int framebuffer) {
        if (failed || workspace == null || camera == null || !Active || Bounds.Width < 1 || Bounds.Height < 1) return;
        try {
            gl.BindFramebuffer((int)Framebuffer, framebuffer);
            int type = 0, texture = 0;
            getAttachment(Framebuffer, ColorAttachment0, AttachmentObjectType, &type);
            if (type != Texture) {
                Fail("The Avalonia OpenGL surface did not expose a color texture.");
                return;
            }
            getAttachment(Framebuffer, ColorAttachment0, AttachmentObjectName, &texture);
            if (texture == 0) {
                Fail("The Avalonia OpenGL surface did not expose a texture name.");
                return;
            }

            if (renderer == null) {
                IntPtr context = GetCurrentEglContext();
                if (GlVersion.Type != GlProfileType.OpenGL || context == IntPtr.Zero) {
                    Fail("The Avalonia context is not a desktop OpenGL EGL context.");
                    return;
                }
                renderer = new RenderEngine(workspace, camera);
                renderer.InitializeViewport(context);
            }

            double scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
            renderer.RenderToSharedTexture((uint)texture,
                Math.Max(1, (int)(Bounds.Width * scale)), Math.Max(1, (int)(Bounds.Height * scale)));
            FrameReady?.Invoke();
            if (renderer.TerrainUploadPending) RequestNextFrameRendering();
        }
        catch (Exception ex) {
            Fail(ex.Message);
        }
        finally {
            gl.BindFramebuffer((int)Framebuffer, framebuffer);
        }
    }

    protected override void OnOpenGlDeinit(GlInterface gl) => ReleaseRenderer();

    protected override void OnOpenGlLost() {
        try {
            ReleaseRenderer();
        }
        catch (Exception ex) {
            Console.Error.WriteLine(ex);
        }
        Fail("The shared OpenGL context was lost.");
    }

    private void ReleaseRenderer() {
        var previous = renderer;
        renderer = null;
        previous?.Dispose();
    }

    private void Fail(string reason) {
        if (failed) return;
        failed = true;
        Failed?.Invoke(reason);
    }
}
