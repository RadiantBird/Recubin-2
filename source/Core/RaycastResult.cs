using System.Numerics;

namespace Recubin;

public readonly record struct RaycastResult(Instance Instance, Vector3 Position, Vector3 Normal,
    double Distance, bool IsLiquid);
