using System.Numerics;
using YamlDotNet.RepresentationModel;
using static Recubin.SceneYaml;

namespace Recubin;

internal static class PropertyRegistry {
    internal abstract record Property;
    internal sealed record ValueProperty(Action<Instance, YamlNode> Apply) : Property;
    internal sealed record TransformProperty(Func<CFrame, YamlNode, CFrame> Read) : Property;
    internal sealed record ReferenceProperty(Action<Instance, Instance, string, YamlNode> Apply) : Property;

    private static readonly Dictionary<(Type, string), Property> properties = new();

    static PropertyRegistry() {
        RegisterValue<Workspace>(nameof(Workspace.Gravity), (workspace, value, name) =>
            workspace.Gravity = ReadVector(value, name));

        properties.Add((typeof(Spatial), nameof(Spatial.Position)), new TransformProperty((local, value) => {
            local.Position = ReadVector(value, nameof(Spatial.Position));
            return local;
        }));
        properties.Add((typeof(Spatial), "Rotation"), new TransformProperty(ReadRotation));

        RegisterValue<BaseCube>(nameof(BaseCube.Size), (cube, value, name) => cube.Size = ReadVector(value, name));
        RegisterValue<BaseCube>(nameof(BaseCube.Color), (cube, value, name) => {
            var color = ReadVector(value, name);
            cube.Color = new Color3(color.X, color.Y, color.Z);
        });
        RegisterValue<BaseCube>(nameof(BaseCube.Transparency), (cube, value, name) =>
            cube.Transparency = ReadNumber(value, name));
        RegisterValue<BaseCube>(nameof(BaseCube.Anchored), (cube, value, name) => cube.Anchored = ReadBool(value, name));
        RegisterValue<BaseCube>(nameof(BaseCube.CanCollide), (cube, value, name) => cube.CanCollide = ReadBool(value, name));
        RegisterValue<BaseCube>(nameof(BaseCube.CanTouch), (cube, value, name) => cube.CanTouch = ReadBool(value, name));

        RegisterValue<Cube>(nameof(Cube.Shape), (cube, value, name) => cube.Shape = ReadEnum<Cube.CubeType>(value, name));

        RegisterReference<Model, Cube>(nameof(Model.PrimaryCube), SetPrimaryCube);

        RegisterValue<Camera>(nameof(Camera.Mode), (camera, value, name) => camera.Mode = ReadEnum<CameraMode>(value, name));
        RegisterValue<Camera>(nameof(Camera.MoveSpeed), (camera, value, name) => camera.MoveSpeed = ReadNumber(value, name));
        RegisterValue<Camera>(nameof(Camera.RotationSpeed), (camera, value, name) =>
            camera.RotationSpeed = ReadNumber(value, name));
        RegisterValue<Camera>(nameof(Camera.LocalRotationOption), (camera, value, name) => {
            var axes = ReadComponents(value, name, 3);
            camera.LocalRotationOption = new LocalRotationOption {
                X = ReadBool(axes[0], name), Y = ReadBool(axes[1], name), Z = ReadBool(axes[2], name)
            };
        });

        RegisterValue<User>(nameof(User.UpVector), (user, value, name) => user.UpVector = ReadVector(value, name));
        RegisterReference<User, Camera>(nameof(User.Camera), (user, camera, _, _) => user.Camera = camera);
        RegisterReference<User, Model>(nameof(User.Character), (user, character, _, _) => user.Character = character);
    }

    internal static Property? Find(Type type, string name) {
        for (Type? current = type; current != null && typeof(Instance).IsAssignableFrom(current); current = current.BaseType) {
            if (properties.TryGetValue((current, name), out var property)) {
                return property;
            }
        }
        return null;
    }

    private static void RegisterValue<T>(string name, Action<T, YamlNode, string> apply) where T : Instance {
        properties.Add((typeof(T), name), new ValueProperty((owner, value) => apply((T)owner, value, name)));
    }

    private static void RegisterReference<T, TTarget>(string name, Action<T, TTarget, string, YamlNode> apply)
        where T : Instance where TTarget : Instance {
        properties.Add((typeof(T), name), new ReferenceProperty((owner, target, path, value) => {
            if (target is not TTarget typedTarget) {
                throw Error(value, $"{name} points to '{path}', which has the wrong class ({target.GetType().Name}).");
            }
            apply((T)owner, typedTarget, path, value);
        }));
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

    private static void SetPrimaryCube(Model model, Cube cube, string path, YamlNode value) {
        for (Instance? ancestor = cube.Parent; ancestor != null; ancestor = ancestor.Parent) {
            if (ancestor == model) {
                model.PrimaryCube = cube;
                return;
            }
        }
        throw Error(value, $"PrimaryCube '{path}' must be a descendant of '{model.Name}'.");
    }
}
