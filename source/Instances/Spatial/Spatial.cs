using System.Numerics;

namespace Recubin;

internal class Spatial : Instance {
    private CFrame cframe;
    public CFrame CFrame {
        get => cframe;
        set {
            if (cframe.Position == value.Position && cframe.Rotation == value.Rotation) return;
            cframe = value;
            Model.UpdateAncestorCenters(Parent, null);
        }
    }
    public Vector3 Position {
        get => CFrame.Position;
        set {
            var transform = CFrame;
            transform.Position = value;
            CFrame = transform;
        }
    }

    private Spatial? SpatialParent {
        get {
            for (Instance? ancestor = Parent; ancestor != null; ancestor = ancestor.Parent) {
                if (ancestor is Spatial spatial) return spatial;
            }
            return null;
        }
    }

    public CFrame WorldCFrame {
        get {
            var parent = SpatialParent;
            return parent == null ? CFrame : parent.WorldCFrame * CFrame;
        }
        set {
            var parent = SpatialParent;
            CFrame = parent == null ? value : parent.WorldCFrame.ToObjectSpace(value);
        }
    }

    public Vector3 WorldPosition {
        get => WorldCFrame.Position;
        set {
            var transform = WorldCFrame;
            transform.Position = value;
            WorldCFrame = transform;
        }
    }
}
