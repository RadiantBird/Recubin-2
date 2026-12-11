using System.Numerics;

namespace Recubin;

internal class Humanoid : Instance {
    internal void FaceCamera(Cube root, Vector3 cameraDirection) {
        if (root.Anchored) return;
        var transform = root.WorldCFrame;
        Vector3 up = Vector3.Transform(Vector3.UnitY, transform.Rotation);
        Vector3 target = cameraDirection - up * Vector3.Dot(cameraDirection, up);
        if (target.LengthSquared() < 1e-8f) return;
        target = Vector3.Normalize(target);
        Vector3 forward = Vector3.Transform(-Vector3.UnitZ, transform.Rotation);
        float sin = Vector3.Dot(up, Vector3.Cross(forward, target));
        float cos = Math.Clamp(Vector3.Dot(forward, target), -1f, 1f);
        float angle = MathF.Atan2(sin, cos);
        if (MathF.Abs(angle) < 1e-5f) return;
        transform.Rotation = Quaternion.CreateFromAxisAngle(up, angle) * transform.Rotation;
        SetCharacterRootCFrame(root, transform);
    }

    internal void Jump(PhysicsEngine physics, Cube root, Vector3 up) {
        physics.JumpCharacter(root, up);
    }

    internal void Move(PhysicsEngine physics, Cube root, Vector3 direction, Vector3 up, float deltaTime) {
        physics.MoveCharacter(root, direction, up, deltaTime);
    }

    internal void Update(User user, PhysicsEngine physics) {
        if (Parent is not Model model ||
            model != user.Character ||
            user.Root is not Cube root ||
            root.Anchored
        ) { return; }
        Vector3 up = user.GetUpVector(root);
        float lengthSquared = up.LengthSquared();
        if (!float.IsFinite(lengthSquared) || lengthSquared < 1e-10f) return;
        Vector3 targetUp = Vector3.Normalize(up);
        var transform = root.WorldCFrame;
        Vector3 currentUp = Vector3.Transform(Vector3.UnitY, transform.Rotation);
        float dot = Math.Clamp(Vector3.Dot(currentUp, targetUp), -1f, 1f);
        if (dot < 0.999999f) {
            Quaternion correction;
            if (dot < -0.999999f) {
                Vector3 axis = Vector3.Transform(Vector3.UnitX, transform.Rotation);
                correction = Quaternion.CreateFromAxisAngle(axis, MathF.PI);
            } else {
                correction = Quaternion.Normalize(new Quaternion(Vector3.Cross(currentUp, targetUp), 1f + dot));
            }
            transform.Rotation = correction * transform.Rotation;
            SetCharacterRootCFrame(root, transform);
        }
        physics.ConstrainAngularVelocity(root, targetUp);
    }

    private static void SetCharacterRootCFrame(Cube root, CFrame transform) {
        if (!Model.TrySetPrimaryCubeWorldCFrame(root, transform)) root.WorldCFrame = transform;
    }
}
