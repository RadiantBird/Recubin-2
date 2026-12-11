using System.Globalization;
using System.Numerics;
using Bgfx.Net;
using ImGuiNET;
using Graphics = Bgfx.Net.Bgfx;

namespace Recubin;

internal unsafe partial class RenderEngine {
    private const ushort GuiView = MotionBlurView + 1;
    private GuiLayout? guiLayout;
    private IntPtr guiContext;
    private ProgramHandle guiProgram;
    private UniformHandle guiSampler;
    private TextureHandle guiFontTexture;
    private VertexLayout guiVertexLayout;
    private bool guiProgramReady, guiSamplerReady, guiTextureReady;

    private void InitializeGui(string backend) {
        guiContext = ImGui.CreateContext();
        ImGui.SetCurrentContext(guiContext);
        var io = ImGui.GetIO();
        io.NativePtr->IniFilename = null;
        string windowsFont = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Fonts", "meiryo.ttc");
        string[] fontCandidates = OperatingSystem.IsWindows()
            ? [windowsFont]
            : ["/usr/share/fonts/opentype/noto/NotoSansCJK-Regular.ttc",
               "/usr/share/fonts/truetype/fonts-japanese-gothic.ttf"];
        string? fontPath = fontCandidates.FirstOrDefault(File.Exists);
        if (fontPath != null) io.Fonts.AddFontFromFileTTF(fontPath, 20, default(ImFontConfigPtr), io.Fonts.GetGlyphRangesJapanese());
        else io.Fonts.AddFontDefault();
        io.Fonts.GetTexDataAsRGBA32(out byte* pixels, out int width, out int height, out int bytesPerPixel);
        guiFontTexture = Graphics.CreateTexture2d(checked((ushort)width), checked((ushort)height), false, 1,
            TextureFormat.RGBA8, 0, Graphics.Copy(pixels, checked((uint)(width * height * bytesPerPixel))), 0);
        if (!guiFontTexture.Valid) throw new InvalidOperationException("Could not create the GUI font texture.");
        guiTextureReady = true;
        guiSampler = Graphics.CreateUniform("s_gui", UniformType.Sampler, 1);
        guiSamplerReady = true;
        guiProgram = Graphics.CreateProgram(LoadShader(backend, "vs_gui.bin"), LoadShader(backend, "fs_gui.bin"), true);
        if (!guiProgram.Valid) throw new InvalidOperationException("Could not create the GUI shader program.");
        guiProgramReady = true;
        var vertexLayout = default(VertexLayout);
        Graphics.VertexLayoutBegin(&vertexLayout, rendererType);
        Graphics.VertexLayoutAdd(&vertexLayout, Attrib.Position, 2, AttribType.Float, false, false);
        Graphics.VertexLayoutAdd(&vertexLayout, Attrib.TexCoord0, 2, AttribType.Float, false, false);
        Graphics.VertexLayoutAdd(&vertexLayout, Attrib.Color0, 4, AttribType.Uint8, true, false);
        Graphics.VertexLayoutEnd(&vertexLayout);
        guiVertexLayout = vertexLayout;
        Graphics.SetViewMode(GuiView, ViewMode.Sequential);
        guiLayout = new GuiLayout(workspace.Parent ?? workspace);
    }

    private void ResetGuiScene() {
        guiLayout?.Dispose();
        guiLayout = guiContext == IntPtr.Zero ? null : new GuiLayout(workspace.Parent ?? workspace);
    }

    private static uint GuiColor(Color3 color, float alpha = 1) {
        static uint Byte(float v) => (uint)(Math.Clamp(float.IsFinite(v) ? v : 0, 0, 1) * 255 + 0.5f);
        return Byte(color.R) | (Byte(color.G) << 8) | (Byte(color.B) << 16) | (Byte(alpha) << 24);
    }

    private void DrawGui(ushort width, ushort height, bool showFps = false) {
        if (guiLayout == null || guiContext == IntPtr.Zero) return;
        var items = guiLayout.GetItems(new Vector2(width, height));
        if (items.Count == 0 && !showFps) return;
        ImGui.SetCurrentContext(guiContext);
        var io = ImGui.GetIO();
        io.DisplaySize = new Vector2(width, height);
        io.DisplayFramebufferScale = Vector2.One;
        io.DeltaTime = 1f / 60f;
        ImGui.NewFrame();
        var draw = ImGui.GetBackgroundDrawList();
        foreach (var item in items) {
            var gui = item.Object;
            var min = item.Bounds.Position;
            var max = min + item.Bounds.Size;
            if (max.X <= min.X || max.Y <= min.Y) continue;
            draw.PushClipRect(item.Clip.Position, item.Clip.Position + item.Clip.Size, true);
            if (gui.BackgroundTransparency < 1) {
                draw.AddRectFilled(min, max, GuiColor(gui.BackgroundColor, 1 - gui.BackgroundTransparency));
            }
            if (gui is GuiText text && !string.IsNullOrEmpty(text.Text)) {
                draw.AddText(ImGui.GetFont(), text.TextSize * height / 720f, min, GuiColor(text.TextColor), text.Text);
            }
            draw.PopClipRect();
        }
        foreach (var item in items) {
            if (item.Object is not ScrollingFrame frame) continue;
            var bounds = item.Bounds;
            float thickness = frame.ScrollBarThickness;
            draw.PushClipRect(item.Clip.Position, item.Clip.Position + item.Clip.Size, true);
            if (frame.VerticalScrollEnabled && frame.CanvasSize.Y > 1 && thickness > 0) {
                float track = MathF.Max(1, bounds.Size.Y - (frame.HorizontalScrollEnabled && frame.CanvasSize.X > 1 ? thickness : 0));
                float thumb = MathF.Max(thickness, track / frame.CanvasSize.Y);
                float y = bounds.Position.Y + (track - thumb) * frame.CanvasPosition.Y / MathF.Max(1, bounds.Size.Y * (frame.CanvasSize.Y - 1));
                draw.AddRectFilled(new Vector2(bounds.Position.X + bounds.Size.X - thickness, bounds.Position.Y),
                    new Vector2(bounds.Position.X + bounds.Size.X, bounds.Position.Y + track), GuiColor(new Color3(0.12f, 0.12f, 0.12f), .55f));
                draw.AddRectFilled(new Vector2(bounds.Position.X + bounds.Size.X - thickness, y),
                    new Vector2(bounds.Position.X + bounds.Size.X, y + thumb), GuiColor(new Color3(.72f, .72f, .72f), .95f));
            }
            if (frame.HorizontalScrollEnabled && frame.CanvasSize.X > 1 && thickness > 0) {
                float track = MathF.Max(1, bounds.Size.X - (frame.VerticalScrollEnabled && frame.CanvasSize.Y > 1 ? thickness : 0));
                float thumb = MathF.Max(thickness, track / frame.CanvasSize.X);
                float x = bounds.Position.X + (track - thumb) * frame.CanvasPosition.X / MathF.Max(1, bounds.Size.X * (frame.CanvasSize.X - 1));
                draw.AddRectFilled(new Vector2(bounds.Position.X, bounds.Position.Y + bounds.Size.Y - thickness),
                    new Vector2(bounds.Position.X + track, bounds.Position.Y + bounds.Size.Y), GuiColor(new Color3(0.12f, 0.12f, 0.12f), .55f));
                draw.AddRectFilled(new Vector2(x, bounds.Position.Y + bounds.Size.Y - thickness),
                    new Vector2(x + thumb, bounds.Position.Y + bounds.Size.Y), GuiColor(new Color3(.72f, .72f, .72f), .95f));
            }
            draw.PopClipRect();
        }
        if (showFps) {
            Vector2 size = ImGui.CalcTextSize(fpsText);
            Vector2 padding = new(9,5);
            string? coordinates = null;
            if (user?.Root is { } root && user.GravityCenter is { } center) {
                Vector3 global = root.WorldPosition;
                Vector3 local = global - center;
                coordinates = string.Create(CultureInfo.InvariantCulture,
                    $"Global  X {global.X:F2}  Y {global.Y:F2}  Z {global.Z:F2}\nLocal   X {local.X:F2}  Y {local.Y:F2}  Z {local.Z:F2}");
            }
            Vector2 coordinatesSize = coordinates == null ? Vector2.Zero : ImGui.CalcTextSize(coordinates);
            float coordinatesOffset = size.Y + 4;
            float heightWithCoordinates = coordinates == null ? size.Y : coordinatesOffset + coordinatesSize.Y;
            size = new Vector2(MathF.Max(size.X, coordinatesSize.X), heightWithCoordinates);
            Vector2 topLeft = new(MathF.Max(0,width-size.X-2*padding.X-10),10);
            draw.AddRectFilled(topLeft,topLeft+size+2*padding,0xd8201820,4);
            draw.AddText(topLeft+padding,lowFps ? 0xff96b5ff : 0xfff3f3f3,fpsText);
            if (coordinates != null)
                draw.AddText(topLeft+padding+new Vector2(0,coordinatesOffset),0xfff3f3f3,coordinates);
        }
        ImGui.Render();
        var data = ImGui.GetDrawData();
        Graphics.SetViewRect(GuiView, 0, 0, width, height, 0, 1);
        var projection = Matrix4x4.CreateOrthographicOffCenter(0, width, height, 0, 0, 1);
        var view = Matrix4x4.Identity;
        Graphics.SetViewTransform(GuiView, &view, &projection);
        for (int i = 0; i < data.CmdListsCount; i++) {
            var list = data.CmdLists[i];
            uint vertices = checked((uint)list.VtxBuffer.Size);
            uint indices = checked((uint)list.IdxBuffer.Size);
            if (vertices == 0 || indices == 0) continue;
            var vertex = default(TransientVertexBuffer);
            var index = default(TransientIndexBuffer);
            fixed (VertexLayout* layout = &guiVertexLayout) {
                if (!Graphics.AllocTransientBuffers(&vertex, layout, vertices, &index, indices, false)) continue;
            }
            Buffer.MemoryCopy((void*)list.VtxBuffer.Data, vertex.Data, vertex.Size, vertices * (uint)sizeof(ImDrawVert));
            Buffer.MemoryCopy((void*)list.IdxBuffer.Data, index.Data, index.Size, indices * sizeof(ushort));
            for (int j = 0; j < list.CmdBuffer.Size; j++) {
                var command = list.CmdBuffer[j];
                if (command.UserCallback != IntPtr.Zero || command.ElemCount == 0) continue;
                var clip = command.ClipRect;
                int left = Math.Clamp((int)MathF.Floor(clip.X), 0, width);
                int top = Math.Clamp((int)MathF.Floor(clip.Y), 0, height);
                int right = Math.Clamp((int)MathF.Ceiling(clip.Z), 0, width);
                int bottom = Math.Clamp((int)MathF.Ceiling(clip.W), 0, height);
                if (right <= left || bottom <= top) continue;
                Graphics.SetScissor((ushort)left, (ushort)top, (ushort)(right - left), (ushort)(bottom - top));
                Graphics.SetTexture(0, guiSampler, guiFontTexture, uint.MaxValue);
                Graphics.SetTransientVertexBuffer(0, &vertex, command.VtxOffset, vertices - command.VtxOffset);
                Graphics.SetTransientIndexBuffer(&index, command.IdxOffset, command.ElemCount);
                ulong src = (ulong)StateFlags.BlendSrcAlpha;
                ulong dst = (ulong)StateFlags.BlendInvSrcAlpha;
                Graphics.SetState((ulong)(StateFlags.WriteRgb | StateFlags.WriteA | StateFlags.Msaa) |
                    src | (dst << 4) | ((ulong)StateFlags.BlendOne << 8) | (dst << 12), 0);
                Graphics.Submit(GuiView, guiProgram, 0, 255);
            }
        }
    }

    private void ReleaseGui() {
        guiLayout?.Dispose();
        guiLayout = null;
        if (guiTextureReady) { Graphics.DestroyTexture(guiFontTexture); guiTextureReady = false; }
        if (guiSamplerReady) { Graphics.DestroyUniform(guiSampler); guiSamplerReady = false; }
        if (guiProgramReady) { Graphics.DestroyProgram(guiProgram); guiProgramReady = false; }
        if (guiContext != IntPtr.Zero) {
            ImGui.DestroyContext(guiContext);
            guiContext = IntPtr.Zero;
        }
    }
}
