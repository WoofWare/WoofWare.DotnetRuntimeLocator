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
/// <param name="SetsRollForwardSettings">
///     Whether the reference sets its own <c>rollForward</c>, <c>applyPatches</c> or
///     <c>rollForwardOnNoCandidateFx</c>.
/// </param>
internal sealed record WalkedFramework(HostString Name, HostString Version, bool SetsRollForwardSettings);

/// <summary>
///     The <c>runtimeOptions</c> of a runtimeconfig.json, as <c>runtime_config_t::parse_opts</c> reads them.
/// </summary>
/// <param name="ConfigProperties">The <c>configProperties</c>, if there are any.</param>
/// <param name="RollForward">The policy the <c>rollForward</c> names, if there is one.</param>
/// <param name="SetsLegacyRollForward">Whether there is an <c>applyPatches</c> or <c>rollForwardOnNoCandidateFx</c>.</param>
/// <param name="Tfm">The <c>tfm</c>, up to any NUL, if there is one.</param>
/// <param name="IsFrameworkDependent">Whether there is a <c>framework</c> or a <c>frameworks</c>, even an empty one.</param>
/// <param name="Frameworks">The references in <c>framework</c> and then <c>frameworks</c>, in order.</param>
internal sealed record RuntimeOptions(
    HostJsonValue.Object? ConfigProperties,
    RollForward? RollForward,
    bool SetsLegacyRollForward,
    HostString? Tfm,
    bool IsFrameworkDependent,
    IReadOnlyList<WalkedFramework> Frameworks)
{
    /// <summary>What hostfxr reads from a null <c>runtimeOptions</c>: nothing.</summary>
    public static readonly RuntimeOptions Empty = new(null, null, false, null, false, []);

    /// <summary>Whether <paramref name="other" /> says the same as this.</summary>
    public bool Same(RuntimeOptions other)
    {
        return ReferenceEquals(ConfigProperties, other.ConfigProperties) && RollForward == other.RollForward &&
               SetsLegacyRollForward == other.SetsLegacyRollForward && Equals(Tfm, other.Tfm) &&
               IsFrameworkDependent == other.IsFrameworkDependent && Frameworks.SequenceEqual(other.Frameworks);
    }
}

/// <summary>
///     hostfxr's <c>runtime_config_t::parse_opts</c>, as every generation of hostfxr from 7 to 11 does it.
/// </summary>
internal static class RuntimeOptionsWalk
{
    /// <summary>
    ///     The settings <c>runtime_config_t::mark_specified_setting</c> tracks across one runtimeconfig: settings of
    ///     both kinds fail the file.
    /// </summary>
    [Flags]
    private enum Specified
    {
        None = 0,
        RollForward = 1,
        Legacy = 2
    }

    /// <summary>
    ///     What <c>parse_opts</c> makes of <paramref name="options" />, the value of a runtimeconfig.json's
    ///     <c>runtimeOptions</c>, for an application launched with <paramref name="rollForwardVariable" /> as its
    ///     DOTNET_ROLL_FORWARD (null or empty where it is unset). This answers <see cref="OptionsWalk.Unknowable" />
    ///     where the generations of hostfxr differ.
    /// </summary>
    public static OptionsWalk Walk(HostJsonValue options, string? rollForwardVariable)
    {
        var old = Walk(options, rollForwardVariable, OptionsReader.Net7To9);
        var current = Walk(options, rollForwardVariable, OptionsReader.Net10To11);

        switch (old, current)
        {
            case (OptionsWalk.Read oldRead, OptionsWalk.Read currentRead):
                // The generations differ only where hostfxr 10 on fails a reference which hostfxr 7 to 9 reads, or
                // hostfxr 7 to 9 fail an empty name, so where both read the options they read the same.
                Debug.Assert(oldRead.Options.Same(currentRead.Options), "both generations read the same options");
                return current;
            case (OptionsWalk.Invalid, OptionsWalk.Invalid):
            case (OptionsWalk.Undefined, OptionsWalk.Undefined):
                return current;
            default:
                return new OptionsWalk.Unknowable(
                    $"hostfxr 7 to 9 and hostfxr 10 on read these runtimeOptions differently: to hostfxr 7 to 9 {Describe(old)}, and to hostfxr 10 on {Describe(current)}.");
        }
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

    private static OptionsWalk Walk(HostJsonValue value, string? rollForwardVariable, OptionsReader reader)
    {
        if (value is HostJsonValue.Null) return new OptionsWalk.Read(RuntimeOptions.Empty);
        if (value is not HostJsonValue.Object options)
            return new OptionsWalk.Invalid($"The `runtimeOptions` is a {value.Kind}, where hostfxr requires an object or null.");

        var configProperties = options.FirstMember("configProperties");
        if (configProperties is not null and not HostJsonValue.Object)
            return Unchecked("configProperties", configProperties, "an object");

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

        var specified = Specified.None;

        RollForward? policy = null;
        if (options.FirstMember("rollForward") is { } rollForward)
        {
            var (parsed, failure) = ReadRollForward(rollForward, "The `rollForward`");
            if (failure is not null) return failure;
            policy = parsed;
            if (Mark(ref specified, Specified.RollForward) is { } conflict) return conflict;
        }

        var legacy = false;
        if (options.FirstMember("applyPatches") is { } applyPatches)
        {
            if (applyPatches is not HostJsonValue.Boolean) return Unchecked("applyPatches", applyPatches, "a boolean");
            legacy = true;
            if (Mark(ref specified, Specified.Legacy) is { } conflict) return conflict;
        }

        if (options.FirstMember("rollForwardOnNoCandidateFx") is { } onNoCandidate)
        {
            if (!IsInt(onNoCandidate)) return Unchecked("rollForwardOnNoCandidateFx", onNoCandidate, "an int");
            legacy = true;
            if (Mark(ref specified, Specified.Legacy) is { } conflict) return conflict;
        }

        HostString? tfm = null;
        if (options.FirstMember("tfm") is { } tfmValue)
        {
            if (tfmValue is not HostJsonValue.String { Value: var tfmString })
                return Unchecked("tfm", tfmValue, "a string");
            tfm = tfmString.TruncatedAtNul();
        }

        var frameworkDependent = false;
        var frameworks = new List<WalkedFramework>();

        if (options.FirstMember("framework") is { } single)
        {
            frameworkDependent = true;
            var (framework, failure) = ReadReference(single, false, reader, ref specified, rollForwardVariable);
            if (failure is not null) return failure;
            frameworks.Add(framework!);
        }

        if (options.FirstMember("frameworks") is { } array)
        {
            frameworkDependent = true;
            if (array is not HostJsonValue.Array items) return Unchecked("frameworks", array, "an array");
            if (ReadArray(items, false, reader, ref specified, rollForwardVariable, frameworks,
                    [..frameworks.Select(f => f.Name)]) is { } failure)
                return failure;
        }

        if (options.FirstMember("includedFrameworks") is { } included)
        {
            if (frameworkDependent)
                return new OptionsWalk.Invalid(
                    "There is both a `framework` or `frameworks` and an `includedFrameworks`, which hostfxr refuses.");
            if (included is not HostJsonValue.Array items)
                return Unchecked("includedFrameworks", included, "an array");
            if (ReadArray(items, true, reader, ref specified, rollForwardVariable, [], []) is { } failure)
                return failure;
        }

        return new OptionsWalk.Read(new RuntimeOptions(configProperties as HostJsonValue.Object, policy, legacy, tfm,
            frameworkDependent, frameworks));
    }

    /// <summary>
    ///     hostfxr's <c>read_framework_array</c>: each reference of <paramref name="items" />, appended to
    ///     <paramref name="read" />, whose names are <paramref name="names" />, or why <c>parse_opts</c> stops.
    /// </summary>
    private static OptionsWalk? ReadArray(HostJsonValue.Array items, bool nameAndVersionOnly, OptionsReader reader,
        ref Specified specified, string? rollForwardVariable, List<WalkedFramework> read, HashSet<HostString> names)
    {
        foreach (var element in items.Items)
        {
            var (framework, failure) = ReadReference(element, nameAndVersionOnly, reader, ref specified,
                rollForwardVariable);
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
        bool nameAndVersionOnly, OptionsReader reader, ref Specified specified, string? rollForwardVariable)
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

        if (nameAndVersionOnly) return (new WalkedFramework(name, version, false), null);

        var setsSettings = false;

        if (reference.FirstMember("rollForward") is { } rollForward)
        {
            var (_, failure) = ReadRollForward(rollForward, $"The `rollForward` of the framework '{name}'");
            if (failure is not null) return (null, failure);
            setsSettings = true;
            if (Mark(ref specified, Specified.RollForward) is { } conflict) return (null, conflict);
        }

        if (reference.FirstMember("applyPatches") is { } applyPatches)
        {
            if (applyPatches is not HostJsonValue.Boolean)
                return (null, Unchecked("applyPatches", applyPatches, "a boolean", "a framework's "));
            setsSettings = true;
            if (Mark(ref specified, Specified.Legacy) is { } conflict) return (null, conflict);
        }

        if (reference.FirstMember("rollForwardOnNoCandidateFx") is { } onNoCandidate)
        {
            if (!IsInt(onNoCandidate))
                return (null, Unchecked("rollForwardOnNoCandidateFx", onNoCandidate, "an int", "a framework's "));
            setsSettings = true;
            if (Mark(ref specified, Specified.Legacy) is { } conflict) return (null, conflict);
        }

        // Step 4 of runtime_config.cpp: DOTNET_ROLL_FORWARD, which hostfxr reads here, once per reference. Its
        // pal::getenv reports an empty variable as unset.
        if (!string.IsNullOrEmpty(rollForwardVariable) && DotnetRuntime.ParseRollForwardName(rollForwardVariable) is null)
            return (null, new OptionsWalk.Invalid(
                $"The environment variable DOTNET_ROLL_FORWARD is '{rollForwardVariable}'. hostfxr accepts exactly the six policy names (Disable, LatestPatch, Minor, LatestMinor, Major, LatestMajor), in any casing but with nothing added, and refuses to launch on anything else."));

        return (new WalkedFramework(name, version, setsSettings), null);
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
    private static OptionsWalk? Mark(ref Specified specified, Specified setting)
    {
        if ((specified & ~setting) != 0)
            return new OptionsWalk.Invalid(
                "There is both a `rollForward` and an `applyPatches` or `rollForwardOnNoCandidateFx`, which hostfxr refuses in one runtimeconfig.");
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
