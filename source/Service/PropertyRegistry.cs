using System.Numerics;
using YamlDotNet.RepresentationModel;
using static Recubin.SceneYaml;

namespace Recubin;

internal static class PropertyRegistry {
    internal abstract record Property(Func<Instance, YamlNode> Write);
    internal sealed record ValueProperty(Action<Instance, YamlNode> Apply, Func<Instance, YamlNode> ReadValue, bool Persist = true) : Property(ReadValue);
    internal sealed record ResourcePathProperty()
        : Property(owner => new YamlScalarNode(((Resource)owner).FilePath) { Style = YamlDotNet.Core.ScalarStyle.DoubleQuoted });
    internal sealed record TransformProperty(Func<CFrame, YamlNode, CFrame> Read, Func<Instance, YamlNode> ReadValue) : Property(ReadValue);
    internal sealed record ReferenceProperty(Action<Instance, Instance?, string, YamlNode> Apply, Func<Instance, Instance?> Target)
        : Property(_ => throw new InvalidOperationException("References require a scene root."));

    private static readonly Dictionary<(Type, string), Property> properties = new();

    static PropertyRegistry() {
        RegisterValue<ScreenGui>(nameof(ScreenGui.Enabled), (x, v, n) => x.Enabled = ReadBool(v, n), x => Bool(x.Enabled));
        RegisterValue<Sound>(nameof(Sound.Volume), (x, v, n) => x.Volume = ReadNumber(v, n), x => Number(x.Volume));
        RegisterValue<Sound>(nameof(Sound.Looped), (x, v, n) => x.Looped = ReadBool(v, n), x => Bool(x.Looped));
        RegisterValue<ScrollingFrame>(nameof(ScrollingFrame.CanvasSize), (x, v, n) => x.CanvasSize = ReadVector2(v, n), x => Components(x.CanvasSize.X, x.CanvasSize.Y));
        RegisterValue<ScrollingFrame>(nameof(ScrollingFrame.CanvasPosition), (x, v, n) => x.CanvasPosition = ReadVector2(v, n), x => Components(x.CanvasPosition.X, x.CanvasPosition.Y));
        RegisterValue<ScrollingFrame>(nameof(ScrollingFrame.ScrollBarThickness), (x, v, n) => x.ScrollBarThickness = ReadNumber(v, n), x => Number(x.ScrollBarThickness));
        RegisterValue<ScrollingFrame>(nameof(ScrollingFrame.HorizontalScrollEnabled), (x, v, n) => x.HorizontalScrollEnabled = ReadBool(v, n), x => Bool(x.HorizontalScrollEnabled));
        RegisterValue<ScrollingFrame>(nameof(ScrollingFrame.VerticalScrollEnabled), (x, v, n) => x.VerticalScrollEnabled = ReadBool(v, n), x => Bool(x.VerticalScrollEnabled));
        RegisterValue<GuiObject>(nameof(GuiObject.Position), (x, v, n) => x.Position = ReadVector2(v, n), x => Components(x.Position.X, x.Position.Y));
        RegisterValue<GuiObject>(nameof(GuiObject.Size), (x, v, n) => x.Size = ReadVector2(v, n), x => Components(x.Size.X, x.Size.Y));
        RegisterValue<GuiObject>(nameof(GuiObject.BackgroundColor), (x, v, n) => x.BackgroundColor = ReadColor(v, n), x => WriteColor(x.BackgroundColor));
        RegisterValue<GuiObject>(nameof(GuiObject.BackgroundTransparency), (x, v, n) => x.BackgroundTransparency = ReadNumber(v, n), x => Number(x.BackgroundTransparency));
        RegisterValue<GuiObject>(nameof(GuiObject.Visible), (x, v, n) => x.Visible = ReadBool(v, n), x => Bool(x.Visible));
        RegisterValue<GuiText>(nameof(GuiText.Text), (x, v, n) => x.Text = v is YamlScalarNode scalar ? scalar.Value ?? "" : throw Error(v, $"{n} must be a scalar."), x => new YamlScalarNode(x.Text) { Style = YamlDotNet.Core.ScalarStyle.DoubleQuoted });
        RegisterValue<GuiText>(nameof(GuiText.TextColor), (x, v, n) => x.TextColor = ReadColor(v, n), x => WriteColor(x.TextColor));
        RegisterValue<GuiText>(nameof(GuiText.TextSize), (x, v, n) => x.TextSize = ReadNumber(v, n), x => Number(x.TextSize));

        properties.Add((typeof(Resource), nameof(Resource.FilePath)), new ResourcePathProperty());
        RegisterValue<SmoothTerrain>(nameof(SmoothTerrain.Origin), (terrain,value,name) =>
            terrain.Origin = ReadVector(value,name), terrain => Vector(terrain.Origin));
        RegisterValue<SmoothTerrain>(nameof(SmoothTerrain.RenderDistance), (terrain,value,name) =>
            terrain.RenderDistance = ReadNumber(value,name), terrain => Number(terrain.RenderDistance));
        RegisterValue<SmoothTerrain>(nameof(SmoothTerrain.FluidGravity), (terrain,value,name) =>
            terrain.FluidGravity = IsNull(value) ? null : ReadVector(value,name),
            terrain => terrain.FluidGravity is { } gravity ? Vector(gravity) : new YamlScalarNode("null"));
        RegisterValue<SmoothTerrain>(nameof(SmoothTerrain.FluidGravityCenter), (terrain,value,name) =>
            terrain.FluidGravityCenter = IsNull(value) ? null : ReadVector(value,name),
            terrain => terrain.FluidGravityCenter is { } center ? Vector(center) : new YamlScalarNode("null"));
        RegisterValue<Workspace>(nameof(Workspace.Gravity), (workspace, value, name) =>
            workspace.Gravity = ReadVector(value, name), workspace => Vector(workspace.Gravity));

        properties.Add((typeof(Spatial), nameof(Spatial.Position)), new TransformProperty((local, value) => {
            local.Position = ReadVector(value, nameof(Spatial.Position));
            return local;
        }, node => Vector(((Spatial)node).Position)));
        properties.Add((typeof(Spatial), "Rotation"), new TransformProperty(ReadRotation, node => { var q = ((Spatial)node).CFrame.Rotation; return Components(q.X, q.Y, q.Z, q.W); }));

        RegisterValue<Lighting>(nameof(Lighting.AmbientColor), (x, v, n) => x.AmbientColor = ReadColor(v, n), x => WriteColor(x.AmbientColor));
        RegisterValue<Lighting>(nameof(Lighting.AmbientBrightness), (x, v, n) => x.AmbientBrightness = ReadNumber(v, n), x => Number(x.AmbientBrightness));
        RegisterValue<Lighting>(nameof(Lighting.ShadowsEnabled), (x, v, n) => x.ShadowsEnabled = ReadBool(v, n), x => Bool(x.ShadowsEnabled));
        RegisterValue<Lighting>(nameof(Lighting.ShadowMapResolution), (x, v, n) => {
            if (!int.TryParse(ReadText(v, n), System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out int resolution) || resolution <= 0) {
                throw Error(v, $"{n} must be a positive integer.");
            }
            x.ShadowMapResolution = resolution;
        }, x => new YamlScalarNode(x.ShadowMapResolution.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        RegisterValue<Lighting>(nameof(Lighting.ShadowDistance), (x, v, n) => x.ShadowDistance = ReadNumber(v, n), x => Number(x.ShadowDistance));
        RegisterValue<Lighting>(nameof(Lighting.ShadowBias), (x, v, n) => x.ShadowBias = ReadNumber(v, n), x => Number(x.ShadowBias));

        RegisterLightSource<Light>(light => light.Source, nameof(LightSource.Color));
        RegisterLightSource<Planet>(planet => planet.Source, "LightColor");
        RegisterValue<PointLight>(nameof(PointLight.Range), (x, v, n) => x.Range = ReadNumber(v, n), x => Number(x.Range));
        RegisterValue<SpotLight>(nameof(SpotLight.Range), (x, v, n) => x.Range = ReadNumber(v, n), x => Number(x.Range));
        RegisterValue<SpotLight>(nameof(SpotLight.ConeAngle), (x, v, n) => x.ConeAngle = ReadNumber(v, n), x => Number(x.ConeAngle));
        properties.Add((typeof(AimedLight), "CFrameRotation"), properties[(typeof(Spatial), "Rotation")]);
        RegisterValue<AimedLight>(nameof(AimedLight.Rotation), (x, v, n) => {
            var angles = ReadComponents(v, n, 2);
            x.Rotation = new Vector2(ReadNumber(angles[0], n), ReadNumber(angles[1], n));
        }, x => Components(x.Rotation.X, x.Rotation.Y), persist: false);
        RegisterValue<AimedLight>(nameof(AimedLight.Direction), (x, v, n) => {
            Vector3 direction = ReadVector(v, n);
            if (direction == Vector3.Zero) throw Error(v, $"{n} must be nonzero.");
            x.Direction = direction;
        }, x => Vector(x.Direction));
        RegisterValue<Planet>(nameof(Planet.Color), (x, v, n) => x.Color = ReadColor(v, n), x => WriteColor(x.Color));
        RegisterValue<Planet>(nameof(Planet.AngularDiameter), (x, v, n) => x.AngularDiameter = ReadNumber(v, n), x => Number(x.AngularDiameter));

        RegisterValue<BaseCube>(nameof(BaseCube.Size), (cube, value, name) => cube.Size = ReadVector(value, name), cube => Vector(cube.Size));
        RegisterValue<BaseCube>(nameof(BaseCube.Material), (cube, value, name) => cube.Material = ReadEnum<Material>(value, name), cube => new YamlScalarNode(cube.Material.ToString()));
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

        RegisterReference<VectorForce, BaseCube>(nameof(VectorForce.Target), (force, cube, _, _) => force.Target = cube, force => force.Target);
        RegisterValue<VectorForce>(nameof(VectorForce.Force), (force, value, name) => force.Force = ReadVector(value, name), force => Vector(force.Force));
        RegisterValue<VectorForce>(nameof(VectorForce.Direction), (force, value, name) =>
            force.Direction = IsNull(value) ? null : ReadVector(value, name),
            force => force.Direction is { } direction ? Vector(direction) : new YamlScalarNode("null"));
        RegisterValue<VectorForce>(nameof(VectorForce.TargetPosition), (force, value, name) =>
            force.TargetPosition = IsNull(value) ? null : ReadVector(value, name),
            force => force.TargetPosition is { } position ? Vector(position) : new YamlScalarNode("null"));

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
        RegisterValue<User>(nameof(User.GravityCenter), (user, value, name) => {
            if (IsNull(value)) user.GravityCenter = null;
            else user.GravityCenter = ReadVector(value, name);
        }, user => {
            if (user.GravityCenter is { } center) return Vector(center);
            return new YamlScalarNode("null");
        });
        RegisterReference<User, Camera>(nameof(User.Camera), (user, camera, _, _) => user.Camera = camera, user => user.Camera);
        RegisterReference<User, Model>(nameof(User.Character), (user, character, _, _) => user.Character = character, user => user.Character);
    }

    private static void RegisterLightSource<T>(Func<T, LightSource> source, string colorName) where T : Instance {
        RegisterValue<T>(colorName, (x, v, n) => source(x).Color = ReadColor(v, n), x => WriteColor(source(x).Color));
        RegisterValue<T>(nameof(LightSource.Brightness), (x, v, n) => source(x).Brightness = ReadNumber(v, n), x => Number(source(x).Brightness));
        RegisterValue<T>(nameof(LightSource.Enabled), (x, v, n) => source(x).Enabled = ReadBool(v, n), x => Bool(source(x).Enabled));
        RegisterValue<T>(nameof(LightSource.CastShadows), (x, v, n) => source(x).CastShadows = ReadBool(v, n), x => Bool(source(x).CastShadows));
    }

    private static Vector2 ReadVector2(YamlNode value, string name) {
        var components = ReadComponents(value, name, 2);
        return new Vector2(ReadNumber(components[0], name), ReadNumber(components[1], name));
    }

    private static Color3 ReadColor(YamlNode value, string name) {
        var color = ReadVector(value, name);
        return new Color3(color.X, color.Y, color.Z);
    }

    private static YamlNode WriteColor(Color3 color) => Components(color.R, color.G, color.B);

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

    private static void RegisterValue<T>(string name, Action<T, YamlNode, string> apply, Func<T, YamlNode> write, bool persist = true) where T : Instance {
        properties.Add((typeof(T), name), new ValueProperty((owner, value) => apply((T)owner, value, name), owner => write((T)owner), persist));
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
