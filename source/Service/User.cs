using SDL3;
using System.Numerics;

namespace Recubin;

// User will be removed when the user leaves or got kicked.
internal class User : Service {
    private const float MouseRadiansPerPixel = 0.0035f;
    private const float MinimumOrbitDistance = 3f;
    private const float MaximumOrbitDistance = 80f;
    private const float HideCharacterDistance = 6f;
    private readonly Dictionary<BaseCube, float> visibleCharacterTransparency = new();
    private Model? character;
    private Humanoid? humanoid;
    private int humanoidVersion = -1;
    public Model? Character {
        get => character;
        set {
            if (character == value) return;
            SetCharacterHidden(false);
            character = value;
            humanoid = null;
            humanoidVersion = -1;
            orbitRoot = null;
        }
    }
    public Camera? Camera { get; set; }
    public Vector3 UpVector { get; set; } = Vector3.UnitY;
    public Vector3? GravityCenter { get; set; }
    private bool jumpKeyDown;
    private Cube? orbitRoot;
    private Camera? orbitCamera;
    private Vector3 orbitOffset;
    private Vector3 orbitUp;

    public User(Camera? camera) {
        Camera = camera;
    }

    internal Cube? Root {
        get {
            return Character != null && Character.Children.TryGetValue("Root", out var root) ? root as Cube : null;
        }
    }

    internal Vector3 GetUpVector(Cube root) {
        if (GravityCenter is { } center) {
            Vector3 radialUp = root.WorldPosition - center;
            float lengthSquared = radialUp.LengthSquared();
            if (float.IsFinite(lengthSquared) && lengthSquared >= 1e-10f) return radialUp;
        }
        return UpVector;
    }

    public void UpdateCharacter(PhysicsEngine physics) {
        if (Character == null) return;
        if (humanoidVersion != Character.ChildrenVersion) {
            humanoid = Character.Children.Values.OfType<Humanoid>().FirstOrDefault();
            humanoidVersion = Character.ChildrenVersion;
        }
        if (Root != null) humanoid?.Update(this, physics);
    }

    public void receiveContol(IntPtr window, Workspace workspace, PhysicsEngine physics, ApplicationInput input, float delta) {
        Vector2 mouseDelta = input.TakeRightDragDelta();
        float wheelDelta = input.TakeMouseWheelDelta().Y;
        bool focused = SDL.GetKeyboardFocus() == window;
        ReadOnlySpan<bool> keys = SDL.GetKeyboardState(out _);
        bool jumpDown = focused && keys[(int)SDL.Scancode.Space];
        bool jumpPressed = jumpDown && !jumpKeyDown;
        jumpKeyDown = jumpDown;
        Vector3 movement = focused ? new(
            (keys[(int)SDL.Scancode.D] ? 1 : 0) - (keys[(int)SDL.Scancode.A] ? 1 : 0),
            (keys[(int)SDL.Scancode.E] ? 1 : 0) - (keys[(int)SDL.Scancode.Q] ? 1 : 0),
            (keys[(int)SDL.Scancode.S] ? 1 : 0) - (keys[(int)SDL.Scancode.W] ? 1 : 0)) : Vector3.Zero;
        Vector2 look = focused ? new(
            (keys[(int)SDL.Scancode.Left] ? 1 : 0) - (keys[(int)SDL.Scancode.Right] ? 1 : 0),
            (keys[(int)SDL.Scancode.Up] ? 1 : 0) - (keys[(int)SDL.Scancode.Down] ? 1 : 0)) : Vector2.Zero;
        if (!focused) {
            mouseDelta = Vector2.Zero;
            wheelDelta = 0;
        }

        if (UpdateCamera(movement, look, mouseDelta, wheelDelta, delta, workspace) is not { } orbit || Camera is not { } camera ||
            humanoid == null || humanoid.Parent != Character) return;

        var (root, up) = orbit;
        humanoid.FaceCamera(root, camera.Direction);
        if (jumpPressed) humanoid.Jump(physics, root, up);
        Vector3 characterUp = Vector3.Transform(Vector3.UnitY, root.WorldCFrame.Rotation);
        if (movement.X == 0 && movement.Z == 0 && !jumpPressed) {
            physics.BrakeCharacterOnGround(root, characterUp);
        }
        Vector3 forward = camera.Direction - characterUp * Vector3.Dot(camera.Direction, characterUp);
        if (forward.LengthSquared() > 1e-8f) {
            forward = Vector3.Normalize(forward);
            Vector3 rightDirection = Vector3.Cross(forward, characterUp);
            Vector3 characterMovement = forward * -movement.Z + rightDirection * movement.X;
            if (characterMovement != Vector3.Zero) {
                humanoid.Move(physics, root, Vector3.Normalize(characterMovement), characterUp, delta);
            }
        }
    }

    internal void ResetCameraOrbit() {
        SetCharacterHidden(false);
        orbitRoot = null;
        orbitCamera = null;
    }

    private void SetCharacterHidden(bool hidden) {
        if (!hidden) {
            foreach (var (cube, transparency) in visibleCharacterTransparency) cube.Transparency = transparency;
            visibleCharacterTransparency.Clear();
            return;
        }
        if (Character == null) return;

        void Hide(Instance instance) {
            if (instance is BaseCube cube) {
                if (!visibleCharacterTransparency.ContainsKey(cube)) visibleCharacterTransparency.Add(cube, cube.Transparency);
                if (cube.Transparency < 1f) cube.Transparency = 1f;
            }
            foreach (var child in instance.Children.Values) Hide(child);
        }
        Hide(Character);
    }

    internal (Cube Root, Vector3 Up)? UpdateCamera(Vector3 movement, Vector2 look,
        Vector2 mouseDelta, float wheelDelta, float delta, Workspace? workspace = null) {
        var camera = Camera;
        if (camera == null || camera.Mode == CameraMode.Programmable) {
            ResetCameraOrbit();
            return null;
        }

        float yaw = look.X * camera.RotationSpeed * delta - mouseDelta.X * MouseRadiansPerPixel;
        float pitch = look.Y * camera.RotationSpeed * delta - mouseDelta.Y * MouseRadiansPerPixel;
        if (camera.Mode == CameraMode.Character && Root is { } root) {
            Vector3 up = GetUpVector(root);
            float upLengthSquared = up.LengthSquared();
            if (!float.IsFinite(upLengthSquared) || upLengthSquared < 1e-10f) return null;
            up = Vector3.Normalize(up);
            if (orbitRoot != root || orbitCamera != camera) {
                orbitRoot = root;
                orbitCamera = camera;
                orbitOffset = camera.WorldPosition - root.WorldPosition;
                if (orbitOffset.LengthSquared() < 1e-8f) orbitOffset = Vector3.Transform(Vector3.UnitZ, root.WorldCFrame.Rotation) * 10f;
            }
            else if (GravityCenter.HasValue) {
                // Carry the orbit along the surface so walking preserves the camera's pitch.
                float alignment = Vector3.Dot(orbitUp, up);
                Quaternion transport;
                if (alignment < -0.999999f) {
                    Vector3 rightAxis = Vector3.Transform(Vector3.UnitX, camera.WorldCFrame.Rotation);
                    transport = Quaternion.CreateFromAxisAngle(rightAxis, MathF.PI);
                }
                else {
                    transport = Quaternion.Normalize(new Quaternion(Vector3.Cross(orbitUp, up), 1f + alignment));
                }
                orbitOffset = Vector3.Transform(orbitOffset, transport);
            }
            orbitUp = up;
            if (wheelDelta != 0) {
                float distance = orbitOffset.Length();
                if (float.IsFinite(distance) && distance > 1e-5f) {
                    float zoomedDistance = Math.Clamp(distance * MathF.Pow(0.9f, wheelDelta),
                        MinimumOrbitDistance, MaximumOrbitDistance);
                    orbitOffset *= zoomedDistance / distance;
                }
            }
            orbitOffset = Vector3.Transform(orbitOffset, Quaternion.CreateFromAxisAngle(up, yaw));
            Vector3 right = Vector3.Cross(up, orbitOffset);
            if (right.LengthSquared() <= 1e-8f) {
                Vector3 reference = MathF.Abs(up.X) < 0.9f ? Vector3.UnitX : Vector3.UnitZ;
                orbitOffset = Vector3.Normalize(Vector3.Cross(up, reference)) * orbitOffset.Length();
                right = Vector3.Cross(up, orbitOffset);
            }
            if (right.LengthSquared() > 1e-8f) {
                right = Vector3.Normalize(right);
                var candidate = Vector3.Transform(orbitOffset, Quaternion.CreateFromAxisAngle(right, pitch));
                if (MathF.Abs(Vector3.Dot(Vector3.Normalize(candidate), up)) < 0.995f) orbitOffset = candidate;
            }
            Vector3 target = root.WorldPosition;
            Vector3 direction = Vector3.Normalize(orbitOffset);
            float distanceFromTarget = orbitOffset.Length();
            if (workspace?.Raycast(target, orbitOffset, new RaycastParams {
                Exclude = [Character!], IgnoreLiquids = true, IgnoreNonCollidable = true
            }) is { } obstruction) {
                distanceFromTarget = MathF.Max(0, (float)obstruction.Distance - 0.25f);
            }
            SetCharacterHidden(distanceFromTarget < HideCharacterDistance);
            Vector3 position = target + direction * distanceFromTarget;
            Matrix4x4.Invert(Matrix4x4.CreateLookAt(Vector3.Zero, -direction, up), out Matrix4x4 cameraWorld);
            camera.WorldCFrame = new CFrame(position, Quaternion.CreateFromRotationMatrix(cameraWorld));
            return (root, up);
        }

        ResetCameraOrbit();
        if (GravityCenter is { } gravityCenter) {
            Vector3 position = camera.WorldPosition;
            Vector3 radial = position - gravityCenter;
            Vector3 up = radial.LengthSquared() >= 1e-10f ? Vector3.Normalize(radial) : UpVector;
            if (!float.IsFinite(up.LengthSquared()) || up.LengthSquared() < 1e-10f) up = Vector3.UnitY;
            else up = Vector3.Normalize(up);
            Vector3 forward = camera.Direction;
            Vector3 horizontal = forward - up * Vector3.Dot(forward, up);
            if (horizontal.LengthSquared() < 1e-8f) {
                Vector3 cameraRight = Vector3.Transform(Vector3.UnitX, camera.WorldCFrame.Rotation);
                horizontal = Vector3.Cross(up, cameraRight);
                if (horizontal.LengthSquared() < 1e-8f) {
                    Vector3 reference = MathF.Abs(up.X) < 0.9f ? Vector3.UnitX : Vector3.UnitZ;
                    horizontal = Vector3.Cross(up, reference);
                }
            }
            horizontal = Vector3.Normalize(horizontal);
            horizontal = Vector3.Transform(horizontal, Quaternion.CreateFromAxisAngle(up, yaw));
            float elevation = MathF.Asin(Math.Clamp(Vector3.Dot(forward, up), -1f, 1f));
            elevation = Math.Clamp(elevation + pitch, -MathF.PI * 0.495f, MathF.PI * 0.495f);
            forward = horizontal * MathF.Cos(elevation) + up * MathF.Sin(elevation);
            Vector3 right = Vector3.Normalize(Vector3.Cross(forward, up));
            if (movement != Vector3.Zero) {
                movement = Vector3.Normalize(movement);
                position += (right * movement.X + up * movement.Y - forward * movement.Z) * (camera.MoveSpeed * delta);
            }
            position += forward * (camera.MoveSpeed * wheelDelta);
            radial = position - gravityCenter;
            if (radial.LengthSquared() >= 1e-10f) {
                Vector3 nextUp = Vector3.Normalize(radial);
                float alignment = Vector3.Dot(up, nextUp);
                Quaternion transport = alignment < -0.999999f
                    ? Quaternion.CreateFromAxisAngle(right, MathF.PI)
                    : Quaternion.Normalize(new Quaternion(Vector3.Cross(up, nextUp), 1f + alignment));
                forward = Vector3.Transform(forward, transport);
                up = nextUp;
            }
            Matrix4x4.Invert(Matrix4x4.CreateLookAt(Vector3.Zero, forward, up), out Matrix4x4 cameraWorld);
            camera.WorldCFrame = new CFrame(position, Quaternion.CreateFromRotationMatrix(cameraWorld));
            return null;
        }
        if (yaw != 0 || pitch != 0) camera.Rotate(new Vector3(pitch, yaw, 0));
        if (movement != Vector3.Zero) {
            movement = Vector3.Normalize(movement);
            camera.Position += Vector3.Transform(movement, camera.CFrame.Rotation) * (camera.MoveSpeed * delta);
        }
        if (wheelDelta != 0) camera.Position += camera.Direction * (camera.MoveSpeed * wheelDelta);
        return null;
    }
}
