namespace Recubin;

public sealed class RaycastParams {
    public IReadOnlyList<Instance>? Include { get; set; }
    public IReadOnlyList<Instance>? Exclude { get; set; }
    public bool IgnoreLiquids { get; set; }
    public bool IgnoreNonCollidable { get; set; }
}
