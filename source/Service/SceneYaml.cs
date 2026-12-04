using System.Globalization;
using System.Numerics;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Recubin;

internal static class SceneYaml {
    internal static YamlNode Required(YamlMappingNode mapping, string name) =>
        mapping.Children.TryGetValue(name, out var value) ? value : throw Error(mapping, $"Missing '{name}'.");

    internal static bool IsNull(YamlNode node) =>
        node is YamlScalarNode { Style: ScalarStyle.Plain or ScalarStyle.Any } scalar &&
        scalar.Value is null or "" or "~" or "null" or "Null" or "NULL";

    internal static YamlMappingNode ReadMapping(YamlNode node, string name) =>
        node as YamlMappingNode ?? throw Error(node, $"{name} must be a mapping.");

    internal static string ReadText(YamlNode node, string name) =>
        node is YamlScalarNode { Value: string text } && !IsNull(node)
            ? text
            : throw Error(node, $"{name} must be a scalar.");

    internal static IList<YamlNode> ReadComponents(YamlNode node, string name, int count) =>
        node is YamlSequenceNode sequence && sequence.Children.Count == count
            ? sequence.Children
            : throw Error(node, $"{name} must have {count} components.");

    internal static Vector3 ReadVector(YamlNode node, string name) {
        var values = ReadComponents(node, name, 3);
        return new Vector3(ReadNumber(values[0], name), ReadNumber(values[1], name), ReadNumber(values[2], name));
    }

    internal static float ReadNumber(YamlNode node, string name) =>
        float.TryParse(ReadText(node, name), NumberStyles.Float, CultureInfo.InvariantCulture, out float number)
        && float.IsFinite(number)
            ? number
            : throw Error(node, $"{name} must contain finite numbers.");

    internal static bool ReadBool(YamlNode node, string name) =>
        bool.TryParse(ReadText(node, name), out bool value)
            ? value
            : throw Error(node, $"{name} must contain true or false.");

    internal static T ReadEnum<T>(YamlNode node, string name) where T : struct, Enum {
        string text = ReadText(node, name);
        if (Enum.GetNames<T>().Contains(text, StringComparer.Ordinal)) return Enum.Parse<T>(text);
        throw Error(node, $"Unknown {name} '{text}'.");
    }

    internal static YamlException Error(YamlNode node, string message) => new(node.Start, node.End, message);
}
