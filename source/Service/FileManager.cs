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
            string sceneFile = Path.GetFullPath(path);
            using var reader = File.OpenText(sceneFile);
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
            var errors = new List<string>();
            ReadInstance(root, application, CFrame.Identity, pending, ancestors, Path.GetDirectoryName(sceneFile)!, sceneFile, errors);

            foreach (var (instance, property, value) in pending.Values) {
                try {
                    property.Apply(instance, value);
                }
                catch (YamlException ex) {
                    errors.Add(FormatError(sceneFile, ex));
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or InvalidDataException) {
                    errors.Add(FormatError(sceneFile, value, ex.Message));
                }
            }
            foreach (var (instance, world) in pending.Transforms) {
                try {
                    instance.WorldCFrame = world;
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) {
                    errors.Add($"'{sceneFile}': {ex.Message}");
                }
            }
            foreach (var (owner, name, property, value) in pending.References) {
                if (!IsNull(value)) {
                    try {
                        var (target, referencePath) = ResolveReference(application, name, value);
                        property.Apply(owner, target, referencePath, value);
                    }
                    catch (YamlException ex) {
                        errors.Add(FormatError(sceneFile, ex));
                    }
                }
            }
            if (errors.Count != 0) throw new InvalidDataException(string.Join(Environment.NewLine, errors));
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
        if (!string.Equals(Path.GetExtension(path), ".rcbn", StringComparison.OrdinalIgnoreCase)) {
            throw new InvalidDataException($"'{path}': expected a .rcbn scene file.");
        }
        string destination = Path.GetFullPath(path);
        string sceneDirectory = Path.GetDirectoryName(destination)!;
        var document = new YamlMappingNode {
            { "recubin", new YamlMappingNode { { "type", "scene" }, { "version", "2" } } },
            { "Application", WriteInstance(application, application, sceneDirectory) }
        };
        string temporary = Path.Combine(sceneDirectory, $".{Guid.NewGuid():N}.tmp");
        try {
            using (var file = new FileStream(temporary, FileMode.CreateNew))
            using (var writer = new StreamWriter(file)) {
                new YamlStream(new YamlDocument(document)).Save(writer, assignAnchors: false);
            }
            File.Move(temporary, destination, overwrite: true);
        }
        finally {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static YamlMappingNode WriteInstance(Application root, Instance owner, string sceneDirectory) {
        var node = new YamlMappingNode();
        if (owner != root) {
            node.Add("ClassName", owner.GetType().Name);
            node.Add("Name", new YamlScalarNode(owner.Name) { Style = ScalarStyle.DoubleQuoted });
        }
        var values = new YamlMappingNode();
        foreach (var (name, definition) in PropertyRegistry.For(owner)) {
            if (definition is PropertyRegistry.ValueProperty { Persist: false }) continue;
            if (definition is PropertyRegistry.ReferenceProperty reference) {
                if (reference.Target(owner) is { } target) values.Add(name, ReferencePath(root, target));
            } else if (definition is PropertyRegistry.ResourcePathProperty) {
                string filePath = ((Resource)owner).FilePath;
                if (filePath.Length != 0) {
                    values.Add(name, new YamlScalarNode(RelativeFilePath(sceneDirectory, filePath)) { Style = ScalarStyle.DoubleQuoted });
                }
            } else {
                values.Add(name, definition.Write(owner));
            }
        }
        if (values.Children.Count > 0) node.Add("Properties", values);
        if (owner.Children.Count > 0) {
            node.Add("Children", new YamlSequenceNode(owner.Children.Values.Select(child => WriteInstance(root, child, sceneDirectory))));
        }
        return node;
    }

    internal static string ResourcePathForScene(string scenePath, Resource resource) =>
        resource.FilePath.Length == 0 ? "" : RelativeFilePath(Path.GetDirectoryName(Path.GetFullPath(scenePath))!, resource.FilePath);

    internal static void EditResourcePath(string scenePath, Resource resource, string filePath) =>
        resource.FilePath = ResolveFilePath(Path.GetDirectoryName(Path.GetFullPath(scenePath))!, filePath);

    private static string RelativeFilePath(string sceneDirectory, string filePath) {
        string relative = Path.GetRelativePath(sceneDirectory, filePath);
        return Path.IsPathFullyQualified(relative) ? relative : relative.Replace(Path.DirectorySeparatorChar, '/');
    }

    private static string ResolveFilePath(string sceneDirectory, string filePath) {
        if (filePath.Length == 0) return "";
        if (Path.IsPathRooted(filePath) && !Path.IsPathFullyQualified(filePath)) {
            throw new ArgumentException("FilePath must be relative to the scene or fully qualified.", nameof(filePath));
        }
        return Path.GetFullPath(filePath, sceneDirectory);
    }

    internal static string ReferencePath(Application root, Instance target) {
        var segments = new Stack<string>();
        for (Instance? item = target; item != root; item = item.Parent) {
            if (item == null) throw new InvalidDataException("The reference target is outside this scene.");
            segments.Push(item.Name.Replace("~", "~0").Replace("/", "~1"));
        }
        if (segments.Count == 0) throw new InvalidDataException("A reference cannot target the application root.");
        return "/" + string.Join('/', segments);
    }

    internal static void EditProperty(Application root, Instance owner, string name, PropertyRegistry.Property definition, YamlNode value) {
        switch (definition) {
            case PropertyRegistry.ValueProperty property:
                property.Apply(owner, value);
                break;
            case PropertyRegistry.TransformProperty transform:
                var spatial = (Spatial)owner;
                spatial.CFrame = transform.Read(spatial.CFrame, value);
                break;
            case PropertyRegistry.ReferenceProperty reference:
                if (IsNull(value)) reference.Apply(owner, null, "", value);
                else {
                    var (target, path) = ResolveReference(root, name, value);
                    reference.Apply(owner, target, path, value);
                }
                break;
        }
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
        HashSet<YamlNode> ancestors, string sceneDirectory, string sceneFile, List<string> errors) {
        if (!ancestors.Add(node)) {
            errors.Add(FormatError(sceneFile, node, "Children contains a recursive YAML alias."));
            return;
        }

        var local = instance is Spatial spatial ? spatial.CFrame : CFrame.Identity;
        if (node.Children.TryGetValue("Properties", out var propertyNode) && !IsNull(propertyNode)) {
            YamlMappingNode? properties = null;
            try {
                properties = ReadMapping(propertyNode, "Properties");
            }
            catch (YamlException ex) {
                errors.Add(FormatError(sceneFile, ex));
            }
            if (properties != null) {
                foreach (var (key, value) in properties.Children) {
                    string name;
                    try {
                        name = ReadText(key, "Property name");
                    }
                    catch (YamlException ex) {
                        errors.Add(FormatError(sceneFile, ex));
                        continue;
                    }
                    switch (PropertyRegistry.Find(instance.GetType(), name)) {
                        case PropertyRegistry.ResourcePathProperty:
                            try {
                                ((Resource)instance).FilePath = ResolveFilePath(sceneDirectory, IsNull(value) ? "" : ReadText(value, name));
                            }
                            catch (YamlException ex) {
                                errors.Add(FormatError(sceneFile, ex));
                            }
                            catch (ArgumentException ex) {
                                errors.Add(FormatError(sceneFile, value, $"Invalid FilePath: {ex.Message}"));
                            }
                            break;
                        case PropertyRegistry.ValueProperty property:
                            pending.Values.Add((instance, property, value));
                            break;
                        case PropertyRegistry.TransformProperty property:
                            try {
                                local = property.Read(local, value);
                            }
                            catch (YamlException ex) {
                                errors.Add(FormatError(sceneFile, ex));
                            }
                            break;
                        case PropertyRegistry.ReferenceProperty property:
                            pending.References.Add((instance, name, property, value));
                            break;
                        default:
                            errors.Add(FormatError(sceneFile, value,
                                $"Unknown property '{name}' on {instance.GetType().Name} '{instance.Name}'."));
                            break;
                    }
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
                errors.Add(FormatError(sceneFile, children, "Children must be a sequence."));
            } else {
                foreach (var item in sequence.Children) {
                    YamlMappingNode childNode;
                    Instance child;
                    string childName;
                    YamlNode? nameNode = null;
                    try {
                        childNode = ReadMapping(item, "Child");
                        var classNode = Required(childNode, "ClassName");
                        string className = ReadText(classNode, "ClassName");
                        child = CreateInstance(className, classNode);
                        if (childNode.Children.TryGetValue("Name", out nameNode)) childName = ReadText(nameNode, "Name");
                        else childName = className;
                    }
                    catch (YamlException ex) {
                        errors.Add(FormatError(sceneFile, ex));
                        continue;
                    }

                    child.Name = childName;
                    if (instance.Children.ContainsKey(child.Name)) {
                        errors.Add(FormatError(sceneFile, nameNode ?? item,
                            $"Duplicate child name '{child.Name}' under '{instance.Name}'."));
                        continue;
                    }
                    try {
                        ReadInstance(childNode, child, world, pending, ancestors, sceneDirectory, sceneFile, errors);
                        child.Parent = instance;
                    }
                    catch (YamlException ex) {
                        errors.Add(FormatError(sceneFile, ex));
                    }
                }
            }
        }
        ancestors.Remove(node);
    }

    private static string FormatError(string path, YamlException error) =>
        $"'{path}' (line {error.Start.Line}, column {error.Start.Column}): {error.Message}";

    private static string FormatError(string path, YamlNode node, string message) =>
        $"'{path}' (line {node.Start.Line}, column {node.Start.Column}): {message}";

    internal static Type[] CreatableInstanceTypes() => typeof(Instance).Assembly.GetTypes()
        .Where(type => !type.IsAbstract && typeof(Instance).IsAssignableFrom(type)
            && !typeof(Service).IsAssignableFrom(type) && type.GetConstructors(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic).Any(ctor => ctor.GetParameters().Length == 0 && (ctor.IsPublic || ctor.IsAssembly)))
        .OrderBy(type => type.Name, StringComparer.Ordinal).ToArray();

    private static Instance CreateInstance(string name, YamlNode node) => name switch {
        nameof(Instance) => new Instance(),
        nameof(Workspace) => new Workspace(),
        nameof(Lighting) => new Lighting(),
        nameof(PointLight) => new PointLight(),
        nameof(SpotLight) => new SpotLight(),
        nameof(DirectionalLight) => new DirectionalLight(),
        nameof(Planet) => new Planet(),
        nameof(Folder) => new Folder(),
        nameof(Resource) => new Resource(),
        nameof(Sound) => new Sound(),
        nameof(ScrollingFrame) => new ScrollingFrame(),
        nameof(SmoothTerrain) => new SmoothTerrain(),
        nameof(Source) => new Source(),
        nameof(Spatial) => new Spatial(),
        nameof(Model) => new Model(),
        nameof(BaseCube) => new BaseCube(),
        nameof(Cube) => new Cube(),
        nameof(MeshCube) => new MeshCube(),
        nameof(Illusion) => new Illusion(),
        nameof(Humanoid) => new Humanoid(),
        nameof(Camera) => new Camera(),
        nameof(User) => new User(null),
        _ => CreatableInstanceTypes().FirstOrDefault(type => type.Name == name) is { } type
            ? (Instance)Activator.CreateInstance(type, nonPublic: true)!
            : throw Error(node, $"Unknown ClassName '{name}'.")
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
