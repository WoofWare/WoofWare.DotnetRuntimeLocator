using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace WoofWare.DotnetRuntimeLocator;

/// <summary>
///     The generations of hostfxr's <c>runtime_config_t::parse_opts</c>, which read a framework reference differently.
/// </summary>
internal enum OptionsReader
{
    /// <summary>
    ///     hostfxr 7 to 9: <c>parse_framework</c> reads a reference's <c>name</c> and <c>version</c> only if they are
    ///     there, leaving them empty if not; <c>read_framework_array</c> then fails a reference whose name is empty.
    /// </summary>
    Net7To9,

    /// <summary>
    ///     hostfxr 10 and 11: <c>parse_framework</c> fails a reference with no <c>name</c> or no <c>version</c>, and
    ///     nothing fails an empty name.
    /// </summary>
    Net10To11
}

/// <summary>
///     What hostfxr's <c>runtime_config_t::parse_opts</c> makes of the <c>runtimeOptions</c> of a runtimeconfig.json.
///     This is <c>type OptionsWalk = Read of RuntimeOptions | Invalid of string | Undefined of string | Unknowable of
///     string</c>.
/// </summary>
internal abstract record OptionsWalk
{
    private OptionsWalk()
    {
    }

    /// <summary>hostfxr reads the options, and this is what it reads.</summary>
    public sealed record Read(RuntimeOptions Options) : OptionsWalk;

    /// <summary><c>parse_opts</c> fails, so that hostfxr refuses the runtimeconfig.json; the reason is a sentence.</summary>
    public sealed record Invalid(string Reason) : OptionsWalk;

    /// <summary>
    ///     hostfxr reaches a value of a type its rapidjson accessors do not expect, which is undefined behaviour; the
    ///     reason is a sentence.
    /// </summary>
    public sealed record Undefined(string Reason) : OptionsWalk;

    /// <summary>The generations of hostfxr do different things with the options; the reason is a sentence.</summary>
    public sealed record Unknowable(string Reason) : OptionsWalk;
}

/// <summary>
///     A framework reference as hostfxr's <c>parse_framework</c> reads it.
/// </summary>
/// <param name="Name">The name, up to any NUL, as hostfxr copies it out as a C string.</param>
/// <param name="Version">The version, up to any NUL.</param>
/// <param name="Policy">
///     The roll-forward policy hostfxr gives the reference, but for any the reference sets itself: DOTNET_ROLL_FORWARD's,
///     or the default in force when the reference is read. A <c>rollForward</c> read later does not change it.
/// </param>
/// <param name="SetsRollForwardSettings">
///     Whether the reference sets its own <c>rollForward</c>, <c>applyPatches</c> or
///     <c>rollForwardOnNoCandidateFx</c>.
/// </param>
internal sealed record WalkedFramework(
    HostString Name,
    HostString Version,
    RollForward Policy,
    bool SetsRollForwardSettings);

/// <summary>
///     The settings <c>runtime_config_t::mark_specified_setting</c> tracks across a runtimeconfig.json and its
///     runtimeconfig.dev.json: settings of both kinds fail the file.
/// </summary>
[Flags]
internal enum SpecifiedSettings
{
    None = 0,
    RollForward = 1,
    Legacy = 2
}

/// <summary>
///     What hostfxr's <c>runtime_config_t</c> holds once <c>parse_opts</c> has read the <c>runtimeOptions</c> of a
///     runtimeconfig.dev.json and a runtimeconfig.json, in that order, into it.
/// </summary>
/// <param name="ConfigProperties">Each <c>configProperties</c> read, in the order read.</param>
/// <param name="RollForward">The policy the last <c>rollForward</c> read names, if there is one.</param>
/// <param name="SetsLegacyRollForward">Whether there is an <c>applyPatches</c> or <c>rollForwardOnNoCandidateFx</c>.</param>
/// <param name="Specified">What <c>mark_specified_setting</c> has recorded.</param>
/// <param name="Tfm">The last <c>tfm</c> read, up to any NUL, if there is one.</param>
/// <param name="IsFrameworkDependent">Whether there is a <c>framework</c> or a <c>frameworks</c>, even an empty one.</param>
/// <param name="Frameworks">The references in <c>framework</c> and <c>frameworks</c>, in the order read.</param>
/// <param name="IncludedFrameworks">The names in <c>includedFrameworks</c>, in the order read.</param>
internal sealed record RuntimeOptions(
    IReadOnlyList<HostJsonValue.Object> ConfigProperties,
    RollForward? RollForward,
    bool SetsLegacyRollForward,
    SpecifiedSettings Specified,
    HostString? Tfm,
    bool IsFrameworkDependent,
    IReadOnlyList<WalkedFramework> Frameworks,
    IReadOnlyList<HostString> IncludedFrameworks)
{
    /// <summary>What hostfxr holds before it reads anything.</summary>
    public static readonly RuntimeOptions Empty =
        new([], null, false, SpecifiedSettings.None, null, false, [], []);

    /// <summary>Whether <paramref name="other" /> holds the same as this.</summary>
    public bool Same(RuntimeOptions other)
    {
        return ConfigProperties.Count == other.ConfigProperties.Count &&
               ConfigProperties.Zip(other.ConfigProperties).All(pair => ReferenceEquals(pair.First, pair.Second)) &&
               RollForward == other.RollForward && SetsLegacyRollForward == other.SetsLegacyRollForward &&
               Specified == other.Specified && Equals(Tfm, other.Tfm) &&
               IsFrameworkDependent == other.IsFrameworkDependent && Frameworks.SequenceEqual(other.Frameworks) &&
               IncludedFrameworks.SequenceEqual(other.IncludedFrameworks);
    }
}

/// <summary>
///     hostfxr's <c>runtime_config_t::ensure_parsed</c> and <c>parse_opts</c>, as every generation of hostfxr from 7
///     to 11 does them.
/// </summary>
internal static class RuntimeOptionsWalk
{
    /// <summary>
    ///     What hostfxr makes of an application's runtimeconfig.dev.json, whose root is <paramref name="devRoot" />
    ///     (null where there is none, or hostfxr cannot read or parse it), and then its runtimeconfig.json, whose root
    ///     is <paramref name="mainRoot" /> (null where there is none), for an application launched with
    ///     <paramref name="rollForwardVariable" /> as its DOTNET_ROLL_FORWARD (null or empty where it is unset). This
    ///     answers <see cref="OptionsWalk.Unknowable" /> where the generations of hostfxr differ.
    /// </summary>
    /// <remarks>
    ///     Both files are read into one <c>runtime_config_t</c>. hostfxr ignores a runtimeconfig.dev.json which
    ///     <c>parse_opts</c> fails, but keeps what it read of it before failing, and that goes on to decide what it
    ///     makes of the runtimeconfig.json.
    /// </remarks>
    public static OptionsWalk Walk(HostJsonValue.Object? devRoot, HostJsonValue.Object? mainRoot,
        string? rollForwardVariable)
    {
        var old = Walk(devRoot, mainRoot, rollForwardVariable, OptionsReader.Net7To9);
        var current = Walk(devRoot, mainRoot, rollForwardVariable, OptionsReader.Net10To11);

        switch (old, current)
        {
            // From one starting point the generations differ only where hostfxr 10 on fails a reference which hostfxr
            // 7 to 9 read, or hostfxr 7 to 9 fail an empty name; but a runtimeconfig.dev.json can leave them at
            // different starting points for the runtimeconfig.json.
            case (OptionsWalk.Read oldRead, OptionsWalk.Read currentRead) when oldRead.Options.Same(currentRead.Options):
            case (OptionsWalk.Invalid, OptionsWalk.Invalid):
            case (OptionsWalk.Undefined, OptionsWalk.Undefined):
                return current;
            case (OptionsWalk.Read oldRead, OptionsWalk.Read currentRead):
                return new OptionsWalk.Unknowable(
                    $"hostfxr 7 to 9 and hostfxr 10 on both read these runtimeOptions, but are left holding different ones ({Differences(oldRead.Options, currentRead.Options)}): a runtimeconfig.dev.json which one generation reads further than the other leaves them at different places for the runtimeconfig.json.");
            default:
                return new OptionsWalk.Unknowable(
                    $"hostfxr 7 to 9 and hostfxr 10 on read these runtimeOptions differently: to hostfxr 7 to 9 {Describe(old)}, and to hostfxr 10 on {Describe(current)}.");
        }
    }

    /// <summary>
    ///     Whether hostfxr's behaviour on the runtimeconfig.dev.json whose root is <paramref name="devRoot" /> (null
    ///     where there is none it can read) is defined in every generation: what matters where hostfxr then cannot
    ///     read the runtimeconfig.json, which it refuses whatever it held from the dev file.
    /// </summary>
    public static bool DevFileIsDefined(HostJsonValue.Object? devRoot, string? rollForwardVariable)
    {
        return Walk(devRoot, null, rollForwardVariable, OptionsReader.Net7To9) is not OptionsWalk.Undefined &&
               Walk(devRoot, null, rollForwardVariable, OptionsReader.Net10To11) is not OptionsWalk.Undefined;
    }

    /// <summary>What differs between <paramref name="old" /> and <paramref name="current" />, as a phrase.</summary>
    private static string Differences(RuntimeOptions old, RuntimeOptions current)
    {
        var differences = new List<string>();
        if (old.ConfigProperties.Count != current.ConfigProperties.Count) differences.Add("the configProperties read");
        if (old.RollForward != current.RollForward || old.SetsLegacyRollForward != current.SetsLegacyRollForward ||
            old.Specified != current.Specified)
            differences.Add("the roll-forward settings");
        if (!Equals(old.Tfm, current.Tfm)) differences.Add("the tfm");
        if (old.IsFrameworkDependent != current.IsFrameworkDependent || !old.Frameworks.SequenceEqual(current.Frameworks))
            differences.Add(
                $"the framework references: hostfxr 7 to 9 hold [{string.Join(", ", old.Frameworks.Select(f => $"'{f.Name}' '{f.Version}'"))}], and hostfxr 10 on [{string.Join(", ", current.Frameworks.Select(f => $"'{f.Name}' '{f.Version}'"))}]");
        if (!old.IncludedFrameworks.SequenceEqual(current.IncludedFrameworks))
            differences.Add("the included frameworks");
        return string.Join("; ", differences);
    }

    private static string Describe(OptionsWalk walk)
    {
        return walk switch
        {
            OptionsWalk.Read => "they are fine",
            OptionsWalk.Invalid invalid => $"they are invalid: {invalid.Reason.TrimEnd('.')}",
            OptionsWalk.Undefined undefined => $"they are undefined behaviour: {undefined.Reason.TrimEnd('.')}",
            var other => throw new InvalidOperationException($"unexpected walk outcome {other}")
        };
    }

    private static OptionsWalk Walk(HostJsonValue.Object? devRoot, HostJsonValue.Object? mainRoot,
        string? rollForwardVariable, OptionsReader reader)
    {
        var read = new Accumulator(RuntimeOptions.Empty);

        // ensure_dev_config_parsed, whose result ensure_parsed ignores.
        if (devRoot?.FirstMember("runtimeOptions") is { } devOptions)
            switch (ParseOpts(devOptions, read, rollForwardVariable, reader))
            {
                case null:
                case OptionsWalk.Invalid:
                    break;
                case OptionsWalk.Undefined undefined:
                    return new OptionsWalk.Undefined($"In the runtimeconfig.dev.json: {undefined.Reason}");
                case var other:
                    throw new InvalidOperationException($"unexpected walk outcome {other}");
            }

        // "Not existing is not an error."
        if (mainRoot is null) return new OptionsWalk.Read(read.Snapshot());

        if (mainRoot.FirstMember("runtimeOptions") is not { } mainOptions)
            return new OptionsWalk.Invalid("The runtimeconfig.json has no `runtimeOptions`.");

        return ParseOpts(mainOptions, read, rollForwardVariable, reader) ?? new OptionsWalk.Read(read.Snapshot());
    }

    /// <summary>
    ///     What hostfxr's <c>runtime_config_t</c> holds as <c>parse_opts</c> reads into it: mutable, and private to
    ///     one walk.
    /// </summary>
    private sealed class Accumulator(RuntimeOptions start)
    {
        public readonly List<HostJsonValue.Object> ConfigProperties = [..start.ConfigProperties];
        public readonly List<WalkedFramework> Frameworks = [..start.Frameworks];
        public readonly List<HostString> IncludedFrameworks = [..start.IncludedFrameworks];
        public bool IsFrameworkDependent = start.IsFrameworkDependent;
        public RollForward? RollForward = start.RollForward;
        public bool SetsLegacyRollForward = start.SetsLegacyRollForward;
        public SpecifiedSettings Specified = start.Specified;
        public HostString? Tfm = start.Tfm;

        /// <summary>
        ///     The policy <c>m_default_settings</c> holds, but for what an <c>applyPatches</c> or
        ///     <c>rollForwardOnNoCandidateFx</c> does to it.
        /// </summary>
        public RollForward DefaultPolicy => RollForward ?? DotnetRuntimeLocator.RollForward.Minor;

        public RuntimeOptions Snapshot()
        {
            return new RuntimeOptions([..ConfigProperties], RollForward, SetsLegacyRollForward, Specified, Tfm,
                IsFrameworkDependent, [..Frameworks], [..IncludedFrameworks]);
        }
    }

    /// <summary>
    ///     hostfxr's <c>parse_opts</c>: read <paramref name="value" />, a file's <c>runtimeOptions</c>, into
    ///     <paramref name="read" />, as far as it reads; and null, or why it stops.
    /// </summary>
    private static OptionsWalk? ParseOpts(HostJsonValue value, Accumulator read, string? rollForwardVariable,
        OptionsReader reader)
    {
        if (value is HostJsonValue.Null) return null;
        if (value is not HostJsonValue.Object options)
            return new OptionsWalk.Invalid($"The `runtimeOptions` is a {value.Kind}, where hostfxr requires an object or null.");

        switch (options.FirstMember("configProperties"))
        {
            case null:
                break;
            case HostJsonValue.Object configProperties:
                read.ConfigProperties.Add(configProperties);
                break;
            case var other:
                return Unchecked("configProperties", other, "an object");
        }

        switch (options.FirstMember("additionalProbingPaths"))
        {
            case null:
            case HostJsonValue.String:
                break;
            case HostJsonValue.Array paths:
                if (paths.Items.FirstOrDefault(p => p is not HostJsonValue.String) is { } path)
                    return Unchecked("additionalProbingPaths", path, "a string", "an entry of ");
                break;
            case var other:
                return new OptionsWalk.Invalid(
                    $"The `additionalProbingPaths` is a {other.Kind}, where hostfxr requires a string or an array.");
        }

        if (options.FirstMember("rollForward") is { } rollForward)
        {
            var (parsed, failure) = ReadRollForward(rollForward, "The `rollForward`");
            if (failure is not null) return failure;
            read.RollForward = parsed;
            if (Mark(ref read.Specified, SpecifiedSettings.RollForward) is { } conflict) return conflict;
        }

        if (options.FirstMember("applyPatches") is { } applyPatches)
        {
            if (applyPatches is not HostJsonValue.Boolean) return Unchecked("applyPatches", applyPatches, "a boolean");
            read.SetsLegacyRollForward = true;
            if (Mark(ref read.Specified, SpecifiedSettings.Legacy) is { } conflict) return conflict;
        }

        if (options.FirstMember("rollForwardOnNoCandidateFx") is { } onNoCandidate)
        {
            if (!IsInt(onNoCandidate)) return Unchecked("rollForwardOnNoCandidateFx", onNoCandidate, "an int");
            read.SetsLegacyRollForward = true;
            if (Mark(ref read.Specified, SpecifiedSettings.Legacy) is { } conflict) return conflict;
        }

        if (options.FirstMember("tfm") is { } tfmValue)
        {
            if (tfmValue is not HostJsonValue.String { Value: var tfmString })
                return Unchecked("tfm", tfmValue, "a string");
            read.Tfm = tfmString.TruncatedAtNul();
        }

        if (options.FirstMember("framework") is { } single)
        {
            read.IsFrameworkDependent = true;
            // A lone `framework` is added without looking for its name among those already read.
            var (framework, failure) = ReadReference(single, false, reader, ref read.Specified, read.DefaultPolicy,
                rollForwardVariable);
            if (failure is not null) return failure;
            read.Frameworks.Add(framework!);
        }

        if (options.FirstMember("frameworks") is { } array)
        {
            read.IsFrameworkDependent = true;
            if (array is not HostJsonValue.Array items) return Unchecked("frameworks", array, "an array");
            if (ReadArray(items, false, reader, ref read.Specified, read.DefaultPolicy, rollForwardVariable,
                    read.Frameworks,
                    [..read.Frameworks.Select(f => f.Name)]) is { } failure)
                return failure;
        }

        if (options.FirstMember("includedFrameworks") is { } included)
        {
            if (read.IsFrameworkDependent)
                return new OptionsWalk.Invalid(
                    "There is both a `framework` or `frameworks` and an `includedFrameworks`, which hostfxr refuses.");
            if (included is not HostJsonValue.Array items)
                return Unchecked("includedFrameworks", included, "an array");
            var includedFrameworks = new List<WalkedFramework>();
            var failure = ReadArray(items, true, reader, ref read.Specified, read.DefaultPolicy, rollForwardVariable,
                includedFrameworks, [..read.IncludedFrameworks]);
            read.IncludedFrameworks.AddRange(includedFrameworks.Select(f => f.Name));
            if (failure is not null) return failure;
        }

        return null;
    }

    /// <summary>
    ///     hostfxr's <c>read_framework_array</c>: each reference of <paramref name="items" />, appended to
    ///     <paramref name="read" />, whose names are <paramref name="names" />, or why <c>parse_opts</c> stops.
    /// </summary>
    private static OptionsWalk? ReadArray(HostJsonValue.Array items, bool nameAndVersionOnly, OptionsReader reader,
        ref SpecifiedSettings specified, RollForward defaultPolicy, string? rollForwardVariable,
        List<WalkedFramework> read, HashSet<HostString> names)
    {
        foreach (var element in items.Items)
        {
            var (framework, failure) = ReadReference(element, nameAndVersionOnly, reader, ref specified,
                defaultPolicy, rollForwardVariable);
            if (failure is not null) return failure;

            if (reader == OptionsReader.Net7To9 && framework!.Name.Bytes.IsEmpty)
                return new OptionsWalk.Invalid("A framework reference in an array has no name.");

            if (!names.Add(framework!.Name))
                return new OptionsWalk.Invalid($"The framework '{framework.Name}' is named more than once.");

            read.Add(framework!);
        }

        return null;
    }

    /// <summary>
    ///     hostfxr's <c>parse_framework</c>: the reference <paramref name="element" />, or why <c>parse_opts</c>
    ///     stops. With <paramref name="nameAndVersionOnly" />, as for <c>includedFrameworks</c>, it reads no more than
    ///     the name and version.
    /// </summary>
    private static (WalkedFramework? Framework, OptionsWalk? Failure) ReadReference(HostJsonValue element,
        bool nameAndVersionOnly, OptionsReader reader, ref SpecifiedSettings specified, RollForward defaultPolicy,
        string? rollForwardVariable)
    {
        if (element is not HostJsonValue.Object reference)
            return (null, new OptionsWalk.Undefined(
                $"A framework reference is a {element.Kind}, which hostfxr takes as an object without checking."));

        var empty = new HostString([]);

        var name = empty;
        switch (reference.FirstMember("name"))
        {
            case null when reader == OptionsReader.Net10To11:
                return (null, new OptionsWalk.Invalid("A framework reference has no `name`."));
            case null:
                break;
            case HostJsonValue.String { Value: var nameString }:
                name = nameString.TruncatedAtNul();
                break;
            case var other:
                return (null, Unchecked("name", other, "a string", "a framework's "));
        }

        var version = empty;
        switch (reference.FirstMember("version"))
        {
            case null when reader == OptionsReader.Net10To11:
                return (null, new OptionsWalk.Invalid($"The framework '{name}' has no `version`."));
            case null:
                break;
            case HostJsonValue.String { Value: var versionString }:
                version = versionString.TruncatedAtNul();
                break;
            case var other:
                return (null, Unchecked("version", other, "a string", "a framework's "));
        }

        if (nameAndVersionOnly) return (new WalkedFramework(name, version, defaultPolicy, false), null);

        var setsSettings = false;

        if (reference.FirstMember("rollForward") is { } rollForward)
        {
            var (_, failure) = ReadRollForward(rollForward, $"The `rollForward` of the framework '{name}'");
            if (failure is not null) return (null, failure);
            setsSettings = true;
            if (Mark(ref specified, SpecifiedSettings.RollForward) is { } conflict) return (null, conflict);
        }

        if (reference.FirstMember("applyPatches") is { } applyPatches)
        {
            if (applyPatches is not HostJsonValue.Boolean)
                return (null, Unchecked("applyPatches", applyPatches, "a boolean", "a framework's "));
            setsSettings = true;
            if (Mark(ref specified, SpecifiedSettings.Legacy) is { } conflict) return (null, conflict);
        }

        if (reference.FirstMember("rollForwardOnNoCandidateFx") is { } onNoCandidate)
        {
            if (!IsInt(onNoCandidate))
                return (null, Unchecked("rollForwardOnNoCandidateFx", onNoCandidate, "an int", "a framework's "));
            setsSettings = true;
            if (Mark(ref specified, SpecifiedSettings.Legacy) is { } conflict) return (null, conflict);
        }

        // Step 4 of runtime_config.cpp: DOTNET_ROLL_FORWARD, which hostfxr reads here, once per reference. Its
        // pal::getenv reports an empty variable as unset.
        var policy = defaultPolicy;
        if (!string.IsNullOrEmpty(rollForwardVariable))
        {
            if (DotnetRuntime.ParseRollForwardName(rollForwardVariable) is not { } environmentPolicy)
                return (null, new OptionsWalk.Invalid(
                $"The environment variable DOTNET_ROLL_FORWARD is '{rollForwardVariable}'. hostfxr accepts exactly the six policy names (Disable, LatestPatch, Minor, LatestMinor, Major, LatestMajor), in any casing but with nothing added, and refuses to launch on anything else."));
            policy = environmentPolicy;
        }

        return (new WalkedFramework(name, version, policy, setsSettings), null);
    }

    /// <summary>
    ///     The policy a <c>rollForward</c> names, as hostfxr reads it with <c>GetString</c>, up to any NUL, and
    ///     compares it with <c>strcasecmp</c>; or why <c>parse_opts</c> stops.
    /// </summary>
    private static (RollForward? Policy, OptionsWalk? Failure) ReadRollForward(HostJsonValue value, string what)
    {
        if (value is not HostJsonValue.String { Value: var text })
            return (null, new OptionsWalk.Undefined(
                $"{what} is a {value.Kind}, which hostfxr takes as a string without checking."));

        var truncated = text.TruncatedAtNul();
        // Bytes which are not UTF-8 are not ASCII, so they name no policy.
        var policy = truncated.Text is { } policyName ? DotnetRuntime.ParseRollForwardName(policyName) : null;
        return policy is null
            ? (null, new OptionsWalk.Invalid($"{what} '{truncated}' is not a policy name."))
            : (policy, null);
    }

    /// <summary>
    ///     hostfxr's <c>runtime_config_t::mark_specified_setting</c>: record <paramref name="setting" />, or fail the
    ///     file where a setting of the other kind is already there.
    /// </summary>
    private static OptionsWalk? Mark(ref SpecifiedSettings specified, SpecifiedSettings setting)
    {
        if ((specified & ~setting) != 0)
            return new OptionsWalk.Invalid(
                "There is both a `rollForward` and an `applyPatches` or `rollForwardOnNoCandidateFx`, which hostfxr refuses in one runtimeconfig (counting its runtimeconfig.dev.json).");
        specified |= setting;
        return null;
    }

    /// <summary>Whether rapidjson holds <paramref name="value" /> with <c>kIntFlag</c>, so that <c>GetInt</c> reads it.</summary>
    private static bool IsInt(HostJsonValue value)
    {
        return value is HostJsonValue.Integer { Value: var integer } && integer >= int.MinValue &&
               integer <= int.MaxValue;
    }

    private static OptionsWalk Unchecked(string member, HostJsonValue value, string expected, string prefix = "the ")
    {
        return new OptionsWalk.Undefined(
            $"{char.ToUpperInvariant(prefix[0])}{prefix.Substring(1)}`{member}` is a {value.Kind}, which hostfxr takes as {expected} without checking.");
    }
}
