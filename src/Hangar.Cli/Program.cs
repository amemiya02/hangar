using System.CommandLine;
using System.CommandLine.Parsing;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Hangar.Cli;
using Hangar.Core.Declarative;
using Hangar.Core.Discovery;
using Hangar.Core.Domain;
using Hangar.Core.Localization;
using Hangar.Core.Networking;
using Hangar.Core.Orchestration;
using Hangar.Core.Persistence;
using Hangar.Core.Runtime;
using Hangar.Core.Security;
using Hangar.Providers.Scoop;
using Microsoft.Extensions.DependencyInjection;

Console.OutputEncoding = Encoding.UTF8;
HangarLocalizer.InitializeFromEnvironmentAndSetting(PreParseLangArg(args));

var rootOption = new Option<string?>("--root")
{
    Description = "Override Hangar root directory (defaults to %LocalAppData%\\Hangar or HANGAR_ROOT).",
    Recursive = true
};
var langOption = new Option<string?>("--lang")
{
    Description = HangarLocalizer.Get("Cli.LangOptionDescription"),
    Recursive = true
};
var rootCommand = new RootCommand(HangarLocalizer.Get("Cli.RootDescription"));
string[] providerNames = ["winget", "scoop", "portable", "github", "gitlab"];
string[] matchModeNames = ["heuristic", "regex", "glob"];
rootCommand.Add(rootOption);
rootCommand.Add(langOption);

// 1. search
{
    var queryArg = new Argument<string>("query") { Description = "Search query string." };
    var providerOpt = new Option<string?>("--provider", "-p") { Description = "Filter provider: winget | scoop | portable." };
    RestrictTo(providerOpt, providerNames);
    var limitOpt = new Option<int>("--limit") { Description = "Max results per provider.", DefaultValueFactory = _ => 20 };

    var cmd = new Command("search", "Search packages across WinGet (COM), Scoop (JSON), and GitHub Releases.")
    {
        queryArg, providerOpt, limitOpt
    };
    cmd.SetAction(async (parseResult, ct) =>
    {
        await using var sp = await InitAsync(parseResult.GetValue(rootOption), parseResult.GetValue(langOption), ct);
        var orchestrator = sp.GetRequiredService<PackageOrchestrator>();
        string query = parseResult.GetValue(queryArg)!;
        var providerFilter = ParseOptionalProvider(parseResult.GetValue(providerOpt));
        int limit = parseResult.GetValue(limitOpt);

        var search = await orchestrator.SearchAllDetailedAsync(query, providerFilter, limit, ct);
        WarnAboutFailures(search.Failures);
        var trackedInstalled = await sp.GetRequiredService<HangarRepository>().GetInstalledPackagesAsync(providerFilter, ct);
        var results = PackageOrchestrator.EnrichSearchResultsWithInstalledState(search.Items, trackedInstalled);
        if (results.Count == 0)
        {
            Console.WriteLine(HangarLocalizer.Get("Cli.SearchNoMatches"));
            return 0;
        }

        Console.WriteLine($"{"PROVIDER",-10} {"SOURCE",-12} {"PACKAGE ID",-38} {"VERSION",-16} {"STATE",-18} NAME");
        Console.WriteLine(new string('-', 114));
        foreach (var r in results)
        {
            string state = r.IsInstalled ? r.InstalledBadgeText : "-";
            Console.WriteLine($"{r.Provider,-10} {Trunc(r.Source, 12),-12} {Trunc(r.PackageId, 38),-38} {Trunc(r.LatestVersion ?? "-", 16),-16} {Trunc(state, 18),-18} {r.DisplayName}");
        }

        return 0;
    });
    rootCommand.Add(cmd);
}

// 2. list
{
    var providerOpt = new Option<string?>("--provider", "-p") { Description = "Filter provider: winget | scoop | portable." };
    RestrictTo(providerOpt, providerNames);
    var jsonOpt = new Option<bool>("--json") { Description = "Emit structured JSON output." };
    var dbOnlyOpt = new Option<bool>("--db-only") { Description = "Read only Hangar SQLite state without querying external live providers." };

    var cmd = new Command("list", "List installed packages across providers.")
    {
        providerOpt, jsonOpt, dbOnlyOpt
    };
    cmd.SetAction(async (parseResult, ct) =>
    {
        await using var sp = await InitAsync(parseResult.GetValue(rootOption), parseResult.GetValue(langOption), ct);
        var providerFilter = ParseOptionalProvider(parseResult.GetValue(providerOpt));
        bool dbOnly = parseResult.GetValue(dbOnlyOpt);

        IReadOnlyList<InstalledPackageRecord> items;
        if (dbOnly)
        {
            items = await sp.GetRequiredService<HangarRepository>().GetInstalledPackagesAsync(providerFilter, ct);
        }
        else
        {
            var installed = await sp.GetRequiredService<PackageOrchestrator>().GetAllInstalledDetailedAsync(providerFilter, ct);
            WarnAboutFailures(installed.Failures);
            items = installed.Items;
        }

        if (parseResult.GetValue(jsonOpt))
        {
            Console.WriteLine(JsonSerializer.Serialize(items.ToList(), HangarJsonContext.Default.ListInstalledPackageRecord));
            return 0;
        }

        Console.WriteLine($"{"PROVIDER",-10} {"SOURCE",-12} {"PACKAGE ID",-36} {"VERSION",-18} {"PIN",-12} STATUS");
        Console.WriteLine(new string('-', 100));
        foreach (var pkg in items)
        {
            Console.WriteLine($"{pkg.Provider,-10} {Trunc(pkg.Source, 12),-12} {Trunc(pkg.PackageId, 36),-36} {Trunc(pkg.CurrentVersion, 18),-18} {Trunc(pkg.PinnedVersion ?? "-", 12),-12} {pkg.Status}");
        }

        return 0;
    });
    rootCommand.Add(cmd);
}

// 3. updates
{
    var providerOpt = new Option<string?>("--provider", "-p") { Description = "Filter provider: winget | scoop | portable." };
    RestrictTo(providerOpt, providerNames);
    var jsonOpt = new Option<bool>("--json") { Description = "Emit structured JSON output." };
    var syncOpt = new Option<bool>("--sync-buckets") { Description = "Update the local Scoop buckets with git pull before checking." };

    var cmd = new Command("updates", "Check available updates across WinGet COM, Scoop buckets, and ETag-cached GitHub/GitLab releases.")
    {
        providerOpt, jsonOpt, syncOpt
    };
    cmd.SetAction(async (parseResult, ct) =>
    {
        await using var sp = await InitAsync(parseResult.GetValue(rootOption), parseResult.GetValue(langOption), ct);
        var orchestrator = sp.GetRequiredService<PackageOrchestrator>();
        if (parseResult.GetValue(syncOpt))
        {
            var buckets = await sp.GetRequiredService<ScoopPackageProvider>().SyncBucketsViaGitAsync(ct);
            foreach (string bucket in buckets.Where(b => !b.Value).Select(b => b.Key))
            {
                Warn(HangarLocalizer.Format("Cli.BucketNotSynced", bucket));
            }
        }

        var check = await orchestrator.CheckAllUpdatesDetailedAsync(ParseOptionalProvider(parseResult.GetValue(providerOpt)), ct);
        var updates = check.Items;
        WarnAboutFailures(check.Failures);

        if (parseResult.GetValue(jsonOpt))
        {
            Console.WriteLine(JsonSerializer.Serialize(updates.ToList(), HangarJsonContext.Default.ListPackageUpdateInfo));
            return 0;
        }

        if (updates.Count == 0)
        {
            Console.WriteLine(HangarLocalizer.Get(check.Failures.Count == 0 ? "Cli.UpdatesAllUpToDate" : "Cli.UpdatesIncomplete"));
            return 0;
        }

        Console.WriteLine($"{"PROVIDER",-10} {"PACKAGE ID",-36} {"INSTALLED",-16} {"AVAILABLE",-16} PINNED");
        Console.WriteLine(new string('-', 90));
        foreach (var u in updates)
        {
            Console.WriteLine($"{u.Provider,-10} {Trunc(u.PackageId, 36),-36} {Trunc(u.InstalledVersion, 16),-16} {Trunc(u.AvailableVersion, 16),-16} {(u.IsPinned ? "yes" : "no")}");
        }

        return 0;
    });
    rootCommand.Add(cmd);
}

// 4. install
{
    var idArg = new Argument<string>("id") { Description = "Package ID, Scoop name, GitHub owner/repo, GitLab URL, or direct archive URL." };
    var providerOpt = new Option<string>("--provider", "-p") { Description = "Provider: winget | scoop | portable.", DefaultValueFactory = _ => "portable" };
    var sourceOpt = new Option<string?>("--source", "-s") { Description = "Provider source / Scoop bucket / github|gitlab|direct." };
    var versionOpt = new Option<string?>("--version", "-v") { Description = "Optional pinned version / tag." };
    var repoOpt = new Option<string?>("--repo") { Description = "Explicit repository or archive URL (for portable)." };
    var matchOpt = new Option<string?>("--match") { Description = "Custom asset match regex or glob override." };
    var matchModeOpt = new Option<string>("--match-mode") { Description = "heuristic | regex | glob.", DefaultValueFactory = _ => "heuristic" };
    var shimOpt = new Option<string[]>("--shim") { Description = "Declare shim(s) as name=relativePath.exe or name=relativePath.exe:gui.", AllowMultipleArgumentsPerToken = true };
    var persistOpt = new Option<string[]>("--persist") { Description = "Persist relative directory/file path(s) across upgrades.", AllowMultipleArgumentsPerToken = true };
    var defenderOpt = new Option<bool>("--defender") { Description = "Run local Windows Defender MpCmdRun on-demand scan." };
    var reqCsOpt = new Option<bool>("--require-checksum") { Description = "Abort if no SHA-256 checksum asset is found." };
    var confirmMotwOpt = new Option<bool>("--confirm-motw") { Description = "Confirm removal of Mark of the Web (Zone.Identifier ADS) after verification passes." };
    var scopeOpt = new Option<string?>("--scope") { Description = "WinGet install scope: user | machine (defaults to user)." };
    RestrictTo(providerOpt, providerNames);
    RestrictTo(matchModeOpt, matchModeNames);
    RestrictTo(scopeOpt, ["user", "machine"]);
    RequireShimSpecs(shimOpt);

    var cmd = new Command("install", "Install a WinGet, Scoop, or Portable (GitHub/GitLab/archive) package.")
    {
        idArg, providerOpt, sourceOpt, versionOpt, repoOpt, matchOpt, matchModeOpt, shimOpt, persistOpt, defenderOpt, reqCsOpt, confirmMotwOpt, scopeOpt
    };
    cmd.SetAction(async (parseResult, ct) =>
    {
        await using var sp = await InitAsync(parseResult.GetValue(rootOption), parseResult.GetValue(langOption), ct);
        var orchestrator = sp.GetRequiredService<PackageOrchestrator>();
        DateTime startedUtc = DateTime.UtcNow;

        var provider = EnumDatabaseConversions.ParseProviderKind(parseResult.GetValue(providerOpt)!);
        var shims = ParseShimSpecs(parseResult.GetValue(shimOpt) ?? []);
        var persist = parseResult.GetValue(persistOpt) ?? [];
        string? matchRule = parseResult.GetValue(matchOpt);

        var result = await orchestrator.InstallAsync(provider, new PackageInstallRequest
        {
            PackageId = parseResult.GetValue(idArg)!,
            Source = parseResult.GetValue(sourceOpt),
            Version = parseResult.GetValue(versionOpt),
            RepoUrl = parseResult.GetValue(repoOpt),
            AssetMatchRule = matchRule,
            AssetMatchMode = PortableSpecParser.ResolveMatchMode(matchRule, EnumDatabaseConversions.ParseAssetMatchMode(parseResult.GetValue(matchModeOpt))),
            Scope = EnumDatabaseConversions.ParseInstallScope(parseResult.GetValue(scopeOpt)),
            Shims = shims,
            PersistPaths = persist,
            RunDefenderScan = parseResult.GetValue(defenderOpt),
            RequireChecksumVerification = parseResult.GetValue(reqCsOpt),
            ConfirmedMotwRemoval = parseResult.GetValue(confirmMotwOpt)
        }, new ConsoleProgress(Console.Out), ct);

        Console.WriteLine(result.Message ?? (result.Succeeded ? "Installed." : "Failed."));
        if (result.Succeeded)
        {
            HintAboutPathForNewShims(sp.GetRequiredService<HangarPaths>(), startedUtc);
        }

        return result.Succeeded ? 0 : 1;
    });
    rootCommand.Add(cmd);
}

// 5. upgrade
{
    var idArg = new Argument<string?>("id") { Description = "Package ID to upgrade.", Arity = ArgumentArity.ZeroOrOne };
    var allOpt = new Option<bool>("--all") { Description = "Upgrade every package that has an update, except pinned ones." };
    var providerOpt = new Option<string?>("--provider", "-p") { Description = "Provider: winget | scoop | portable (defaults to portable, or to every provider with --all)." };
    var versionOpt = new Option<string?>("--version", "-v") { Description = "Optional target version." };
    var forceCloseOpt = new Option<bool>("--force-close") { Description = "Close locking processes detected by Windows Restart Manager." };
    var confirmMotwOpt = new Option<bool>("--confirm-motw") { Description = "Confirm MOTW ADS removal after verification passes." };
    var defenderOpt = new Option<bool>("--defender") { Description = "Run local Windows Defender MpCmdRun on-demand scan." };
    var reqCsOpt = new Option<bool>("--require-checksum") { Description = "Abort if no SHA-256 checksum asset is found." };
    RestrictTo(providerOpt, providerNames);

    var cmd = new Command("upgrade", "Upgrade one installed package, or all of them, atomically.")
    {
        idArg, allOpt, providerOpt, versionOpt, forceCloseOpt, confirmMotwOpt, defenderOpt, reqCsOpt
    };
    cmd.Validators.Add(result =>
    {
        bool all = result.GetValue(allOpt);
        if (all != string.IsNullOrWhiteSpace(result.GetValue(idArg)) || (all && result.GetValue(versionOpt) is not null))
        {
            result.AddError(HangarLocalizer.Get("Cli.UpgradeUsage"));
        }
    });
    cmd.SetAction(async (parseResult, ct) =>
    {
        await using var sp = await InitAsync(parseResult.GetValue(rootOption), parseResult.GetValue(langOption), ct);
        var orchestrator = sp.GetRequiredService<PackageOrchestrator>();
        var provider = ParseOptionalProvider(parseResult.GetValue(providerOpt));
        var progress = new ConsoleProgress(Console.Out);
        var request = new PackageUpgradeRequest
        {
            PackageId = parseResult.GetValue(idArg) ?? string.Empty,
            TargetVersion = parseResult.GetValue(versionOpt),
            ForceCloseLockingProcesses = parseResult.GetValue(forceCloseOpt),
            RunDefenderScan = parseResult.GetValue(defenderOpt),
            RequireChecksumVerification = parseResult.GetValue(reqCsOpt),
            ConfirmedMotwRemoval = parseResult.GetValue(confirmMotwOpt)
        };

        if (parseResult.GetValue(allOpt))
        {
            var check = await orchestrator.CheckAllUpdatesDetailedAsync(provider, ct);
            WarnAboutFailures(check.Failures);
            if (check.Items.Any(u => u.Provider == PackageProviderKind.WinGet && !u.IsPinned) && !PrivilegeService.IsCurrentProcessElevated())
            {
                Warn(HangarLocalizer.Get("Cli.UpgradeAllNotElevated"));
            }

            var summary = await BatchUpgrade.RunAsync(orchestrator, check.Items, request, Console.Out, progress, ct);

            // A machine without WinGet has nothing to upgrade there, but any other failed check may hide an update.
            bool checkedAll = check.Failures.All(f => check.UnavailableProviders.Contains(f.Provider));
            return summary.NotCompleted == 0 && checkedAll ? 0 : 1;
        }

        var result = await orchestrator.UpgradeAsync(provider ?? PackageProviderKind.Portable, request, progress, ct);

        Console.WriteLine(result.Message ?? (result.Succeeded ? "Upgraded." : "Failed."));
        return result.Succeeded ? 0 : 1;
    });
    rootCommand.Add(cmd);
}

// 6. rollback
{
    var appArg = new Argument<string>("app-id") { Description = "Portable app ID." };
    var verArg = new Argument<string>("version") { Description = "Retained version to activate." };
    var forceCloseOpt = new Option<bool>("--force-close") { Description = "Close locking processes detected by Windows Restart Manager." };

    var cmd = new Command("rollback", "Instantly re-point a portable app's current NTFS Junction to a previously retained version.")
    {
        appArg, verArg, forceCloseOpt
    };
    cmd.SetAction(async (parseResult, ct) =>
    {
        await using var sp = await InitAsync(parseResult.GetValue(rootOption), parseResult.GetValue(langOption), ct);
        var runtime = sp.GetRequiredService<PortableRuntimeService>();
        var result = await runtime.RollbackAsync(
            parseResult.GetValue(appArg)!,
            parseResult.GetValue(verArg)!,
            forceCloseLockingProcesses: parseResult.GetValue(forceCloseOpt),
            cancellationToken: ct);
        Console.WriteLine(result.Message);
        return result.Succeeded ? 0 : 1;
    });
    rootCommand.Add(cmd);
}

// 7. uninstall
{
    var idArg = new Argument<string>("id") { Description = "Package ID to uninstall." };
    var providerOpt = new Option<string>("--provider", "-p") { Description = "Provider: winget | scoop | portable.", DefaultValueFactory = _ => "portable" };
    var sourceOpt = new Option<string?>("--source", "-s") { Description = "Optional provider source." };
    var purgeOpt = new Option<bool>("--purge-persist") { Description = "Also delete persisted user data in persist\\<app-id>." };
    RestrictTo(providerOpt, providerNames);

    var cmd = new Command("uninstall", "Uninstall a package safely (preserves persist data unless --purge-persist is passed).")
    {
        idArg, providerOpt, sourceOpt, purgeOpt
    };
    cmd.SetAction(async (parseResult, ct) =>
    {
        await using var sp = await InitAsync(parseResult.GetValue(rootOption), parseResult.GetValue(langOption), ct);
        var orchestrator = sp.GetRequiredService<PackageOrchestrator>();
        var provider = EnumDatabaseConversions.ParseProviderKind(parseResult.GetValue(providerOpt)!);
        var result = await orchestrator.UninstallAsync(provider, new PackageUninstallRequest
        {
            PackageId = parseResult.GetValue(idArg)!,
            Source = parseResult.GetValue(sourceOpt),
            PurgePersistData = parseResult.GetValue(purgeOpt)
        }, cancellationToken: ct);
        Console.WriteLine(result.Message);
        return result.Succeeded ? 0 : 1;
    });
    rootCommand.Add(cmd);
}

// 8. export
{
    var outOpt = new Option<string?>("--output", "-o") { Description = "Destination hangar.toml path (prints to stdout if omitted)." };
    var dbOnlyOpt = new Option<bool>("--db-only") { Description = "Export only Hangar SQLite state without querying live external providers." };

    var cmd = new Command("export", "Export current machine state to a deterministic Git-friendly hangar.toml.")
    {
        outOpt, dbOnlyOpt
    };
    cmd.SetAction(async (parseResult, ct) =>
    {
        await using var sp = await InitAsync(parseResult.GetValue(rootOption), parseResult.GetValue(langOption), ct);
        var orchestrator = sp.GetRequiredService<PackageOrchestrator>();
        string? outPath = parseResult.GetValue(outOpt);
        var export = await orchestrator.ExportManifestDetailedAsync(
            includeLiveExternalProviders: !parseResult.GetValue(dbOnlyOpt),
            replacedManifest: await ReadReplacedManifestAsync(outPath, ct),
            cancellationToken: ct);
        var manifest = export.Manifest;
        if (!string.IsNullOrWhiteSpace(outPath))
        {
            await HangarTomlSerializer.WriteFileAsync(outPath, manifest, ct);
            Console.WriteLine(HangarLocalizer.Format("Cli.ExportSaved", Path.GetFullPath(outPath)));
        }
        else
        {
            Console.Write(HangarTomlSerializer.Serialize(manifest));
        }

        WarnAboutFailures(export.Failures);
        if (export.LocalOnlyPackages.Count > 0)
        {
            Warn(HangarLocalizer.Format("Cli.ExportLocalOnly", string.Join(", ", export.LocalOnlyPackages.Select(p => p.PackageId))));
        }

        if (manifest.WinGet.Count > 0)
        {
            Console.Error.WriteLine(HangarLocalizer.Get("Cli.ExportOverrideArgs"));
        }

        return 0;
    });
    rootCommand.Add(cmd);
}

// 9. diff
{
    var fileArg = new Argument<string>("manifest") { Description = "Path to hangar.toml." };
    var dbOnlyOpt = new Option<bool>("--db-only") { Description = "Compare against SQLite state only." };

    var cmd = new Command("diff", "Compute Desired (hangar.toml) - Actual Machine State without applying changes.")
    {
        fileArg, dbOnlyOpt
    };
    cmd.SetAction(async (parseResult, ct) =>
    {
        await using var sp = await InitAsync(parseResult.GetValue(rootOption), parseResult.GetValue(langOption), ct);
        var manifest = await HangarTomlSerializer.ParseFileAsync(parseResult.GetValue(fileArg)!, ct);
        var engine = sp.GetRequiredService<RehydrationEngine>();
        if (manifest.UnknownKeys.Count > 0)
        {
            Warn(HangarLocalizer.Format("Cli.ManifestUnknownKeys", string.Join(", ", manifest.UnknownKeys)));
        }

        var plan = await engine.PlanAsync(manifest, includeLiveExternalProviders: !parseResult.GetValue(dbOnlyOpt), ct);
        foreach (string warning in plan.Warnings)
        {
            Warn(warning);
        }

        if (!plan.HasChanges)
        {
            Console.WriteLine(HangarLocalizer.Format("Cli.DiffConverged", plan.UnchangedPackageKeys.Count));
            return 0;
        }

        Console.WriteLine(HangarLocalizer.Format("Cli.DiffPlanned", plan.Actions.Count, plan.UnchangedPackageKeys.Count, plan.UnmanagedPackages.Count));
        foreach (var action in plan.Actions)
        {
            Console.WriteLine($"  [{action.Kind}] {action.Provider}:{action.PackageId} — {action.Reason}");
        }

        return 0;
    });
    rootCommand.Add(cmd);
}

// 10. apply (rehydrate)
{
    var fileArg = new Argument<string>("manifest") { Description = "Path to hangar.toml." };
    var confirmMotwOpt = new Option<bool>("--confirm-motw") { Description = "Confirm MOTW Zone.Identifier ADS removal after verification." };
    var dbOnlyOpt = new Option<bool>("--db-only") { Description = "Compare against SQLite state only." };
    var retriesOpt = new Option<int>("--retries") { Description = "Max retries per action.", DefaultValueFactory = _ => 2 };

    var cmd = new Command("apply", "Execute idempotent concurrent machine-state rehydration from hangar.toml.")
    {
        fileArg, confirmMotwOpt, dbOnlyOpt, retriesOpt
    };
    cmd.SetAction(async (parseResult, ct) =>
    {
        await using var sp = await InitAsync(parseResult.GetValue(rootOption), parseResult.GetValue(langOption), ct);
        var manifest = await HangarTomlSerializer.ParseFileAsync(parseResult.GetValue(fileArg)!, ct);
        var engine = sp.GetRequiredService<RehydrationEngine>();

        var summary = await engine.ApplyAsync(
            manifest,
            confirmedMotwRemoval: parseResult.GetValue(confirmMotwOpt),
            includeLiveExternalProviders: !parseResult.GetValue(dbOnlyOpt),
            maxRetries: parseResult.GetValue(retriesOpt),
            progress: new ConsoleProgress(Console.Out),
            cancellationToken: ct);

        foreach (string warning in summary.Plan.Warnings)
        {
            Warn(warning);
        }

        Console.WriteLine(HangarLocalizer.Format("Cli.ApplyComplete", summary.TotalDuration.TotalSeconds, summary.SucceededCount, summary.FailedCount));
        foreach (var fail in summary.Results.Where(r => !r.Succeeded))
        {
            Console.Error.WriteLine($"  FAILED {fail.Action.Provider}:{fail.Action.PackageId} — {fail.Message}");
        }

        return summary.AllSucceeded ? 0 : 1;
    });
    rootCommand.Add(cmd);
}

// 11. inspect-release (asset scorer preview)
{
    var repoArg = new Argument<string>("repo") { Description = "GitHub owner/repo or GitLab URL." };
    var tagOpt = new Option<string?>("--tag") { Description = "Specific release tag (defaults to latest)." };
    var matchOpt = new Option<string?>("--match") { Description = "Test custom regex/glob override." };
    var modeOpt = new Option<string>("--match-mode") { Description = "heuristic | regex | glob.", DefaultValueFactory = _ => "heuristic" };
    var sourceOpt = new Option<string?>("--source", "-s") { Description = "github | gitlab (needed for self-hosted GitLab)." };
    RestrictTo(modeOpt, matchModeNames);
    RestrictTo(sourceOpt, ["github", "gitlab"]);

    var cmd = new Command("inspect-release", "Inspect a GitHub/GitLab release and show Heuristic Asset Scorer rankings.")
    {
        repoArg, tagOpt, matchOpt, modeOpt, sourceOpt
    };
    cmd.SetAction(async (parseResult, ct) =>
    {
        await using var sp = await InitAsync(parseResult.GetValue(rootOption), parseResult.GetValue(langOption), ct);
        var portable = sp.GetRequiredService<IPortableReleaseProvider>();
        var scorer = sp.GetRequiredService<HeuristicAssetScorer>();

        string repo = parseResult.GetValue(repoArg)!;
        string? tag = parseResult.GetValue(tagOpt);
        var release = string.IsNullOrWhiteSpace(tag)
            ? await portable.GetLatestReleaseAsync(repo, parseResult.GetValue(sourceOpt), cancellationToken: ct)
            : await portable.GetReleaseByTagAsync(repo, tag, parseResult.GetValue(sourceOpt), ct);

        Console.WriteLine($"Release: {release.Repository} {release.TagName} (cached304={release.FromNotModifiedCache})");
        string? rule = parseResult.GetValue(matchOpt);
        var mode = PortableSpecParser.ResolveMatchMode(rule, EnumDatabaseConversions.ParseAssetMatchMode(parseResult.GetValue(modeOpt)));

        var scored = scorer.ScoreAssets(release.Assets, EnumDatabaseConversions.GetHostArchitecture(), rule, mode);
        foreach (var s in scored)
        {
            string status = s.IsRejected ? $"REJECT ({s.RejectionReason})" : $"SCORE {s.Score}";
            Console.WriteLine($"  {status,-32} {s.Asset.Name}");
        }

        return 0;
    });
    rootCommand.Add(cmd);
}

// 12. verify (standalone supply-chain check)
{
    var fileArg = new Argument<string>("file") { Description = "Local archive or executable file to verify." };
    var shaOpt = new Option<string?>("--sha256") { Description = "Expected SHA-256 hex digest." };
    var defenderOpt = new Option<bool>("--defender") { Description = "Run Windows Defender on-demand scan." };

    var cmd = new Command("verify", "Compute SHA-256, inspect WinVerifyTrust Authenticode signature, check MOTW ADS, and optionally scan with Defender.")
    {
        fileArg, shaOpt, defenderOpt
    };
    cmd.SetAction(async (parseResult, ct) =>
    {
        await using var sp = await InitAsync(parseResult.GetValue(rootOption), parseResult.GetValue(langOption), ct);
        string file = Path.GetFullPath(parseResult.GetValue(fileArg)!);
        string hash = await ResumableDownloader.ComputeFileSha256Async(file, ct);
        var auth = sp.GetRequiredService<AuthenticodeInspector>().InspectFile(file);
        bool hasMotw = MotwManager.HasMotw(file);

        Console.WriteLine(HangarLocalizer.Format("Cli.VerifyFile", file));
        Console.WriteLine(HangarLocalizer.Format("Cli.VerifySha256", hash));
        Console.WriteLine(HangarLocalizer.Format("Cli.VerifyAuthenticode", auth.Status, auth.PublisherName ?? "none", auth.Message));
        Console.WriteLine(HangarLocalizer.Format("Cli.VerifyMotw", HangarLocalizer.Get(hasMotw ? "Cli.VerifyMotwPresent" : "Cli.VerifyMotwAbsent")));

        string? expected = parseResult.GetValue(shaOpt);
        if (!string.IsNullOrWhiteSpace(expected))
        {
            bool match = string.Equals(expected.Trim(), hash, StringComparison.OrdinalIgnoreCase);
            string statusMsg = match
                ? HangarLocalizer.Get("Cli.VerifyMatch")
                : HangarLocalizer.Format("Cli.VerifyMismatch", expected);
            Console.WriteLine(HangarLocalizer.Format("Cli.VerifyChecksum", statusMsg));
            if (!match)
            {
                return 2;
            }
        }

        if (parseResult.GetValue(defenderOpt))
        {
            var scan = await sp.GetRequiredService<DefenderScanner>().ScanFileAsync(file, ct);
            Console.WriteLine(HangarLocalizer.Format("Cli.VerifyDefender", scan.Status, scan.Message));
            if (scan.Status == DefenderScanStatus.ThreatDetected)
            {
                return 3;
            }
        }

        return 0;
    });
    rootCommand.Add(cmd);
}

// 13. token (Windows Credential Manager)
{
    var tokenCmd = new Command("token", "Manage GitHub/GitLab personal access tokens securely in Windows Credential Manager.");

    var providerArg = new Argument<string>("provider") { Description = "github | gitlab | <hostname>." };
    var valueOpt = new Option<string?>("--value") { Description = "Personal access token value. Without it the token is read from piped input or typed at a prompt, which keeps it out of the shell history." };
    var setCmd = new Command("set", "Store a token in Windows Credential Manager.") { providerArg, valueOpt };
    setCmd.SetAction(parseResult =>
    {
        var vault = new CredentialVaultService();
        string target = CredentialVaultService.GetTargetNameForProvider(parseResult.GetValue(providerArg)!);
        string? token = parseResult.GetValue(valueOpt);
        if (token is null && Console.IsInputRedirected)
        {
            token = SecretInput.ReadPiped(Console.In);
        }
        else if (token is null)
        {
            Console.Error.Write(HangarLocalizer.Format("Cli.TokenPrompt", target));
            token = SecretInput.ReadTyped(() => Console.ReadKey(intercept: true));
            Console.Error.WriteLine();
        }

        if (string.IsNullOrWhiteSpace(token))
        {
            Console.Error.WriteLine(HangarLocalizer.Get("Cli.TokenEmpty"));
            return 1;
        }

        vault.StoreSecret(target, token);
        Console.WriteLine(HangarLocalizer.Format("Cli.TokenStored", target));
        return 0;
    });

    var statusArg = new Argument<string>("provider") { Description = "github | gitlab | <hostname>." };
    var statusCmd = new Command("status", "Check whether a token is stored in Windows Credential Manager.") { statusArg };
    statusCmd.SetAction(parseResult =>
    {
        var vault = new CredentialVaultService();
        string target = CredentialVaultService.GetTargetNameForProvider(parseResult.GetValue(statusArg)!);
        Console.WriteLine($"{target}: {HangarLocalizer.Get(vault.HasSecret(target) ? "Common.Configured" : "Common.NotConfigured")}");
        return 0;
    });

    var delArg = new Argument<string>("provider") { Description = "github | gitlab | <hostname>." };
    var delCmd = new Command("delete", "Delete a stored token from Windows Credential Manager.") { delArg };
    delCmd.SetAction(parseResult =>
    {
        var vault = new CredentialVaultService();
        string target = CredentialVaultService.GetTargetNameForProvider(parseResult.GetValue(delArg)!);
        bool removed = vault.DeleteSecret(target);
        Console.WriteLine(removed
            ? HangarLocalizer.Format("Cli.TokenDeleted", target)
            : HangarLocalizer.Format("Cli.TokenNotFound", target));
        return 0;
    });

    tokenCmd.Add(setCmd);
    tokenCmd.Add(statusCmd);
    tokenCmd.Add(delCmd);
    rootCommand.Add(tokenCmd);
}

// 14. path
{
    var pathCmd = new Command("path", "Manage %LocalAppData%\\Hangar\\shims in user PATH (Zero PATH Pollution).");
    var ensureCmd = new Command("ensure", "Add %LocalAppData%\\Hangar\\shims to HKCU\\Environment PATH and broadcast WM_SETTINGCHANGE.");
    ensureCmd.SetAction(_ =>
    {
        bool changed = UserPathManager.EnsureShimsDirectoryInUserPath();
        Console.WriteLine(changed
            ? HangarLocalizer.Format("Cli.PathAdded", UserPathManager.CanonicalShimsToken)
            : HangarLocalizer.Format("Cli.PathAlreadyPresent", UserPathManager.CanonicalShimsToken));
        return 0;
    });
    var removeCmd = new Command("remove", "Remove %LocalAppData%\\Hangar\\shims from user PATH.");
    removeCmd.SetAction(_ =>
    {
        bool changed = UserPathManager.RemoveShimsDirectoryFromUserPath();
        Console.WriteLine(HangarLocalizer.Get(changed ? "Cli.PathRemoved" : "Cli.PathNotPresent"));
        return 0;
    });
    pathCmd.Add(ensureCmd);
    pathCmd.Add(removeCmd);
    rootCommand.Add(pathCmd);
}

// 15. doctor
{
    var cmd = new Command("doctor", "Run diagnostics on Hangar SQLite WAL, WinGet COM, Scoop buckets, C++23 shims, 7z.dll, and Defender.");
    cmd.SetAction(async (parseResult, ct) =>
    {
        await using var sp = await InitAsync(parseResult.GetValue(rootOption), parseResult.GetValue(langOption), ct);
        var paths = sp.GetRequiredService<HangarPaths>();
        var orchestrator = sp.GetRequiredService<PackageOrchestrator>();
        var scoopReader = sp.GetRequiredService<ScoopBucketReader>();
        var defender = sp.GetRequiredService<DefenderScanner>();
        var vault = sp.GetRequiredService<CredentialVaultService>();
        using var native7z = SevenZipNativeBindings.TryLoad();

        Console.WriteLine(HangarLocalizer.Format("Cli.DoctorRoot", paths.RootDirectory));
        Console.WriteLine(HangarLocalizer.Format("Cli.DoctorAppsDir", paths.AppsDirectory));
        Console.WriteLine(HangarLocalizer.Format("Cli.DoctorLanguage", HangarLocalizer.CurrentLanguagePreference, HangarLocalizer.EffectiveCulture.Name));
        Console.WriteLine(HangarLocalizer.Format("Cli.DoctorPrivilege", HangarLocalizer.Get(PrivilegeService.IsCurrentProcessElevated() ? "Cli.DoctorPrivilegeAdmin" : "Cli.DoctorPrivilegeUser")));
        Console.WriteLine(HangarLocalizer.Format("Cli.DoctorDb", paths.DatabasePath, HangarLocalizer.Get(File.Exists(paths.DatabasePath) ? "Cli.DoctorDbOk" : "Cli.DoctorDbMissing")));
        Console.WriteLine(HangarLocalizer.Format("Cli.DoctorArch", EnumDatabaseConversions.GetHostArchitecture()));
        Console.WriteLine(HangarLocalizer.Format("Cli.Doctor7z", native7z is not null ? native7z.DllPath : HangarLocalizer.Get("Cli.Doctor7zFallback")));
        Console.WriteLine(HangarLocalizer.Format("Cli.DoctorDefender", defender.ResolveMpCmdRunPath() ?? HangarLocalizer.Get("Common.Unavailable")));
        Console.WriteLine(HangarLocalizer.Format("Cli.DoctorGitHub", vault.HasSecret(CredentialVaultService.GitHubTargetName) ? HangarLocalizer.Get("Common.Configured") : HangarLocalizer.Get("Cli.DoctorAnonymous")));
        Console.WriteLine(HangarLocalizer.Format("Cli.DoctorGitLab", vault.HasSecret(CredentialVaultService.GitLabTargetName) ? HangarLocalizer.Get("Common.Configured") : HangarLocalizer.Get("Cli.DoctorAnonymous")));

        foreach (var provider in orchestrator.Providers)
        {
            bool avail = await provider.IsAvailableAsync(ct);
            Console.WriteLine(HangarLocalizer.Format("Cli.DoctorProvider", provider.Kind, HangarLocalizer.Get(avail ? "Common.Available" : "Common.Unavailable"), provider.Name));
        }

        Console.WriteLine(HangarLocalizer.Format("Cli.DoctorScoop", string.Join(", ", scoopReader.GetBucketNames())));
        Console.WriteLine(HangarLocalizer.Format("Cli.DoctorShimsPath", paths.ShimsDirectory, DescribeShimsPath(paths)));
        return 0;
    });
    rootCommand.Add(cmd);
}

// 16. self-update
{
    var checkOnlyOpt = new Option<bool>("--check") { Description = "Only check if a newer Hangar release is available without installing." };
    var repoOpt = new Option<string>("--repo") { Description = "GitHub repository for Hangar releases.", DefaultValueFactory = _ => SelfUpdateService.DefaultRepository };
    var relaunchOpt = new Option<string?>("--relaunch") { Description = "Executable to start after the update. Without it nothing is started." };
    var reqCsOpt = new Option<bool>("--require-checksum") { Description = "Require a matching SHA256SUMS entry even when the digest from the release API matches." };

    var cmd = new Command("self-update", "Check GitHub Releases for a newer Hangar version, verify it, and replace the installed files after this command has exited.")
    {
        checkOnlyOpt, repoOpt, relaunchOpt, reqCsOpt
    };
    cmd.SetAction(async (parseResult, ct) =>
    {
        await using var sp = await InitAsync(parseResult.GetValue(rootOption), parseResult.GetValue(langOption), ct);
        var updater = sp.GetRequiredService<SelfUpdateService>();
        string repo = parseResult.GetValue(repoOpt)!;

        var check = await updater.CheckForUpdateAsync(repo, cancellationToken: ct);
        Console.WriteLine(HangarLocalizer.Format("Cli.SelfUpdateCurrent", check.CurrentVersion));
        Console.WriteLine(HangarLocalizer.Format("Cli.SelfUpdateLatest", check.LatestVersion, check.Repository, check.FromNotModifiedCache));

        if (!check.IsUpdateAvailable)
        {
            Console.WriteLine(HangarLocalizer.Get("Cli.SelfUpdateUpToDate"));
            return 0;
        }

        Console.WriteLine(HangarLocalizer.Format("Cli.SelfUpdateAvailable", check.CurrentVersion, check.LatestVersion));
        if (!string.IsNullOrWhiteSpace(check.ReleaseUrl))
        {
            Console.WriteLine(HangarLocalizer.Format("Cli.SelfUpdateReleaseUrl", check.ReleaseUrl));
        }

        if (parseResult.GetValue(checkOnlyOpt))
        {
            return 0;
        }

        var prep = await updater.DownloadStageAndLaunchUpdaterAsync(
            check,
            relaunchExecutableOverride: parseResult.GetValue(relaunchOpt),
            requireChecksum: parseResult.GetValue(reqCsOpt),
            progress: new ConsoleProgress(Console.Out),
            cancellationToken: ct);

        Console.WriteLine(prep.Message);
        return prep.Succeeded ? 0 : 1;
    });
    rootCommand.Add(cmd);
}

// 17. self-update-apply (internal detached worker invoked by SelfUpdateService to swap files & restart app)
{
    var pidOpt = new Option<int>("--pid") { Description = "Parent Hangar process ID to wait for.", DefaultValueFactory = _ => 0 };
    var sourceOpt = new Option<string>("--source") { Description = "Staged release directory.", Required = true };
    var targetOpt = new Option<string>("--target") { Description = "Target Hangar installation directory.", Required = true };
    var relaunchOpt = new Option<string?>("--relaunch") { Description = "Executable to relaunch after swapping binaries." };

    var cmd = new Command("self-update-apply", "Internal self-update worker: waits for exit, swaps binaries, and restarts Hangar.")
    {
        pidOpt, sourceOpt, targetOpt, relaunchOpt
    };
    cmd.Hidden = true;
    cmd.SetAction(async (parseResult, ct) =>
    {
        return await SelfUpdateService.ApplyStagedUpdateAsync(
            waitForPid: parseResult.GetValue(pidOpt),
            sourceStagingDir: parseResult.GetValue(sourceOpt)!,
            targetInstallDir: parseResult.GetValue(targetOpt)!,
            relaunchExecutablePath: parseResult.GetValue(relaunchOpt),
            hangarRoot: parseResult.GetValue(rootOption),
            explicitLanguage: parseResult.GetValue(langOption),
            cancellationToken: ct);
    });
    rootCommand.Add(cmd);
}

// 18. lang (display language preference)
{
    var langArg = new Argument<string?>("language")
    {
        Description = HangarLocalizer.Get("Cli.LangArgDescription"),
        Arity = ArgumentArity.ZeroOrOne
    };

    var cmd = new Command("lang", HangarLocalizer.Get("Cli.LangCommandDescription"))
    {
        langArg
    };
    cmd.SetAction(async (parseResult, ct) =>
    {
        await using var sp = await InitAsync(parseResult.GetValue(rootOption), parseResult.GetValue(langOption), ct);
        var repo = sp.GetRequiredService<HangarRepository>();
        string? requested = parseResult.GetValue(langArg);

        if (string.IsNullOrWhiteSpace(requested))
        {
            Console.WriteLine(HangarLocalizer.Format("Cli.LangCurrent", HangarLocalizer.CurrentLanguagePreference, HangarLocalizer.EffectiveCulture.Name));
            return 0;
        }

        string? normalized = HangarLocalizer.TryNormalizeLanguagePreference(requested);
        if (normalized is null)
        {
            Console.Error.WriteLine(HangarLocalizer.Format("Cli.LangInvalid", requested));
            return 1;
        }

        await repo.SetProviderSettingAsync(HangarLocalizer.SettingsProviderKey, HangarLocalizer.SettingsLanguageKey, normalized, ct);
        HangarLocalizer.SetLanguage(normalized);
        Console.WriteLine(HangarLocalizer.Format("Cli.LangSaved", HangarLocalizer.CurrentLanguagePreference, HangarLocalizer.EffectiveCulture.Name));
        return 0;
    });
    rootCommand.Add(cmd);
}

// 19. scan (discover existing portable apps inside a local directory such as E:\Tools)
{
    var dirArg = new Argument<string?>("directory")
    {
        Description = "Directory to scan for existing portable app folders (defaults to configured portable apps directory).",
        Arity = ArgumentArity.ZeroOrOne
    };

    var cmd = new Command("scan", "Scan a local directory (e.g., E:\\Tools) for existing portable applications to adopt.")
    {
        dirArg
    };
    cmd.SetAction(async (parseResult, ct) =>
    {
        await using var sp = await InitAsync(parseResult.GetValue(rootOption), parseResult.GetValue(langOption), ct);
        var paths = sp.GetRequiredService<HangarPaths>();
        var repo = sp.GetRequiredService<HangarRepository>();
        var adoption = sp.GetRequiredService<PortableAdoptionService>();

        string targetDir = parseResult.GetValue(dirArg) ?? paths.AppsDirectory;
        var existing = await repo.GetInstalledPackagesAsync(PackageProviderKind.Portable, ct);
        var scanned = adoption.ScanDirectory(targetDir, existing);

        if (scanned.Count == 0)
        {
            Console.WriteLine(HangarLocalizer.Format("Cli.ScanNoneFound", targetDir));
            return 0;
        }

        Console.WriteLine($"{"STATUS",-12} {"APP ID",-24} {"VERSION",-14} {"EXECUTABLE",-26} FOLDER");
        Console.WriteLine(new string('-', 104));
        foreach (var item in scanned)
        {
            Console.WriteLine($"{item.StatusBadge,-12} {Trunc(item.SuggestedAppId, 24),-24} {Trunc(item.DetectedVersion ?? "-", 14),-14} {Trunc(item.MainExecutableRelativePath ?? "-", 26),-26} {item.FolderPath}");
        }

        return 0;
    });
    rootCommand.Add(cmd);
}

// 20. adopt (register an existing local portable folder into Hangar and link it to GitHub/GitLab for updates)
{
    var folderArg = new Argument<string>("folder") { Description = "Path to an existing portable app folder (e.g. E:\\Tools\\pdf-x)." };
    var repoOpt = new Option<string?>("--repo") { Description = "GitHub owner/repo, GitHub URL, or GitLab URL for future updates." };
    var idOpt = new Option<string?>("--id") { Description = "Optional portable app ID (defaults to folder name)." };
    var verOpt = new Option<string?>("--version", "-v") { Description = "Optional current version override (auto-detected from .exe PE version by default)." };
    var shimOpt = new Option<string[]>("--shim") { Description = "Optional shim(s) as name=relativePath.exe or name=relativePath.exe:gui.", AllowMultipleArgumentsPerToken = true };
    var sourceOpt = new Option<string?>("--source", "-s") { Description = "github | gitlab | direct (needed for self-hosted GitLab)." };
    var persistOpt = new Option<string[]>("--persist") { Description = "Relative path(s) that an in-place upgrade must keep as they are.", AllowMultipleArgumentsPerToken = true };
    RestrictTo(sourceOpt, ["github", "gitlab", "direct"]);
    RequireShimSpecs(shimOpt);

    var cmd = new Command("adopt", "Adopt an existing local portable folder into Hangar for unified tracking and in-place updates.")
    {
        folderArg, repoOpt, idOpt, verOpt, shimOpt, sourceOpt, persistOpt
    };
    cmd.SetAction(async (parseResult, ct) =>
    {
        await using var sp = await InitAsync(parseResult.GetValue(rootOption), parseResult.GetValue(langOption), ct);
        var adoption = sp.GetRequiredService<PortableAdoptionService>();
        var res = await adoption.AdoptExistingDirectoryAsync(new PortableAdoptRequest
        {
            FolderPath = parseResult.GetValue(folderArg)!,
            RepoUrl = parseResult.GetValue(repoOpt),
            Source = parseResult.GetValue(sourceOpt),
            AppId = parseResult.GetValue(idOpt),
            Version = parseResult.GetValue(verOpt),
            Shims = ParseShimSpecs(parseResult.GetValue(shimOpt) ?? []),
            PersistPaths = parseResult.GetValue(persistOpt) ?? []
        }, ct);

        Console.WriteLine(res.Message);
        return res.Succeeded ? 0 : 1;
    });
    rootCommand.Add(cmd);
}

// 21. portable-dir (view, set, or reset the custom default portable apps directory)
{
    var dirArg = new Argument<string?>("directory")
    {
        Description = "New default directory for portable apps (e.g. E:\\Tools). Omit to view current.",
        Arity = ArgumentArity.ZeroOrOne
    };
    var resetOpt = new Option<bool>("--reset") { Description = "Reset portable apps directory back to default (%LocalAppData%\\Hangar\\apps)." };

    var cmd = new Command("portable-dir", "View, set, or reset the default directory for portable applications.")
    {
        dirArg, resetOpt
    };
    cmd.SetAction(async (parseResult, ct) =>
    {
        await using var sp = await InitAsync(parseResult.GetValue(rootOption), parseResult.GetValue(langOption), ct);
        var paths = sp.GetRequiredService<HangarPaths>();
        var repo = sp.GetRequiredService<HangarRepository>();

        if (parseResult.GetValue(resetOpt))
        {
            await repo.SetProviderSettingAsync(HangarPaths.SettingsProviderKey, HangarPaths.SettingsAppsDirectoryKey, string.Empty, ct);
            paths.SetCustomAppsDirectory(null);
            Console.WriteLine(HangarLocalizer.Format("Cli.PortableDirReset", paths.AppsDirectory));
            return 0;
        }

        string? requested = parseResult.GetValue(dirArg);
        if (string.IsNullOrWhiteSpace(requested))
        {
            Console.WriteLine(HangarLocalizer.Format("Cli.PortableDirCurrent", paths.AppsDirectory));
            return 0;
        }

        string full = Path.GetFullPath(requested.Trim());
        Directory.CreateDirectory(full);
        await repo.SetProviderSettingAsync(HangarPaths.SettingsProviderKey, HangarPaths.SettingsAppsDirectoryKey, full, ct);
        paths.SetCustomAppsDirectory(full);
        Console.WriteLine(HangarLocalizer.Format("Cli.PortableDirSaved", paths.AppsDirectory));
        return 0;
    });
    rootCommand.Add(cmd);
}

try
{
    return await rootCommand.Parse(args).InvokeAsync(new InvocationConfiguration { EnableDefaultExceptionHandler = false });
}
catch (Exception ex)
{
    // An HttpClient timeout is also an OperationCanceledException, but nobody cancelled anything.
    bool cancelled = ex is OperationCanceledException { InnerException: not TimeoutException };
    string message = string.Join(' ', ex.Message.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    Console.Error.WriteLine(cancelled ? HangarLocalizer.Get("Cli.Cancelled") : HangarLocalizer.Format("Cli.Error", message));
    if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("HANGAR_DEBUG")))
    {
        Console.Error.WriteLine(ex);
    }

    return cancelled ? 130 : 1;
}

static async Task<ServiceProvider> InitAsync(string? rootDir, string? langOverride, CancellationToken ct)
{
    var sp = HangarComposition.BuildServiceProvider(rootDir);
    await sp.GetRequiredService<HangarDatabase>().InitializeAsync(ct);
    var repo = sp.GetRequiredService<HangarRepository>();
    var paths = sp.GetRequiredService<HangarPaths>();

    string? persistedAppsDir = await repo.GetProviderSettingAsync(
        HangarPaths.SettingsProviderKey,
        HangarPaths.SettingsAppsDirectoryKey,
        ct);
    paths.SetCustomAppsDirectory(persistedAppsDir);

    string? persistedLang = await repo.GetProviderSettingAsync(
        HangarLocalizer.SettingsProviderKey,
        HangarLocalizer.SettingsLanguageKey,
        ct);
    HangarLocalizer.InitializeFromEnvironmentAndSetting(langOverride, persistedLang);

    foreach (string setting in sp.GetRequiredService<NetworkOptions>().IgnoredSettings)
    {
        Warn(HangarLocalizer.Format("Cli.NetworkSettingIgnored", setting));
    }

    return sp;
}

static void Warn(string message) => Console.Error.WriteLine(HangarLocalizer.Format("Cli.Warning", message));

static void WarnAboutFailures(IEnumerable<ProviderFailure> failures)
{
    foreach (var failure in failures)
    {
        Warn(failure.PackageId is null
            ? $"{failure.Provider}: {failure.Message}"
            : $"{failure.Provider}:{failure.PackageId}: {failure.Message}");
    }
}

static async Task<HangarManifest?> ReadReplacedManifestAsync(string? path, CancellationToken ct)
{
    if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
    {
        return null;
    }

    try
    {
        return await HangarTomlSerializer.ParseFileAsync(path, ct);
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        // WriteFileAsync refuses to overwrite an unreadable manifest and says so.
        return null;
    }
}

static bool IsDefaultRoot(HangarPaths paths) =>
    UserPathManager.IsShimsDirectoryInPath(UserPathManager.CanonicalShimsToken, paths.ShimsDirectory);

static string DescribeShimsPath(HangarPaths paths) => HangarLocalizer.Get(UserPathManager.GetShimsPathState(paths.ShimsDirectory) switch
{
    ShimsPathState.Active => "Cli.ShimsPathActive",
    ShimsPathState.NeedsNewTerminal => "Cli.ShimsPathNeedsNewTerminal",

    // 'hangar path ensure' only ever adds the default folder.
    _ => IsDefaultRoot(paths) ? "Cli.ShimsPathMissing" : "Cli.ShimsPathMissingCustomRoot"
});

static void HintAboutPathForNewShims(HangarPaths paths, DateTime sinceUtc)
{
    if (UserPathManager.GetShimsPathState(paths.ShimsDirectory) != ShimsPathState.Active &&
        Directory.EnumerateFiles(paths.ShimsDirectory, "*.shim").Any(f => File.GetLastWriteTimeUtc(f) >= sinceUtc))
    {
        Console.Error.WriteLine(HangarLocalizer.Format("Cli.ShimsPathHint", paths.ShimsDirectory, DescribeShimsPath(paths)));
    }
}

static void RestrictTo(Option option, string[] allowed) => option.Validators.Add(result =>
{
    foreach (Token token in result.Tokens)
    {
        if (!string.IsNullOrWhiteSpace(token.Value) && !allowed.Contains(token.Value.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            result.AddError(HangarLocalizer.Format("Cli.InvalidOptionValue", token.Value, option.Name, string.Join(" | ", allowed)));
        }
    }
});

static void RequireShimSpecs(Option<string[]> option) => option.Validators.Add(result =>
{
    foreach (Token token in result.Tokens)
    {
        if (!PortableSpecParser.TryParseShim(token.Value, out _))
        {
            result.AddError(HangarLocalizer.Format("Cli.InvalidShim", token.Value));
        }
    }
});

static string? PreParseLangArg(string[] cliArgs)
{
    for (int i = 0; i < cliArgs.Length - 1; i++)
    {
        if (string.Equals(cliArgs[i], "--lang", StringComparison.OrdinalIgnoreCase))
        {
            return cliArgs[i + 1];
        }
    }

    return null;
}

static PackageProviderKind? ParseOptionalProvider(string? value) =>
    string.IsNullOrWhiteSpace(value) ? null : EnumDatabaseConversions.ParseProviderKind(value);

// The specs were checked by RequireShimSpecs while parsing.
static List<ShimDefinition> ParseShimSpecs(string[] specs) =>
    [.. specs.Select(spec => PortableSpecParser.TryParseShim(spec, out var shim) ? shim : throw new FormatException(spec))];

static string Trunc(string s, int max) =>
    s.Length <= max ? s : s[..(max - 1)] + "…";
