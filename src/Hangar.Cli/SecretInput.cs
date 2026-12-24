using System.Text;

namespace Hangar.Cli;

/// <summary>Reads a secret without leaving it in the shell history or on the screen.</summary>
public static class SecretInput
{
    /// <returns>The trimmed secret, or null when nothing was given.</returns>
    public static string? ReadPiped(TextReader input)
    {
        ArgumentNullException.ThrowIfNull(input);
        return NullIfEmpty(input.ReadToEnd().Trim().Trim('\uFEFF'));
    }

    /// <param name="readKey">Returns the next key without echoing it.</param>
    /// <returns>The trimmed secret, or null when nothing was given.</returns>
    public static string? ReadTyped(Func<ConsoleKeyInfo> readKey)
    {
        ArgumentNullException.ThrowIfNull(readKey);
        var secret = new StringBuilder();
        while (true)
        {
            ConsoleKeyInfo key = readKey();
            if (key.Key == ConsoleKey.Enter)
            {
                return NullIfEmpty(secret.ToString().Trim());
            }

            if (key.Key == ConsoleKey.Backspace)
            {
                secret.Length = Math.Max(0, secret.Length - 1);
            }
            else if (!char.IsControl(key.KeyChar))
            {
                secret.Append(key.KeyChar);
            }
        }
    }

    private static string? NullIfEmpty(string value) => value.Length == 0 ? null : value;
}
