using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace WoofWare.DotnetRuntimeLocator;

// hostfxr's walk over an application's frameworks and theirs: fx_resolver.cpp's resolve_frameworks and
// read_framework, with the parts of runtime_config.cpp and fx_reference.cpp which decide each reference.
public static partial class DotnetRuntime
{
    /// <summary>
    ///     hostfxr's <c>Max_Framework_Resolve_Retries</c>: how many times it restarts the walk before giving up.
    /// </summary>
    private const int MaxFrameworkResolveRetries = 100;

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
    ///     </para>
    ///     <para>
    ///         The answer is highest level first: a framework comes after every framework which names it as a base,
    ///         so for an ASP.NET Core application, Microsoft.AspNetCore.App comes before Microsoft.NETCore.App even
    ///         though the SDK lists them the other way round. This is the order of hostfxr's own list, less the
    ///         application, which hostfxr puts first. The application's directory is not in the answer.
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
    ///         DOTNET_ROLL_FORWARD_ON_NO_CANDIDATE_FX; a runtimeconfig.dev.json which sets a roll-forward setting or
    ///         names frameworks; and a runtimeconfig property name which hostfxr would not recognise because it is
    ///         spelled in another case, or which appears twice.
    ///     </para>
    ///     <para>
    ///         Framework names are compared ordinally, so on a case-insensitive filesystem a reference which spells
    ///         a framework's name in another case resolves here to nothing, while hostfxr finds the framework.
    ///     </para>
    /// </remarks>
    /// <param name="dllPath">Path to an OutputType=Exe .dll file. Its runtimeconfig.json must exist beside it.</param>
    /// <param name="dotnet">
    ///     Path to the `dotnet` binary which you would use e.g. in `dotnet exec` to run the DLL specified by
    ///     `dllPath`. If null, we find one as <see cref="DotnetEnvironmentInfo.Get" /> does.
    /// </param>
    /// <returns>
    ///     The frameworks hostfxr resolves, highest level first, each with its name, the version found on disk and
    ///     its directory.
    /// </returns>
    /// <exception cref="ArgumentException">
    ///     <paramref name="dllPath" /> does not end in ".dll"; or DOTNET_ROLL_FORWARD is set to something other than a
    ///     policy name, which hostfxr refuses.
    /// </exception>
    /// <exception cref="FileNotFoundException">The DLL's runtimeconfig.json does not exist.</exception>
    /// <exception cref="DirectoryNotFoundException">
    ///     No installed version of some framework satisfies the reference to it, so hostfxr would refuse to launch the
    ///     application.
    /// </exception>
    /// <exception cref="InvalidDataException">
    ///     A runtimeconfig.json which hostfxr would read is invalid; or two references to one framework cannot both
    ///     be satisfied; or hostfxr would give up restarting the walk. hostfxr would refuse to launch the application.
    /// </exception>
    /// <exception cref="NotSupportedException">A setting described above, which is not modelled, is in effect.</exception>
    public static IReadOnlyList<ResolvedFramework> ResolveFrameworksForDll(string dllPath, string? dotnet = null)
    {
        var configFilePath = RuntimeConfigPathForDll(dllPath);

        // hostfxr's pal::getenv reports an empty variable as unset.
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOTNET_ROLL_FORWARD_ON_NO_CANDIDATE_FX")))
            throw new NotSupportedException(
                "DOTNET_ROLL_FORWARD_ON_NO_CANDIDATE_FX is set. hostfxr takes the default roll-forward policy from it, and this library does not model that.");

        if (!File.Exists(configFilePath))
            throw new FileNotFoundException(
                $"ResolveFrameworksForDll requires the DLL's runtimeconfig.json, which does not exist: {configFilePath}",
                configFilePath);

        var appConfig = ReadConfigForResolution(configFilePath) switch
        {
            ConfigForResolution.Present present => present.Options,
            ConfigForResolution.Invalid invalid => throw new InvalidDataException(invalid.Reason),
            ConfigForResolution.Unsupported unsupported => throw new NotSupportedException(unsupported.Reason),
            ConfigForResolution.Absent => throw new FileNotFoundException(
                $"The DLL's runtimeconfig.json does not exist: {configFilePath}", configFilePath),
            var other => throw new InvalidOperationException($"unrecognised config outcome {other}")
        };

        var env = dotnet == null
            ? DotnetEnvironmentInfo.Get()
            : DotnetEnvironmentInfo.GetSpecific(new FileInfo(dotnet));

        var frameworkConfigs = env.Frameworks
            .Distinct()
            .ToDictionary(fx => fx,
                fx => ReadConfigForResolution(Path.Combine(fx.Path, fx.Version, $"{fx.Name}.runtimeconfig.json")));

        return ResolveFrameworks(appConfig, configFilePath, env, frameworkConfigs);
    }

    /// <summary>
    ///     hostfxr's <c>resolve_frameworks</c> over the application's runtimeconfig <paramref name="appConfig" />,
    ///     against the installed frameworks <paramref name="env" />, whose own runtimeconfigs are
    ///     <paramref name="frameworkConfigs" />.
    /// </summary>
    private static IReadOnlyList<ResolvedFramework> ResolveFrameworks(RuntimeOptions? appConfig,
        string appConfigPath, DotnetEnvironmentInfo env,
        IReadOnlyDictionary<DotnetEnvironmentFrameworkInfo, ConfigForResolution> frameworkConfigs)
    {
        // fx_muxer.cpp resolves frameworks only for a framework-dependent application: one whose runtimeconfig has a
        // `framework` or `frameworks` property, even an empty one.
        if (appConfig is null || (appConfig.Framework is null && appConfig.Frameworks is null))
        {
            if (appConfig?.IncludedFrameworks is { } included) FrameworkReferencesOf(included, appConfigPath);
            return [];
        }

        var appReferences = ReferencesOf(appConfig, appConfigPath);

        // hostfxr's m_effective_fx_references, which survives the restarts.
        var effective = new Dictionary<string, FrameworkReference>(StringComparer.Ordinal);

        // hostfxr makes one attempt and then up to MaxFrameworkResolveRetries more.
        for (var attempt = 0; attempt <= MaxFrameworkResolveRetries; attempt++)
        {
            var resolved = new List<ResolvedFramework>();
            if (ReadFramework(appReferences, null, resolved, effective, env, frameworkConfigs)) return resolved;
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
    ///     The frameworks resolved so far, in hostfxr's order. A framework is appended when it is first resolved, and
    ///     moved to the end whenever another reference to it is met, so that it comes after everything naming it.
    /// </param>
    /// <param name="effective">For each framework name, the reconciliation of every reference to it met so far.</param>
    /// <param name="env">The installed frameworks.</param>
    /// <param name="frameworkConfigs">The runtimeconfig of each installed framework.</param>
    /// <returns>
    ///     True on success; false when a reference changed the effective reference of a framework which is already
    ///     resolved, so that hostfxr restarts the walk (its <c>FrameworkCompatRetry</c>).
    /// </returns>
    private static bool ReadFramework(IReadOnlyList<FrameworkReference> references,
        FrameworkReference? effectiveParent, List<ResolvedFramework> resolved,
        Dictionary<string, FrameworkReference> effective, DotnetEnvironmentInfo env,
        IReadOnlyDictionary<DotnetEnvironmentFrameworkInfo, ConfigForResolution> frameworkConfigs)
    {
        // update_newest_references
        foreach (var reference in references) effective.TryAdd(reference.Name, reference);

        foreach (var original in references)
        {
            // "Propagate the roll_to_highest_version into all framework references inside the framework"
            var reference = effectiveParent is { RollToHighest: true }
                ? original with { RollToHighest = true }
                : original;

            var currentEffective = effective[reference.Name];
            var newEffective = Reconcile(reference, currentEffective);

            var existing = resolved.FindIndex(fx => string.Equals(fx.Name, reference.Name, StringComparison.Ordinal));
            if (existing < 0)
            {
                effective[reference.Name] = newEffective;

                var (framework, installed) = ResolveReference(newEffective, env) ??
                                             throw new DirectoryNotFoundException(
                                                 $"No installed version of framework '{newEffective.Name}' satisfies the reference to version '{newEffective.Requested.Version}' with the roll-forward policy {newEffective.Policy}, so hostfxr would refuse to launch the application.");

                IReadOnlyList<FrameworkReference> baseReferences = frameworkConfigs[installed] switch
                {
                    // hostfxr reads a framework without a runtimeconfig as one with no base frameworks.
                    ConfigForResolution.Absent => [],
                    ConfigForResolution.Present present => present.Options is null
                        ? []
                        : ReferencesOf(present.Options, framework.Directory),
                    ConfigForResolution.Invalid invalid => throw new InvalidDataException(invalid.Reason),
                    ConfigForResolution.Unsupported unsupported => throw new NotSupportedException(unsupported.Reason),
                    var other => throw new InvalidOperationException($"unrecognised config outcome {other}")
                };

                resolved.Add(framework);
                if (!ReadFramework(baseReferences, newEffective, resolved, effective, env, frameworkConfigs))
                    return false;
            }
            else
            {
                if (newEffective != currentEffective)
                {
                    effective[reference.Name] = newEffective;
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
        var installed = ResolveAgainstInstalled(reference.Name, reference.Requested, policy, reference.PreferRelease,
            env);
        if (installed is null) return null;

        // On the exact path hostfxr names the directory by the requested version's spelling; otherwise by the version
        // it found.
        var version = policy == RollForward.Disable ? reference.Requested.Version : installed.Version;
        return (new ResolvedFramework(reference.Name, version, Path.Combine(installed.Path, version)), installed);
    }

    /// <summary>
    ///     The framework references a runtimeconfig makes, as hostfxr's <c>runtime_config_t::parse_framework</c>
    ///     settles each one.
    /// </summary>
    /// <param name="options">The runtimeconfig's <c>runtimeOptions</c>.</param>
    /// <param name="describe">Where the runtimeconfig is, for error messages.</param>
    private static IReadOnlyList<FrameworkReference> ReferencesOf(RuntimeOptions options, string describe)
    {
        var frameworks = new List<RuntimeConfigFramework>();
        if (options.Framework is not null) frameworks.Add(options.Framework);
        if (options.Frameworks is not null) frameworks.AddRange(options.Frameworks);

        if (options.IncludedFrameworks is not null && frameworks.Count > 0)
            throw new InvalidDataException(
                $"The runtimeconfig at {describe} has both `framework`/`frameworks` and `includedFrameworks`, which hostfxr refuses.");

        FrameworkReferencesOf(frameworks, describe);

        if (frameworks.Count == 0) return [];

        // Step 2 of runtime_config.cpp: the runtimeOptions' rollForward, or Minor; then step 4: DOTNET_ROLL_FORWARD.
        var policy = ApplyRollForwardEnv(options.RollForward ?? RollForward.Minor);
        var rollForwardToPrerelease = RollForwardToPrereleaseFromEnv();

        return frameworks.Select(fx => FrameworkReference.Of(fx, policy, rollForwardToPrerelease)).ToList();
    }

    /// <summary>
    ///     Check <paramref name="frameworks" /> as hostfxr's <c>read_framework_array</c> does: no framework is named
    ///     twice.
    /// </summary>
    /// <exception cref="InvalidDataException">A framework is named twice.</exception>
    private static void FrameworkReferencesOf(IReadOnlyList<RuntimeConfigFramework> frameworks, string describe)
    {
        var duplicate = frameworks.GroupBy(fx => fx.Name, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
            throw new InvalidDataException(
                $"The runtimeconfig at {describe} names framework '{duplicate.Key}' more than once, which hostfxr refuses.");
    }

    /// <summary>
    ///     What hostfxr would read from the runtimeconfig at <paramref name="path" />, together with the
    ///     runtimeconfig.dev.json beside it.
    /// </summary>
    private static ConfigForResolution ReadConfigForResolution(string path)
    {
        var devPath = path.Substring(0, path.Length - ".json".Length) + ".dev.json";
        if (File.Exists(devPath))
        {
            var devRefusal = DevConfigRefusal(File.ReadAllText(devPath), devPath);
            if (devRefusal is not null) return new ConfigForResolution.Unsupported(devRefusal);
        }

        // hostfxr's runtime_config_t::ensure_parsed: "Not existing is not an error."
        if (!File.Exists(path)) return new ConfigForResolution.Absent();

        var contents = File.ReadAllText(path);

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(contents);
        }
        catch (JsonException e)
        {
            return new ConfigForResolution.Invalid($"The runtimeconfig at {path} is not valid JSON: {e.Message}");
        }

        using (document)
        {
            var refusal = ConfigRefusal(document.RootElement, path);
            if (refusal is not null) return new ConfigForResolution.Unsupported(refusal);
        }

        RuntimeConfig? config;
        try
        {
            config = DeserializeRuntimeConfig(contents);
        }
        catch (JsonException e)
        {
            return new ConfigForResolution.Invalid($"The runtimeconfig at {path} could not be read: {e.Message}");
        }

        return config is null
            ? new ConfigForResolution.Invalid($"The runtimeconfig at {path} could not be read.")
            : new ConfigForResolution.Present(config.RuntimeOptions);
    }

    /// <summary>The <c>runtimeOptions</c> properties which this library's reader takes.</summary>
    private static readonly string[] ReadOptions = ["rollForward", "framework", "frameworks", "includedFrameworks"];

    /// <summary>The <c>runtimeOptions</c> properties which affect framework resolution and are not modelled.</summary>
    private static readonly string[] UnmodelledOptions = ["applyPatches", "rollForwardOnNoCandidateFx"];

    /// <summary>
    ///     The properties of a framework reference which affect framework resolution and are not modelled. hostfxr
    ///     reads them in <c>framework</c> and <c>frameworks</c>, but not in <c>includedFrameworks</c>.
    /// </summary>
    private static readonly string[] UnmodelledReferenceProperties =
        ["rollForward", "applyPatches", "rollForwardOnNoCandidateFx"];

    /// <summary>
    ///     Why the runtimeconfig <paramref name="root" /> holds something which hostfxr reads and which this library
    ///     would read differently or not at all; or null if it holds nothing of the kind.
    /// </summary>
    /// <remarks>
    ///     hostfxr reads property names case-sensitively, and of a name which appears twice it takes the first, while
    ///     this library's reader ignores case and takes the last.
    /// </remarks>
    private static string? ConfigRefusal(JsonElement root, string path)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;

        var refusal = SpellingRefusal(root, ["runtimeOptions"], path, "the file");
        if (refusal is not null) return refusal;

        if (!root.TryGetProperty("runtimeOptions", out var options) || options.ValueKind != JsonValueKind.Object)
            return null;

        refusal = SpellingRefusal(options, ReadOptions, path, "runtimeOptions");
        if (refusal is not null) return refusal;

        foreach (var unmodelled in UnmodelledOptions)
            if (options.TryGetProperty(unmodelled, out _))
                return
                    $"The runtimeconfig at {path} sets `{unmodelled}`, which hostfxr honours and this library does not model.";

        var references = new List<JsonElement>();
        if (options.TryGetProperty("framework", out var single)) references.Add(single);
        if (options.TryGetProperty("frameworks", out var array) && array.ValueKind == JsonValueKind.Array)
            references.AddRange(array.EnumerateArray());

        foreach (var reference in references.Where(r => r.ValueKind == JsonValueKind.Object))
        {
            refusal = SpellingRefusal(reference, ["name", "version"], path, "a framework reference");
            if (refusal is not null) return refusal;

            foreach (var unmodelled in UnmodelledReferenceProperties)
                if (reference.TryGetProperty(unmodelled, out _))
                    return
                        $"The runtimeconfig at {path} sets `{unmodelled}` on a framework reference, which hostfxr honours and this library does not model.";
        }

        return null;
    }

    /// <summary>
    ///     Why <paramref name="obj" /> spells one of <paramref name="names" /> other than as hostfxr reads it: in another
    ///     case, or more than once; or null if it does neither.
    /// </summary>
    private static string? SpellingRefusal(JsonElement obj, string[] names, string path, string where)
    {
        foreach (var name in names)
        {
            var spellings = obj.EnumerateObject()
                .Where(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
                .Select(p => p.Name)
                .ToList();

            if (spellings.Count == 0) continue;

            if (spellings.Count > 1)
                return
                    $"The runtimeconfig at {path} gives `{name}` more than once in {where} ({string.Join(", ", spellings)}). hostfxr reads the first exact spelling, and this library's reader does not.";

            if (!string.Equals(spellings[0], name, StringComparison.Ordinal))
                return
                    $"The runtimeconfig at {path} spells `{name}` as `{spellings[0]}` in {where}. hostfxr reads property names case-sensitively and would ignore it, while this library's reader would not.";
        }

        return null;
    }

    /// <summary>
    ///     Why the runtimeconfig.dev.json <paramref name="contents" /> affects framework resolution, or null if it does
    ///     not.
    /// </summary>
    /// <remarks>
    ///     hostfxr reads a runtimeconfig.dev.json before the runtimeconfig.json beside it, with the same reader, so its
    ///     roll-forward settings and framework references count. A file it cannot parse it ignores.
    /// </remarks>
    private static string? DevConfigRefusal(string contents, string devPath)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(contents);
        }
        catch (JsonException)
        {
            return null;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("runtimeOptions", out var options)
                || options.ValueKind != JsonValueKind.Object)
                return null;

            foreach (var name in ReadOptions.Concat(UnmodelledOptions))
                if (options.TryGetProperty(name, out _))
                    return
                        $"The runtimeconfig.dev.json at {devPath} sets `{name}`, which affects framework resolution, and this library does not model a runtimeconfig.dev.json.";
        }

        return null;
    }

    /// <summary>
    ///     What hostfxr would read from one runtimeconfig. This is
    ///     <c>type ConfigForResolution = | Absent | Present of RuntimeOptions | Invalid of string | Unsupported of string</c>.
    /// </summary>
    private abstract record ConfigForResolution
    {
        /// <summary>There is no such file, which hostfxr reads as a runtimeconfig naming no frameworks.</summary>
        public sealed record Absent : ConfigForResolution;

        /// <summary>The file's <c>runtimeOptions</c>, which may be null.</summary>
        public sealed record Present(RuntimeOptions? Options) : ConfigForResolution;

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
        ///     The reference which runtimeconfig.cpp's <c>parse_framework</c> makes from <paramref name="framework" />,
        ///     whose runtimeconfig (with DOTNET_ROLL_FORWARD applied) sets the policy <paramref name="policy" />.
        /// </summary>
        public static FrameworkReference Of(RuntimeConfigFramework framework, RollForward policy,
            bool rollForwardToPrerelease)
        {
            var requested = RequestedFramework.Of(framework);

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

            return new FrameworkReference(framework.Name, requested, range, rollToHighest, preferRelease);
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
