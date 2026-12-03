using System.Numerics;

namespace Recubin;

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
