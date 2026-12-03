namespace Recubin;

internal class Instance {
    internal static event Action<Instance?, Instance?>? TreeChanged;
    private Instance? parent;
    private string name = "Instance";
    private readonly Dictionary<string, Instance> children = new();
    internal int ChildrenVersion { get; private set; }

    public Instance? Parent {
        get => parent;
        set {
            if (parent == value) {
                return;
            }
            for (Instance? ancestor = value; ancestor != null; ancestor = ancestor.parent) {
                if (ancestor == this) {
                    Console.Error.WriteLine("Warning: A parent assignment cannot create a cycle.");
                    return;
                }
            }
            if (value != null && value.children.ContainsKey(name)) {
                Console.Error.WriteLine($"Warning: A child named '{name}' already exists.");
                return;
            }
            Instance? oldParent = parent;
            if (value != null) {
                value.children.Add(name, this);
                value.ChildrenVersion++;
            }
            if (parent != null) {
                parent.children.Remove(name);
                parent.ChildrenVersion++;
            }
            parent = value;
            Model.UpdateAncestorCenters(oldParent, value);
            TreeChanged?.Invoke(oldParent, value);
        }
    }

    public string Name {
        get => name;
        set {
            if (value == name) {
                return;
            }
            if (value == null) {
                Console.Error.WriteLine("Warning: An instance name cannot be null.");
                return;
            }
            if (parent != null) {
                if (parent.children.ContainsKey(value)) {
                    Console.Error.WriteLine($"Warning: A child named '{value}' already exists.");
                    return;
                }
                parent.children.Add(value, this);
                parent.children.Remove(name);
            }
            name = value;
        }
    }

    public IReadOnlyDictionary<string, Instance> Children { get; }

    public Instance() {
        Children = new System.Collections.ObjectModel.ReadOnlyDictionary<string, Instance>(children);
    }

    public virtual void Destroy() {
        InterDestroy();
    }

    internal void InterDestroy() {
        Parent = null;
        foreach (Instance child in children.Values.ToArray()) {
            child.Parent = null;
        }
    }
}
