namespace Recubin;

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
