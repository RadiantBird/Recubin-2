using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using System.Diagnostics;

namespace Recubin.Editor;

internal sealed partial class EditorWindow {
    private async void AddInstanceClicked(object? sender, RoutedEventArgs e) {
        if (scene == null || Explorer.SelectedItem is not ExplorerEntry parent) {
            SetStatus("Select a parent instance first.");
            return;
        }
        var search = new TextBox { PlaceholderText = "Search instance types" };
        var list = new ListBox { Height = 240 };
        var types = FileManager.CreatableInstanceTypes();
        void Filter() {
            list.ItemsSource = types.Where(type => type.Name.Contains(search.Text ?? "", StringComparison.OrdinalIgnoreCase))
                .Select(type => type.Name).ToArray();
            if (list.ItemCount > 0) list.SelectedIndex = 0;
        }
        var add = new Button { Content = "Add", HorizontalAlignment = HorizontalAlignment.Right };
        var dialog = new Window {
            Title = "Add Instance", Width = 330, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel { Margin = new Thickness(12), Spacing = 6, Children = { search, list, add } }
        };
        void Add() { if (list.SelectedItem is string name) dialog.Close(name); }
        add.Click += (_, _) => Add();
        search.TextChanged += (_, _) => Filter();
        search.KeyDown += (_, args) => {
            if (args.Key == Avalonia.Input.Key.Enter) { Add(); args.Handled = true; }
            else if (args.Key == Avalonia.Input.Key.Escape) { dialog.Close(); args.Handled = true; }
            else if (args.Key == Avalonia.Input.Key.Down && list.ItemCount > 0) { list.Focus(); args.Handled = true; }
        };
        list.KeyDown += (_, args) => {
            if (args.Key == Avalonia.Input.Key.Enter) { Add(); args.Handled = true; }
            else if (args.Key == Avalonia.Input.Key.Escape) { dialog.Close(); args.Handled = true; }
        };
        list.DoubleTapped += (_, _) => Add();
        dialog.Opened += (_, _) => search.Focus();
        Filter();
        var selected = await dialog.ShowDialog<string?>(this);
        if (selected == null) return;
        try {
            if (!BelongsToScene(parent.Instance)) throw new InvalidOperationException("The selected parent is no longer in the scene.");
            var type = types.First(item => item.Name == selected);
            if (parent.Instance == scene && type == typeof(Workspace) && scene.Children.Values.OfType<Workspace>().Any())
                throw new InvalidOperationException("Application already has a Workspace.");
            var child = (Instance)Activator.CreateInstance(type, nonPublic: true)!;
            string name = type.Name;
            int suffix = 2;
            while (parent.Instance.Children.ContainsKey(name)) name = $"{type.Name} {suffix++}";
            child.Name = name;
            child.Parent = parent.Instance;
            if (child.Parent != parent.Instance) throw new InvalidOperationException("The parent rejected the instance.");
            history.Record("Add instance",
                () => {
                    child.Parent = null;
                    RefreshAfterHistory();
                    SetExplorerSelection([parent.Instance], parent.Instance);
                },
                () => {
                    child.Parent = parent.Instance;
                    RefreshAfterHistory();
                    SetExplorerSelection([child], child);
                });
            roots[0].Refresh();
            parent.IsExpanded = true;
            Explorer.SelectedItem = parent.Children.First(entry => entry.Instance == child);
            SetDirty(true);
            Viewport.RequestFrame();
            SetStatus($"Added {name}.");
        }
        catch (Exception ex) { SetStatus($"Could not add instance: {ex.Message}"); }
    }
    private async void AssetsClicked(object? sender, RoutedEventArgs e) {
        try {
            string? assets = FindAssetsDirectory();
            if (assets == null) throw new DirectoryNotFoundException("Could not find the development Assets directory.");
            await ShowAssetsAsync(assets);
        }
        catch (Exception ex) { SetStatus($"Assets: {ex.Message}"); }
    }

    private static string? FindAssetsDirectory() {
        foreach (string start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory }) {
            for (var dir = new DirectoryInfo(start); dir != null; dir = dir.Parent) {
                string candidate = Path.Combine(dir.FullName, "Assets");
                if (File.Exists(Path.Combine(dir.FullName, "Recubin-2.csproj")) && Directory.Exists(candidate))
                    return candidate;
            }
        }
        return null;
    }

    private async Task ShowAssetsAsync(string root) {
        string current = root;
        var location = new TextBlock();
        var status = new TextBlock { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        var list = new ListBox { Height = 280 };
        var up = new Button { Content = "Up" };
        var import = new Button { Content = "Import" };
        var newFile = new Button { Content = "New file" };
        var newFolder = new Button { Content = "New folder" };
        var rename = new Button { Content = "Rename" };
        var open = new Button { Content = "Open" };
        var assign = new Button { Content = "Assign" };
        var clear = new Button { Content = "Clear reference" };
        var dialog = new Window {
            Title = "Assets", Width = 620, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel { Margin = new Thickness(12), Spacing = 8, Children = {
                location, list,
                new WrapPanel { Orientation = Orientation.Horizontal, Children = { up, import, newFile, newFolder, rename, open, assign, clear } },
                status
            } }
        };
        string? selectedPath() => (list.SelectedItem as AssetEntry)?.Path;
        void Refresh() {
            location.Text = Path.GetRelativePath(root, current) is "." ? "Assets" : "Assets / " + Path.GetRelativePath(root, current);
            var entries = Directory.EnumerateDirectories(current).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                .Concat(Directory.EnumerateFiles(current).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
                .Select(path => new AssetEntry(path)).ToArray();
            list.ItemsSource = entries;
            up.IsEnabled = current != root;
            assign.IsEnabled = Explorer.SelectedItem is ExplorerEntry { Instance: Resource };
            clear.IsEnabled = assign.IsEnabled;
        }
        void Report(Exception ex) { status.Text = ex.Message; SetStatus($"Assets: {ex.Message}"); }
        void NavigateOrOpen() {
            try {
                if (selectedPath() is not { } path) return;
                if (Directory.Exists(path)) { current = path; Refresh(); }
                else if (File.Exists(path)) Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                else throw new FileNotFoundException("The asset no longer exists.", path);
            }
            catch (Exception ex) { Report(ex); }
        }
        up.Click += (_, _) => {
            try { if (current != root) { current = Directory.GetParent(current)!.FullName; Refresh(); } }
            catch (Exception ex) { Report(ex); }
        };
        list.DoubleTapped += (_, _) => NavigateOrOpen();
        list.KeyDown += (_, args) => {
            if (args.Key == Avalonia.Input.Key.Enter) { NavigateOrOpen(); args.Handled = true; }
            else if (args.Key == Avalonia.Input.Key.Escape) { dialog.Close(); args.Handled = true; }
        };
        open.Click += (_, _) => NavigateOrOpen();
        import.Click += async (_, _) => {
            try {
                var files = await dialog.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions {
                    Title = "Import assets", AllowMultiple = true
                });
                foreach (var file in files) {
                    string source = file.TryGetLocalPath() ?? throw new IOException("Select a local file.");
                    File.Copy(source, Path.Combine(current, Path.GetFileName(source)), false);
                }
                Refresh();
            }
            catch (Exception ex) { Report(ex); try { Refresh(); } catch (Exception refreshError) { Report(refreshError); } }
        };
        async Task Create(bool folder) {
            try {
                string? name = await AskAssetNameAsync(dialog, folder ? "New folder" : "New file", "");
                if (name == null) return;
                ValidateAssetName(name);
                string path = Path.Combine(current, name);
                if (folder) {
                    if (File.Exists(path) || Directory.Exists(path)) throw new IOException("An asset with this name already exists.");
                    Directory.CreateDirectory(path);
                } else {
                    using var stream = new FileStream(path, FileMode.CreateNew);
                }
                Refresh();
            }
            catch (Exception ex) { Report(ex); }
        }
        newFile.Click += async (_, _) => await Create(false);
        newFolder.Click += async (_, _) => await Create(true);
        rename.Click += async (_, _) => {
            try {
                if (selectedPath() is not { } path) throw new InvalidOperationException("Select an asset to rename.");
                string? name = await AskAssetNameAsync(dialog, "Rename asset", Path.GetFileName(path));
                if (name == null) return;
                ValidateAssetName(name);
                string destination = Path.Combine(current, name);
                if (Directory.Exists(path)) Directory.Move(path, destination);
                else File.Move(path, destination);
                Refresh();
                status.Text = "Renamed. Existing Resource references are not changed.";
            }
            catch (Exception ex) { Report(ex); }
        };
        assign.Click += (_, _) => {
            try {
                if (Explorer.SelectedItem is not ExplorerEntry { Instance: Resource resource })
                    throw new InvalidOperationException("Select a Resource in Explorer first.");
                string path = selectedPath() ?? throw new InvalidOperationException("Select a file to assign.");
                if (!File.Exists(path)) throw new FileNotFoundException("Select an existing file.", path);
                resource.FilePath = Path.GetFullPath(path);
                Properties.ShowInstance(scene, resource, scenePath);
                SetDirty(true);
                status.Text = $"Assigned {path}.";
            }
            catch (Exception ex) { Report(ex); }
        };
        clear.Click += (_, _) => {
            try {
                if (Explorer.SelectedItem is not ExplorerEntry { Instance: Resource resource })
                    throw new InvalidOperationException("Select a Resource in Explorer first.");
                resource.FilePath = "";
                Properties.ShowInstance(scene, resource, scenePath);
                SetDirty(true);
                status.Text = "Reference cleared.";
            }
            catch (Exception ex) { Report(ex); }
        };
        dialog.Activated += (_, _) => { try { Refresh(); } catch (Exception ex) { Report(ex); } };
        Refresh();
        await dialog.ShowDialog(this);
    }

    private static void ValidateAssetName(string name) {
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains('/') || name.Contains((char)92))
            throw new ArgumentException("Enter a valid file or folder name.");
    }

    private static async Task<string?> AskAssetNameAsync(Window owner, string title, string initial) {
        var input = new TextBox { Text = initial };
        var ok = new Button { Content = "OK", IsDefault = true };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        var dialog = new Window {
            Title = title, Width = 350, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel { Margin = new Thickness(12), Spacing = 8, Children = {
                input, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { ok, cancel } }
            } }
        };
        ok.Click += (_, _) => dialog.Close(input.Text);
        cancel.Click += (_, _) => dialog.Close();
        dialog.Opened += (_, _) => { input.Focus(); input.SelectAll(); };
        return await dialog.ShowDialog<string?>(owner);
    }

    private sealed record AssetEntry(string Path) {
        public override string ToString() => (Directory.Exists(Path) ? "[Folder] " : "") + System.IO.Path.GetFileName(Path);
    }
}
