using System.Numerics;

namespace Recubin;

/// <summary>Physics controls for a character driven by game code. Attach to its dynamic root Cube.</summary>
public sealed class CharacterMotor : Instance {
    public Vector3 Up { get; set; } = Vector3.UnitY;
    public Vector3 DesiredVelocity { get; set; }
    public bool Grounded { get; internal set; }
    public int JumpCount { get; internal set; }
    internal Vector3? JumpVelocity { get; private set; }
    internal int GroundCheckCountdown { get; set; }

    public void RequestJump(Vector3 launchVelocity) => JumpVelocity = launchVelocity;

    internal Vector3? TakeJump() {
        var request = JumpVelocity;
        JumpVelocity = null;
        return request;
    }
}
