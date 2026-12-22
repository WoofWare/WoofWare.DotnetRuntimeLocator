using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("Test")]

namespace WoofWare.DotnetRuntimeLocator;

/// <summary>
///     The result of a call to `DotnetRuntime.Select`.
///     This is `type DotnetRuntimeSelection = | Framework of DotnetEnvironmentFrameworkInfo | Sdk of
///     DotnetEnvironmentSdkInfo | Absent`.
/// </summary>
internal class DotnetRuntimeSelection
{
    private readonly int _discriminator;
    private readonly DotnetEnvironmentFrameworkInfo? _framework;
    private readonly DotnetEnvironmentSdkInfo? _sdk;

    /// <summary>
    ///     The constructor which means "We found the right runtime, and it's from this framework".
    /// </summary>
    /// <param name="framework">For example, </param>
    public DotnetRuntimeSelection(DotnetEnvironmentFrameworkInfo framework)
    {
        _discriminator = 1;
        _framework = framework;
    }

    /// <summary>
    ///     The constructor which means "We found the right runtime, and it's from this SDK".
    /// </summary>
    /// <param name="sdk">For example, </param>
    public DotnetRuntimeSelection(DotnetEnvironmentSdkInfo sdk)
    {
        _discriminator = 2;
        _sdk = sdk;
    }

    /// <summary>
    ///     The constructor which means "We were unable to find an appropriate runtime".
    /// </summary>
    public DotnetRuntimeSelection()
    {
        _discriminator = 3;
    }

    /// <summary>
    ///     Exhaustive match on this discriminated union.
    /// </summary>
    /// <param name="withFramework">If `this` is a `Framework`, call this continuation with its value.</param>
    /// <param name="withSdk">If `this` is a `Sdk`, call this continuation with its value.</param>
    /// <param name="withNone">If `this` represents the absence of a result, call this continuation.</param>
    /// <returns>The result of the continuation which was called.</returns>
    public TRet Visit<TRet>(Func<DotnetEnvironmentFrameworkInfo, TRet> withFramework,
        Func<DotnetEnvironmentSdkInfo, TRet> withSdk,
        Func<TRet> withNone)
    {
        return _discriminator switch
        {
            1 => withFramework.Invoke(_framework!),
            2 => withSdk.Invoke(_sdk!),
            3 => withNone.Invoke(),
            _ => throw new InvalidOperationException($"unrecognised union discriminator %i{_discriminator}")
        };
    }
}

/// <summary>
///     Module to hold methods for automatically identifying a .NET runtime.
/// </summary>
public static partial class DotnetRuntime
{
    /// <summary>
    ///     The policy which <paramref name="value" /> names, as hostfxr's roll_forward_option_from_string decides it: a
    ///     strcasecmp of the whole string against each policy name, so ASCII letters match regardless of case and every
    ///     other character must match exactly. Nothing is trimmed, and the numeric form of the enum is not a name.
    /// </summary>
    /// <returns>The named policy, or null when hostfxr would report the value as invalid.</returns>
    internal static RollForward? ParseRollForwardName(string value)
    {
        foreach (var policy in Enum.GetValues<RollForward>())
        {
            var name = policy.ToString();
            if (name.Length != value.Length) continue;

            var matches = true;
            for (var i = 0; i < name.Length; i++)
            {
                // The policy names are ASCII letters, so folding the candidate's ASCII uppercase is the whole of what
                // strcasecmp does here; a non-ASCII character in the candidate can only ever fail to match.
                var c = value[i];
                if (c is >= 'A' and <= 'Z') c = (char) (c + ('a' - 'A'));
                if (c != char.ToLowerInvariant(name[i]))
                {
                    matches = false;
                    break;
                }
            }

            if (matches) return policy;
        }

        return null;
    }

    /// <summary>
    ///     For each framework the runtimeconfig <paramref name="runtimeConfig" /> names, where it is installed in
    ///     <paramref name="env" />. The runtimeconfig is read as <see cref="SelectForDll" /> reads one, with no
    ///     runtimeconfig.dev.json beside it.
    /// </summary>
    internal static IReadOnlyDictionary<string, DotnetRuntimeSelection> SelectRuntime(byte[] runtimeConfig,
        DotnetEnvironmentInfo env)
    {
        const string path = "<the given runtimeconfig>";
        var config = ParseHostJson(runtimeConfig, path) switch
        {
            HostJsonFile.Parsed parsed => ParseConfig(null, parsed.Root, path, RollForwardEnvironment.OfThisProcess()),
            HostJsonFile.Invalid invalid => new ConfigForResolution.Invalid(invalid.Reason),
            HostJsonFile.Unknowable unknowable => new ConfigForResolution.Unsupported(unknowable.Reason),
            var other => throw new InvalidOperationException($"unrecognised parse outcome {other}")
        };

        return SelectRuntime(ReferencesToSelect(config, path), env);
    }

    /// <summary>
    ///     The framework references whose frameworks <see cref="SelectForDll" /> looks for, given what hostfxr reads
    ///     from the runtimeconfig at <paramref name="path" />. A runtimeconfig which is not framework-dependent makes
    ///     none.
    /// </summary>
    /// <exception cref="FileNotFoundException">There is no runtimeconfig.</exception>
    /// <exception cref="InvalidDataException">hostfxr would report the runtimeconfig as invalid.</exception>
    /// <exception cref="NotSupportedException">The runtimeconfig holds a setting which is not modelled.</exception>
    private static IReadOnlyList<FrameworkReference> ReferencesToSelect(ConfigForResolution config, string path)
    {
        return config switch
        {
            ConfigForResolution.Present present => present.Config.References,
            ConfigForResolution.Absent => throw new FileNotFoundException(
                $"SelectForDll requires the DLL's runtimeconfig.json, which does not exist: {path}", path),
            ConfigForResolution.Invalid invalid => throw new InvalidDataException(invalid.Reason),
            ConfigForResolution.Unsupported unsupported => throw new NotSupportedException(unsupported.Reason),
            var other => throw new InvalidOperationException($"unrecognised config outcome {other}")
        };
    }

    /// <summary>
    ///     <paramref name="references" /> with those to one framework reconciled into one, as hostfxr's
    ///     <c>read_framework</c> does. One file cannot name a framework twice, but a <c>framework</c> may name one which
    ///     the runtimeconfig.dev.json also names. Each framework comes where the last reference to it does, since
    ///     hostfxr moves a framework to the end whenever it meets another reference to it.
    /// </summary>
    /// <exception cref="InvalidDataException">
    ///     Two references to one framework cannot both be satisfied, or hostfxr would give up reconciling them.
    /// </exception>
    private static IReadOnlyList<FrameworkReference> ReconcileByName(IReadOnlyList<FrameworkReference> references)
    {
        var reconciled = new List<FrameworkReference>();
        foreach (var reference in references)
        {
            var existing =
                reconciled.FindIndex(r => string.Equals(r.Name, reference.Name, StringComparison.Ordinal));
            if (existing < 0)
            {
                reconciled.Add(reference);
                continue;
            }

            var merged = Reconcile(reference, reconciled[existing]);
            reconciled.RemoveAt(existing);
            reconciled.Add(merged);
        }

        // hostfxr starts again whenever a reference changes the one it resolved the framework by, so it settles only
        // on one which none of them changes. Versions differing only in build metadata replace each other for ever.
        foreach (var reference in references)
        {
            var settled = reconciled.Single(r => string.Equals(r.Name, reference.Name, StringComparison.Ordinal));
            if (Reconcile(reference, settled) != settled)
                throw new InvalidDataException(
                    $"Framework '{reference.Name}' is referenced at version '{reference.Requested.Version}' and at version '{settled.Requested.Version}', which differ only in build metadata. hostfxr restarts its framework resolution for each in turn until it gives up, so it would refuse to launch the application.");
        }

        return reconciled;
    }

    /// <returns>For each of <paramref name="references" />, the resolved place in which to find that framework.</returns>
    private static IReadOnlyDictionary<string, DotnetRuntimeSelection> SelectRuntime(
        IReadOnlyList<FrameworkReference> references, DotnetEnvironmentInfo env)
    {
        var selections = new Dictionary<string, DotnetRuntimeSelection>(StringComparer.Ordinal);
        foreach (var reference in ReconcileByName(references))
        {
            var installed = ResolveAgainstInstalled(reference.Name, reference.Requested, reference.Policy,
                reference.PreferRelease, env);
            selections.Add(reference.Name,
                installed is null ? new DotnetRuntimeSelection() : new DotnetRuntimeSelection(installed));
        }

        return selections;
    }

    /// <summary>
    ///     The installed framework which hostfxr's <c>resolve_framework_reference</c> resolves one reference to:
    ///     framework <paramref name="name" /> at <paramref name="desired" />, under <paramref name="rollForward" />.
    ///     <paramref name="preferRelease" /> is hostfxr's <c>prefer_release</c>: search the release versions on their
    ///     own first, and fall back to the whole list only when that finds nothing, which is what stops an installed
    ///     preview displacing a release.
    /// </summary>
    /// <returns>The installed framework, or null when hostfxr would find none.</returns>
    private static DotnetEnvironmentFrameworkInfo? ResolveAgainstInstalled(string name, RequestedFramework desired,
        RollForward rollForward, bool preferRelease, DotnetEnvironmentInfo env)
    {
        if (rollForward == RollForward.Disable)
            // hostfxr's "exact" compatibility range consults no list of versions: fx_resolver.cpp
            // appends the requested version string to the framework directory and takes that directory
            // or nothing. So none of what follows applies to it -- no version is parsed, none is
            // rejected for ranking below the request, and a release is not preferred to a prerelease.
            return ExactDirectoryFor(name, desired, env);

        var available = env.Frameworks.SelectMany(availableFramework =>
        {
            if (!string.Equals(availableFramework.Name, name, StringComparison.Ordinal)) return [];

            // hostfxr skips an installed framework whose version string it cannot parse, rather than
            // failing: fx_resolver.cpp pushes onto its version_list only when fx_ver_t::parse succeeds.
            // So one unrecognisable directory name does not make every lookup fail.
            var availableVersion = FxVersion.ParseOrNull(availableFramework.Version);
            if (availableVersion is null) return [];

            // It's never desired to roll *backward*.
            if (availableVersion < desired.ParsedVersion) return [];

            return new List<RuntimeOnDisk> { new(availableFramework, availableVersion) };
        }).ToList();

        if (preferRelease)
        {
            var releaseOnly = available.Where(r => !r.InstalledVersion.IsPrerelease).ToList();
            var releaseMatch = SearchForBestFrameworkMatch(rollForward, desired, releaseOnly);
            if (releaseMatch != null) return releaseMatch.Installed;
        }

        return SearchForBestFrameworkMatch(rollForward, desired, available)?.Installed;
    }

    /// <summary>
    ///     The installed framework which hostfxr's exact compatibility range resolves
    ///     <paramref name="desired" /> to: the one living in the directory the requested version names.
    /// </summary>
    /// <remarks>
    ///     hostfxr asks the filesystem for that name rather than comparing it against anything; by contrast,
    ///     we expose a pure function.
    ///     We use a case-insensitive comparsion unconditionally, so on a case-sensitive filesystem,
    ///     we will fail to distinguish versions that hostfxr does distinguish.
    /// </remarks>
    private static DotnetEnvironmentFrameworkInfo? ExactDirectoryFor(string name, RequestedFramework desired,
        DotnetEnvironmentInfo env)
    {
        DotnetEnvironmentFrameworkInfo? caseVariant = null;

        foreach (var candidate in env.Frameworks)
        {
            if (!string.Equals(candidate.Name, name, StringComparison.Ordinal)) continue;

            if (string.Equals(candidate.Version, desired.Version, StringComparison.Ordinal))
                return candidate;

            if (caseVariant is null
                && string.Equals(candidate.Version, desired.Version, StringComparison.OrdinalIgnoreCase))
                caseVariant = candidate;
        }

        return caseVariant;
    }

    /// <summary>
    ///     The version hostfxr's <c>search_for_best_framework_match</c> picks out of
    ///     <paramref name="available" />, which holds exactly those installed versions at or above
    ///     <paramref name="desired" />.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Two phases. First the policy's compatibility range says which candidates are admissible,
    ///         and the lowest of them is taken -- or the highest, for the policies which set hostfxr's
    ///         <c>roll_to_highest_version</c>. Then <c>automatic_roll_to_latest_patch</c> moves to the
    ///         highest patch at that major.minor, except from a prerelease, where hostfxr keeps the
    ///         closest match rather than rolling.
    ///     </para>
    ///     <para>
    ///         The only way a tie can happen is if two candidates differ only in build metadata.
    ///         hostfxr's choice in that case is undefined, being derived as the last element of a list built by walking <c>readdir</c>, whose order is undefined.
    ///         The list we are handed instead came from <c>hostfxr_get_dotnet_environment_info</c>, which
    ///         <c>std::sort</c>s by precedence, and that sort is not stable, so even the order of the tied
    ///         pair we receive is unspecified. There is no order here to agree with. We keep the first, so
    ///         that our answer is at least a function of our input.
    ///     </para>
    /// </remarks>
    /// <returns>The chosen runtime, or null when the policy admits none of the candidates.</returns>
    private static RuntimeOnDisk? SearchForBestFrameworkMatch(RollForward rollForward,
        RequestedFramework desired, IReadOnlyList<RuntimeOnDisk> available)
    {
        var admissible = available
            .Where(a => WithinCompatibilityRange(rollForward, desired.ParsedVersion, a.InstalledVersion))
            .ToList();

        // LatestMinor and LatestMajor are the policies which set roll_to_highest_version. It has no effect
        // on the patch range, which hostfxr excludes explicitly, and LatestPatch is that range.
        var preferHigher = rollForward is RollForward.LatestMinor or RollForward.LatestMajor;

        // Both phases are folds which move off the incumbent only for a strict improvement, so a tie
        // leaves the earlier candidate standing.
        RuntimeOnDisk? best = null;
        foreach (var candidate in admissible)
            if (best is null
                || (preferHigher
                    ? candidate.InstalledVersion > best.InstalledVersion
                    : candidate.InstalledVersion < best.InstalledVersion))
                best = candidate;

        if (best is null) return null;

        // "If we've found a pre-release version match, then don't apply automatic roll to latest patch."
        if (best.InstalledVersion.IsPrerelease) return best;

        // Seeding with best rather than with the first candidate is safe: it is one of the candidates here.
        // Depending on the policy's ordering, it's either
        // already the winner or it ties for last among the versions with this major/minor.
        var latestPatch = best;
        foreach (var candidate in admissible)
            if (candidate.InstalledVersion.Major == best.InstalledVersion.Major
                && candidate.InstalledVersion.Minor == best.InstalledVersion.Minor
                && candidate.InstalledVersion > latestPatch.InstalledVersion)
                latestPatch = candidate;

        return latestPatch;
    }

    /// <summary>
    ///     Whether <paramref name="candidate" /> is within the version compatibility range which
    ///     <paramref name="rollForward" /> selects, given that it is already at or above
    ///     <paramref name="desired" />.
    /// </summary>
    private static bool WithinCompatibilityRange(RollForward rollForward, FxVersion desired, FxVersion candidate)
    {
        return rollForward switch
        {
            RollForward.LatestPatch => candidate.Major == desired.Major && candidate.Minor == desired.Minor,
            RollForward.Minor or RollForward.LatestMinor => candidate.Major == desired.Major,
            RollForward.Major or RollForward.LatestMajor => true,
            RollForward.Disable => throw new InvalidOperationException(
                "logic error: the exact compatibility range does not consult the version list"),
            _ => throw new ArgumentOutOfRangeException(nameof(rollForward), rollForward,
                "unrecognised roll-forward policy")
        };
    }

    /// <summary>
    ///     Whether DOTNET_ROLL_FORWARD_TO_PRERELEASE asks for prerelease versions to be considered on an
    ///     equal footing with releases, as hostfxr's runtime_config.cpp reads it: <c>pal::getenv</c> reports
    ///     an empty variable as unset, and the value goes through <c>atoi</c>, which skips leading
    ///     whitespace, takes an optional sign and the leading run of digits, and yields 0 when there are
    ///     none. Only the value 1 turns the preference off.
    /// </summary>
    private static bool RollForwardToPrereleaseFromEnv()
    {
        var value = Environment.GetEnvironmentVariable("DOTNET_ROLL_FORWARD_TO_PRERELEASE");
        if (string.IsNullOrEmpty(value)) return false;

        return AtoiIsOne(value);
    }

    /// <summary>
    ///     Whether C's <c>atoi</c> reads <paramref name="value" /> as 1: it skips leading whitespace, takes an
    ///     optional sign and the leading run of digits, and yields 0 when there are none.
    /// </summary>
    private static bool AtoiIsOne(string value)
    {
        var i = 0;
        // The whitespace atoi skips is the C locale's isspace, not Unicode's.
        while (i < value.Length && value[i] is ' ' or '\t' or '\n' or '\v' or '\f' or '\r') i++;

        var negated = false;
        if (i < value.Length && value[i] is '+' or '-')
        {
            negated = value[i] == '-';
            i++;
        }

        long accumulated = 0;
        var digitsStart = i;
        while (i < value.Length && value[i] is >= '0' and <= '9')
        {
            accumulated = accumulated * 10 + (value[i] - '0');
            // Anything this large is not 1, so stop rather than model atoi's overflow.
            if (accumulated > int.MaxValue) return false;
            i++;
        }

        if (i == digitsStart) return false;

        return !negated && accumulated == 1;
    }

    /// <summary>
    ///     Given a .NET executable DLL, compute the path at which its runtimeconfig.json sits, as hostfxr finds it: the
    ///     DLL's symbolic links are resolved (except on Windows), and the file is beside the DLL they lead to, named
    ///     after it less its extension. This is the file <see cref="SelectForDll" /> and
    ///     <see cref="ResolveFrameworksForDll" /> read. The runtimeconfig.json is not required to exist, and this method
    ///     does not check; nor is the DLL, and where it does not exist, the path given is used as it is.
    /// </summary>
    /// <param name="dllPath">Path to an OutputType=Exe .dll file.</param>
    /// <returns>The absolute path at which the runtimeconfig.json for <paramref name="dllPath" /> would sit.</returns>
    /// <exception cref="ArgumentException">
    ///     <paramref name="dllPath" /> does not end in ".dll", or names no parent directory.
    /// </exception>
    /// <exception cref="NotSupportedException">
    ///     <paramref name="dllPath" /> runs through more symbolic links than the lowest platform's realpath follows.
    /// </exception>
    public static string RuntimeConfigPathForDll(string dllPath)
    {
        RequireDllExtension(dllPath, nameof(RuntimeConfigPathForDll));

        return RuntimeConfigPathOf(ApplicationFile(dllPath).Path);
    }

    /// <summary>
    ///     Given a .NET executable DLL, identify the most appropriate .NET runtime to run it.
    ///     This is pretty half-baked at the moment; test this yourself to make sure it does what you want it to!
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The application is read as <see cref="ResolveFrameworksForDll" /> reads it, which is as hostfxr reads
    ///         it: a symbolic link to the DLL is followed (except on Windows), and the runtimeconfig.json beside the file
    ///         it leads to is read together with any runtimeconfig.dev.json there. Property names are case-sensitive, the
    ///         first of two equal names counts, comments are allowed, and a runtimeconfig which hostfxr refuses is
    ///         refused. The settings which <see cref="ResolveFrameworksForDll" /> refuses as not modelled are refused
    ///         here too. Unlike there, the DLL itself need not exist. The first folder in the answer is the application's directory: the one the DLL's link leads into, which hostfxr makes the application's base directory, or the directory of the path given where there is no DLL there. A runtimeconfig which names no framework with <c>framework</c> or <c>frameworks</c> (a
    ///         self-contained application's, say, or one whose <c>runtimeOptions</c> is null) selects no framework.
    ///     </para>
    ///     <para>
    ///         Each framework the runtimeconfig names is looked for in the installation on its own, without
    ///         following that framework's own runtimeconfig to the frameworks it is built on, as hostfxr does. A
    ///         framework which is not installed is left out of the answer, where hostfxr would refuse to launch. Nor
    ///         does it refuse the installations whose versions hostfxr ranks in a way not modelled here: two versions
    ///         differing only in build metadata, of which it takes the first listed, and a numeric prerelease
    ///         identifier wider than 32 bits, which it compares at full width.
    ///         <see cref="ResolveFrameworksForDll" /> does all of these as hostfxr does. The installation is the one
    ///         <paramref name="dotnet" /> leads to, found as <see cref="ResolveFrameworksForDll" /> finds it, or where
    ///         <paramref name="dotnet" /> is null, the one <see cref="DotnetEnvironmentInfo.Get" /> finds; where the
    ///         runtimeconfig names no framework, none is looked for.
    ///     </para>
    /// </remarks>
    /// <param name="dllPath">Path to an OutputType=Exe .dll file.</param>
    /// <param name="dotnet">
    ///     Path to the `dotnet` binary which you would use e.g. in `dotnet exec` to run the DLL specified by
    ///     `dllPath`.
    /// </param>
    /// <returns>
    ///     An ordered collection of folder paths. When resolving any particular DLL during the execution of the input
    ///     DLL, search these folders; if a DLL name appears in multiple of these folders, the earliest is correct for that
    ///     DLL.
    /// </returns>
    /// <exception cref="ArgumentException"><paramref name="dllPath" /> does not end in ".dll".</exception>
    /// <exception cref="FileNotFoundException">The DLL's runtimeconfig.json does not exist.</exception>
    /// <exception cref="InvalidDataException">
    ///     hostfxr would refuse the runtimeconfig.json as invalid, or DOTNET_ROLL_FORWARD is not a policy name; or the
    ///     runtimeconfig.dev.json and the runtimeconfig.json name one framework in ways which cannot both be satisfied.
    /// </exception>
    /// <exception cref="NotSupportedException">
    ///     A setting which <see cref="ResolveFrameworksForDll" /> does not model is in effect, in the runtimeconfig
    ///     files or the environment; or the runtimeconfig holds one on which hostfxr's behaviour is undefined.
    /// </exception>
    public static IReadOnlyList<string> SelectForDll(string dllPath, string? dotnet = null)
    {
        RequireDllExtension(dllPath, nameof(SelectForDll));

        var (appDirectory, _, config) = ReadApplicationConfig(dllPath, nameof(SelectForDll), false,
            RollForwardEnvironment.OfThisProcess());

        // No framework to look for, so no installation to look in.
        if (config.References.Count == 0) return [appDirectory];

        // As before this read runtimeconfigs as hostfxr does, the installation found without a `dotnet` is
        // DotnetEnvironmentInfo.Get's.
        var installation = dotnet is null ? DotnetEnvironmentInfo.Get() : InstallationFor(dotnet);
        var runtimes = SelectRuntime(config.References, installation);

        return runtimes.SelectMany(runtime => runtime.Value.Visit(framework => new[] { $"{framework.Path}/{framework.Version}" },
            sdk => [sdk.Path],
            () => []
        )).Prepend(appDirectory).ToList();
    }

    private record RuntimeOnDisk(
        DotnetEnvironmentFrameworkInfo Installed,
        FxVersion InstalledVersion);

    /// <summary>
    ///     A framework reference from the runtimeconfig, keeping the requested version both as written
    ///     and as parsed -- as hostfxr's <c>fx_reference_t</c> keeps <c>fx_version</c> beside
    ///     <c>fx_version_number</c>, because the exact/Disable path matches the directory name against
    ///     the string while every roll-forward path compares precedence.
    /// </summary>
    /// <param name="Version">The version exactly as the runtimeconfig spelled it.</param>
    /// <param name="ParsedVersion">That version parsed, for the precedence comparisons.</param>
    private record RequestedFramework(string Version, FxVersion ParsedVersion);
}
