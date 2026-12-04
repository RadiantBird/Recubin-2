using SDL3;
using System.Numerics;

namespace Recubin;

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

    public User(Camera? camera) {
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
