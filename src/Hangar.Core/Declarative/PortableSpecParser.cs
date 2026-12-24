using System.Diagnostics.CodeAnalysis;
using Hangar.Core.Domain;

namespace Hangar.Core.Declarative;

/// <summary>Reads the shim and asset match values that users type in the CLI and the app.</summary>
public static class PortableSpecParser
{
    /// <summary>Parses <c>name=relative\path.exe</c>, optionally followed by <c>:gui</c> or <c>:cli</c>.</summary>
    public static bool TryParseShim(string spec, [NotNullWhen(true)] out ShimDefinition? shim)
    {
        ArgumentNullException.ThrowIfNull(spec);
        shim = null;
        string[] parts = spec.Split('=', 2, StringSplitOptions.TrimEntries);
        if (parts.Length != 2)
        {
            return false;
        }

        string target = parts[1];
        var subsystem = ShimSubsystem.Cli;
        if (target.EndsWith(":gui", StringComparison.OrdinalIgnoreCase))
        {
            subsystem = ShimSubsystem.Gui;
            target = target[..^4].TrimEnd();
        }
        else if (target.EndsWith(":cli", StringComparison.OrdinalIgnoreCase))
        {
            target = target[..^4].TrimEnd();
        }

        if (target.Length == 0 || !IsValidShimName(parts[0]))
        {
            return false;
        }

        shim = new ShimDefinition(parts[0], target, null, subsystem);
        return true;
    }

    /// <summary>A rule given without a mode is a regular expression, because the heuristic mode would ignore it.</summary>
    public static AssetMatchMode ResolveMatchMode(string? rule, AssetMatchMode requestedMode) =>
        string.IsNullOrWhiteSpace(rule)
            ? AssetMatchMode.Heuristic
            : requestedMode == AssetMatchMode.Heuristic ? AssetMatchMode.Regex : requestedMode;

    private static bool IsValidShimName(string name)
    {
        try
        {
            return HangarPaths.NormalizeShimName(name).Length > 0;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
