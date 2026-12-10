using System.Numerics;

namespace Recubin;

public class BaseCube : Spatial {
    public Color3 Color { get; set; } = new(1f, 1f, 1f);
    private Material material = Material.Plastic;
    public Material Material {
        get => material;
        set {
            if (material == value) return;
            _ = PhysicalProperties.For(value);
            material = value;
            Model.UpdateAncestorCenters(Parent, null);
        }
    }
    private float transparency;
    public float Transparency {
        get => transparency;
        set => transparency = Math.Clamp(value, 0f, 1f);
    }
    public bool Anchored = false;
    public bool CanCollide = true;
    public bool CanTouch = true;

    public float Mass => PhysicalProperties.For(Material).Density * Volume;

    private Vector3 size = Vector3.One;
    public Vector3 Size {
        get => size;
        set {
            if (size == value) return;
            size = value;
            Model.UpdateAncestorCenters(Parent, null);
        }
    }

    internal virtual float Volume => MathF.Abs(Size.X * Size.Y * Size.Z);
}
