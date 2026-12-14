using Microsoft.Data.Sqlite;

namespace EraTrans.v2.Tests;

internal sealed class TestTempScope : IDisposable
{
    public string Dir { get; }
    public string Root => Path.Combine(Dir, "game");
    public string OutDir => Path.Combine(Dir, "out");
    public string DbPath => Path.Combine(Dir, "eraloc.db");

    public TestTempScope(string prefix = "eraloc_test_")
    {
        Dir = Path.Combine(Path.GetTempPath(), $"{prefix}{Guid.NewGuid():N}");
        Directory.CreateDirectory(Dir);
    }

    public string CreateSubDir(string name)
    {
        string path = Path.Combine(Dir, name);
        Directory.CreateDirectory(path);
        return path;
    }

    public void Dispose()
    {
        try { SqliteConnection.ClearAllPools(); } catch { }
        try { if (Directory.Exists(Dir)) Directory.Delete(Dir, recursive: true); } catch { }
    }
}
