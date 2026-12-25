namespace Hangar.App.Services;

internal static class ErrorLog
{
    /// <summary>Appends to the log in the root, or to one in the temp folder when the root is unavailable.</summary>
    /// <returns>The file that was written; null when neither could be.</returns>
    public static string? Write(string rootDirectory, string text) =>
        TryAppend(Path.Combine(rootDirectory, "logs", "ui-unhandled.log"), text)
        ?? TryAppend(Path.Combine(Path.GetTempPath(), "hangar-ui-unhandled.log"), text);

    private static string? TryAppend(string path, string text)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.AppendAllText(path, $"[{DateTimeOffset.UtcNow:O}] {text}\n---\n");
            return path;
        }
        catch
        {
            // Best effort crash log
            return null;
        }
    }
}
