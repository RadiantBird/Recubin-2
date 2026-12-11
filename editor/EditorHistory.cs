using System.Numerics;

namespace Recubin.Editor;

internal sealed class EditorHistory {
    private readonly Stack<Entry> undo = new();
    private readonly Stack<Entry> redo = new();

    private sealed record Entry(string Name, Action Undo, Action Redo);

    internal bool CanUndo => undo.Count != 0;
    internal bool CanRedo => redo.Count != 0;

    internal void Record(string name, Action undoAction, Action redoAction) {
        undo.Push(new Entry(name, undoAction, redoAction));
        redo.Clear();
    }

    internal string? Undo() {
        if (!undo.TryPop(out var entry)) return null;
        entry.Undo();
        redo.Push(entry);
        return entry.Name;
    }

    internal string? Redo() {
        if (!redo.TryPop(out var entry)) return null;
        entry.Redo();
        undo.Push(entry);
        return entry.Name;
    }

    internal void Clear() {
        undo.Clear();
        redo.Clear();
    }
}

internal sealed record SpatialTransformState(Spatial Target, CFrame WorldCFrame, Vector3? Size);

internal sealed class SpatialTransformSnapshot {
    internal SpatialTransformState[] States { get; }
    internal IEnumerable<Spatial> Targets => States.Select(state => state.Target);

    private SpatialTransformSnapshot(SpatialTransformState[] states) => States = states;

    internal static SpatialTransformSnapshot Capture(IEnumerable<Spatial> targets) => new(targets
        .Distinct()
        .Select(target => new SpatialTransformState(target, target.WorldCFrame, target is BaseCube cube ? cube.Size : null))
        .ToArray());

    internal void Apply() {
        foreach (var state in States) {
            if (state.Size is { } size && state.Target is BaseCube cube) cube.Size = size;
        }
        foreach (var state in States) state.Target.WorldCFrame = state.WorldCFrame;
    }

    internal bool Matches(SpatialTransformSnapshot other) => States.Length == other.States.Length &&
        States.Zip(other.States).All(pair => ReferenceEquals(pair.First.Target, pair.Second.Target) &&
            pair.First.WorldCFrame.Position == pair.Second.WorldCFrame.Position &&
            pair.First.WorldCFrame.Rotation == pair.Second.WorldCFrame.Rotation && pair.First.Size == pair.Second.Size);
}
