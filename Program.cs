using Bgfx.Net;
using Graphics = Bgfx.Net.Bgfx;
using SDL3;
using System.Numerics;

// "Unlock the Dreams"
// @RadiantBird presents
// Recubin 2

// demo: classes will be separated by files

namespace Recubin;

internal class Instance {
    internal static event Action<Instance?, Instance?>? TreeChanged;
    private Instance? parent;
    private string name = "Instance";
    private readonly Dictionary<string, Instance> children = new();
    internal int ChildrenVersion { get; private set; }

    public Instance? Parent {
        get => parent;
        set {
            if (parent == value) {
                return;
            }
            for (Instance? ancestor = value; ancestor != null; ancestor = ancestor.parent) {
                if (ancestor == this) {
                    Console.Error.WriteLine("Warning: A parent assignment cannot create a cycle.");
                    return;
                }
            }
            if (value != null && value.children.ContainsKey(name)) {
                Console.Error.WriteLine($"Warning: A child named '{name}' already exists.");
                return;
            }
            Instance? oldParent = parent;
            if (value != null) {
                value.children.Add(name, this);
                value.ChildrenVersion++;
            }
            if (parent != null) {
                parent.children.Remove(name);
                parent.ChildrenVersion++;
            }
            parent = value;
            Model.UpdateAncestorCenters(oldParent, value);
            TreeChanged?.Invoke(oldParent, value);
        }
    }

    public string Name {
        get => name;
        set {
            if (value == name) {
                return;
            }
            if (value == null) {
                Console.Error.WriteLine("Warning: An instance name cannot be null.");
                return;
            }
            if (parent != null) {
                if (parent.children.ContainsKey(value)) {
                    Console.Error.WriteLine($"Warning: A child named '{value}' already exists.");
                    return;
                }
                parent.children.Add(value, this);
                parent.children.Remove(name);
            }
            name = value;
        }
    }

    public IReadOnlyDictionary<string, Instance> Children { get; }

    public Instance() {
        Children = new System.Collections.ObjectModel.ReadOnlyDictionary<string, Instance>(children);
    }

    public virtual void Destroy() {
        InterDestroy();
    }

    internal void InterDestroy() {
        Parent = null;
        foreach (Instance child in children.Values.ToArray()) {
            child.Parent = null;
        }
    }
}

// --- Service ---

// The Instance that inherited from Service class is non removable by game.

internal class Service : Instance {
    public sealed override void Destroy() {
        Console.Error.WriteLine("Warning: Services cannot be destroyed through Destroy().");
    }
}

internal class Application : Service {

}

internal partial class PhysicsEngine : Service, IDisposable {

}

internal unsafe class RenderEngine : Service, IDisposable {
    private readonly Workspace workspace;
    public Camera Camera { get; set; }
    private readonly List<Cube> cubes = new();
    private bool cacheDirty = true;

    public RenderEngine(Workspace workspace, Camera camera) {
        this.workspace = workspace;
        Camera = camera;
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

    private void RefreshCubes(Instance node) {
        if (node is Cube cube) cubes.Add(cube);
        foreach (Instance child in node.Children.Values) RefreshCubes(child);
    }

    private readonly Dictionary<Cube.CubeType, (VertexBufferHandle Vertex, IndexBufferHandle Index)> meshes = new();
    private UniformHandle colorUniform;
    private bool colorUniformInitialized;
    private ProgramHandle program;
    private bool programInitialized;

    private (VertexBufferHandle Vertex, IndexBufferHandle Index) GetMesh(Cube.CubeType type) {
        if (meshes.TryGetValue(type, out var existing)) return existing;
        var mesh = Cube.GenerateMesh(type);
        var indices = Array.ConvertAll(mesh.Indices, index => checked((ushort)index));
        var layout = default(VertexLayout);
        Graphics.VertexLayoutBegin(&layout, RendererType.Direct3D12);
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

    private static ShaderHandle LoadShader(string name) {
        byte[] data = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "shaders", name));
        fixed (byte* bytes = data) {
            return Graphics.CreateShader(Graphics.Copy(bytes, (uint)data.Length));
        }
    }

    private IntPtr window;
    public IntPtr Window => window;
    private bool sdlInitialized;
    private bool bgfxInitialized;
    private bool drawable;
    private SwapChain swapChain;

    public void init() {
        if (!OperatingSystem.IsWindows()) {
            throw new PlatformNotSupportedException("The SDL3/bgfx window integration currently supports Windows only.");
        }
        if (!SDL.Init(SDL.InitFlags.Video)) {
            throw new InvalidOperationException($"SDL initialization failed: {SDL.GetError()}");
        }
        sdlInitialized = true;

        window = SDL.CreateWindow("Recubin 2", 1280, 720, SDL.WindowFlags.Resizable);
        if (window == IntPtr.Zero) {
            throw new InvalidOperationException($"Window creation failed: {SDL.GetError()}");
        }
        uint properties = SDL.GetWindowProperties(window);
        IntPtr hwnd = SDL.GetPointerProperty(properties, "SDL.window.win32.hwnd", IntPtr.Zero);
        if (hwnd == IntPtr.Zero) {
            throw new InvalidOperationException($"Could not get the native window handle: {SDL.GetError()}");
        }
        if (!SDL.GetWindowSizeInPixels(window, out int width, out int height) || width <= 0 || height <= 0) {
            throw new InvalidOperationException($"Could not get the window size: {SDL.GetError()}");
        }
        if (width > ushort.MaxValue || height > ushort.MaxValue) {
            throw new InvalidOperationException("The window is too large for a bgfx view.");
        }

        var settings = default(Init);
        Graphics.InitCtor(&settings);
        settings.Type = RendererType.Direct3D12;
        settings.Fallback = 0;
        settings.SwapChain.Nwh = (void*)hwnd;
        settings.SwapChain.Width = (uint)width;
        settings.SwapChain.Height = (uint)height;
        settings.Reset = (uint)ResetFlags.Vsync;
        if (!Graphics.Init(&settings)) {
            throw new InvalidOperationException("bgfx D3D12 initialization failed.");
        }
        bgfxInitialized = true;
        swapChain = settings.SwapChain;
        drawable = true;
        Graphics.SetViewClear(0, (ushort)(ClearFlags.Color | ClearFlags.Depth), 0x303080ff, 1.0f, 0);
        var vertexShader = LoadShader("vs_cube.bin");
        var fragmentShader = LoadShader("fs_cube.bin");
        program = Graphics.CreateProgram(vertexShader, fragmentShader, true);
        programInitialized = true;
        colorUniform = Graphics.CreateUniform("u_color", UniformType.Vec4, 1);
        colorUniformInitialized = true;
        Graphics.SetViewMode(0, ViewMode.Sequential);
    }

    public bool pollEvents() {
        while (SDL.PollEvent(out SDL.Event evt)) {
            if (evt.Type == (uint)SDL.EventType.Quit || evt.Type == (uint)SDL.EventType.WindowCloseRequested) {
                return false;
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
            Graphics.Reset((uint)ResetFlags.Vsync, &updatedSwapChain);
        }
        return true;
    }

    public void draw() {
        if (cacheDirty) {
            cubes.Clear();
            RefreshCubes(workspace);
            cacheDirty = false;
        }
        if (!drawable) {
            SDL.Delay(16);
            return;
        }
        Graphics.SetViewRect(0, 0, 0, (ushort)swapChain.Width, (ushort)swapChain.Height, 0.0f, 1.0f);
        Camera.UpdateMatrices((float)swapChain.Width / swapChain.Height);
        var view = Camera.View;
        var projection = Camera.Projection;
        Graphics.SetViewTransform(0, &view, &projection);
        Graphics.Touch(0);
        foreach (Cube cube in cubes.Where(cube => cube.Transparency == 0).Concat(cubes.Where(cube => cube.Transparency > 0 && cube.Transparency < 1).OrderByDescending(cube => Vector3.DistanceSquared(Camera.WorldPosition, cube.WorldPosition)))) {
            var mesh = GetMesh(cube.Shape);
            var world = cube.WorldCFrame;
            var model = Matrix4x4.CreateScale(cube.Size) * Matrix4x4.CreateFromQuaternion(world.Rotation) * Matrix4x4.CreateTranslation(world.Position);
            Graphics.SetTransform(&model, 1);
            Graphics.SetVertexBuffer(0, mesh.Vertex, 0, uint.MaxValue);
            Graphics.SetIndexBuffer(mesh.Index, 0, uint.MaxValue);
            var color4 = new Color4(cube.Color.R, cube.Color.G, cube.Color.B, 1.0f - cube.Transparency);
            Graphics.SetUniform(colorUniform, &color4, 1);
            ulong state = (ulong)(StateFlags.WriteRgb | StateFlags.WriteA | StateFlags.DepthTestLess | StateFlags.CullCw | StateFlags.Msaa);
            if (cube.Transparency == 0) {
                state |= (ulong)StateFlags.WriteZ;
            } else {
                ulong src = (ulong)StateFlags.BlendSrcAlpha;
                ulong dst = (ulong)StateFlags.BlendInvSrcAlpha;
                state |= src | (dst << 4) | (src << 8) | (dst << 12);
            }
            Graphics.SetState(state, 0);
            Graphics.Submit(0, program, 0, 255);
        }
        Graphics.Frame(0);
    }

    public void Dispose() {
        Instance.TreeChanged -= OnTreeChanged;
        shutdown();
    }

    public void shutdown() {
        try {
            if (bgfxInitialized) {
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
            }
        } finally {
            try {
                if (window != IntPtr.Zero) {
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

// User will be removed when the user leaves or got kicked.
internal class User : Service {
    private Model? character;
    private Humanoid? humanoid;
    private int humanoidVersion = -1;
    public Model? Character {
        get => character;
        set {
            if (character == value) return;
            character = value;
            humanoid = null;
            humanoidVersion = -1;
            orbitRoot = null;
        }
    }
    public Camera? Camera { get; set; }
    public Vector3 UpVector { get; set; } = Vector3.UnitY;
    private ulong previousTicks;
    private bool jumpKeyDown;
    private Cube? orbitRoot;
    private Camera? orbitCamera;
    private Vector3 orbitOffset;

    public User(Camera camera) {
        Camera = camera;
    }

    internal Cube? Root {
        get {
            return Character != null && Character.Children.TryGetValue("Root", out var root) ? root as Cube : null;
        }
    }

    public void UpdateCharacter(PhysicsEngine physics) {
        if (Character == null) return;
        if (humanoidVersion != Character.ChildrenVersion) {
            humanoid = Character.Children.Values.OfType<Humanoid>().FirstOrDefault();
            humanoidVersion = Character.ChildrenVersion;
        }
        if (Root != null) humanoid?.Update(this, physics);
    }

    public void receiveContol(IntPtr window, PhysicsEngine physics) {
        ulong ticks = SDL.GetTicks();
        float delta = previousTicks == 0 ? 0 : MathF.Min((ticks - previousTicks) / 1000f, 0.1f);
        previousTicks = ticks;
        bool focused = SDL.GetKeyboardFocus() == window;
        ReadOnlySpan<bool> keys = SDL.GetKeyboardState(out _);
        bool jumpDown = focused && keys[(int)SDL.Scancode.Space];
        bool jumpPressed = jumpDown && !jumpKeyDown;
        jumpKeyDown = jumpDown;
        var camera = Camera;
        if (camera == null || camera.Mode == CameraMode.Programmable) {
            orbitRoot = null;
            orbitCamera = null;
            return;
        }
        float yaw = focused ? (keys[(int)SDL.Scancode.Left] ? 1 : 0) - (keys[(int)SDL.Scancode.Right] ? 1 : 0) : 0;
        float pitch = focused ? (keys[(int)SDL.Scancode.Up] ? 1 : 0) - (keys[(int)SDL.Scancode.Down] ? 1 : 0) : 0;

        if (camera.Mode == CameraMode.Character && Character != null && Root != null) {
            var root = Root;
            if (root == null || !float.IsFinite(UpVector.LengthSquared()) || UpVector.LengthSquared() < 1e-10f) return;
            Vector3 up = Vector3.Normalize(UpVector);
            if (orbitRoot != root || orbitCamera != camera) {
                orbitRoot = root;
                orbitCamera = camera;
                orbitOffset = camera.WorldPosition - root.WorldPosition;
                if (orbitOffset.LengthSquared() < 1e-8f) orbitOffset = Vector3.Transform(Vector3.UnitZ, root.WorldCFrame.Rotation) * 10f;
            }
            orbitOffset = Vector3.Transform(orbitOffset, Quaternion.CreateFromAxisAngle(up, yaw * camera.RotationSpeed * delta));
            Vector3 right = Vector3.Cross(up, orbitOffset);
            if (right.LengthSquared() <= 1e-8f) {
                Vector3 reference = MathF.Abs(up.X) < 0.9f ? Vector3.UnitX : Vector3.UnitZ;
                orbitOffset = Vector3.Normalize(Vector3.Cross(up, reference)) * orbitOffset.Length();
                right = Vector3.Cross(up, orbitOffset);
            }
            if (right.LengthSquared() > 1e-8f) {
                right = Vector3.Normalize(right);
                var candidate = Vector3.Transform(orbitOffset, Quaternion.CreateFromAxisAngle(right, pitch * camera.RotationSpeed * delta));
                if (MathF.Abs(Vector3.Dot(Vector3.Normalize(candidate), up)) < 0.995f) orbitOffset = candidate;
            }
            Vector3 position = root.WorldPosition + orbitOffset;
            Matrix4x4.Invert(Matrix4x4.CreateLookAt(position, root.WorldPosition, up), out Matrix4x4 cameraWorld);
            camera.WorldCFrame = new CFrame(position, Quaternion.CreateFromRotationMatrix(cameraWorld));
            if (humanoid != null && humanoid.Parent == Character) humanoid.FaceCamera(root, camera.Direction);
            if (focused && humanoid != null && humanoid.Parent == Character) {
                if (jumpPressed) humanoid.Jump(physics, root, up);
                Vector3 characterUp = Vector3.Transform(Vector3.UnitY, root.WorldCFrame.Rotation);
                Vector3 forward = camera.Direction - characterUp * Vector3.Dot(camera.Direction, characterUp);
                if (forward.LengthSquared() > 1e-8f) {
                    forward = Vector3.Normalize(forward);
                    Vector3 rightDirection = Vector3.Normalize(Vector3.Cross(forward, characterUp));
                    float forwardInput = (keys[(int)SDL.Scancode.W] ? 1 : 0) - (keys[(int)SDL.Scancode.S] ? 1 : 0);
                    float rightInput = (keys[(int)SDL.Scancode.D] ? 1 : 0) - (keys[(int)SDL.Scancode.A] ? 1 : 0);
                    Vector3 characterMovement = forward * forwardInput + rightDirection * rightInput;
                    if (characterMovement != Vector3.Zero) humanoid.Move(physics, root, Vector3.Normalize(characterMovement), characterUp, delta);
                }
            }
            return;
        }
        orbitRoot = null;
        orbitCamera = null;
        if (!focused) return;
        if (yaw != 0 || pitch != 0) camera.Rotate(new Vector3(pitch * camera.RotationSpeed * delta, yaw * camera.RotationSpeed * delta, 0));
        Vector3 movement = new(
            (keys[(int)SDL.Scancode.D] ? 1 : 0) - (keys[(int)SDL.Scancode.A] ? 1 : 0),
            (keys[(int)SDL.Scancode.E] ? 1 : 0) - (keys[(int)SDL.Scancode.Q] ? 1 : 0),
            (keys[(int)SDL.Scancode.S] ? 1 : 0) - (keys[(int)SDL.Scancode.W] ? 1 : 0));
        if (movement != Vector3.Zero) {
            movement = Vector3.Normalize(movement);
            camera.Position += Vector3.Transform(movement, camera.CFrame.Rotation) * (camera.MoveSpeed * delta);
        }
    }
}

// --- Cubes ---

enum Material {
    Plastic,
    Wood,
    Rock,
    Metal,
    Water
}

struct PhysicalProperties {
    float Density = 1.0f;
    float Friction = 1.0f;
    float Elasticity = 1.0f;

    public PhysicalProperties(Material material = Material.Plastic) {
        switch (material) {
            case Material.Plastic:
                Density = 0.060125f; // Lego brick density in studs (481kg/m^3)
                break;
            default:
                // \(^^)/
                break;
        }
    }
}

internal class Spatial : Instance {
    private CFrame cframe;
    public CFrame CFrame {
        get => cframe;
        set {
            if (cframe.Position == value.Position && cframe.Rotation == value.Rotation) return;
            cframe = value;
            Model.UpdateAncestorCenters(Parent, null);
        }
    }
    public Vector3 Position {
        get => CFrame.Position;
        set {
            var transform = CFrame;
            transform.Position = value;
            CFrame = transform;
        }
    }

    private Spatial? SpatialParent {
        get {
            for (Instance? ancestor = Parent; ancestor != null; ancestor = ancestor.Parent) {
                if (ancestor is Spatial spatial) return spatial;
            }
            return null;
        }
    }

    public CFrame WorldCFrame {
        get {
            var parent = SpatialParent;
            return parent == null ? CFrame : parent.WorldCFrame * CFrame;
        }
        set {
            var parent = SpatialParent;
            CFrame = parent == null ? value : parent.WorldCFrame.ToObjectSpace(value);
        }
    }

    public Vector3 WorldPosition {
        get => WorldCFrame.Position;
        set {
            var transform = WorldCFrame;
            transform.Position = value;
            WorldCFrame = transform;
        }
    }
}

internal class BaseCube : Spatial {
    public Color3 Color { get; set; } = new(1f, 1f, 1f);
    private float transparency;
    public float Transparency {
        get => transparency;
        set => transparency = Math.Clamp(value, 0f, 1f);
    }
    public bool Anchored = false;
    public bool CanCollide = true;
    public bool CanTouch = true;

    public float Mass { get; private set; } = 1.0f;

    public Vector3 Size = Vector3.One;
}

internal partial class Cube : BaseCube {
    public enum CubeType {
        Block,
        Ball,
        Cylinder,
        Wedge,
        CornerWedge
    }
    public CubeType Shape = CubeType.Block;
    
}

internal class MeshCube : BaseCube {
    
}

// --- Other ---

public struct LocalRotationOption {
    public bool X;
    public bool Y;
    public bool Z;
}

internal enum CameraMode { Character, Free, Programmable }

internal class Camera : Spatial {
    public CameraMode Mode { get; set; } = CameraMode.Free;
    public float MoveSpeed { get; set; } = 3f;
    public float RotationSpeed { get; set; } = 1.5f;
    public LocalRotationOption LocalRotationOption = new() { X = true, Y = true, Z = true };

    public void Rotate(Vector3 angles) {
        Quaternion rotation = CFrame.Rotation;
        if (angles.Y != 0) {
            Quaternion step = Quaternion.CreateFromAxisAngle(Vector3.UnitY, angles.Y);
            rotation = LocalRotationOption.Y ? rotation * step : step * rotation;
        }
        if (angles.X != 0) {
            Quaternion step = Quaternion.CreateFromAxisAngle(Vector3.UnitX, angles.X);
            rotation = LocalRotationOption.X ? rotation * step : step * rotation;
        }
        if (angles.Z != 0) {
            Quaternion step = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, angles.Z);
            rotation = LocalRotationOption.Z ? rotation * step : step * rotation;
        }
        var transform = CFrame;
        transform.Rotation = rotation;
        CFrame = transform;
    }
    public Vector3 Direction => Vector3.Transform(-Vector3.UnitZ, WorldCFrame.Rotation);
    public Matrix4x4 View { get; private set; }
    public Matrix4x4 Projection { get; private set; }

    public Camera() {
        Position = new Vector3(2.5f, 2, 4);
        var view = Matrix4x4.CreateLookAt(Position, Vector3.Zero, Vector3.UnitY);
        Matrix4x4.Invert(view, out Matrix4x4 world);
        var transform = CFrame;
        transform.Rotation = Quaternion.CreateFromRotationMatrix(world);
        CFrame = transform;
    }

    public void UpdateMatrices(float aspectRatio) {
        var transform = WorldCFrame;
        var world = Matrix4x4.CreateFromQuaternion(transform.Rotation) * Matrix4x4.CreateTranslation(transform.Position);
        Matrix4x4.Invert(world, out Matrix4x4 view);
        View = view;
        Projection = Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3, aspectRatio, 0.1f, 100f);
    }
}

internal class Workspace : Instance {
    public Vector3 Gravity = new(0, -196.2f, 0);
}

internal class Illusion : Spatial {

}

internal class Folder : Instance {

}

// --- Main ---

internal static class Program {
    public static int Main(string[] args) {
        try {
            var workspace = new Workspace();
            var floor = new Cube {
                Name = "Floor", Position = new Vector3(0, -1, 0), Size = new Vector3(40, 2, 30),
                Color = new Color3(0.45f, 0.5f, 0.45f), Anchored = true, Parent = workspace
            };
            var block = new Cube {
                Name = "Block", Position = new Vector3(-8, 10, 0), Size = new Vector3(3, 3, 3),
                Color = new Color3(0.9f, 0.25f, 0.2f), Parent = workspace
            };
            var ball = new Cube {
                Name = "Ball", Shape = Cube.CubeType.Ball, Position = new Vector3(-4, 14, 0), Size = new Vector3(3, 3, 3),
                Color = new Color3(0.2f, 0.5f, 0.95f), Parent = workspace
            };
            var cylinder = new Cube {
                Name = "Cylinder", Shape = Cube.CubeType.Cylinder, Position = new Vector3(0, 18, 0), Size = new Vector3(3, 4, 3),
                Color = new Color3(0.95f, 0.75f, 0.2f), Parent = workspace
            };
            var wedge = new Cube {
                Name = "Wedge", Shape = Cube.CubeType.Wedge, Position = new Vector3(4, 12, 0), Size = new Vector3(3, 3, 3),
                Color = new Color3(0.8f, 0.35f, 0.85f), Parent = workspace
            };
            var corner = new Cube {
                Name = "CornerWedge", Shape = Cube.CubeType.CornerWedge, Position = new Vector3(8, 16, 0), Size = new Vector3(3, 3, 3),
                Color = new Color3(0.25f, 0.85f, 0.55f), Parent = workspace
            };
            var camera = new Camera();
            camera.Position = new Vector3(18, 17, 32);
            var initialView = Matrix4x4.CreateLookAt(camera.Position, new Vector3(0, 6, 0), Vector3.UnitY);
            Matrix4x4.Invert(initialView, out Matrix4x4 cameraWorld);
            var cameraTransform = camera.CFrame;
            cameraTransform.Rotation = Quaternion.CreateFromRotationMatrix(cameraWorld);
            camera.CFrame = cameraTransform;
            camera.LocalRotationOption.Y = false;
            var character = new Model { Name = "Character", Parent = workspace };
            var root = new Cube {
                Name = "Root", Position = new Vector3(0, 4, 8), Size = new Vector3(2, 4, 2),
                Color = new Color3(0.95f, 0.55f, 0.15f), Parent = character
            };
            character.PrimaryCube = root;
            var humanoid = new Humanoid { Name = "Humanoid", Parent = character };
            camera.Mode = CameraMode.Character;
            var user = new User(camera) { Character = character };
            using var physics = new PhysicsEngine(workspace);
            using var renderer = new RenderEngine(workspace, camera);
            renderer.init();

            ulong previousPhysicsTicks = SDL.GetTicks();
            while (renderer.pollEvents()) {
                ulong physicsTicks = SDL.GetTicks();
                user.UpdateCharacter(physics);
                physics.Update(MathF.Min((physicsTicks - previousPhysicsTicks) / 1000f, 0.1f));
                previousPhysicsTicks = physicsTicks;
                user.receiveContol(renderer.Window, physics);
                if (user.Camera != null) renderer.Camera = user.Camera;
                renderer.draw();
            }

            return 0;
        }
        catch (Exception ex) {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }
}
