using System.Runtime.InteropServices;
using Hangar.Core.Domain;
using Windows.Win32;
using Windows.Win32.System.Com;
using Windows.Win32.UI.Shell;

namespace Hangar.Core.Runtime;

/// <summary>
/// Creates and cleans up Start Menu .lnk shortcuts via native Win32 IShellLinkW / IPersistFile COM interfaces,
/// pointing to current\&lt;executable&gt;.exe so upgrades never break shortcuts.
/// </summary>
public sealed class ShellLinkService(HangarPaths paths)
{
    public unsafe string CreateShortcut(
        string shortcutName,
        string targetExecutablePath,
        string? arguments = null,
        string? workingDirectory = null,
        string? iconPath = null,
        string? description = null,
        string? targetDirectoryOverride = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(shortcutName);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetExecutablePath);

        string safeName = SanitizeShortcutName(shortcutName);
        string shortcutDir = string.IsNullOrWhiteSpace(targetDirectoryOverride)
            ? paths.StartMenuProgramsDirectory
            : Path.GetFullPath(targetDirectoryOverride);
        Directory.CreateDirectory(shortcutDir);

        string lnkPath = Path.Combine(shortcutDir, safeName.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)
            ? safeName
            : safeName + ".lnk");

        string fullTarget = Path.GetFullPath(targetExecutablePath);
        string workDir = string.IsNullOrWhiteSpace(workingDirectory)
            ? (Path.GetDirectoryName(fullTarget) ?? paths.RootDirectory)
            : Path.GetFullPath(workingDirectory);

        // Ensure STA or MTA COM initialization on current thread (tolerate RPC_E_CHANGED_MODE).
        var hrInit = PInvoke.CoInitializeEx(null, COINIT.COINIT_APARTMENTTHREADED);
        bool shouldUninit = hrInit.Succeeded;

        try
        {
            Guid clsidShellLink = typeof(ShellLink).GUID;
            Guid iidShellLinkW = typeof(IShellLinkW).GUID;

            var hrCreate = PInvoke.CoCreateInstance(
                &clsidShellLink,
                null,
                CLSCTX.CLSCTX_INPROC_SERVER,
                &iidShellLinkW,
                out object? rawObj);
            hrCreate.ThrowOnFailure();

            var shellLink = (IShellLinkW)rawObj!;
            try
            {
                shellLink.SetPath(fullTarget);
                shellLink.SetWorkingDirectory(workDir);

                if (!string.IsNullOrWhiteSpace(arguments))
                {
                    shellLink.SetArguments(arguments);
                }

                if (!string.IsNullOrWhiteSpace(description))
                {
                    shellLink.SetDescription(description);
                }

                string effectiveIcon = string.IsNullOrWhiteSpace(iconPath) ? fullTarget : Path.GetFullPath(iconPath);
                shellLink.SetIconLocation(effectiveIcon, 0);

                var persistFile = (IPersistFile)shellLink;
                persistFile.Save(lnkPath, true);
            }
            finally
            {
                Marshal.ReleaseComObject(shellLink);
            }
        }
        finally
        {
            if (shouldUninit)
            {
                PInvoke.CoUninitialize();
            }
        }

        return lnkPath;
    }

    public unsafe (string? TargetPath, string? Arguments, string? WorkingDirectory) ReadShortcut(string lnkPath)
    {
        if (!File.Exists(lnkPath))
        {
            return (null, null, null);
        }

        var hrInit = PInvoke.CoInitializeEx(null, COINIT.COINIT_APARTMENTTHREADED);
        bool shouldUninit = hrInit.Succeeded;
        try
        {
            Guid clsidShellLink = typeof(ShellLink).GUID;
            Guid iidShellLinkW = typeof(IShellLinkW).GUID;

            var hrCreate = PInvoke.CoCreateInstance(
                &clsidShellLink,
                null,
                CLSCTX.CLSCTX_INPROC_SERVER,
                &iidShellLinkW,
                out object? rawObj);
            hrCreate.ThrowOnFailure();

            var shellLink = (IShellLinkW)rawObj!;
            try
            {
                var persistFile = (IPersistFile)shellLink;
                persistFile.Load(lnkPath, STGM.STGM_READ);

                char[] pathBuf = new char[1024];
                char[] argsBuf = new char[1024];
                char[] wdBuf = new char[1024];

                fixed (char* pPath = pathBuf)
                fixed (char* pArgs = argsBuf)
                fixed (char* pWd = wdBuf)
                {
                    shellLink.GetPath(pPath, pathBuf.Length, null, 0);
                    shellLink.GetArguments(pArgs, argsBuf.Length);
                    shellLink.GetWorkingDirectory(pWd, wdBuf.Length);
                }

                return (
                    TrimNulls(pathBuf),
                    TrimNulls(argsBuf),
                    TrimNulls(wdBuf));
            }
            finally
            {
                Marshal.ReleaseComObject(shellLink);
            }
        }
        finally
        {
            if (shouldUninit)
            {
                PInvoke.CoUninitialize();
            }
        }
    }

    public void RemoveShortcut(string shortcutPath)
    {
        if (!string.IsNullOrWhiteSpace(shortcutPath) && File.Exists(shortcutPath))
        {
            File.Delete(shortcutPath);
        }
    }

    private static string SanitizeShortcutName(string name)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        string cleaned = new(name.Trim().Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c).ToArray());
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            throw new ArgumentException($"Invalid shortcut name: '{name}'.", nameof(name));
        }

        return cleaned;
    }

    private static string TrimNulls(char[] buffer)
    {
        int idx = Array.IndexOf(buffer, '\0');
        return idx >= 0 ? new string(buffer, 0, idx) : new string(buffer);
    }
}
