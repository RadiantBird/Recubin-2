using System.Numerics;

namespace Recubin;

public class Model : Spatial {
    private Cube? primaryCube;
    private static bool updatingCenters;

    public Cube? PrimaryCube {
        get => primaryCube;
        set {
            if (value != null && !IsDescendant(value)) {
                Console.Error.WriteLine("Warning: PrimaryCube must be a descendant of the model.");
                return;
            }
            primaryCube = value;
            UpdateAncestorCenters(this, null);
        }
    }

    private bool IsDescendant(Instance instance) {
        for (Instance? ancestor = instance.Parent; ancestor != null; ancestor = ancestor.Parent) {
            if (ancestor == this) return true;
        }
        return false;
    }

    internal static bool TrySetPrimaryCubeWorldCFrame(BaseCube cube, CFrame worldCFrame) {
        for (Instance? parent = cube.Parent; parent != null; parent = parent.Parent) {
            if (parent is not Model model || model.primaryCube != cube) continue;
            CFrame local = model.WorldCFrame.ToObjectSpace(cube.WorldCFrame);
            model.WorldCFrame = worldCFrame * local.Inverse();
            return true;
        }
        return false;
    }

    internal void Recenter() {
        if (primaryCube != null && !IsDescendant(primaryCube)) primaryCube = null;
        Vector3 weightedPosition = Vector3.Zero;
        float totalMass = 0;
        void Accumulate(Instance node) {
            if (node is BaseCube cube) {
                weightedPosition += cube.WorldPosition * cube.Mass;
                totalMass += cube.Mass;
            }
            foreach (var child in node.Children.Values) Accumulate(child);
        }
        if (primaryCube == null) {
            foreach (var child in Children.Values) Accumulate(child);
            if (totalMass == 0) return;
        }
        Vector3 center = primaryCube != null ? primaryCube.WorldPosition : weightedPosition / totalMass;
        if (center == WorldPosition) return;

        var transforms = new List<(Spatial Node, CFrame World)>();
        void Collect(Instance node) {
            if (node is Spatial spatial) {
                transforms.Add((spatial, spatial.WorldCFrame));
                return;
            }
            foreach (var child in node.Children.Values) Collect(child);
        }
        foreach (var child in Children.Values) Collect(child);
        WorldPosition = center;
        foreach (var (node, world) in transforms) node.WorldCFrame = world;
    }

    internal static void UpdateAncestorCenters(Instance? first, Instance? second) {
        if (updatingCenters) return;
        updatingCenters = true;
        try {
            var models = new HashSet<Model>();
            for (Instance? node = first; node != null; node = node.Parent) if (node is Model model) models.Add(model);
            for (Instance? node = second; node != null; node = node.Parent) if (node is Model model) models.Add(model);
            int Depth(Model model) {
                int depth = 0;
                for (Instance? node = model.Parent; node != null; node = node.Parent) depth++;
                return depth;
            }
            foreach (var model in models.OrderByDescending(Depth)) model.Recenter();
        } finally {
            updatingCenters = false;
        }
    }
}
