using System.Numerics;
using YamlDotNet.RepresentationModel;
using static Recubin.SceneYaml;

namespace Recubin;

internal static class PropertyRegistry {
    internal abstract record Property(Func<Instance, YamlNode> Write);
    internal sealed record ValueProperty(Action<Instance, YamlNode> Apply, Func<Instance, YamlNode> ReadValue) : Property(ReadValue);
    internal sealed record ResourcePathProperty()
        : Property(owner => new YamlScalarNode(((Resource)owner).FilePath) { Style = YamlDotNet.Core.ScalarStyle.DoubleQuoted });
    internal sealed record TransformProperty(Func<CFrame, YamlNode, CFrame> Read, Func<Instance, YamlNode> ReadValue) : Property(ReadValue);
    internal sealed record ReferenceProperty(Action<Instance, Instance?, string, YamlNode> Apply, Func<Instance, Instance?> Target)
        : Property(_ => throw new InvalidOperationException("References require a scene root."));

    private static readonly Dictionary<(Type, string), Property> properties = new();

    static PropertyRegistry() {
        properties.Add((typeof(Resource), nameof(Resource.FilePath)), new ResourcePathProperty());
        RegisterValue<Workspace>(nameof(Workspace.Gravity), (workspace, value, name) =>
            workspace.Gravity = ReadVector(value, name), workspace => Vector(workspace.Gravity));

        properties.Add((typeof(Spatial), nameof(Spatial.Position)), new TransformProperty((local, value) => {
            local.Position = ReadVector(value, nameof(Spatial.Position));
            return local;
        }, node => Vector(((Spatial)node).Position)));
        properties.Add((typeof(Spatial), "Rotation"), new TransformProperty(ReadRotation, node => { var q = ((Spatial)node).CFrame.Rotation; return Components(q.X, q.Y, q.Z, q.W); }));

        RegisterValue<BaseCube>(nameof(BaseCube.Size), (cube, value, name) => cube.Size = ReadVector(value, name), cube => Vector(cube.Size));
        RegisterValue<BaseCube>(nameof(BaseCube.Color), (cube, value, name) => {
            var color = ReadVector(value, name);
            cube.Color = new Color3(color.X, color.Y, color.Z);
        }, cube => Components(cube.Color.R, cube.Color.G, cube.Color.B));
        RegisterValue<BaseCube>(nameof(BaseCube.Transparency), (cube, value, name) =>
            cube.Transparency = ReadNumber(value, name), cube => Number(cube.Transparency));
        RegisterValue<BaseCube>(nameof(BaseCube.Anchored), (cube, value, name) => cube.Anchored = ReadBool(value, name), cube => Bool(cube.Anchored));
        RegisterValue<BaseCube>(nameof(BaseCube.CanCollide), (cube, value, name) => cube.CanCollide = ReadBool(value, name), cube => Bool(cube.CanCollide));
        RegisterValue<BaseCube>(nameof(BaseCube.CanTouch), (cube, value, name) => cube.CanTouch = ReadBool(value, name), cube => Bool(cube.CanTouch));

        RegisterValue<Cube>(nameof(Cube.Shape), (cube, value, name) => cube.Shape = ReadEnum<Cube.CubeType>(value, name), cube => new YamlScalarNode(cube.Shape.ToString()));

        RegisterReference<Model, Cube>(nameof(Model.PrimaryCube), SetPrimaryCube, model => model.PrimaryCube);

        RegisterValue<Camera>(nameof(Camera.Mode), (camera, value, name) => camera.Mode = ReadEnum<CameraMode>(value, name), camera => new YamlScalarNode(camera.Mode.ToString()));
        RegisterValue<Camera>(nameof(Camera.MoveSpeed), (camera, value, name) => camera.MoveSpeed = ReadNumber(value, name), camera => Number(camera.MoveSpeed));
        RegisterValue<Camera>(nameof(Camera.RotationSpeed), (camera, value, name) =>
            camera.RotationSpeed = ReadNumber(value, name), camera => Number(camera.RotationSpeed));
        RegisterValue<Camera>(nameof(Camera.LocalRotationOption), (camera, value, name) => {
            var axes = ReadComponents(value, name, 3);
            camera.LocalRotationOption = new LocalRotationOption {
                X = ReadBool(axes[0], name), Y = ReadBool(axes[1], name), Z = ReadBool(axes[2], name)
            };
        }, camera => new YamlSequenceNode(Bool(camera.LocalRotationOption.X), Bool(camera.LocalRotationOption.Y),
            Bool(camera.LocalRotationOption.Z)) { Style = YamlDotNet.Core.Events.SequenceStyle.Flow });

        RegisterValue<User>(nameof(User.UpVector), (user, value, name) => user.UpVector = ReadVector(value, name), user => Vector(user.UpVector));
        RegisterReference<User, Camera>(nameof(User.Camera), (user, camera, _, _) => user.Camera = camera, user => user.Camera);
        RegisterReference<User, Model>(nameof(User.Character), (user, character, _, _) => user.Character = character, user => user.Character);
    }

    internal static IEnumerable<(string Name, Property Definition)> For(Instance owner) {
        foreach (var (key, definition) in properties) {
            if (key.Item1.IsInstanceOfType(owner) && ReferenceEquals(Find(owner.GetType(), key.Item2), definition)) {
                yield return (key.Item2, definition);
            }
        }
    }

    private static YamlScalarNode Number(float number) {
        if (!float.IsFinite(number)) throw new InvalidDataException("Cannot save a nonfinite number.");
        return new YamlScalarNode(number.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
    }

    private static YamlScalarNode Bool(bool value) => new(value ? "true" : "false");
    private static YamlSequenceNode Components(params float[] values) =>
        new(values.Select(Number)) { Style = YamlDotNet.Core.Events.SequenceStyle.Flow };
    private static YamlSequenceNode Vector(Vector3 value) => Components(value.X, value.Y, value.Z);

    internal static Property? Find(Type type, string name) {
        for (Type? current = type; current != null && typeof(Instance).IsAssignableFrom(current); current = current.BaseType) {
            if (properties.TryGetValue((current, name), out var property)) {
                return property;
            }
        }
        return null;
    }

    private static void RegisterValue<T>(string name, Action<T, YamlNode, string> apply, Func<T, YamlNode> write) where T : Instance {
        properties.Add((typeof(T), name), new ValueProperty((owner, value) => apply((T)owner, value, name), owner => write((T)owner)));
    }

    private static void RegisterReference<T, TTarget>(string name, Action<T, TTarget?, string, YamlNode> apply, Func<T, TTarget?> read)
        where T : Instance where TTarget : Instance {
        properties.Add((typeof(T), name), new ReferenceProperty((owner, target, path, value) => {
            if (target != null && target is not TTarget) {
                throw Error(value, $"{name} points to '{path}', which has the wrong class ({target.GetType().Name}).");
            }
            apply((T)owner, (TTarget?)target, path, value);
        }, owner => read((T)owner)));
    }

    private static CFrame ReadRotation(CFrame local, YamlNode value) {
        const string name = "Rotation";
        var rotation = ReadComponents(value, name, 4);
        try {
            local.Rotation = new Quaternion(
                ReadNumber(rotation[0], name), ReadNumber(rotation[1], name),
                ReadNumber(rotation[2], name), ReadNumber(rotation[3], name));
        }
        catch (ArgumentException ex) {
            throw Error(value, $"Rotation: {ex.Message}");
        }
        return local;
    }

    private static void SetPrimaryCube(Model model, Cube? cube, string path, YamlNode value) {
        if (cube == null) { model.PrimaryCube = null; return; }
        for (Instance? ancestor = cube.Parent; ancestor != null; ancestor = ancestor.Parent) {
            if (ancestor == model) {
                model.PrimaryCube = cube;
                return;
            }
        }
        throw Error(value, $"PrimaryCube '{path}' must be a descendant of '{model.Name}'.");
    }
}
