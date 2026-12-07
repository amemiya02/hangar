using System.Runtime.InteropServices;
using System.Text;
using Hangar.Core.Runtime;

namespace Hangar.Core.Security;

/// <summary>
/// Mark of the Web (MOTW) NTFS Alternate Data Stream (Zone.Identifier) compliance manager.
/// Non-negotiable policy: Zone.Identifier ADS is ONLY removed after verification passes AND
/// the user explicitly confirms installation.
/// </summary>
public static partial class MotwManager
{
    private const string ZoneStreamSuffix = ":Zone.Identifier";

    [LibraryImport("kernel32.dll", EntryPoint = "DeleteFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteFileNative(string lpFileName);

    public static bool HasMotw(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return false;
        }

        string adsPath = Path.GetFullPath(filePath) + ZoneStreamSuffix;
        try
        {
            using var _ = File.Open(adsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static void ApplyInternetZoneMotw(string filePath, string? hostUrl = null, string? referrerUrl = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        string adsPath = Path.GetFullPath(filePath) + ZoneStreamSuffix;

        var sb = new StringBuilder();
        sb.AppendLine("[ZoneTransfer]");
        sb.AppendLine("ZoneId=3");
        if (!string.IsNullOrWhiteSpace(referrerUrl))
        {
            sb.Append("ReferrerUrl=").AppendLine(referrerUrl);
        }

        if (!string.IsNullOrWhiteSpace(hostUrl))
        {
            sb.Append("HostUrl=").AppendLine(hostUrl);
        }

        File.WriteAllText(adsPath, sb.ToString(), new UTF8Encoding(false));
    }

    /// <summary>
    /// Removes Zone.Identifier ADS ONLY when userConfirmed == true.
    /// Never traverses NTFS reparse points when clearing a directory.
    /// </summary>
    public static bool ClearMotwIfConfirmed(string path, bool userConfirmed)
    {
        if (!userConfirmed || string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        string fullPath = Path.GetFullPath(path);
        if (File.Exists(fullPath))
        {
            return TryDeleteZoneStream(fullPath);
        }

        if (!Directory.Exists(fullPath))
        {
            return false;
        }

        bool clearedAny = false;
        var queue = new Queue<string>();
        queue.Enqueue(fullPath);

        while (queue.Count > 0)
        {
            string dir = queue.Dequeue();
            foreach (string entry in Directory.EnumerateFileSystemEntries(dir))
            {
                if (ReparsePointManager.IsReparsePoint(entry))
                {
                    continue;
                }

                if (ReparsePointManager.IsDirectory(entry))
                {
                    queue.Enqueue(entry);
                }
                else if (TryDeleteZoneStream(entry))
                {
                    clearedAny = true;
                }
            }
        }

        return clearedAny;
    }

    private static bool TryDeleteZoneStream(string filePath)
    {
        string adsPath = filePath + ZoneStreamSuffix;
        return DeleteFileNative(adsPath);
    }
}
