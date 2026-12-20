using System.Text;

namespace Transmissao.Core.Logging;

/// <summary>Logger simples em arquivo, thread-safe, com rotação diária.</summary>
public static class Log
{
    private static readonly object Gate = new();
    private static string? _directory;

    public static void Initialize(string directory)
    {
        Directory.CreateDirectory(directory);
        _directory = directory;
        foreach (var old in Directory.GetFiles(directory, "*.log")
                     .Where(f => File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddDays(-7)))
        {
            try { File.Delete(old); } catch { /* ignora */ }
        }
    }

    public static void Info(string message) => Write("INFO", message, null);
    public static void Warn(string message, Exception? ex = null) => Write("WARN", message, ex);
    public static void Error(string message, Exception? ex = null) => Write("ERRO", message, ex);

    private static void Write(string level, string message, Exception? ex)
    {
        var line = new StringBuilder()
            .Append(DateTime.Now.ToString("HH:mm:ss.fff")).Append(' ')
            .Append(level).Append(' ')
            .Append(message);
        if (ex != null) line.Append(" | ").Append(ex.GetType().Name).Append(": ").Append(ex.Message);
        var text = line.ToString();
        System.Diagnostics.Debug.WriteLine(text);
        if (_directory == null) return;
        lock (Gate)
        {
            try
            {
                File.AppendAllText(Path.Combine(_directory, $"{DateTime.Now:yyyy-MM-dd}.log"),
                    text + Environment.NewLine + (ex != null ? ex + Environment.NewLine : ""));
            }
            catch { /* logging nunca derruba o app */ }
        }
    }
}
