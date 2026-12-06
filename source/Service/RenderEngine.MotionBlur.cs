using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using Bgfx.Net;
using ImGuiNET;
using Graphics = Bgfx.Net.Bgfx;

namespace Recubin;

internal unsafe partial class RenderEngine {
    private const ushort MotionBlurView = SceneView + 1;
    private ProgramHandle motionProgram = new(ushort.MaxValue);
    private UniformHandle motionCurrent = new(ushort.MaxValue);
    private UniformHandle motionPrevious = new(ushort.MaxValue);
    private readonly FrameBufferHandle[] motionTargets = [new(ushort.MaxValue),new(ushort.MaxValue)];
    private readonly TextureHandle[] motionColors = [new(ushort.MaxValue),new(ushort.MaxValue)];
    private TextureHandle motionDepth = new(ushort.MaxValue);
    private ushort motionWidth, motionHeight;
    private int motionIndex;
    private bool motionHistoryValid;

    private string fpsText = "FPS --";
    private bool lowFps;
    private long fpsWindowStart, previousDraw;
    private int fpsIntervals;
    private double peakIntervalMs;

    private void InitializeMotionBlur(string backend) {
        motionProgram = Graphics.CreateProgram(LoadShader(backend,"vs_gui.bin"),LoadShader(backend,"fs_motion_blur.bin"),true);
        if (!motionProgram.Valid) throw new InvalidOperationException("Could not create the motion blur shader program.");
        motionCurrent = Graphics.CreateUniform("s_motion_current",UniformType.Sampler,1);
        motionPrevious = Graphics.CreateUniform("s_motion_previous",UniformType.Sampler,1);
        if (!motionCurrent.Valid || !motionPrevious.Valid) throw new InvalidOperationException("Could not create the motion blur samplers.");
    }

    private void BeginMotionBlur(ushort width, ushort height) {
        if (motionWidth != width || motionHeight != height || !motionTargets[0].Valid) {
            ReleaseMotionTargets();
            motionDepth = Graphics.CreateTexture2d(width,height,false,1,TextureFormat.D24S8,(ulong)TextureFlags.RtWriteOnly,null,0);
            var attachments = stackalloc TextureHandle[2];
            attachments[1] = motionDepth;
            for (int i = 0; i < motionTargets.Length; i++) {
                motionColors[i] = Graphics.CreateTexture2d(width,height,false,1,TextureFormat.BGRA8,(ulong)TextureFlags.Rt,null,0);
                attachments[0] = motionColors[i];
                if (attachments[0].Valid && attachments[1].Valid)
                    motionTargets[i] = Graphics.CreateFrameBufferFromHandles(2,attachments,false);
                if (!motionTargets[i].Valid) {
                    ReleaseMotionTargets();
                    throw new InvalidOperationException("Could not create the motion blur framebuffer.");
                }
            }
            motionWidth = width;
            motionHeight = height;
        }
        Graphics.SetViewFrameBuffer(SceneView,motionTargets[motionIndex]);
    }

    private void DrawMotionBlur(ushort width, ushort height) {
        using var timing = TerrainProfile.Measure("motion_blur_submit");
        // UVs follow the render target's origin; the triangle covers the viewport without a diagonal seam.
        float top = Graphics.GetCaps()->OriginBottomLeft != 0 ? 1 : 0;
        float bottom = 2 - 3 * top;
        var vertices = stackalloc ImDrawVert[3];
        vertices[0] = new ImDrawVert { pos=Vector2.Zero,uv=new(0,top),col=uint.MaxValue };
        vertices[1] = new ImDrawVert { pos=new(2f*width,0),uv=new(2,top),col=uint.MaxValue };
        vertices[2] = new ImDrawVert { pos=new(0,2f*height),uv=new(0,bottom),col=uint.MaxValue };
        var buffer = default(TransientVertexBuffer);
        fixed (VertexLayout* layout = &guiVertexLayout) {
            if (Graphics.GetAvailTransientVertexBuffer(3,layout) != 3) return;
            Graphics.AllocTransientVertexBuffer(&buffer,3,layout);
        }
        Buffer.MemoryCopy(vertices,buffer.Data,buffer.Size,3 * sizeof(ImDrawVert));
        Graphics.SetViewRect(MotionBlurView,0,0,width,height,0,1);
        var view = Matrix4x4.Identity;
        var projection = Matrix4x4.CreateOrthographicOffCenter(0,width,height,0,0,1);
        Graphics.SetViewTransform(MotionBlurView,&view,&projection);
        Graphics.SetTexture(0,motionCurrent,motionColors[motionIndex],uint.MaxValue);
        Graphics.SetTexture(1,motionPrevious,motionColors[motionHistoryValid ? 1-motionIndex : motionIndex],uint.MaxValue);
        Graphics.SetTransientVertexBuffer(0,&buffer,0,3);
        Graphics.SetState((ulong)(StateFlags.WriteRgb | StateFlags.WriteA),0);
        Graphics.Submit(MotionBlurView,motionProgram,0,255);
        motionHistoryValid = true;
        motionIndex = 1-motionIndex;
    }

    private void RecordDrawRate() {
        long now = Stopwatch.GetTimestamp();
        if (previousDraw == 0) fpsWindowStart = now;
        else {
            fpsIntervals++;
            peakIntervalMs = Math.Max(peakIntervalMs,Stopwatch.GetElapsedTime(previousDraw,now).TotalMilliseconds);
            double elapsed = Stopwatch.GetElapsedTime(fpsWindowStart,now).TotalSeconds;
            if (elapsed >= 0.5) {
                double fps = fpsIntervals / elapsed;
                fpsText = string.Create(CultureInfo.InvariantCulture,$"FPS {fps:F1}   Peak {peakIntervalMs:F1} ms");
                lowFps = fps < 29.5;
                TerrainProfile.Record("render_fps",fps);
                fpsWindowStart = now;
                fpsIntervals = 0;
                peakIntervalMs = 0;
            }
        }
        previousDraw = now;
    }

    private void ReleaseMotionTargets() {
        var invalid = (ushort)ushort.MaxValue;
        Graphics.SetViewFrameBuffer(SceneView,new FrameBufferHandle(invalid));
        for (int i = 0; i < motionTargets.Length; i++) {
            if (motionTargets[i].Valid) Graphics.DestroyFrameBuffer(motionTargets[i]);
            if (motionColors[i].Valid) Graphics.DestroyTexture(motionColors[i]);
            motionTargets[i] = new(invalid);
            motionColors[i] = new(invalid);
        }
        if (motionDepth.Valid) Graphics.DestroyTexture(motionDepth);
        motionDepth = new(invalid);
        motionHistoryValid = false;
        motionIndex = 0;
    }

    private void ReleaseMotionBlur() {
        if (motionTargets[0].Valid) ReleaseMotionTargets();
        if (motionCurrent.Valid) Graphics.DestroyUniform(motionCurrent);
        if (motionPrevious.Valid) Graphics.DestroyUniform(motionPrevious);
        if (motionProgram.Valid) Graphics.DestroyProgram(motionProgram);
        motionCurrent = new(ushort.MaxValue);
        motionPrevious = new(ushort.MaxValue);
        motionProgram = new(ushort.MaxValue);
    }
}
