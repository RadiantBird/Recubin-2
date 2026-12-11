using Bgfx.Net;
using Graphics = Bgfx.Net.Bgfx;
using SDL3;
using System.Numerics;

namespace Recubin;

internal unsafe partial class RenderEngine : Service, IDisposable {
    private Workspace workspace;
    private readonly User? user;
    public Camera Camera { get; set; }
    private readonly List<Cube> cubes = new();
    private bool cacheDirty = true;

    public RenderEngine(Workspace workspace, Camera camera, User? user = null) {
        this.workspace = workspace;
        Camera = camera;
        this.user = user;
        Instance.TreeChanged += OnTreeChanged;
    }

    private void OnTreeChanged(Instance? oldParent, Instance? newParent) {
        for (Instance? node = oldParent; node != null; node = node.Parent) {
            if (node == workspace) { cacheDirty = true; return; }
        }
        for (Instance? node = newParent; node != null; node = node.Parent) {
            if (node == workspace) { cacheDirty = true; return; }
        }
    }

    private void RefreshScene(Instance node, bool collectLighting) {
        if (node != workspace && node is Workspace) collectLighting = false;
        if (node is Cube cube) cubes.Add(cube);
        if (collectLighting) {
            if (node is Lighting settings) lighting ??= settings;
            if (node is Light or Planet) lightNodes.Add((Spatial)node);
            if (node is Planet planet) planets.Add(planet);
            if (node is SmoothTerrain terrain) terrains.Add(terrain);
        }
        foreach (Instance child in node.Children.Values) RefreshScene(child, collectLighting);
    }

    private readonly Dictionary<Cube.CubeType, (VertexBufferHandle Vertex, IndexBufferHandle Index)> meshes = new();
    private UniformHandle colorUniform;
    private bool colorUniformInitialized;
    private ProgramHandle program;
    private bool programInitialized;

    private (VertexBufferHandle Vertex, IndexBufferHandle Index) GetMesh(Cube.CubeType type) {
        if (meshes.TryGetValue(type, out var existing)) return existing;
        var mesh = Cube.GetMesh(type);
        var indices = Array.ConvertAll(mesh.Indices, index => checked((ushort)index));
        var layout = default(VertexLayout);
        Graphics.VertexLayoutBegin(&layout, rendererType);
        Graphics.VertexLayoutAdd(&layout, Attrib.Position, 3, AttribType.Float, false, false);
        Graphics.VertexLayoutAdd(&layout, Attrib.Normal, 3, AttribType.Float, false, false);
        Graphics.VertexLayoutAdd(&layout, Attrib.TexCoord0, 2, AttribType.Float, false, false);
        Graphics.VertexLayoutEnd(&layout);
        VertexBufferHandle vertex;
        IndexBufferHandle index;
        fixed (Cube.Vertex* data = mesh.Vertices) {
            vertex = Graphics.CreateVertexBuffer(Graphics.Copy(data, (uint)(mesh.Vertices.Length * sizeof(Cube.Vertex))), &layout, 0);
        }
        fixed (ushort* data = indices) {
            index = Graphics.CreateIndexBuffer(Graphics.Copy(data, (uint)(indices.Length * sizeof(ushort))), 0);
        }
        meshes.Add(type, (vertex, index));
        return (vertex, index);
    }

    private static ShaderHandle LoadShader(string backend, string name) {
        byte[] data = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "shaders", backend, name));
        fixed (byte* bytes = data) {
            return Graphics.CreateShader(Graphics.Copy(bytes, (uint)data.Length));
        }
    }

    private IntPtr window;
    public IntPtr Window => window;
    private bool sdlInitialized;
    private bool bgfxInitialized;
    private bool drawable;
    private bool relativeMouseMode;
    private SwapChain swapChain;
    private RendererType rendererType;
    private bool homogeneousDepth;

    private void ConfigureNativeWindow(ref Init settings) {
        uint properties = SDL.GetWindowProperties(window);
        string? driver = SDL.GetCurrentVideoDriver();
        switch (driver) {
            case "windows" when OperatingSystem.IsWindows():
                settings.SwapChain.Nwh = (void*)SDL.GetPointerProperty(properties, "SDL.window.win32.hwnd", IntPtr.Zero);
                break;
            case "x11" when OperatingSystem.IsLinux():
                settings.SwapChain.Ndt = (void*)SDL.GetPointerProperty(properties, "SDL.window.x11.display", IntPtr.Zero);
                settings.SwapChain.Nwh = (void*)(nuint)SDL.GetNumberProperty(properties, "SDL.window.x11.window", 0);
                break;
            case "wayland" when OperatingSystem.IsLinux():
                settings.PlatformData.Type = NativeWindowHandleType.Wayland;
                settings.SwapChain.Ndt = (void*)SDL.GetPointerProperty(properties, "SDL.window.wayland.display", IntPtr.Zero);
                settings.SwapChain.Nwh = (void*)SDL.GetPointerProperty(properties, "SDL.window.wayland.surface", IntPtr.Zero);
                break;
            default:
                throw new PlatformNotSupportedException($"Unsupported SDL video driver: '{driver}'.");
        }
        if (settings.SwapChain.Nwh == null || (OperatingSystem.IsLinux() && settings.SwapChain.Ndt == null)) {
            throw new InvalidOperationException($"Could not get native window handles for SDL driver '{driver}': {SDL.GetError()}");
        }
    }

    private void InitializeSdlWindow(SDL.WindowFlags flags) {
        if (!SDL.Init(SDL.InitFlags.Video)) {
            throw new InvalidOperationException($"SDL initialization failed: {SDL.GetError()}");
        }
        sdlInitialized = true;

        window = SDL.CreateWindow("Recubin 2", 1280, 720, flags);
        if (window == IntPtr.Zero) {
            throw new InvalidOperationException($"Window creation failed: {SDL.GetError()}");
        }
    }

    private uint windowResetFlags;
    private uint? lastProfiledGpuFrame;

    public void init(bool vsync = true) {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) {
            throw new PlatformNotSupportedException("The SDL3/bgfx window integration supports Windows and Linux.");
        }
        InitializeSdlWindow(SDL.WindowFlags.Resizable);
        if (!SDL.GetWindowSizeInPixels(window, out int width, out int height) || width <= 0 || height <= 0) {
            throw new InvalidOperationException($"Could not get the window size: {SDL.GetError()}");
        }
        if (width > ushort.MaxValue || height > ushort.MaxValue) {
            throw new InvalidOperationException("The window is too large for a bgfx view.");
        }

        var settings = default(Init);
        Graphics.InitCtor(&settings);
        settings.Type = OperatingSystem.IsWindows() ? RendererType.Direct3D12 : RendererType.OpenGL;
        settings.Fallback = 0;
        ConfigureNativeWindow(ref settings);
        settings.SwapChain.Width = (uint)width;
        settings.SwapChain.Height = (uint)height;
        windowResetFlags = vsync ? (uint)ResetFlags.Vsync : 0;
        settings.Reset = windowResetFlags;
        InitializeGraphics(settings, 0x303080ff);
        InitializeMotionBlur(OperatingSystem.IsWindows() ? "d3d12" : "opengl");
        if (TerrainProfile.Enabled) Graphics.SetDebug((uint)DebugFlags.Profiler, new(ushort.MaxValue), 0);
    }

    private void InitializeGraphics(Init settings, uint clearColor) {
        rendererType = settings.Type;
        if (!Graphics.Init(&settings)) {
            throw new InvalidOperationException($"bgfx {rendererType} initialization failed.");
        }
        bgfxInitialized = true;
        homogeneousDepth = Graphics.GetCaps()->HomogeneousDepth != 0;
        swapChain = settings.SwapChain;
        drawable = true;
        Graphics.SetViewClear(SceneView, (ushort)(ClearFlags.Color | ClearFlags.Depth), clearColor, 1.0f, 0);
        string shaderBackend = rendererType is RendererType.Direct3D11 or RendererType.Direct3D12 ? "d3d12" : "opengl";
        var vertexShader = LoadShader(shaderBackend, "vs_cube.bin");
        var fragmentShader = LoadShader(shaderBackend, "fs_cube.bin");
        program = Graphics.CreateProgram(vertexShader, fragmentShader, true);
        if (!program.Valid) {
            throw new InvalidOperationException($"Could not create the cube shader program for {rendererType}.");
        }
        programInitialized = true;
        colorUniform = Graphics.CreateUniform("u_color", UniformType.Vec4, 1);
        colorUniformInitialized = true;
        Graphics.SetViewMode(SceneView, ViewMode.Sequential);
        InitializeLighting(shaderBackend);
        InitializeTerrain(shaderBackend);
        InitializeGui(shaderBackend);
    }

    internal bool pollEvents(ApplicationInput input, GuiInput? guiInput = null) {
        input.BeginFrame();
        uint windowId = SDL.GetWindowID(window);
        while (SDL.PollEvent(out SDL.Event evt)) {
            if (evt.Type == (uint)SDL.EventType.Quit || evt.Type == (uint)SDL.EventType.WindowCloseRequested) {
                return false;
            }
            bool wasLeftDown = input.IsMouseButtonDown(MouseButton.Left);
            bool wasRightDown = input.IsMouseButtonDown(MouseButton.Right);
            input.Process(evt, windowId);
            bool lostFocus = evt.Type == (uint)SDL.EventType.WindowFocusLost && evt.Window.WindowID == windowId;
            bool isRightDown = input.IsMouseButtonDown(MouseButton.Right);
            if (wasRightDown != isRightDown || lostFocus) SetRelativeMouseMode(isRightDown && !lostFocus);
            if (guiInput != null) {
                if (lostFocus) {
                    guiInput.Cancel();
                } else if (evt.Button.WindowID == windowId && evt.Button.Button == 1 &&
                    (evt.Type == (uint)SDL.EventType.MouseButtonDown || evt.Type == (uint)SDL.EventType.MouseButtonUp) &&
                    wasLeftDown != input.IsMouseButtonDown(MouseButton.Left) &&
                    SDL.GetWindowSize(window, out int logicalWidth, out int logicalHeight) && logicalWidth > 0 && logicalHeight > 0) {
                    guiInput.PointerButton(input.IsMouseButtonDown(MouseButton.Left), input.MousePosition,
                        new Vector2(logicalWidth, logicalHeight));
                } else if (evt.Type == (uint)SDL.EventType.MouseMotion && evt.Motion.WindowID == windowId &&
                    SDL.GetWindowSize(window, out logicalWidth, out logicalHeight) && logicalWidth > 0 && logicalHeight > 0) {
                    guiInput.PointerMove(input.MousePosition, new Vector2(logicalWidth, logicalHeight));
                } else if (evt.Type == (uint)SDL.EventType.MouseWheel && evt.Wheel.WindowID == windowId &&
                    SDL.GetWindowSize(window, out logicalWidth, out logicalHeight) && logicalWidth > 0 && logicalHeight > 0) {
                    Vector2 wheel = new(evt.Wheel.X, evt.Wheel.Y);
                    if (evt.Wheel.Direction == SDL.MouseWheelDirection.Flipped) wheel = -wheel;
                    bool shift = input.IsKeyDown(Key.LeftShift) || input.IsKeyDown(Key.RightShift);
                    if (guiInput.Wheel(wheel, input.MousePosition, new Vector2(logicalWidth, logicalHeight), shift))
                        input.ConsumeMouseWheelDelta(wheel);
                }
                input.PointerOverGui = guiInput.PointerOverGui;
            }
        }
        if (!SDL.GetWindowSizeInPixels(window, out int width, out int height)) {
            throw new InvalidOperationException($"Could not get the window size: {SDL.GetError()}");
        }
        drawable = width > 0 && height > 0;
        if (!drawable) {
            return true;
        }
        if (width > ushort.MaxValue || height > ushort.MaxValue) {
            throw new InvalidOperationException("The window is too large for a bgfx view.");
        }
        if ((uint)width != swapChain.Width || (uint)height != swapChain.Height) {
            swapChain.Width = (uint)width;
            swapChain.Height = (uint)height;
            var updatedSwapChain = swapChain;
            Graphics.Reset(windowResetFlags, &updatedSwapChain);
        }
        return true;
    }

    private void SetRelativeMouseMode(bool enabled) {
        if (relativeMouseMode == enabled || window == IntPtr.Zero) return;
        if (!SDL.SetWindowRelativeMouseMode(window, enabled)) {
            Console.Error.WriteLine($"Could not {(enabled ? "enable" : "disable")} relative mouse mode: {SDL.GetError()}");
            return;
        }
        relativeMouseMode = enabled;
    }

    public void draw() {
        if (!drawable) return;
        using var timing = TerrainProfile.Measure("render_frame");
        ushort width = (ushort)swapChain.Width, height = (ushort)swapChain.Height;
        RecordDrawRate();
        BeginMotionBlur(width,height);
        DrawScene(width,height,preserveAlpha:false);
        DrawMotionBlur(width,height);
        DrawGui(width,height,showFps:true);
        using (TerrainProfile.Measure("bgfx_frame")) Graphics.Frame(0);
        if (TerrainProfile.Enabled) RecordGpuTimings();
    }

    private void RecordGpuTimings() {
        var stats = Graphics.GetStats();
        if (stats == null || stats->GpuTimerFreq <= 0 || stats->GpuTimeEnd <= stats->GpuTimeBegin ||
            lastProfiledGpuFrame == stats->GpuFrameNum) return;

        lastProfiledGpuFrame = stats->GpuFrameNum;
        double milliseconds = 1000.0 / stats->GpuTimerFreq;
        TerrainProfile.Record("gpu_frame", (stats->GpuTimeEnd - stats->GpuTimeBegin) * milliseconds);
        double shadows = 0;
        for (int index = 0; index < stats->NumViews; index++) {
            var view = stats->ViewStats[index];
            if (view.GpuFrameNum != stats->GpuFrameNum || view.GpuTimeEnd <= view.GpuTimeBegin) continue;
            double elapsed = (view.GpuTimeEnd - view.GpuTimeBegin) * milliseconds;
            if (view.View < MaxShadowFaces) shadows += elapsed;
            else if (view.View == SceneView) TerrainProfile.Record("gpu_scene", elapsed);
            else if (view.View == MotionBlurView) TerrainProfile.Record("gpu_motion_blur", elapsed);
        }
        if (shadows > 0) TerrainProfile.Record("gpu_shadows", shadows);
    }

    private void DrawScene(ushort width, ushort height, bool preserveAlpha) {
        if (cacheDirty) {
            cubes.Clear();
            lightNodes.Clear();
            planets.Clear();
            terrains.Clear();
            lighting = null;
            RefreshScene(workspace, collectLighting: true);
            cacheDirty = false;
        }
        Graphics.SetViewRect(SceneView, 0, 0, width, height, 0.0f, 1.0f);
        Camera.UpdateMatrices((float)width / height);
        var view = Camera.View;
        var projection = Camera.Projection;
        AdjustClipDepth(ref projection);
        if (terrains.Count != 0 || terrainViews.Count != 0) PrepareTerrain();
        PrepareLighting();
        Graphics.SetViewTransform(SceneView, &view, &projection);
        Graphics.Touch(SceneView);
        DrawPlanets();
        using (TerrainProfile.Measure("terrain_opaque_submit")) {
            foreach (var draw in opaqueTerrain) DrawTerrain(draw,preserveAlpha,transparent:false);
        }
        foreach (var cube in cubes) {
            if (cube.Transparency == 0) DrawCube(cube,preserveAlpha);
        }

        using var transparentTiming = TerrainProfile.Measure("transparent_sort_submit");
        var transparentCubes = cubes.Where(cube => cube.Transparency > 0 && cube.Transparency < 1)
            .Select(cube => (Cube:(Cube?)cube, Terrain:default(TerrainDraw), Distance:Vector3.DistanceSquared(Camera.WorldPosition,cube.WorldPosition)));
        var transparentTerrain = visibleLiquids.Select(draw => (Cube:(Cube?)null,Terrain:draw,Distance:draw.DistanceSquared));
        foreach (var item in transparentCubes.Concat(transparentTerrain).OrderByDescending(item => item.Distance)) {
            if (item.Cube is { } cube) DrawCube(cube,preserveAlpha);
            else DrawTerrain(item.Terrain,preserveAlpha,transparent:true);
        }
    }

    private void DrawCube(Cube cube, bool preserveAlpha) {
        BindMesh(cube.Shape,CubeTransform(cube));
        BindLighting();
        BindEmission(cube.Material == Material.Neon ? 1f : 0f);
        var color = new Color4(cube.Color.R,cube.Color.G,cube.Color.B,1f-cube.Transparency);
        Graphics.SetUniform(colorUniform,&color,1);
        Graphics.SetState(SceneState(preserveAlpha,cube.Transparency > 0),0);
        Graphics.Submit(SceneView,program,0,255);
    }

    private static ulong SceneState(bool preserveAlpha, bool transparent) {
        ulong state = (ulong)(StateFlags.WriteRgb | StateFlags.DepthTestLess | StateFlags.CullCw | StateFlags.Msaa);
        if (!preserveAlpha) state |= (ulong)StateFlags.WriteA;
        if (!transparent) return state | (ulong)StateFlags.WriteZ;
        ulong src = (ulong)StateFlags.BlendSrcAlpha;
        ulong dst = (ulong)StateFlags.BlendInvSrcAlpha;
        return state | src | (dst << 4) | (src << 8) | (dst << 12);
    }

    private void AdjustClipDepth(ref Matrix4x4 projection) {
        if (!homogeneousDepth) return;
        projection.M33 = 2 * projection.M33 - projection.M34;
        projection.M43 = 2 * projection.M43 - projection.M44;
    }

    private static Matrix4x4 CubeTransform(Cube cube) {
        var world = cube.WorldCFrame;
        return Matrix4x4.CreateScale(cube.Size) * Matrix4x4.CreateFromQuaternion(world.Rotation) *
            Matrix4x4.CreateTranslation(world.Position);
    }

    private void BindMesh(Cube.CubeType shape, Matrix4x4 model) {
        var mesh = GetMesh(shape);
        Graphics.SetTransform(&model, 1);
        Graphics.SetVertexBuffer(0, mesh.Vertex, 0, uint.MaxValue);
        Graphics.SetIndexBuffer(mesh.Index, 0, uint.MaxValue);
    }

    public void Dispose() {
        Instance.TreeChanged -= OnTreeChanged;
        shutdown();
    }

    public void shutdown() {
        try {
            StopTerrainMeshWorker();
            if (bgfxInitialized) {
                ReleaseMotionBlur();
                ReleaseGui();
                ReleaseEditorTarget();
                FreeTerrain();
                ReleaseLighting();
                foreach (var mesh in meshes.Values) {
                    Graphics.DestroyVertexBuffer(mesh.Vertex);
                    Graphics.DestroyIndexBuffer(mesh.Index);
                }
                meshes.Clear();
                if (colorUniformInitialized) {
                    Graphics.DestroyUniform(colorUniform);
                    colorUniformInitialized = false;
                }
                if (programInitialized) {
                    Graphics.DestroyProgram(program);
                    programInitialized = false;
                }
                bgfxInitialized = false;
                Graphics.Shutdown();
                pendingPixels = null;
            }
        } finally {
            try {
                if (window != IntPtr.Zero) {
                    SetRelativeMouseMode(false);
                    SDL.DestroyWindow(window);
                    window = IntPtr.Zero;
                }
            } finally {
                if (sdlInitialized) {
                    sdlInitialized = false;
                    SDL.Quit();
                }
            }
        }
    }
}
