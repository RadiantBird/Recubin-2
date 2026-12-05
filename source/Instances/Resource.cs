namespace Recubin;

public class Resource : Instance {
    private string filePath = "";

    protected virtual void OnFilePathChanging() { }

    public string FilePath {
        get => filePath;
        set {
            ArgumentNullException.ThrowIfNull(value);
            if (value.Length != 0 && !Path.IsPathFullyQualified(value)) {
                throw new ArgumentException("FilePath must be absolute.", nameof(value));
            }
            string path = value.Length == 0 ? "" : Path.GetFullPath(value);
            if (path == filePath) return;
            OnFilePathChanging();
            filePath = path;
        }
    }
}
