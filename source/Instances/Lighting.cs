namespace Recubin;

public sealed class Lighting : Instance {
    public Color3 AmbientColor { get; set; } = new(1, 1, 1);
    public float AmbientBrightness { get; set; } = 0.25f;
    public bool ShadowsEnabled { get; set; } = true;
    public int ShadowMapResolution { get; set; } = 512;
    public float ShadowDistance { get; set; } = 60f;
    public float ShadowBias { get; set; } = 0.0002f;

    public Lighting() => Name = nameof(Lighting);
}

public sealed class LightSource {
    public Color3 Color { get; set; } = new(1, 1, 1);
    public float Brightness { get; set; } = 1f;
    public bool Enabled { get; set; } = true;
    public bool CastShadows { get; set; } = true;
}
