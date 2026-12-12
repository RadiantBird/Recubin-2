using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Numerics;
using System.Text;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace Recubin.Editor;

internal sealed partial class EditorWindow : Window {
    private readonly ObservableCollection<ExplorerEntry> roots = new();
    private readonly EditorHistory history = new();
    private Recubin.Application? scene;
    private Workspace? workspace;
    private User? previewUser;
    private string? scenePath;
    private Process? playback;
    private bool dirty;
    private bool discardConfirmed;
    private bool confirmingDiscard;
    private bool refreshing;
    private bool dockLeft;
    private bool tabbed;
    private bool explorerTabSelected;
    private double explorerWidth = 280;
    private GizmoMode gizmoMode = GizmoMode.Move;
    private bool localGizmoAxes;

    internal EditorWindow(string? initialPath, bool forceCpu) {
        InitializeComponent();
        Explorer.ItemsSource = roots;
        Viewport.ForceCpu = forceCpu;
        Viewport.StatusChanged += text => ViewportStatus.Text = text;
        Viewport.FpsChanged += text => ViewportFps.Text = text;
        Viewport.TemplateRequested += CreateTemplateScene;
        Viewport.GuiSelected += selected => {
            if (FindEntry(selected) is { } entry) Explorer.SelectedItem = entry;
        };
        Viewport.InstanceSelected += SelectFromViewport;
        Viewport.InstanceRightClicked += (instance, modifiers) => {
            SelectFromViewport(instance, modifiers);
            ShowInstanceContextMenu(Viewport);
        };
        Viewport.SelectionCleared += _ => Explorer.UnselectAll();
        Viewport.TransformCommitted += () => {
            SetDirty(true);
            Properties.RefreshValues();
        };
        Viewport.SpatialTransformCommitted += RecordSpatialTransform;
        Properties.Error += SetStatus;
        Properties.HistoryCommitted += (undo, redo) => history.Record("Edit property",
            () => { undo(); RefreshAfterHistory(); },
            () => { redo(); RefreshAfterHistory(); });
        Properties.Edited += owner => {
            SetDirty(true);
            if (roots.Count != 0) roots[0].Refresh();
            if (owner is Camera or User) UpdatePreview();
            Viewport.RequestFrame();
            SetStatus($"Updated {owner.Name}.");
        };
        Closing += async (_, e) => {
            if (!dirty || discardConfirmed) return;
            e.Cancel = true;
            if (await ConfirmDiscardAsync()) {
                discardConfirmed = true;
                Close();
            }
        };
        Instance.TreeChanged += TreeChanged;
        Deactivated += (_, _) => {
            Viewport.ClearInput();
            Viewport.CancelGizmo();
        };
        foreach (var checkbox in new[] { MoveSnap, RotateSnap, ResizeSnap }) {
            checkbox.IsCheckedChanged += (_, _) => ApplyGizmoSettings();
        }
        foreach (var input in new[] { MoveIncrement, RotateIncrement, ResizeIncrement }) {
            input.ValueChanged += (_, _) => ApplyGizmoSettings();
        }
        ApplyGizmoSettings();
        Closed += (_, _) => {
            Instance.TreeChanged -= TreeChanged;
            StopPlayback();
            Viewport.Dispose();
        };
        ApplyLayout(updateColumns: true);
        Opened += (_, _) => {
            if (initialPath != null) _ = LoadSceneAsync(initialPath);
        };
    }

    private async void OpenClicked(object? sender, RoutedEventArgs e) {
        OpenButton.IsEnabled = false;
        try {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions {
                Title = "Open Recubin Scene",
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("Recubin Scene") { Patterns = ["*.rcbn"] }]
            });
            if (files.Count == 0) return;
            if (files[0].TryGetLocalPath() is { } path) {
                if (await ConfirmDiscardAsync()) await LoadSceneAsync(path);
            }
            else SetStatus("Select a .rcbn file on the local filesystem.");
        }
        catch (Exception ex) {
            SetStatus(ex.Message);
        }
        finally {
            OpenButton.IsEnabled = true;
        }
    }

    private async void ReloadClicked(object? sender, RoutedEventArgs e) {
        if (scenePath != null && await ConfirmDiscardAsync()) await LoadSceneAsync(scenePath);
    }

    private async void PlayClicked(object? sender, RoutedEventArgs e) {
        if (playback != null) {
            PlayButton.IsEnabled = false;
            StopPlayback();
            return;
        }

        if (scenePath == null) return;
        if (dirty) {
            SetStatus("Save the scene before playing.");
            return;
        }

        try {
            var settings = Program.CreateChildStartInfo(Program.PlaybackChildArgument);
            settings.ArgumentList.Add(scenePath);
            settings.RedirectStandardError = true;
            using var child = Process.Start(settings) ?? throw new InvalidOperationException("Could not start the engine.");
            playback = child;
            PlayButton.Content = "Stop";
            SetStatus($"Playing {Path.GetFileName(scenePath)}.");

            var diagnostics = new StringBuilder();
            string? watchmanDiagnostic = null;
            while (await child.StandardError.ReadLineAsync() is { } line) {
                if (line.StartsWith("Watchman:", StringComparison.Ordinal)) watchmanDiagnostic = line;
                diagnostics.AppendLine(line);
            }
            await child.WaitForExitAsync();
            if (IsVisible) {
                string result = child.ExitCode == 0 ? "Playback ended." : $"Engine exited with code {child.ExitCode}.";
                if (child.ExitCode != 0 && diagnostics.Length != 0) {
                    SetStatus(result);
                    await ShowErrorReportAsync("Playback errors", "Engine playback failed. Full diagnostics:", diagnostics.ToString());
                } else if (watchmanDiagnostic != null) {
                    SetStatus($"{result} {watchmanDiagnostic}");
                    ToolTip.SetTip(Status, $"{result}{Environment.NewLine}{diagnostics}");
                } else {
                    SetStatus(diagnostics.Length == 0 ? result : $"{result} {diagnostics}");
                }
            }
        }
        catch (Exception ex) {
            if (IsVisible) SetStatus($"Playback failed: {ex.Message}");
        }
        finally {
            playback = null;
            PlayButton.Content = "Play";
            PlayButton.IsEnabled = scenePath != null;
        }
    }

    private void StopPlayback() {
        try {
            playback?.StandardInput.Close();
        }
        catch (IOException) {
            // The engine may already have exited.
        }
    }

    private async void SaveClicked(object? sender, RoutedEventArgs e) {
        if (scenePath != null) SaveScene(scenePath);
        else await PickSavePathAsync();
    }

    private async void SaveAsClicked(object? sender, RoutedEventArgs e) => await PickSavePathAsync();

    private async Task PickSavePathAsync() {
        if (scene == null) return;
        try {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions {
                Title = "Save Recubin Scene",
                SuggestedFileName = Path.GetFileName(scenePath) ?? "Untitled.rcbn",
                DefaultExtension = "rcbn",
                ShowOverwritePrompt = true,
                FileTypeChoices = [new FilePickerFileType("Recubin Scene") { Patterns = ["*.rcbn"] }]
            });
            if (file == null) return;
            if (file.TryGetLocalPath() is { } path) SaveScene(path);
            else SetStatus("Choose a local path for the scene.");
        }
        catch (Exception ex) {
            SetStatus($"Save failed: {ex.Message}");
        }
    }

    private void SaveScene(string path) {
        if (scene == null) return;
        try {
            new FileManager().Save(path, scene);
            scenePath = Path.GetFullPath(path);
            if ((Explorer.SelectedItem as ExplorerEntry)?.Instance is Resource resource) {
                Properties.ShowInstance(scene, resource, scenePath);
            }
            SetDirty(false);
            SetStatus($"Saved {Path.GetFileName(path)}.");
        }
        catch (Exception ex) {
            SetStatus($"Save failed: {ex.Message}");
        }
    }

    private void SetDirty(bool value) {
        dirty = value;
        DocumentName.Text = $"{Path.GetFileName(scenePath) ?? "Untitled"}{(dirty ? " *" : "")}";
        SaveButton.IsEnabled = SaveAsButton.IsEnabled = scene != null;
        ReloadButton.IsEnabled = scenePath != null;
        if (playback == null) PlayButton.IsEnabled = scenePath != null;
    }

    private async Task<bool> ConfirmDiscardAsync() {
        if (!dirty) return true;
        if (confirmingDiscard) return false;
        confirmingDiscard = true;
        try {
            var cancel = new Button { Content = "Cancel", IsCancel = true, IsDefault = true };
            var discard = new Button { Content = "Discard" };
            var dialog = new Window {
                Title = "Unsaved changes", Width = 340, SizeToContent = SizeToContent.Height,
                CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Content = new StackPanel {
                    Margin = new Avalonia.Thickness(16), Spacing = 12,
                    Children = {
                        new TextBlock { Text = "Discard unsaved changes to this scene?" },
                        new StackPanel {
                            Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8,
                            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                            Children = { cancel, discard }
                        }
                    }
                }
            };
            cancel.Click += (_, _) => dialog.Close(false);
            discard.Click += (_, _) => dialog.Close(true);
            return await dialog.ShowDialog<bool>(this);
        }
        finally {
            confirmingDiscard = false;
        }
    }

    private async Task LoadSceneAsync(string path) {
        try {
            ShowScene(new FileManager().Load(path), Path.GetFullPath(path));
        }
        catch (Exception ex) {
            SetStatus($"Could not load scene. {ex.Message}");
            await ShowErrorReportAsync("Scene load errors", "The scene contains errors and was not loaded.", ex.Message);
        }
    }

    private async Task ShowErrorReportAsync(string title, string description, string errors) {
        var copy = new Button { Content = "Copy all errors" };
        var close = new Button { Content = "Close", IsDefault = true, IsCancel = true };
        var dialog = new Window {
            Title = title,
            Width = 820,
            Height = 560,
            MinWidth = 520,
            MinHeight = 320,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new Grid {
                Margin = new Avalonia.Thickness(16),
                RowDefinitions = new RowDefinitions("Auto,*,Auto"),
                RowSpacing = 12,
                Children = {
                    new TextBlock { Text = $"{description} Copy the full report below." },
                    new TextBox {
                        [Grid.RowProperty] = 1,
                        Text = errors,
                        IsReadOnly = true,
                        AcceptsReturn = true,
                        TextWrapping = Avalonia.Media.TextWrapping.NoWrap,
                        [ScrollViewer.VerticalScrollBarVisibilityProperty] = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                        [ScrollViewer.HorizontalScrollBarVisibilityProperty] = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto
                    },
                    new StackPanel {
                        [Grid.RowProperty] = 2,
                        Orientation = Avalonia.Layout.Orientation.Horizontal,
                        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { copy, close }
                    }
                }
            }
        };
        copy.Click += async (_, _) => {
            try {
                var clipboard = TopLevel.GetTopLevel(dialog)?.Clipboard;
                if (clipboard == null) throw new InvalidOperationException("Clipboard is unavailable.");
                await clipboard.SetTextAsync(errors);
                copy.Content = "Copied";
            }
            catch (Exception ex) {
                SetStatus($"Could not copy errors: {ex.Message}");
            }
        };
        close.Click += (_, _) => dialog.Close();
        await dialog.ShowDialog(this);
    }

    private void CreateTemplateScene() {
        if (scene != null) return;

        var template = new Recubin.Application { Name = "Application" };
        var templateWorkspace = new Workspace { Name = "Workspace", Parent = template };
        _ = new Cube {
            Name = "Baseplate",
            Size = new Vector3(2048, 32, 2048),
            Position = new Vector3(0, -16, 0),
            Color = new Color3(0.45f, 0.5f, 0.45f),
            Anchored = true,
            Parent = templateWorkspace
        };
        var lighting = new Lighting { Parent = templateWorkspace };
        _ = new DirectionalLight { Name = "Sun", Direction = new Vector3(-0.4f, -0.8f, -0.5f), Parent = lighting };
        var camera = new Camera { Name = "Camera", Parent = template };
        var position = new Vector3(24, 18, 32);
        Matrix4x4.Invert(Matrix4x4.CreateLookAt(position, Vector3.Zero, Vector3.UnitY), out var world);
        camera.CFrame = new CFrame(position, Quaternion.CreateFromRotationMatrix(world));
        _ = new User(camera) { Name = "User", Parent = template };

        ShowScene(template, null);
        roots[0].IsExpanded = true;
        roots[0].Children.First(entry => entry.Instance == templateWorkspace).IsExpanded = true;
    }

    private void ShowScene(Recubin.Application loaded, string? path) {
        history.Clear();
        var workspaces = loaded.Children.Values.OfType<Workspace>().ToArray();
        workspace = workspaces.Length == 1 ? workspaces[0] : null;
        var sceneUser = loaded.Children.Values.OfType<User>().FirstOrDefault();
        var sceneCamera = sceneUser?.Camera ?? loaded.Children.Values.OfType<Camera>().FirstOrDefault();
        var camera = new Camera();
        if (sceneCamera != null) {
            camera.CFrame = sceneCamera.WorldCFrame;
            camera.Mode = CameraMode.Free;
            camera.MoveSpeed = sceneCamera.MoveSpeed;
            camera.RotationSpeed = sceneCamera.RotationSpeed;
            camera.LocalRotationOption = sceneCamera.LocalRotationOption;
        }
        previewUser = new User(camera) {
            Character = sceneUser?.Character,
            UpVector = sceneUser?.UpVector ?? Vector3.UnitY,
            GravityCenter = sceneUser?.GravityCenter
        };

        scene = loaded;
        scenePath = path;
        roots.Clear();
        roots.Add(new ExplorerEntry(loaded));
        SetDirty(path == null);
        Properties.ShowInstance(scene, null, scenePath);
        FrameButton.IsEnabled = workspace != null;
        Viewport.SetScene(workspace, previewUser);
        if (workspace != null) {
            if (sceneCamera == null) FrameInstance(workspace);
            SetStatus(path == null ? "Template scene created. Save to choose a file." :
                "Scene loaded. Click the viewport to control the camera.");
        } else {
            SetStatus("Viewport requires exactly one Workspace under Application.");
        }
    }

    private void SetStatus(string message) {
        Status.Text = message;
        ToolTip.SetTip(Status, message);
    }

    private void TreeChanged(Instance? oldParent, Instance? newParent) {
        if (!BelongsToScene(oldParent) && !BelongsToScene(newParent)) return;
        if (refreshing) return;
        refreshing = true;
        Dispatcher.UIThread.Post(() => {
            refreshing = false;
            if (roots.Count == 0) return;
            roots[0].Refresh();
            Viewport.RequestFrame();
        });
    }

    private bool BelongsToScene(Instance? instance) {
        for (var node = instance; node != null; node = node.Parent) {
            if (ReferenceEquals(node, scene)) return true;
        }
        return false;
    }

    private void ExplorerSelectionChanged(object? sender, SelectionChangedEventArgs e) {
        var entries = Explorer.SelectedItems.OfType<ExplorerEntry>().ToArray();
        var primary = Explorer.SelectedItem as ExplorerEntry;
        if (primary == null || !entries.Contains(primary)) primary = entries.LastOrDefault();
        Viewport.SetSelection(entries.Select(entry => entry.Instance), primary?.Instance);
        Viewport.SetGuiTarget(primary?.Instance as GuiObject);
        Properties.ShowInstance(scene, primary?.Instance, scenePath);
        if (entries.Length == 1 && primary != null) SetStatus($"{primary.Name}  ·  {primary.ClassName}");
        else if (entries.Length > 1) SetStatus($"{entries.Length} instances selected.");
    }

    private ExplorerEntry? FindEntry(Instance instance) {
        if (roots.Count == 0) return null;
        ExplorerEntry? Find(ExplorerEntry entry) {
            if (entry.Instance == instance) return entry;
            foreach (var child in entry.Children) {
                if (Find(child) is { } found) { entry.IsExpanded = true; return found; }
            }
            return null;
        }
        return Find(roots[0]);
    }

    private void SelectFromViewport(Instance instance, KeyModifiers modifiers) {
        var selected = Explorer.SelectedItems.OfType<ExplorerEntry>().Select(entry => entry.Instance).ToList();
        bool control = (modifiers & KeyModifiers.Control) != 0;
        bool shift = (modifiers & KeyModifiers.Shift) != 0;
        if (control) {
            if (selected.Contains(instance)) selected.Remove(instance);
            else selected.Add(instance);
        } else if (shift) {
            if (!selected.Contains(instance)) selected.Add(instance);
        } else if (!selected.Contains(instance)) {
            selected.Clear();
            selected.Add(instance);
        }
        SetExplorerSelection(selected, selected.Contains(instance) ? instance : selected.LastOrDefault());
    }

    private void SetExplorerSelection(IEnumerable<Instance> instances, Instance? primary) {
        var entries = instances.Distinct().Select(FindEntry).Where(entry => entry != null).Cast<ExplorerEntry>().ToList();
        if (primary != null && FindEntry(primary) is { } primaryEntry) {
            entries.Remove(primaryEntry);
            entries.Add(primaryEntry);
        }
        Explorer.SelectedItems.Clear();
        foreach (var entry in entries) Explorer.SelectedItems.Add(entry);
        if (entries.Count == 0) Explorer.UnselectAll();
    }

    private void ExplorerPointerReleased(object? sender, PointerReleasedEventArgs e) {
        if (e.InitialPressMouseButton != Avalonia.Input.MouseButton.Right) return;
        for (Control? current = e.Source as Control; current != null && current != Explorer; current = current.Parent as Control) {
            if (current is not TreeViewItem { DataContext: ExplorerEntry entry }) continue;
            if (!Explorer.SelectedItems.Contains(entry)) SetExplorerSelection([entry.Instance], entry.Instance);
            ShowInstanceContextMenu(Explorer);
            e.Handled = true;
            return;
        }
    }

    private void ShowInstanceContextMenu(Control target) {
        var menu = new ContextMenu { Placement = PlacementMode.Pointer, PlacementTarget = target };
        var add = new MenuItem { Header = "Add Instance", IsEnabled = Explorer.SelectedItems.Count == 1 };
        add.Click += AddInstanceClicked;
        var frame = new MenuItem { Header = "Frame Selection" };
        frame.Click += (_, _) => FrameSelectedInstances();
        var delete = new MenuItem { Header = "Delete", IsEnabled = Explorer.SelectedItems.Count > 0 };
        delete.Click += DeleteSelectedClicked;
        menu.Items.Add(add);
        menu.Items.Add(frame);
        menu.Items.Add(new Separator());
        menu.Items.Add(delete);
        menu.Open(target);
    }

    private void DeleteSelectedClicked(object? sender, RoutedEventArgs e) => DeleteSelectedInstances();

    private void DeleteSelectedInstances() {
        var selected = Explorer.SelectedItems.OfType<ExplorerEntry>().Select(entry => entry.Instance).Distinct().ToArray();
        if (selected.Length == 0 || scene == null) return;
        if (selected.Contains(scene)) {
            SetStatus("The Application root cannot be deleted.");
            return;
        }
        var rootsToDelete = selected.Where(instance => !selected.Any(parent => parent != instance && IsDescendant(instance, parent))).ToArray();
        var removed = rootsToDelete.Select(instance => (Instance: instance, Parent: instance.Parent!)).ToArray();
        foreach (var item in removed) item.Instance.Parent = null;
        history.Record("Delete instances",
            () => {
                foreach (var item in removed) item.Instance.Parent = item.Parent;
                RefreshAfterHistory();
                SetExplorerSelection(removed.Select(item => item.Instance), removed[^1].Instance);
            },
            () => {
                foreach (var item in removed) item.Instance.Parent = null;
                RefreshAfterHistory();
                Explorer.UnselectAll();
            });
        RefreshAfterHistory();
        Explorer.UnselectAll();
        SetStatus($"Deleted {rootsToDelete.Length} instance{(rootsToDelete.Length == 1 ? "" : "s")}.");
    }

    private static bool IsDescendant(Instance instance, Instance ancestor) {
        for (var parent = instance.Parent; parent != null; parent = parent.Parent) if (parent == ancestor) return true;
        return false;
    }

    private void EditorKeyDown(object? sender, KeyEventArgs e) {
        if (e.Handled || e.Source is TextBox or NumericUpDown) return;
        bool control = (e.KeyModifiers & KeyModifiers.Control) != 0;
        bool shift = (e.KeyModifiers & KeyModifiers.Shift) != 0;
        if (control && (e.KeyModifiers & (KeyModifiers.Alt | KeyModifiers.Meta)) == 0 && e.Key == Avalonia.Input.Key.Z) {
            string? action = shift ? history.Redo() : history.Undo();
            if (action != null) SetStatus($"{(shift ? "Redid" : "Undid")} {action}.");
            e.Handled = true;
            return;
        }
        if ((e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta)) != 0) return;
        if (e.Key == Avalonia.Input.Key.Back) {
            DeleteSelectedInstances();
            e.Handled = true;
        } else if (e.Key == Avalonia.Input.Key.F) {
            FrameSelectedInstances();
            e.Handled = true;
        }
    }

    private void RecordSpatialTransform(SpatialTransformSnapshot before, SpatialTransformSnapshot after) {
        history.Record("Transform",
            () => ApplyHistoryTransform(before),
            () => ApplyHistoryTransform(after));
    }

    private void ApplyHistoryTransform(SpatialTransformSnapshot snapshot) {
        snapshot.Apply();
        if (snapshot.Targets.Any(target => target is Camera)) UpdatePreview();
        RefreshAfterHistory();
    }

    private void RefreshAfterHistory() {
        if (scene != null && roots.Count != 0) roots[0].Refresh();
        if (Explorer.SelectedItems.OfType<ExplorerEntry>().Any(entry => entry.Instance is Camera)) UpdatePreview();
        Properties.RefreshValues();
        SetDirty(true);
        Viewport.RequestFrame();
    }

    private void FrameSelectedInstances() {
        var selected = Explorer.SelectedItems.OfType<ExplorerEntry>().Select(entry => entry.Instance).ToArray();
        if (selected.Length > 0) FrameInstances(selected);
        else if (workspace != null) FrameInstance(workspace);
    }

    private void MoveGizmoClicked(object? sender, RoutedEventArgs e) => SetGizmoMode(GizmoMode.Move);
    private void RotateGizmoClicked(object? sender, RoutedEventArgs e) => SetGizmoMode(GizmoMode.Rotate);
    private void ResizeGizmoClicked(object? sender, RoutedEventArgs e) => SetGizmoMode(GizmoMode.Resize);

    private void SetGizmoMode(GizmoMode mode) {
        gizmoMode = mode;
        ApplyGizmoSettings();
        if (mode == GizmoMode.Resize && !Explorer.SelectedItems.OfType<ExplorerEntry>()
            .Any(entry => GizmoTransform.CanResize(entry.Instance as Spatial))) {
            SetStatus("Select an instance with a positive Size to resize it.");
        }
    }

    private void GizmoSpaceClicked(object? sender, RoutedEventArgs e) {
        localGizmoAxes = !localGizmoAxes;
        ApplyGizmoSettings();
    }

    private void ApplyGizmoSettings() {
        MoveGizmoButton.Classes.Set("active", gizmoMode == GizmoMode.Move);
        RotateGizmoButton.Classes.Set("active", gizmoMode == GizmoMode.Rotate);
        ResizeGizmoButton.Classes.Set("active", gizmoMode == GizmoMode.Resize);
        GizmoSpaceButton.Content = localGizmoAxes ? "Local" : "World";
        GizmoSpaceButton.Classes.Set("active", localGizmoAxes);
        var (enabled, increment) = gizmoMode switch {
            GizmoMode.Rotate => (RotateSnap.IsChecked, RotateIncrement.Value ?? 15m),
            GizmoMode.Resize => (ResizeSnap.IsChecked, ResizeIncrement.Value ?? 1m),
            _ => (MoveSnap.IsChecked, MoveIncrement.Value ?? 1m)
        };
        Viewport.SetGizmoSettings(new GizmoSettings(gizmoMode, localGizmoAxes, enabled == true ? (float)increment : 0));
    }

    private void FrameClicked(object? sender, RoutedEventArgs e) {
        FrameSelectedInstances();
    }

    private void UpdatePreview() {
        if (scene == null || previewUser?.Camera is not { } view) return;
        var user = scene.Children.Values.OfType<User>().FirstOrDefault();
        var authored = user?.Camera ?? scene.Children.Values.OfType<Camera>().FirstOrDefault();
        if (authored != null) {
            view.CFrame = authored.WorldCFrame;
            view.Mode = CameraMode.Free;
            view.MoveSpeed = authored.MoveSpeed;
            view.RotationSpeed = authored.RotationSpeed;
            view.LocalRotationOption = authored.LocalRotationOption;
        }
        previewUser.Character = user?.Character;
        previewUser.UpVector = user?.UpVector ?? Vector3.UnitY;
        previewUser.GravityCenter = user?.GravityCenter;
        previewUser.ResetCameraOrbit();
    }

    private void FrameInstance(Instance instance) => FrameInstances([instance]);

    private void FrameInstances(IEnumerable<Instance> instances) {
        if (previewUser is not { Camera: { } camera } user) return;
        Instance[] targets = instances.ToArray();
        Vector3 min = new(float.PositiveInfinity), max = new(float.NegativeInfinity);
        void Measure(Instance node) {
            if (node is BaseCube cube) {
                var radius = new Vector3(cube.Size.Length() * 0.5f);
                min = Vector3.Min(min, cube.WorldPosition - radius);
                max = Vector3.Max(max, cube.WorldPosition + radius);
            }
            foreach (var child in node.Children.Values) Measure(child);
        }
        foreach (var instance in targets) Measure(instance);
        var fallback = targets.OfType<Spatial>().FirstOrDefault()?.WorldPosition ?? Vector3.Zero;
        var center = float.IsFinite(min.X) ? (min + max) * 0.5f : fallback;
        float distance = float.IsFinite(min.X) ? Math.Max(4, Vector3.Distance(min, max) * 1.1f) : 5;
        var offset = Vector3.Normalize(new Vector3(1, 0.65f, 1)) * distance;
        var view = Matrix4x4.CreateLookAt(center + offset, center, Vector3.UnitY);
        Matrix4x4.Invert(view, out var world);
        camera.CFrame = new CFrame(center + offset, Quaternion.CreateFromRotationMatrix(world));
        user.ResetCameraOrbit();
        Viewport.RequestFrame();
    }

    private void DockLeftClicked(object? sender, RoutedEventArgs e) => SetLayout(true, false);
    private void DockRightClicked(object? sender, RoutedEventArgs e) => SetLayout(false, false);
    private void TabsClicked(object? sender, RoutedEventArgs e) => SetLayout(dockLeft, true);
    private void ViewportTabClicked(object? sender, RoutedEventArgs e) { explorerTabSelected = false; ApplyLayout(false); }
    private void ExplorerTabClicked(object? sender, RoutedEventArgs e) { explorerTabSelected = true; ApplyLayout(false); }

    private void SetLayout(bool left, bool tabs) {
        if (!tabbed) {
            double width = Panels.ColumnDefinitions[dockLeft ? 0 : 2].ActualWidth;
            if (width >= 160) explorerWidth = width;
        }
        dockLeft = left;
        tabbed = tabs;
        explorerTabSelected = false;
        ApplyLayout(true);
    }

    private void ApplyLayout(bool updateColumns) {
        if (updateColumns) {
            Panels.ColumnDefinitions[0].MinWidth = 0;
            Panels.ColumnDefinitions[2].MinWidth = 0;
            Panels.ColumnDefinitions[0].Width = dockLeft && !tabbed ? new GridLength(explorerWidth) : GridLength.Star;
            Panels.ColumnDefinitions[1].Width = new GridLength(tabbed ? 0 : 5);
            Panels.ColumnDefinitions[2].Width = tabbed ? new GridLength(0) : dockLeft ? GridLength.Star : new GridLength(explorerWidth);
            if (!tabbed) {
                Panels.ColumnDefinitions[dockLeft ? 0 : 2].MinWidth = 170;
                Panels.ColumnDefinitions[dockLeft ? 2 : 0].MinWidth = 260;
            }
        }
        Grid.SetColumn(ViewportPane, tabbed || !dockLeft ? 0 : 2);
        Grid.SetColumn(ExplorerPane, tabbed || dockLeft ? 0 : 2);
        TabBar.IsVisible = tabbed;
        Splitter.IsVisible = !tabbed;
        ViewportPane.IsVisible = !tabbed || !explorerTabSelected;
        ExplorerPane.IsVisible = !tabbed || explorerTabSelected;
        DockLeftButton.Classes.Set("active", !tabbed && dockLeft);
        DockRightButton.Classes.Set("active", !tabbed && !dockLeft);
        TabsButton.Classes.Set("active", tabbed);
        ViewportTab.Classes.Set("active", !explorerTabSelected);
        ExplorerTab.Classes.Set("active", explorerTabSelected);
        Viewport.SetActive(ViewportPane.IsVisible);
    }
}

internal sealed class ExplorerEntry : INotifyPropertyChanged {
    public Instance Instance { get; }
    public string Name => Instance.Name;
    public string ClassName => Instance.GetType().Name;
    public string ClassLabel => Name == ClassName ? "" : ClassName;
    private bool isExpanded;
    public bool IsExpanded {
        get => isExpanded;
        set {
            if (isExpanded == value) return;
            isExpanded = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsExpanded)));
        }
    }
    public ObservableCollection<ExplorerEntry> Children { get; } = new();
    public event PropertyChangedEventHandler? PropertyChanged;

    internal ExplorerEntry(Instance instance) {
        Instance = instance;
        IsExpanded = instance is Recubin.Application or Workspace;
        Refresh();
    }

    internal void Refresh() {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ClassLabel)));
        var existing = Children.ToDictionary(entry => entry.Instance);
        int index = 0;
        foreach (var child in Instance.Children.Values) {
            if (existing.Remove(child, out var entry)) {
                entry.Refresh();
                int oldIndex = Children.IndexOf(entry);
                if (oldIndex != index) Children.Move(oldIndex, index);
            } else {
                Children.Insert(index, new ExplorerEntry(child));
            }
            index++;
        }
        while (Children.Count > index) Children.RemoveAt(Children.Count - 1);
    }
}
