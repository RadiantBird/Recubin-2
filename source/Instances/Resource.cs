namespace Recubin;

public class Resource : Instance {
    private string filePath = "";

    public string FilePath {
        get => filePath;
        set {
            ArgumentNullException.ThrowIfNull(value);
            if (value.Length != 0 && !Path.IsPathFullyQualified(value)) {
                throw new ArgumentException("FilePath must be absolute.", nameof(value));
            }
            filePath = value.Length == 0 ? "" : Path.GetFullPath(value);
        }
    }
}
