using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace WoofWare.DotnetRuntimeLocator;

// hostfxr's walk over an application's frameworks and theirs: fx_resolver.cpp's resolve_frameworks and
// read_framework, with the parts of runtime_config.cpp and fx_reference.cpp which decide each reference.
public static partial class DotnetRuntime
{
    /// <summary>
    ///     The most symbolic links one path may run through before <see cref="RealPath" /> refuses it: the lower of
    ///     the platforms' limits, MAXSYMLINKS in macOS's <c>sys/param.h</c> (32). Linux's realpath allows 40.
    /// </summary>
    private const int MaxSymlinksBeforeRefusal = 32;

    /// <summary>
    ///     hostfxr's <c>Max_Framework_Resolve_Retries</c>: how many times it restarts the walk before giving up.
    /// </summary>
    private const int MaxFrameworkResolveRetries = 100;

    /// <summary>
    ///     The <c>runtimeOptions</c> properties which make a runtimeconfig.dev.json affect framework resolution.
    /// </summary>
    private static readonly string[] DevResolutionProperties =
    [
        "rollForward", "applyPatches", "rollForwardOnNoCandidateFx", "framework", "frameworks", "includedFrameworks"
    ];

    /// <summary>
    ///     Given a .NET executable DLL, identify the frameworks which hostfxr would resolve to run it, in hostfxr's
    ///     order.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         This follows hostfxr's <c>resolve_frameworks</c>. Each framework the application's runtimeconfig.json
    ///         names is resolved against the installed versions; then that framework's own
    ///         <c>&lt;name&gt;.runtimeconfig.json</c> is read, and the frameworks it names (its base frameworks) are
    ///         resolved in turn. Two references to one framework are reconciled as hostfxr reconciles them, restarting
    ///         the walk when a later reference asks for a higher version than an earlier one was resolved at.
    ///         Runtimeconfig files are read as hostfxr reads them: byte for byte with the rules of the host's own JSON
    ///         reader in hostfxr 7 to 11, so property names are case-sensitive, the first of two equal names counts, and
    ///         comments are allowed.
    ///     </para>
    ///     <para>
    ///         The answer is in the order of hostfxr's own list, less the application, which hostfxr puts first. A
    ///         framework is appended when it is first resolved and moved to the end each time another reference to it
    ///         is met, so for an ASP.NET Core application, Microsoft.AspNetCore.App comes before Microsoft.NETCore.App
    ///         even though the SDK lists them the other way round. That is not a full dependency order: a base which
    ///         was reached once and not met again can stay ahead of a framework which names it later. The application's
    ///         directory is not in the answer.
    ///     </para>
    ///     <para>
    ///         This models launching the application as <c>dotnet app.dll</c> with no command-line options, under
    ///         the environment variables DOTNET_ROLL_FORWARD and DOTNET_ROLL_FORWARD_TO_PRERELEASE as this process
    ///         sees them. A runtimeconfig which is not framework-dependent (one with <c>includedFrameworks</c>, or
    ///         with no framework property at all) resolves no frameworks, so the answer is empty.
    ///     </para>
    ///     <para>
    ///         Some settings hostfxr honours are not modelled, and are refused with
    ///         <see cref="NotSupportedException" /> rather than ignored: <c>applyPatches</c> and
    ///         <c>rollForwardOnNoCandidateFx</c>; <c>rollForward</c> on an individual framework reference;
    ///         DOTNET_ROLL_FORWARD_ON_NO_CANDIDATE_FX and DOTNET_DISABLE_RUNTIME_VERSIONS; a runtimeconfig.dev.json
    ///         which sets a roll-forward setting or names frameworks; multi-level lookup,
    ///         which hostfxr may do on Windows for an application targeting a .NET before 7; two installed versions of
    ///         the chosen framework which differ only in build metadata; a version (requested, or installed for a
    ///         framework whose versions hostfxr ranks) with a numeric prerelease identifier wider than 32 bits; a link
    ///         whose target ends in `/` but is not a directory; a path (to the DLL, the `dotnet` binary or a
    ///         runtimeconfig) through more symbolic links than the lowest platform's realpath follows; a runtimeconfig
    ///         nested more than a thousand levels deep, where the host's own reader may run out of stack, or one which
    ///         hostfxr 7 to 11 read differently from each other (one holding the escape of a lone low surrogate, say,
    ///         or ending unfinished at what may be a page boundary for the host), since which of them reads it depends
    ///         on what is installed; a tfm whose major version may overflow hostfxr's <c>std::stoul</c>, which aborts the
    ///         host; a framework name which is not UTF-8 or which holds a NUL; and a few malformed values on which hostfxr's
    ///         behaviour is undefined, such as a framework name which is not a string.
    ///     </para>
    ///     <para>
    ///         Framework names are compared ordinally, so on a case-insensitive filesystem a reference which spells
    ///         a framework's name in another case resolves here to nothing, while hostfxr finds the framework.
    ///     </para>
    /// </remarks>
    /// <param name="dllPath">
    ///     Path to an OutputType=Exe .dll file, which must exist. As hostfxr does, symbolic links in it are resolved
    ///     (except on Windows) before the runtimeconfig.json beside it is looked for, named after the file it leads to.
    /// </param>
    /// <param name="dotnet">
    ///     Path to the `dotnet` binary which you would use e.g. in `dotnet exec` to run the DLL specified by
    ///     `dllPath`. If null, we find one as <see cref="DotnetEnvironmentInfo.Get" /> does.
    /// </param>
    /// <returns>
    ///     The frameworks hostfxr resolves, highest level first, each with its name, the version found on disk and
    ///     its directory. The directory is spelled from the `dotnet` installation's root as hostfxr reports it to
    ///     <see cref="DotnetEnvironmentInfo.GetSpecific" />, so it can differ from hostfxr's own spelling by symbolic
    ///     links.
    /// </returns>
    /// <exception cref="ArgumentException"><paramref name="dllPath" /> does not end in ".dll".</exception>
    /// <exception cref="FileNotFoundException">The DLL, or its runtimeconfig.json, does not exist.</exception>
    /// <exception cref="DirectoryNotFoundException">
    ///     No installed version of some framework satisfies the reference to it, so hostfxr would refuse to launch the
    ///     application.
    /// </exception>
    /// <exception cref="InvalidDataException">
    ///     A runtimeconfig.json which hostfxr reads is invalid, or DOTNET_ROLL_FORWARD is not a policy name; or two
    ///     references to one framework cannot both be satisfied; or hostfxr would give up restarting the walk. hostfxr
    ///     would refuse to launch the application.
    /// </exception>
    /// <exception cref="NotSupportedException">A setting described above, which is not modelled, is in effect.</exception>
    public static IReadOnlyList<ResolvedFramework> ResolveFrameworksForDll(string dllPath, string? dotnet = null)
    {
        RequireDllExtension(dllPath, nameof(ResolveFrameworksForDll));

        var (_, configFilePath, appConfig) = ReadApplicationConfig(dllPath, nameof(ResolveFrameworksForDll), true);

        // fx_muxer.cpp resolves frameworks only for a framework-dependent application: one whose runtimeconfig has a
        // `framework` or `frameworks` property, even an empty one.
        if (!appConfig.IsFrameworkDependent) return [];

        return new FrameworkWalk(InstallationFor(dotnet), configFilePath).Resolve(appConfig.References);
    }

    /// <exception cref="ArgumentException"><paramref name="dllPath" /> does not end in ".dll".</exception>
    private static void RequireDllExtension(string dllPath, string caller)
    {
        if (!dllPath.EndsWith(".dll", StringComparison.Ordinal))
            throw new ArgumentException(
                $"{caller} requires the input DLL to have the extension '.dll'; provided: {dllPath}");
    }

    /// <summary>
    ///     The installation the `dotnet` muxer at <paramref name="dotnet" /> runs applications from, or that of the
    ///     muxer <see cref="DotnetEnvironmentInfo.Get" /> finds, if null.
    /// </summary>
    /// <exception cref="FileNotFoundException">There is no muxer at <paramref name="dotnet" />.</exception>
    private static DotnetEnvironmentInfo InstallationFor(string? dotnet)
    {
        // The muxer at this path finds its root from its own realpath, and .NET's FileInfo would collapse a `..`
        // without regard to links, inventorying some other directory. A path found rather than given is no different.
        var dotnetPath = dotnet ?? DotnetEnvironmentInfo.DefaultDotnetExePath();

        // No `dotnet` found: as DotnetEnvironmentInfo.Get does, let hostfxr decide.
        if (dotnetPath == null) return DotnetEnvironmentInfo.GetSpecific(null);

        // A path ending in a separator names a directory, which an executable is not; RealPath would drop the `/`.
        var muxer = Path.EndsInDirectorySeparator(dotnetPath) ? null
            : OperatingSystem.IsWindows() ? dotnetPath : RealPath(dotnetPath);
        if (muxer is null || !File.Exists(muxer))
            throw new FileNotFoundException($"The dotnet executable does not exist: {dotnetPath}", dotnetPath);
        return DotnetEnvironmentInfo.GetSpecific(new FileInfo(muxer));
    }

    /// <summary>
    ///     The runtimeconfig of the application at <paramref name="dllPath" />, with any runtimeconfig.dev.json beside
    ///     it, as hostfxr reads them when it launches the application; refusing as
    ///     <see cref="ResolveFrameworksForDll" /> documents, up to the installation, which this does not look at.
    /// </summary>
    /// <param name="dllPath">The application, whose extension the caller has checked.</param>
    /// <param name="caller">The public method asking, which the exceptions name.</param>
    /// <param name="requireDll">
    ///     Whether the DLL must exist. Where it need not and does not, the runtimeconfig is looked for beside the path
    ///     given, named after it.
    /// </param>
    /// <returns>
    ///     The application's directory, which hostfxr makes its base directory; the path of its runtimeconfig.json;
    ///     and what hostfxr reads from that.
    /// </returns>
    private static (string AppDirectory, string ConfigFilePath, HostRuntimeConfig Config) ReadApplicationConfig(
        string dllPath, string caller, bool requireDll)
    {
        var (app, exists) = ApplicationFile(dllPath);
        if (!exists && requireDll)
            throw new FileNotFoundException($"{caller} requires the DLL to exist: {dllPath}", dllPath);

        var appDirectory = Path.GetDirectoryName(app) ??
                           throw new ArgumentException($"dll path {dllPath} had no parent");
        var configFilePath = RuntimeConfigPathOf(app);

        // hostfxr's pal::getenv reports an empty variable as unset.
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOTNET_ROLL_FORWARD_ON_NO_CANDIDATE_FX")))
            throw new NotSupportedException(
                "DOTNET_ROLL_FORWARD_ON_NO_CANDIDATE_FX is set. hostfxr takes the default roll-forward policy from it, and this library does not model that.");

        // The installation is listed by this process's hostfxr, which may not be the one the given `dotnet` loads, and
        // older ones ignore this variable.
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOTNET_DISABLE_RUNTIME_VERSIONS")))
            throw new NotSupportedException(
                "DOTNET_DISABLE_RUNTIME_VERSIONS is set. Whether hostfxr honours it depends on the hostfxr which `dotnet` loads, and this library lists the installation with its own process's hostfxr.");

        // hostfxr reads a missing runtimeconfig.json as one naming no frameworks, but this library requires the
        // application's, whatever a runtimeconfig.dev.json beside it says.
        var appConfig = ReadConfigForResolution(configFilePath, true) switch
        {
            ConfigForResolution.Present present => present.Config,
            ConfigForResolution.Absent => throw new FileNotFoundException(
                $"{caller} requires the DLL's runtimeconfig.json, which does not exist: {configFilePath}",
                configFilePath),
            ConfigForResolution.Invalid invalid => throw new InvalidDataException(invalid.Reason),
            ConfigForResolution.Unsupported unsupported => throw new NotSupportedException(unsupported.Reason),
            var other => throw new InvalidOperationException($"unrecognised config outcome {other}")
        };

        // fx_muxer.cpp reads a major version from the tfm only for a framework-dependent application, when it resolves
        // the application's frameworks.
        if (!appConfig.IsFrameworkDependent) return (appDirectory, configFilePath, appConfig);

        // An unsigned long is 32 bits on Windows, and elsewhere as wide as the host, which this library does not know.
        var tfmUnits = appConfig.Tfm is null ? [] : TfmUnits(appConfig.Tfm);
        var tfmMajor = CompatMajorVersion(tfmUnits, OperatingSystem.IsWindows() ? 32 : 64);
        if (tfmMajor is TfmMajorVersion.Overflows)
            throw new NotSupportedException(
                $"The runtimeconfig at {configFilePath} (or its runtimeconfig.dev.json) has the `tfm` '{appConfig.Tfm}', whose major version is too large for an unsigned long: hostfxr reads it with std::stoul, which throws, and the host aborts.");
        if (CompatMajorVersion(tfmUnits, 32) is TfmMajorVersion.Overflows)
            throw new NotSupportedException(
                $"The runtimeconfig at {configFilePath} (or its runtimeconfig.dev.json) has the `tfm` '{appConfig.Tfm}', whose major version is too large for a 32-bit unsigned long: hostfxr reads it with std::stoul, which throws, and the host aborts, if the host is 32-bit, and this library does not know whether it is.");

        if (OperatingSystem.IsWindows() && MultilevelLookupMayApply(tfmMajor))
            throw new NotSupportedException(
                $"The runtimeconfig at {configFilePath} targets '{appConfig.Tfm}', for which hostfxr on Windows may also search the global .NET installations (multi-level lookup), and this library does not model that. Setting DOTNET_MULTILEVEL_LOOKUP=0 turns it off.");

        return (appDirectory, configFilePath, appConfig);
    }

    /// <summary>
    ///     The application hostfxr launches for <paramref name="dllPath" />: its realpath (except on Windows), and
    ///     whether it exists. Where it does not (or is a link to nothing), this is the file named as given, in its
    ///     directory's realpath; or, where that directory has none, the path given, made absolute.
    /// </summary>
    /// <exception cref="NotSupportedException">See <see cref="RealPath" />.</exception>
    private static (string Path, bool Exists) ApplicationFile(string dllPath)
    {
        // The realpath comes first: .NET's own file APIs collapse `..` without regard to links.
        if (OperatingSystem.IsWindows())
        {
            var full = Path.GetFullPath(dllPath);
            return (full, File.Exists(full));
        }

        var app = RealPath(dllPath);
        if (app is not null && File.Exists(app)) return (app, true);

        var absolute = Path.IsPathRooted(dllPath) ? dllPath : Path.Combine(Environment.CurrentDirectory, dllPath);
        var name = absolute.Substring(absolute.LastIndexOf('/') + 1);
        var directory = absolute.Substring(0, absolute.LastIndexOf('/') + 1);
        // RealPath does not ask whether the last component exists, and a directory which does not exist has no realpath.
        var realDirectory = RealPath(directory);
        return realDirectory is not null && Directory.Exists(realDirectory)
            ? (Path.Combine(realDirectory, name), false)
            : (Path.GetFullPath(dllPath), false);
    }

    /// <summary>
    ///     hostfxr's <c>get_runtime_config_paths_from_app</c>: the runtimeconfig.json of the application at
    ///     <paramref name="app" /> is beside it, named after it less its last extension, whatever that extension is.
    /// </summary>
    private static string RuntimeConfigPathOf(string app)
    {
        var directory = Path.GetDirectoryName(app) ?? throw new ArgumentException($"dll path {app} had no parent");
        return Path.Combine(directory, $"{FileNameWithoutExtension(app)}.runtimeconfig.json");
    }

    /// <summary>
    ///     hostfxr's <c>get_filename_without_ext</c>: the name after the last <c>/</c> or <c>\</c> (on every
    ///     platform), less anything from its last <c>.</c>.
    /// </summary>
    private static string FileNameWithoutExtension(string path)
    {
        var start = path.LastIndexOfAny(['/', '\\']) + 1;
        var dot = path.LastIndexOf('.');
        return dot < start ? path.Substring(start) : path.Substring(start, dot - start);
    }

    /// <summary>
    ///     <paramref name="path" /> with every symbolic link in it resolved, as C's <c>realpath</c> resolves it: a
    ///     <c>..</c> steps up from wherever the components before it, links resolved, led. Null where realpath fails
    ///     because the path runs through something which is not a directory.
    /// </summary>
    /// <exception cref="NotSupportedException">
    ///     The path runs through more links than <see cref="MaxSymlinksBeforeRefusal" />. realpath fails there with
    ///     ELOOP on some platforms and not others.
    /// </exception>
    private static string? RealPath(string path)
    {
        var absolute = Path.IsPathRooted(path) ? path : Path.Combine(Environment.CurrentDirectory, path);

        // realpath counts every link it follows in one resolution, not only nested ones.
        var links = 0;
        return Resolve("/", absolute.Split('/', StringSplitOptions.RemoveEmptyEntries));

        // `resolved` is a directory with no links in it; resolve `components` on top of it.
        string? Resolve(string resolved, IReadOnlyList<string> components)
        {
            foreach (var component in components)
            {
                // realpath fails on a path through something which is not a directory.
                if (!Directory.Exists(resolved)) return null;

                if (component == ".") continue;

                if (component == "..")
                {
                    resolved = Path.GetDirectoryName(resolved) ?? resolved;
                    continue;
                }

                var next = Path.Combine(resolved, component);
                var target = new FileInfo(next).LinkTarget;
                if (target is null)
                {
                    resolved = next;
                    continue;
                }

                links++;
                if (links > MaxSymlinksBeforeRefusal)
                    throw new NotSupportedException(
                        $"Resolving {path} follows more than {MaxSymlinksBeforeRefusal} symbolic links, past which realpath fails (ELOOP) on some platforms and not others.");

                var followed = target.StartsWith('/')
                    ? Resolve("/", target.Split('/', StringSplitOptions.RemoveEmptyEntries))
                    : Resolve(resolved, target.Split('/', StringSplitOptions.RemoveEmptyEntries));
                if (followed is null) return null;

                // A target ending in `/` names a directory. Where there is nothing there, every realpath fails. Where
                // there is something other than a directory, glibc's realpath fails (ENOTDIR) and macOS's resolves it
                // anyway, so there is no one answer to give.
                if (target.EndsWith('/') && !Directory.Exists(followed) && !File.Exists(followed)) return null;
                if (target.EndsWith('/') && !Directory.Exists(followed))
                    throw new NotSupportedException(
                        $"Resolving {path} follows the link {next} to '{target}', whose trailing `/` names a directory, but it is not one. realpath fails there on Linux and not on macOS.");

                resolved = followed;
            }

            return resolved;
        }
    }

    /// <summary>
    ///     Whether hostfxr on Windows may search the global .NET installations for an application with target
    ///     framework major version <paramref name="tfmMajor" />: <c>runtime_config_t::get_is_multilevel_lookup_disabled</c> turns it off
    ///     from .NET 7, and an unset or 1-valued DOTNET_MULTILEVEL_LOOKUP leaves it on.
    /// </summary>
    private static bool MultilevelLookupMayApply(TfmMajorVersion tfmMajor)
    {
        var env = Environment.GetEnvironmentVariable("DOTNET_MULTILEVEL_LOOKUP");
        if (!string.IsNullOrEmpty(env) && !AtoiIsOne(env)) return false;

        // An unknown version disables multi-level lookup, as does any from 7.
        return tfmMajor is TfmMajorVersion.Known { Value: < 7 };
    }

    /// <summary>
    ///     Whether <paramref name="version" /> has a numeric prerelease identifier too wide for 32 bits. hostfxr
    ///     truncates such an identifier to 32 bits before comparing, where <see cref="FxVersion" /> compares it at full
    ///     width, so the two can rank versions differently.
    /// </summary>
    private static bool HasWidePrereleaseIdentifier(FxVersion version)
    {
        if (!version.IsPrerelease) return false;

        foreach (var identifier in version.Pre.Substring(1).Split('.'))
            if (identifier.Length > 0 && identifier.All(c => c is >= '0' and <= '9')
                && (identifier.Length > 10 || ulong.Parse(identifier) > uint.MaxValue))
                return true;

        return false;
    }

    private static string WidePrereleaseRefusal(string what)
    {
        return
            $"The version {what} has a numeric prerelease identifier wider than 32 bits. hostfxr truncates it to 32 bits before comparing versions, and this library does not model that.";
    }

    /// <summary>
    ///     hostfxr's <c>reconcile_fx_references</c>: one reference which satisfies both <paramref name="a" /> and
    ///     <paramref name="b" />, which name the same framework. It takes the higher of the two versions, with the
    ///     more restrictive of their compatibility ranges.
    /// </summary>
    /// <exception cref="InvalidDataException">No version can satisfy both references.</exception>
    private static FrameworkReference Reconcile(FrameworkReference a, FrameworkReference b)
    {
        var aIsHigher = a.Requested.ParsedVersion >= b.Requested.ParsedVersion;
        var lower = aIsHigher ? b : a;
        var higher = aIsHigher ? a : b;

        if (!lower.IsCompatibleWithHigherVersion(higher.Requested.ParsedVersion))
            throw new InvalidDataException(
                $"Framework '{a.Name}' is referenced at version '{lower.Requested.Version}' with the roll-forward policy {lower.Policy}, which does not admit version '{higher.Requested.Version}' of another reference to it, so hostfxr would refuse to launch the application.");

        // merge_roll_forward_settings_from
        return higher with
        {
            Range = (CompatibilityRange)Math.Min((int)higher.Range, (int)lower.Range),
            RollToHighest = higher.RollToHighest || lower.RollToHighest,
            PreferRelease = higher.PreferRelease || lower.PreferRelease
        };
    }

    /// <summary>
    ///     The installed framework which <paramref name="reference" /> resolves to, and the framework as hostfxr
    ///     reports it, or null when hostfxr would find none.
    /// </summary>
    private static (ResolvedFramework Framework, DotnetEnvironmentFrameworkInfo Installed)? ResolveReference(
        FrameworkReference reference, DotnetEnvironmentInfo env)
    {
        var policy = reference.Policy;

        // Every parsed version of the framework is a candidate hostfxr ranks, except on the exact path, which compares
        // spellings only.
        if (policy != RollForward.Disable)
            foreach (var candidate in env.Frameworks)
                if (string.Equals(candidate.Name, reference.Name, StringComparison.Ordinal)
                    && FxVersion.ParseOrNull(candidate.Version) is { } parsed
                    && HasWidePrereleaseIdentifier(parsed))
                    throw new NotSupportedException(WidePrereleaseRefusal($"{candidate.Name} {candidate.Version}"));

        var installed = ResolveAgainstInstalled(reference.Name, reference.Requested, policy, reference.PreferRelease,
            env);
        if (installed is null) return null;

        if (policy != RollForward.Disable)
        {
            // Two installed versions differing only in build metadata tie, and hostfxr takes whichever readdir listed
            // last; the installation reaches us sorted, so that order is lost.
            var chosen = FxVersion.ParseOrNull(installed.Version);
            if (env.Frameworks.Any(other =>
                    string.Equals(other.Name, installed.Name, StringComparison.Ordinal)
                    && !string.Equals(other.Version, installed.Version, StringComparison.Ordinal)
                    && FxVersion.ParseOrNull(other.Version) == chosen))
                throw new NotSupportedException(
                    $"Framework '{installed.Name}' is installed at versions differing from '{installed.Version}' only in build metadata. hostfxr chooses among them by the order the filesystem lists them in, which this library cannot see.");

            return (new ResolvedFramework(reference.Name, installed.Version,
                Path.Combine(installed.Path, installed.Version)), installed);
        }

        // On the exact path hostfxr appends the requested version's spelling to the framework's directory, and takes
        // the result if it holds the framework's deps.json. The installed version matched that spelling ignoring case,
        // so whether the directory exists under the requested spelling is the filesystem's call.
        var directory = Path.Combine(installed.Path, reference.Requested.Version);
        // hostfxr's file_exists_in_dir asks access(F_OK), which a directory also satisfies.
        var depsFile = Path.Combine(directory, $"{reference.Name}.deps.json");
        if (!File.Exists(depsFile) && !Directory.Exists(depsFile)) return null;
        return (new ResolvedFramework(reference.Name, reference.Requested.Version, directory), installed);
    }

    /// <summary>
    ///     What hostfxr would read from the runtimeconfig at <paramref name="path" />, together with the
    ///     runtimeconfig.dev.json beside it.
    /// </summary>
    /// <param name="path">The runtimeconfig.json.</param>
    /// <param name="absentWins">
    ///     Whether a missing runtimeconfig.json is <see cref="ConfigForResolution.Absent" /> whatever the
    ///     runtimeconfig.dev.json says. Otherwise the dev file is read as hostfxr reads it, and can make the answer
    ///     <see cref="ConfigForResolution.Unsupported" />.
    /// </param>
    private static ConfigForResolution ReadConfigForResolution(string path, bool absentWins)
    {
        var devPath = path.Substring(0, path.Length - ".json".Length) + ".dev.json";

        // Each file is read once, in hostfxr's order, dev file first: reading may not be pure (a FIFO, say). Whether
        // the main file exists is asked first, which reads nothing.
        var (mainReal, mainOutcome) = LocateHostJson(path);
        if (absentWins && mainOutcome is HostJsonFile.Absent) return new ConfigForResolution.Absent();

        // hostfxr ignores the dev file if it cannot read or parse it.
        HostString? devTfm = null;
        switch (ReadHostJson(devPath))
        {
            case HostJsonFile.Unknowable unknowable:
                return new ConfigForResolution.Unsupported(unknowable.Reason);
            case HostJsonFile.Parsed { Root: var devRoot }:
                if (devRoot.FirstMember("runtimeOptions") is HostJsonValue.Object devOptions)
                {
                    foreach (var name in DevResolutionProperties)
                        if (devOptions.FirstMember(name) is not null)
                            return new ConfigForResolution.Unsupported(
                                $"The runtimeconfig.dev.json at {devPath} sets `{name}`, which affects framework resolution, and this library does not model a runtimeconfig.dev.json.");

                    ConfigForResolution DevUndefined(string what) =>
                        new ConfigForResolution.Unsupported(
                            $"The runtimeconfig.dev.json at {devPath} has {what}, with which hostfxr's behaviour is undefined.");

                    // hostfxr ignores the dev file's failure, but keeps what it read before failing; it reads the
                    // tfm only if it reads on past `additionalProbingPaths`.
                    var (readsOn, earlyFailure) = ReadOptionsBeforeRollForward(devOptions, DevUndefined);
                    if (earlyFailure is not null) return earlyFailure;
                    if (readsOn)
                    {
                        ConfigForResolution? failure;
                        (devTfm, failure) = ReadTfm(devOptions, DevUndefined);
                        if (failure is not null) return failure;
                    }
                }

                break;
        }

        var config = (mainOutcome ?? ReadLocatedHostJson(mainReal!, path)) switch
        {
            // hostfxr's runtime_config_t::ensure_parsed: "Not existing is not an error."
            HostJsonFile.Absent => new ConfigForResolution.Absent(),
            HostJsonFile.Invalid invalid => new ConfigForResolution.Invalid(invalid.Reason),
            HostJsonFile.Unknowable unknowable => new ConfigForResolution.Unsupported(unknowable.Reason),
            HostJsonFile.Parsed parsed => ParseConfig(parsed.Root, path),
            var other => throw new InvalidOperationException($"unrecognised file outcome {other}")
        };

        // hostfxr reads both files into one runtime_config_t, so the dev file's tfm stands unless the
        // runtimeconfig.json has one of its own.
        return config is ConfigForResolution.Present { Config: { Tfm: null } present } && devTfm is not null
            ? new ConfigForResolution.Present(present with { Tfm = devTfm })
            : config;
    }

    /// <summary>
    ///     Read the file at <paramref name="path" /> as hostfxr's <c>json_parser_t::parse_file</c> reads it, having
    ///     found it as hostfxr finds it.
    /// </summary>
    private static HostJsonFile ReadHostJson(string path)
    {
        var (real, outcome) = LocateHostJson(path);
        return outcome ?? ReadLocatedHostJson(real!, path);
    }

    /// <summary>
    ///     The file hostfxr reads for the JSON at <paramref name="path" />, or, where it reads none, what it makes of
    ///     that. Exactly one of the two is non-null. Nothing is read.
    /// </summary>
    /// <exception cref="NotSupportedException">See <see cref="RealPath" />.</exception>
    private static (string? Real, HostJsonFile? Outcome) LocateHostJson(string path)
    {
        // hostfxr asks realpath whether the file exists, and reads a failure (a link to nothing, a component which is
        // not a directory) as the file not existing. realpath follows a link's `..` from the link's target; .NET's
        // ResolveLinkTarget collapses it lexically, so the path is resolved here as realpath resolves it. A path
        // through too many links, where realpath's ELOOP differs by platform, is refused by RealPath. Windows has no
        // such links to follow.
        var real = OperatingSystem.IsWindows() ? Path.GetFullPath(path) : RealPath(path);

        if (real is null) return (null, new HostJsonFile.Absent());

        // A directory satisfies realpath; then hostfxr fails to read it.
        if (Directory.Exists(real))
            return (null, new HostJsonFile.Invalid($"hostfxr cannot read {path}, which is a directory."));

        if (!File.Exists(real)) return (null, new HostJsonFile.Absent());
        return (real, null);
    }

    /// <summary>What hostfxr reads from <paramref name="real" />, which <see cref="LocateHostJson" /> found for <paramref name="path" />.</summary>
    private static HostJsonFile ReadLocatedHostJson(string real, string path)
    {
        byte[] bytes;
        try
        {
            // hostfxr cannot read a file whose size is 0: from 10 it maps the file, and a mapping of length 0 fails;
            // before 10 it reads as many bytes as the file's size, and finds an empty document (or, for a pipe, no
            // size). On Unix a FIFO is of size 0 until something has it open, so this is how a FIFO is not opened here:
            // opening one waits for a writer, and hostfxr reads nothing from it. (A FIFO which something already has
            // open, and has written to, may not be of size 0; then this reads it, where hostfxr would fail to.) On
            // Windows, where there are no such files, FileInfo gives a symbolic link's own size, not its target's; an
            // empty file there is an empty document, which ParseHostJson refuses as hostfxr does.
            if (!OperatingSystem.IsWindows() && new FileInfo(real).Length == 0)
                return new HostJsonFile.Invalid($"hostfxr cannot read {path}, which is empty (or a FIFO).");

            bytes = File.ReadAllBytes(real);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new HostJsonFile.Invalid($"hostfxr cannot read {path}: {e.Message}");
        }

        return ParseHostJson(bytes, path);
    }

    /// <summary>
    ///     Parse <paramref name="bytes" />, the contents of the file at <paramref name="path" />, as hostfxr's
    ///     <c>json_parser_t::parse_file</c> parses them.
    /// </summary>
    private static HostJsonFile ParseHostJson(byte[] bytes, string path)
    {
        // The host's page size need not be this process's: on arm64 macOS, with 16 KiB pages, an x64 host runs under
        // Rosetta with 4 KiB pages. Every page size is a whole number of 4 KiB, so a file which may end at a page
        // boundary for some host ends at a 4 KiB boundary, and reading as if pages were 4 KiB gives no answer
        // wherever some host's might be past the end.
        return HostJson.Parse(bytes, HostJson.CurrentPlatform, HostJson.SmallestPageSize) switch
        {
            HostJsonParse.Parsed parsed => new HostJsonFile.Parsed(parsed.Root),
            HostJsonParse.Rejected rejected => new HostJsonFile.Invalid(
                $"hostfxr cannot parse {path}: {rejected.Reason}"),
            HostJsonParse.Unknowable unknowable => new HostJsonFile.Unknowable(
                $"Whether hostfxr can read {path} is not known: {unknowable.Reason}"),
            var other => throw new InvalidOperationException($"unrecognised parse outcome {other}")
        };
    }

    /// <summary>
    ///     What reading one runtimeconfig file from disk came to. This is
    ///     <c>type HostJsonFile = | Absent | Invalid of string | Unknowable of string | Parsed of HostJsonValue.Object</c>.
    /// </summary>
    private abstract record HostJsonFile
    {
        /// <summary>There is no such file, as hostfxr judges it.</summary>
        public sealed record Absent : HostJsonFile;

        /// <summary>hostfxr cannot read or parse the file, for this reason.</summary>
        public sealed record Invalid(string Reason) : HostJsonFile;

        /// <summary>Whether hostfxr can read the file is not known, for this reason.</summary>
        public sealed record Unknowable(string Reason) : HostJsonFile;

        /// <summary>hostfxr reads the file as this object.</summary>
        public sealed record Parsed(HostJsonValue.Object Root) : HostJsonFile;
    }

    /// <summary>
    ///     The text of the string <paramref name="value" />, or a description of why hostfxr's use of it is not
    ///     modelled: it holds a NUL, at which hostfxr's C strings stop, or it is not UTF-8, which hostfxr on Unix uses
    ///     as raw bytes.
    /// </summary>
    private static (string? Text, string? Unmodelled) StringForHostfxr(HostString value)
    {
        if (value.ContainsNul) return (null, "holding NUL");
        if (value.Text is null) return (null, "which is not UTF-8");
        return (value.Text, null);
    }

    /// <summary>
    ///     hostfxr's <c>runtime_config_t::parse_opts</c> over the runtimeconfig <paramref name="root" />, as far as it
    ///     concerns framework resolution.
    /// </summary>
    private static ConfigForResolution ParseConfig(HostJsonValue.Object root, string path)
    {
        if (root.FirstMember("runtimeOptions") is not { } optionsValue)
            return new ConfigForResolution.Invalid($"The runtimeconfig at {path} has no `runtimeOptions`.");

        if (optionsValue is HostJsonValue.Null)
            return new ConfigForResolution.Present(new HostRuntimeConfig(false, [], null));

        if (optionsValue is not HostJsonValue.Object options)
            return new ConfigForResolution.Invalid(
                $"The runtimeconfig at {path} has a `runtimeOptions` which is not an object.");

        // Below, a value of a type which hostfxr's rapidjson accessors do not expect is undefined behaviour there, so
        // it is refused rather than given a meaning.
        ConfigForResolution Undefined(string what)
        {
            return new ConfigForResolution.Unsupported(
                $"The runtimeconfig at {path} has {what}, on which hostfxr's behaviour is undefined.");
        }

        var (readsOn, earlyFailure) = ReadOptionsBeforeRollForward(options, Undefined);
        if (earlyFailure is not null) return earlyFailure;
        if (!readsOn)
            return new ConfigForResolution.Invalid(
                $"The runtimeconfig at {path} has an `additionalProbingPaths` which is neither a string nor an array.");

        var policy = RollForward.Minor;
        if (options.FirstMember("rollForward") is { } rollForward)
        {
            if (rollForward is not HostJsonValue.String { Value: var rollForwardString })
                return Undefined("a `rollForward` which is not a string");

            // hostfxr reads strings up to a NUL.
            if (rollForwardString.ContainsNul) return Undefined("a `rollForward` holding NUL");

            // hostfxr compares the bytes with strcasecmp, so bytes which are not UTF-8 name no policy.
            var parsed = rollForwardString.Text is null ? null : ParseRollForwardName(rollForwardString.Text);
            if (parsed is null)
                return new ConfigForResolution.Invalid(
                    $"The runtimeconfig at {path} has the `rollForward` '{rollForwardString}', which is not a policy name.");

            policy = parsed.Value;
        }

        foreach (var unmodelled in new[] { "applyPatches", "rollForwardOnNoCandidateFx" })
            if (options.FirstMember(unmodelled) is not null)
                return new ConfigForResolution.Unsupported(
                    $"The runtimeconfig at {path} sets `{unmodelled}`, which hostfxr honours and this library does not model.");

        var (tfm, tfmFailure) = ReadTfm(options, Undefined);
        if (tfmFailure is not null) return tfmFailure;

        var frameworkDependent = false;
        var references = new List<FrameworkReference>();

        if (options.FirstMember("framework") is { } single)
        {
            frameworkDependent = true;
            var (reference, failure) = ParseReference(single, policy, path, Undefined);
            if (failure is not null) return failure;
            references.Add(reference!);
        }

        if (options.FirstMember("frameworks") is { } array)
        {
            frameworkDependent = true;
            if (array is not HostJsonValue.Array frameworksArray)
                return Undefined("a `frameworks` which is not an array");

            foreach (var element in frameworksArray.Items)
            {
                var (reference, failure) = ParseReference(element, policy, path, Undefined);
                if (failure is not null) return failure;
                if (references.Any(r => string.Equals(r.Name, reference!.Name, StringComparison.Ordinal)))
                    return new ConfigForResolution.Invalid(
                        $"The runtimeconfig at {path} names framework '{reference!.Name}' more than once.");
                references.Add(reference!);
            }
        }

        if (options.FirstMember("includedFrameworks") is { } included)
        {
            if (frameworkDependent)
                return new ConfigForResolution.Invalid(
                    $"The runtimeconfig at {path} has both `framework`/`frameworks` and `includedFrameworks`.");

            if (included is not HostJsonValue.Array includedArray)
                return Undefined("an `includedFrameworks` which is not an array");

            var names = new List<string>();
            foreach (var element in includedArray.Items)
            {
                var (name, _, failure) = ParseNameAndVersion(element, path, Undefined);
                if (failure is not null) return failure;
                if (names.Contains(name!, StringComparer.Ordinal))
                    return new ConfigForResolution.Invalid(
                        $"The runtimeconfig at {path} names framework '{name}' more than once.");
                names.Add(name!);
            }
        }

        return new ConfigForResolution.Present(new HostRuntimeConfig(frameworkDependent, references, tfm));
    }

    /// <summary>
    ///     The name and version of the framework reference <paramref name="element" />, checking that it has a string
    ///     name and a string version, as hostfxr's <c>parse_framework</c> does first.
    /// </summary>
    private static (string? Name, string? Version, ConfigForResolution? Failure) ParseNameAndVersion(
        HostJsonValue element, string path, Func<string, ConfigForResolution> undefined)
    {
        if (element is not HostJsonValue.Object reference)
            return (null, null, undefined("a framework reference which is not an object"));

        if (reference.FirstMember("name") is not { } nameValue)
            return (null, null,
                new ConfigForResolution.Invalid($"The runtimeconfig at {path} has a framework reference with no `name`."));
        if (nameValue is not HostJsonValue.String { Value: var nameString })
            return (null, null, undefined("a framework name which is not a string"));
        var (name, nameUnmodelled) = StringForHostfxr(nameString);
        if (nameUnmodelled is not null)
            return (null, null, new ConfigForResolution.Unsupported(
                $"The runtimeconfig at {path} has a framework name {nameUnmodelled}, which hostfxr reads into a path in a way this library does not model."));
        // hostfxr puts the name into a path, so a name which is itself a path finds whatever directory it leads to.
        if (name!.IndexOfAny(['/', '\\']) >= 0 || name is "." or "..")
            return (null, null, new ConfigForResolution.Unsupported(
                $"The runtimeconfig at {path} names the framework '{name}', which hostfxr reads as a path, and this library does not model that."));

        if (reference.FirstMember("version") is not { } versionValue)
            return (null, null, new ConfigForResolution.Invalid(
                $"The runtimeconfig at {path} has no `version` for framework '{name}'."));
        if (versionValue is not HostJsonValue.String { Value: var versionString })
            return (null, null, undefined("a framework version which is not a string"));
        var (version, versionUnmodelled) = StringForHostfxr(versionString);
        if (versionUnmodelled is not null)
            return (null, null, undefined($"a framework version {versionUnmodelled}"));

        return (name, version, null);
    }

    /// <summary>
    ///     The reference which hostfxr's <c>parse_framework</c> makes from <paramref name="element" />, in a
    ///     runtimeconfig whose own policy (or the default) is <paramref name="policy" />.
    /// </summary>
    private static (FrameworkReference? Reference, ConfigForResolution? Failure) ParseReference(HostJsonValue element,
        RollForward policy, string path, Func<string, ConfigForResolution> undefined)
    {
        var (name, version, failure) = ParseNameAndVersion(element, path, undefined);
        if (failure is not null) return (null, failure);

        // hostfxr ignores a failure to parse the version, and goes on with an empty one.
        var parsedVersion = FxVersion.ParseOrNull(version!);
        if (parsedVersion is null)
            return (null, undefined($"the version '{version}' of framework '{name}', which does not parse"));

        if (HasWidePrereleaseIdentifier(parsedVersion))
            return (null, new ConfigForResolution.Unsupported(WidePrereleaseRefusal(version!)));

        var reference = (HostJsonValue.Object)element;
        foreach (var unmodelled in new[] { "rollForward", "applyPatches", "rollForwardOnNoCandidateFx" })
            if (reference.FirstMember(unmodelled) is not null)
                return (null, new ConfigForResolution.Unsupported(
                    $"The runtimeconfig at {path} sets `{unmodelled}` on its reference to framework '{name}', which hostfxr honours and this library does not model."));

        // Step 4 of runtime_config.cpp: DOTNET_ROLL_FORWARD, which hostfxr reads here, once per reference.
        RollForward effectivePolicy;
        try
        {
            effectivePolicy = ApplyRollForwardEnv(policy);
        }
        catch (ArgumentException e)
        {
            return (null, new ConfigForResolution.Invalid(e.Message));
        }

        return (FrameworkReference.Of(name!, new RequestedFramework(version!, parsedVersion), effectivePolicy,
            RollForwardToPrereleaseFromEnv()), null);
    }

    /// <summary>
    ///     One run of hostfxr's <c>resolve_frameworks</c> against the installed frameworks <paramref name="env" />,
    ///     for the application whose runtimeconfig is at <paramref name="appConfigPath" />. It reads a framework's
    ///     runtimeconfig only when it reaches that framework, as hostfxr does.
    /// </summary>
    private sealed class FrameworkWalk(DotnetEnvironmentInfo env, string appConfigPath)
    {
        private readonly Dictionary<DotnetEnvironmentFrameworkInfo, ConfigForResolution> _configs = new();

        // hostfxr's m_effective_fx_references, which survives the restarts.
        private readonly Dictionary<string, FrameworkReference> _effective = new(StringComparer.Ordinal);

        public IReadOnlyList<ResolvedFramework> Resolve(IReadOnlyList<FrameworkReference> appReferences)
        {
            // hostfxr makes one attempt and then up to MaxFrameworkResolveRetries more.
            for (var attempt = 0; attempt <= MaxFrameworkResolveRetries; attempt++)
            {
                var resolved = new List<ResolvedFramework>();
                if (ReadFramework(appReferences, null, resolved)) return resolved;
            }

            throw new InvalidDataException(
                $"hostfxr restarts its framework resolution at most {MaxFrameworkResolveRetries} times, and resolving the frameworks for {appConfigPath} needed more.");
        }

        /// <summary>
        ///     hostfxr's <c>read_framework</c>: resolve each of <paramref name="references" />, which one runtimeconfig
        ///     made, and then the frameworks each of those names, appending them to <paramref name="resolved" />.
        /// </summary>
        /// <param name="references">The framework references of one runtimeconfig, in its order.</param>
        /// <param name="effectiveParent">
        ///     The effective reference which resolved the framework whose runtimeconfig made
        ///     <paramref name="references" />, or null for the application's.
        /// </param>
        /// <param name="resolved">
        ///     The frameworks resolved so far, in hostfxr's order. A framework is appended when it is first resolved,
        ///     and moved to the end whenever another reference to it is met, so that it comes after everything naming
        ///     it.
        /// </param>
        /// <returns>
        ///     True on success; false when a reference changed the effective reference of a framework which is already
        ///     resolved, so that hostfxr restarts the walk (its <c>FrameworkCompatRetry</c>).
        /// </returns>
        private bool ReadFramework(IReadOnlyList<FrameworkReference> references, FrameworkReference? effectiveParent,
            List<ResolvedFramework> resolved)
        {
            // update_newest_references
            foreach (var reference in references) _effective.TryAdd(reference.Name, reference);

            foreach (var original in references)
            {
                // "Propagate the roll_to_highest_version into all framework references inside the framework"
                var reference = effectiveParent is { RollToHighest: true }
                    ? original with { RollToHighest = true }
                    : original;

                var currentEffective = _effective[reference.Name];
                var newEffective = Reconcile(reference, currentEffective);

                var existing =
                    resolved.FindIndex(fx => string.Equals(fx.Name, reference.Name, StringComparison.Ordinal));
                if (existing < 0)
                {
                    _effective[reference.Name] = newEffective;

                    var (framework, installed) = ResolveReference(newEffective, env) ??
                                                 throw new DirectoryNotFoundException(
                                                     $"No installed version of framework '{newEffective.Name}' satisfies the reference to version '{newEffective.Requested.Version}' with the roll-forward policy {newEffective.Policy}, so hostfxr would refuse to launch the application.");

                    var baseReferences = ConfigOf(installed) switch
                    {
                        // hostfxr reads a framework without a runtimeconfig as one with no base frameworks.
                        ConfigForResolution.Absent => [],
                        ConfigForResolution.Present present => present.Config.References,
                        ConfigForResolution.Invalid invalid => throw new InvalidDataException(invalid.Reason),
                        ConfigForResolution.Unsupported unsupported => throw new NotSupportedException(
                            unsupported.Reason),
                        var other => throw new InvalidOperationException($"unrecognised config outcome {other}")
                    };

                    resolved.Add(framework);
                    if (!ReadFramework(baseReferences, newEffective, resolved)) return false;
                }
                else
                {
                    if (newEffective != currentEffective)
                    {
                        _effective[reference.Name] = newEffective;
                        return false;
                    }

                    // "Success but move it to the back ... so that lower-level frameworks come last"
                    var framework = resolved[existing];
                    resolved.RemoveAt(existing);
                    resolved.Add(framework);
                }
            }

            return true;
        }

        private ConfigForResolution ConfigOf(DotnetEnvironmentFrameworkInfo installed)
        {
            if (!_configs.TryGetValue(installed, out var config))
            {
                config = ReadConfigForResolution(Path.Combine(installed.Path, installed.Version,
                    $"{installed.Name}.runtimeconfig.json"), false);
                _configs[installed] = config;
            }

            return config;
        }
    }

    /// <summary>
    ///     What framework resolution needs of one runtimeconfig, as hostfxr reads it.
    /// </summary>
    /// <param name="IsFrameworkDependent">Whether it has a <c>framework</c> or <c>frameworks</c> property.</param>
    /// <param name="References">The framework references it makes, in its order.</param>
    /// <param name="Tfm">
    ///     Its <c>tfm</c>, if it has one: for an application, its runtimeconfig.dev.json's if its runtimeconfig.json
    ///     has none.
    /// </param>
    private sealed record HostRuntimeConfig(
        bool IsFrameworkDependent,
        IReadOnlyList<FrameworkReference> References,
        HostString? Tfm);

    /// <summary>
    ///     What <c>runtime_config_t::parse_opts</c> makes of the options it reads first, <c>configProperties</c> and
    ///     <c>additionalProbingPaths</c>: whether it reads on past them, or why its behaviour is undefined. It stops,
    ///     failing, at an <c>additionalProbingPaths</c> which is neither a string nor an array.
    /// </summary>
    private static (bool ReadsOn, ConfigForResolution? Failure) ReadOptionsBeforeRollForward(
        HostJsonValue.Object options,
        Func<string, ConfigForResolution> undefined)
    {
        // hostfxr takes the value as an object without checking.
        if (options.FirstMember("configProperties") is not null and not HostJsonValue.Object)
            return (false, undefined("a `configProperties` which is not an object"));

        switch (options.FirstMember("additionalProbingPaths"))
        {
            case null:
            case HostJsonValue.String:
                return (true, null);
            case HostJsonValue.Array probeArray:
                // hostfxr takes each element as a string without checking.
                return probeArray.Items.Any(p => p is not HostJsonValue.String)
                    ? (false, undefined("an `additionalProbingPaths` entry which is not a string"))
                    : (true, null);
            default:
                return (false, null);
        }
    }

    /// <summary>
    ///     The <c>tfm</c> of <paramref name="options" />, if it has one, as <c>runtime_config_t::parse_opts</c>
    ///     takes it with <c>GetString</c>; or why hostfxr's behaviour with it is undefined.
    /// </summary>
    private static (HostString? Tfm, ConfigForResolution? Failure) ReadTfm(
        HostJsonValue.Object options,
        Func<string, ConfigForResolution> undefined)
    {
        if (options.FirstMember("tfm") is not { } tfmValue) return (null, null);
        if (tfmValue is not HostJsonValue.String { Value: var tfm }) return (null, undefined("a `tfm` which is not a string"));
        // hostfxr copies the string out as a C string, up to any NUL.
        return (tfm.TruncatedAtNul(), null);
    }

    /// <summary>
    ///     <paramref name="tfm" />'s code units as hostfxr holds them: UTF-16 on Windows, where every string the
    ///     host's reader accepts is UTF-8, and bytes elsewhere.
    /// </summary>
    private static int[] TfmUnits(HostString tfm)
    {
        if (!OperatingSystem.IsWindows()) return tfm.Bytes.ToArray().Select(b => (int)b).ToArray();
        Debug.Assert(tfm.Text is not null, "on Windows the host's reader refuses a string which is not UTF-8");
        return tfm.Text!.Select(c => (int)c).ToArray();
    }

    /// <summary>
    ///     What hostfxr's <c>runtime_config_t::get_compat_major_version_from_tfm</c> makes of a tfm. This is
    ///     <c>type TfmMajorVersion = | Unknown | Known of uint64 | Overflows</c>.
    /// </summary>
    internal abstract record TfmMajorVersion
    {
        private TfmMajorVersion()
        {
        }

        /// <summary>No major version: hostfxr takes the application to be for .NET 7 or later.</summary>
        public sealed record Unknown : TfmMajorVersion;

        /// <summary>This major version.</summary>
        public sealed record Known(ulong Value) : TfmMajorVersion;

        /// <summary>Digits too many for an <c>unsigned long</c>, on which <c>std::stoul</c> throws and the host aborts.</summary>
        public sealed record Overflows : TfmMajorVersion;
    }

    /// <summary>
    ///     <c>runtime_config_t::get_compat_major_version_from_tfm</c>, given the tfm's code units as hostfxr holds
    ///     them, and the width of the platform's <c>unsigned long</c>. hostfxr skips "netcoreapp" if the tfm starts
    ///     with it (exactly), and otherwise three units unchecked; then reads a run of ASCII digits, which must stop
    ///     before the tfm ends.
    /// </summary>
    internal static TfmMajorVersion CompatMajorVersion(ReadOnlySpan<int> tfm, int unsignedLongBits)
    {
        Debug.Assert(unsignedLongBits is 32 or 64, "unsigned long is 32 or 64 bits");
        if (tfm.Length == 0) return new TfmMajorVersion.Unknown();

        const string netcoreapp = "netcoreapp";
        var isNetcoreapp = tfm.Length >= netcoreapp.Length;
        for (var i = 0; isNetcoreapp && i < netcoreapp.Length; i++) isNetcoreapp = tfm[i] == netcoreapp[i];
        var start = isNetcoreapp ? netcoreapp.Length : "net".Length;
        if (start >= tfm.Length) return new TfmMajorVersion.Unknown();

        var end = start;
        while (end < tfm.Length && tfm[end] is >= '0' and <= '9') end++;
        if (end == start || end == tfm.Length) return new TfmMajorVersion.Unknown();

        // std::stoul, which throws out_of_range past the largest unsigned long.
        var max = unsignedLongBits == 64 ? ulong.MaxValue : uint.MaxValue;
        UInt128 value = 0;
        for (var i = start; i < end; i++)
        {
            value = value * 10 + (UInt128)(tfm[i] - '0');
            if (value > max) return new TfmMajorVersion.Overflows();
        }

        return new TfmMajorVersion.Known((ulong)value);
    }

    /// <summary>
    ///     What hostfxr would read from one runtimeconfig. This is
    ///     <c>type ConfigForResolution = | Absent | Present of HostRuntimeConfig | Invalid of string | Unsupported of string</c>.
    /// </summary>
    private abstract record ConfigForResolution
    {
        /// <summary>There is no such file, which hostfxr reads as a runtimeconfig naming no frameworks.</summary>
        public sealed record Absent : ConfigForResolution;

        /// <summary>The file, as framework resolution reads it.</summary>
        public sealed record Present(HostRuntimeConfig Config) : ConfigForResolution;

        /// <summary>hostfxr would report the file as invalid, for this reason.</summary>
        public sealed record Invalid(string Reason) : ConfigForResolution;

        /// <summary>The file holds a setting which is not modelled, as this explains.</summary>
        public sealed record Unsupported(string Reason) : ConfigForResolution;
    }

    /// <summary>
    ///     hostfxr's <c>version_compatibility_range_t</c>, in its order: each admits every version the one before it
    ///     does.
    /// </summary>
    private enum CompatibilityRange
    {
        Exact = 0,
        Patch = 1,
        Minor = 2,
        Major = 3
    }

    /// <summary>
    ///     hostfxr's <c>fx_reference_t</c>: a reference to framework <paramref name="Name" /> at
    ///     <paramref name="Requested" />, with the settings which decide how it rolls forward.
    /// </summary>
    /// <remarks>
    ///     hostfxr's <c>apply_patches</c> is always true here: only the settings which this library refuses can make
    ///     it false.
    /// </remarks>
    /// <param name="Name">The framework's name.</param>
    /// <param name="Requested">The version requested.</param>
    /// <param name="Range">How far from <paramref name="Requested" /> a version may be and still be admitted.</param>
    /// <param name="RollToHighest">Whether to take the highest admissible version rather than the lowest.</param>
    /// <param name="PreferRelease">Whether to search the release versions alone before searching them all.</param>
    private sealed record FrameworkReference(
        string Name,
        RequestedFramework Requested,
        CompatibilityRange Range,
        bool RollToHighest,
        bool PreferRelease)
    {
        /// <summary>
        ///     The policy which behaves as this reference's range and <see cref="RollToHighest" /> do together.
        ///     hostfxr ignores <c>roll_to_highest_version</c> for the exact and patch ranges.
        /// </summary>
        public RollForward Policy => Range switch
        {
            CompatibilityRange.Exact => RollForward.Disable,
            CompatibilityRange.Patch => RollForward.LatestPatch,
            CompatibilityRange.Minor => RollToHighest ? RollForward.LatestMinor : RollForward.Minor,
            CompatibilityRange.Major => RollToHighest ? RollForward.LatestMajor : RollForward.Major,
            _ => throw new InvalidOperationException($"unrecognised compatibility range {Range}")
        };

        /// <summary>
        ///     The reference which runtimeconfig.cpp's <c>parse_framework</c> makes to framework
        ///     <paramref name="name" /> at <paramref name="requested" />, whose runtimeconfig (with DOTNET_ROLL_FORWARD
        ///     applied) sets the policy <paramref name="policy" />.
        /// </summary>
        public static FrameworkReference Of(string name, RequestedFramework requested, RollForward policy,
            bool rollForwardToPrerelease)
        {
            // fx_reference_t::set_roll_forward
            var (range, rollToHighest) = policy switch
            {
                RollForward.Disable => (CompatibilityRange.Exact, false),
                RollForward.LatestPatch => (CompatibilityRange.Patch, false),
                RollForward.Minor => (CompatibilityRange.Minor, false),
                RollForward.LatestMinor => (CompatibilityRange.Minor, true),
                RollForward.Major => (CompatibilityRange.Major, false),
                RollForward.LatestMajor => (CompatibilityRange.Major, true),
                _ => throw new ArgumentOutOfRangeException(nameof(policy), policy, "unrecognised roll-forward policy")
            };

            // "Release version should prefer release versions, unless the rollForwardToPrerelease is set"
            var preferRelease = !requested.ParsedVersion.IsPrerelease && !rollForwardToPrerelease;

            return new FrameworkReference(name, requested, range, rollToHighest, preferRelease);
        }

        /// <summary>
        ///     hostfxr's <c>fx_reference_t::is_compatible_with_higher_version</c>: whether this reference admits
        ///     <paramref name="higher" />, which is at or above the version it requests.
        /// </summary>
        public bool IsCompatibleWithHigherVersion(FxVersion higher)
        {
            Debug.Assert(Requested.ParsedVersion <= higher);

            if (Requested.ParsedVersion == higher) return true;
            if (Requested.ParsedVersion.Major != higher.Major && Range < CompatibilityRange.Major) return false;
            if (Requested.ParsedVersion.Minor != higher.Minor && Range < CompatibilityRange.Minor) return false;
            // hostfxr refuses a different patch for the patch range only when apply_patches is false, which it never
            // is here.
            return Range != CompatibilityRange.Exact;
        }
    }
}
