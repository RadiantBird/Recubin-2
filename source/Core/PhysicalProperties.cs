using BepuPhysics.Constraints;

namespace Recubin;

internal readonly record struct PhysicalProperties(
    float Density, float Friction, SpringSettings SpringSettings, float MaximumRecoveryVelocity) {
    internal static PhysicalProperties For(Material material) => material switch {
        Material.Plastic or Material.Neon => new(0.13125f, 0.45f, DefaultSpringSettings, 2f),
        Material.PlasticBrick => new(0.060125f, 0.45f, DefaultSpringSettings, 2f),
        Material.Wood => new(0.0625f, 0.55f, DefaultSpringSettings, 2f),
        Material.Rock => new(0.3375f, 0.75f, DefaultSpringSettings, 2f),
        Material.Metal => new(0.98125f, 0.40f, DefaultSpringSettings, 2f),
        Material.Rubber => new(0.13125f, 1.25f, DefaultSpringSettings, 2f),
        _ => throw new ArgumentOutOfRangeException(nameof(material))
    };

    internal static PhysicalProperties For(TerrainMaterial material) => material switch {
        TerrainMaterial.None or TerrainMaterial.Rock or TerrainMaterial.Neon => For(Material.Rock),
        TerrainMaterial.Soil => new(0.20f, 0.70f, DefaultSpringSettings, 2f),
        TerrainMaterial.Concrete => new(0.30f, 0.65f, DefaultSpringSettings, 2f),
        _ => throw new ArgumentOutOfRangeException(nameof(material))
    };

    internal static PhysicalProperties ForTerrainSurface(TerrainMaterial material) =>
        material == TerrainMaterial.None ? For(Material.Rock) : For(material);

    internal static TerrainMaterial CollisionMaterial(TerrainMaterial material) => material switch {
        TerrainMaterial.Soil or TerrainMaterial.Concrete => material,
        _ => TerrainMaterial.Rock
    };

    internal static SpringSettings DefaultSpringSettings => new(30, 1);
}
