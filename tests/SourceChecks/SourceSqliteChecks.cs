using Recubin;

internal static class SourceSqliteChecks {
    internal static void Run(string directory) {
        string scriptPath = Path.Combine(directory, "SqliteSource.cs");
        File.WriteAllText(scriptPath, """
            using Microsoft.Data.Sqlite;
            using Recubin;
            using System.Threading;
            public static class Source {
                public static void Run(Workspace workspace, CancellationToken cancellationToken) {
                    using var db = new SqliteConnection("Data Source=:memory:");
                    db.Open();
                    using var command = db.CreateCommand();
                    command.CommandText = "CREATE TABLE sample (value INTEGER); INSERT INTO sample VALUES (1);";
                    command.ExecuteNonQuery();
                    _ = new Instance { Name = "SqliteSourceReady", Parent = workspace };
                }
            }
            """);

        var app = new Application();
        var workspace = new Workspace { Name = "Workspace", Parent = app };
        var source = new Source { Name = "SqliteSource", FilePath = scriptPath, Parent = workspace };
        app.Scheduler.Begin();
        source.Start(app, workspace, CancellationToken.None);
        app.Scheduler.BeginFrame();
        app.Scheduler.Resume();
        if (!workspace.Children.ContainsKey("SqliteSourceReady"))
            throw new InvalidOperationException("Dynamic C# Source could not compile and use Microsoft.Data.Sqlite.");
        Console.WriteLine("Dynamic C# Source can use SQLite.");
    }
}
