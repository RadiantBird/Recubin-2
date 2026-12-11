using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Recubin.Editor;

internal sealed class PropertyInspector : ScrollViewer {
    private readonly StackPanel rows = new() { Spacing = 4, Margin = new Thickness(8) };
    private readonly List<Action> refresh = new();

    internal event Action<Instance>? Edited;
    internal event Action<Action, Action>? HistoryCommitted;
    internal event Action<string>? Error;

    protected override Type StyleKeyOverride => typeof(ScrollViewer);

    public PropertyInspector() {
        VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto;
        HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled;
        Content = rows;
    }

    internal void ShowInstance(Application? root, Instance? instance, string? scenePath) {
        refresh.Clear();
        rows.Children.Clear();
        if (root == null || instance == null) {
            rows.Children.Add(new TextBlock { Text = "Select an instance." });
            return;
        }

        AddRow("ClassName", new TextBlock { Text = instance.GetType().Name, VerticalAlignment = VerticalAlignment.Center });
        if (instance == root) {
            AddRow("Name", new TextBlock { Text = instance.Name, VerticalAlignment = VerticalAlignment.Center });
        } else {
            AddText("Name", () => instance.Name, text => {
                if (instance.Parent?.Children.TryGetValue(text, out var sibling) == true && sibling != instance) {
                    throw new InvalidDataException($"A child named '{text}' already exists.");
                }
                instance.Name = text;
            }, instance);
        }

        foreach (var (name, definition) in PropertyRegistry.For(instance)) {
            if (definition is PropertyRegistry.ResourcePathProperty && instance is Resource resource && scenePath != null) {
                AddText(name, () => FileManager.ResourcePathForScene(scenePath, resource),
                    text => {
                        string path = text.Length == 0 ? "" : Path.GetFullPath(text, Path.GetDirectoryName(Path.GetFullPath(scenePath))!);
                        if (path.Length != 0 && !File.Exists(path)) throw new InvalidDataException("The referenced file does not exist.");
                        FileManager.EditResourcePath(scenePath, resource, text);
                    }, instance);
                continue;
            }
            if (definition is PropertyRegistry.ReferenceProperty reference) {
                AddText(name, () => reference.Target(instance) is { } target ? FileManager.ReferencePath(root, target) : "",
                    text => FileManager.EditProperty(root, instance, name, reference,
                        text.Length == 0 ? new YamlScalarNode("null") : new YamlScalarNode(text)), instance);
                continue;
            }
            if (definition.Write(instance) is YamlScalarNode { Value: "true" or "false" }) {
                var checkbox = new CheckBox();
                void Sync() => checkbox.IsChecked = ((YamlScalarNode)definition.Write(instance)).Value == "true";
                Sync();
                checkbox.IsCheckedChanged += (_, _) => {
                    bool value = checkbox.IsChecked == true;
                    bool before = ((YamlScalarNode)definition.Write(instance)).Value == "true";
                    if (value == before) return;
                    void Apply(bool next) => FileManager.EditProperty(root, instance, name, definition,
                        new YamlScalarNode(next ? "true" : "false"));
                    Apply(value);
                    HistoryCommitted?.Invoke(() => Apply(before), () => Apply(value));
                    Edited?.Invoke(instance);
                };
                refresh.Add(Sync);
                AddRow(name, checkbox);
                continue;
            }
            if (instance is GuiText && name == nameof(GuiText.Text)) {
                AddText(name, () => ((GuiText)instance).Text,
                    text => FileManager.EditProperty(root, instance, name, definition,
                        new YamlScalarNode(text) { Style = ScalarStyle.DoubleQuoted }), instance);
                continue;
            }            AddText(name, () => Display(definition.Write(instance)), text => {
                string input = text.Trim();
                var current = definition.Write(instance);
                if (input != "null" && !input.StartsWith('[') &&
                    (current is YamlSequenceNode || (SceneYaml.IsNull(current) && input.Contains(',')))) {
                    input = $"[{input}]";
                }
                var yaml = new YamlStream();
                yaml.Load(new StringReader(input));
                if (yaml.Documents.Count != 1) throw new InvalidDataException("Enter one value.");
                var value = yaml.Documents[0].RootNode;
                if (name == nameof(BaseCube.Size) && instance is BaseCube) {
                    var size = SceneYaml.ReadVector(value, name);
                    if (size.X <= 0 || size.Y <= 0 || size.Z <= 0) throw new InvalidDataException("Size must be positive.");
                }
                FileManager.EditProperty(root, instance, name, definition, value);
            }, instance);
        }
    }

    internal void RefreshValues() {
        foreach (var field in refresh) field();
    }

    private void AddText(string name, Func<string> read, Action<string> write, Instance owner) {
        var input = new TextBox { Text = read(), MinWidth = 0, MinHeight = 26, Padding = new Thickness(6, 2),
            CornerRadius = new CornerRadius(5) };
        Avalonia.Automation.AutomationProperties.SetName(input, name);
        void Sync() => input.Text = read();
        void Commit() {
            if (input.Text == read()) return;
            try {
                string before = read();
                string after = input.Text ?? "";
                write(after);
                Sync();
                if (before != read()) HistoryCommitted?.Invoke(() => write(before), () => write(after));
                Edited?.Invoke(owner);
            }
            catch (Exception ex) when (ex is YamlException or InvalidDataException or ArgumentException or InvalidOperationException) {
                Error?.Invoke($"{name}: {ex.Message}");
            }
        }
        input.KeyDown += (_, e) => {
            if (e.Key == Avalonia.Input.Key.Enter) { Commit(); e.Handled = true; }
            if (e.Key == Avalonia.Input.Key.Escape) { Sync(); e.Handled = true; }
        };
        input.LostFocus += (_, _) => Commit();
        refresh.Add(() => { if (!input.IsFocused) Sync(); });
        AddRow(name, input);
    }

    private void AddRow(string name, Control input) {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("108,*"), ColumnSpacing = 4 };
        var label = new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        ToolTip.SetTip(label, name);
        Grid.SetColumn(input, 1);
        row.Children.Add(label);
        row.Children.Add(input);
        rows.Children.Add(row);
    }

    private static string Display(YamlNode value) => value switch {
        YamlSequenceNode sequence => string.Join(", ", sequence.Children.Select(Display)),
        YamlScalarNode scalar => scalar.Value ?? "",
        _ => value.ToString()
    };
}
