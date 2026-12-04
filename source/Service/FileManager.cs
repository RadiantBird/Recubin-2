using System.Runtime.InteropServices;
using SDL3;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;
using static Recubin.SceneYaml;

namespace Recubin;

internal sealed class FileManager : InterService {
    internal Application Load(string path) {
        if (!string.Equals(Path.GetExtension(path), ".rcbn", StringComparison.OrdinalIgnoreCase)) {
            throw new InvalidDataException($"'{path}': expected a .rcbn scene file.");
        }

        try {
            using var reader = File.OpenText(path);
            var yaml = new YamlStream();
            yaml.Load(reader);
            if (yaml.Documents.Count != 1) {
                throw new InvalidDataException($"'{path}': expected one YAML document.");
            }

            var document = ReadMapping(yaml.Documents[0].RootNode, "Scene");
            var header = ReadMapping(Required(document, "recubin"), "recubin");
            var type = Required(header, "type");
            if (ReadText(type, "recubin.type") != "scene") {
                throw Error(type, "recubin.type must be 'scene'.");
            }
            var version = Required(header, "version");
            if (ReadText(version, "recubin.version") != "2") {
                throw Error(version, "Unsupported recubin.version. Expected 2.");
            }

            var root = ReadMapping(Required(document, "Application"), "Application");
            var application = new Application { Name = "Application" };
            var pending = new PendingProperties();
            var ancestors = new HashSet<YamlNode>(ReferenceEqualityComparer.Instance);
            ReadInstance(root, application, CFrame.Identity, pending, ancestors);

            foreach (var (instance, property, value) in pending.Values) {
                property.Apply(instance, value);
            }
            foreach (var (instance, world) in pending.Transforms) {
                instance.WorldCFrame = world;
            }
            foreach (var (owner, name, property, value) in pending.References) {
                if (!IsNull(value)) {
                    var (target, referencePath) = ResolveReference(application, name, value);
                    property.Apply(owner, target, referencePath, value);
                }
            }
            return application;
        }
        catch (YamlException ex) {
            throw new InvalidDataException($"'{path}' (line {ex.Start.Line}, column {ex.Start.Column}): {ex.Message}", ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            throw new InvalidDataException($"'{path}': {ex.Message}", ex);
        }
    }

    internal void Save(string path, Application application) {
        throw new NotSupportedException("Saving scenes will be supported by the editor.");
    }

    // Call on the SDL main thread after video initialization.
    internal Task<string> GetReference(IntPtr window) {
        if (!OperatingSystem.IsWindows()) {
            throw new PlatformNotSupportedException("File selection currently supports Windows only.");
        }

        var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handle = GCHandle.Alloc(result);
        try {
            SDL.ShowOpenFileDialog(FileSelected, GCHandle.ToIntPtr(handle), window, null!, 0, null!, false);
        }
        catch {
            handle.Free();
            throw;
        }
        return result.Task;
    }

    private static readonly SDL.DialogFileCallback FileSelected = (userdata, files, _) => {
        var handle = GCHandle.FromIntPtr(userdata);
        var result = (TaskCompletionSource<string>)handle.Target!;
        try {
            if (files == IntPtr.Zero) {
                throw new IOException($"File selection failed: {SDL.GetError()}");
            }

            var path = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(files));
            result.SetResult(string.IsNullOrEmpty(path) ? string.Empty : Path.GetFullPath(path));
        }
        catch (Exception ex) {
            result.SetException(ex);
        }
        finally {
            handle.Free();
        }
    };

    private sealed class PendingProperties {
        internal readonly List<(Instance Owner, PropertyRegistry.ValueProperty Property, YamlNode Value)> Values = new();
        internal readonly List<(Spatial Instance, CFrame World)> Transforms = new();
        internal readonly List<(Instance Owner, string Name, PropertyRegistry.ReferenceProperty Property, YamlNode Value)> References = new();
    }

    private static void ReadInstance(
        YamlMappingNode node, Instance instance, CFrame parentWorld,
        PendingProperties pending,
        HashSet<YamlNode> ancestors) {
        if (!ancestors.Add(node)) {
            throw Error(node, "Children contains a recursive YAML alias.");
        }

        var local = instance is Spatial spatial ? spatial.CFrame : CFrame.Identity;
        if (node.Children.TryGetValue("Properties", out var propertyNode) && !IsNull(propertyNode)) {
            foreach (var (key, value) in ReadMapping(propertyNode, "Properties").Children) {
                string name = ReadText(key, "Property name");
                switch (PropertyRegistry.Find(instance.GetType(), name)) {
                    case PropertyRegistry.ValueProperty property:
                        pending.Values.Add((instance, property, value));
                        break;
                    case PropertyRegistry.TransformProperty property:
                        local = property.Read(local, value);
                        break;
                    case PropertyRegistry.ReferenceProperty property:
                        pending.References.Add((instance, name, property, value));
                        break;
                    default:
                        throw Error(value, $"Unknown property '{name}' on {instance.GetType().Name} '{instance.Name}'.");
                }
            }
        }

        // Compose against the authored transforms before parenting can recenter a Model.
        var world = parentWorld;
        if (instance is Spatial positioned) {
            world = parentWorld * local;
            pending.Transforms.Add((positioned, world));
        }

        if (node.Children.TryGetValue("Children", out var children) && !IsNull(children)) {
            if (children is not YamlSequenceNode sequence) {
                throw Error(children, "Children must be a sequence.");
            }
            foreach (var item in sequence.Children) {
                var childNode = ReadMapping(item, "Child");
                var classNode = Required(childNode, "ClassName");
                var className = ReadText(classNode, "ClassName");
                var child = CreateInstance(className, classNode);
                child.Name = childNode.Children.TryGetValue("Name", out var nameNode)
                    ? ReadText(nameNode, "Name")
                    : className;
                if (instance.Children.ContainsKey(child.Name)) {
                    throw Error(nameNode ?? item, $"Duplicate child name '{child.Name}' under '{instance.Name}'.");
                }
                ReadInstance(childNode, child, world, pending, ancestors);
                child.Parent = instance;
            }
        }
        ancestors.Remove(node);
    }

    private static Instance CreateInstance(string name, YamlNode node) => name switch {
        nameof(Instance) => new Instance(),
        nameof(Workspace) => new Workspace(),
        nameof(Folder) => new Folder(),
        nameof(Spatial) => new Spatial(),
        nameof(Model) => new Model(),
        nameof(BaseCube) => new BaseCube(),
        nameof(Cube) => new Cube(),
        nameof(MeshCube) => new MeshCube(),
        nameof(Illusion) => new Illusion(),
        nameof(Humanoid) => new Humanoid(),
        nameof(Camera) => new Camera(),
        nameof(User) => new User(null),
        _ => throw Error(node, $"Unknown ClassName '{name}'.")
    };

    private static (Instance Target, string Path) ResolveReference(Application root, string property, YamlNode value) {
        string path = ReadText(value, property);
        if (!path.StartsWith('/')) {
            throw Error(value, $"{property} must use an Application-relative path starting with '/'.");
        }

        Instance target = root;
        foreach (string segment in path[1..].Split('/')) {
            for (int i = 0; i < segment.Length; i++) {
                if (segment[i] == '~' && (++i == segment.Length || segment[i] is not ('0' or '1'))) {
                    throw Error(value, $"{property} has an invalid escape in '{path}'.");
                }
            }
            string name = segment.Replace("~1", "/").Replace("~0", "~");
            if (!target.Children.TryGetValue(name, out var child)) {
                throw Error(value, $"{property} could not find '{path}'.");
            }
            target = child;
        }

        return (target, path);
    }
}
