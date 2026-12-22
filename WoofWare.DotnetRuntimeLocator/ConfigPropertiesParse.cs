using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Unicode;

namespace WoofWare.DotnetRuntimeLocator;

/// <summary>
///     What the .NET host puts in the runtime's property bag from a runtimeconfig.json file's "configProperties", or
///     why this library cannot say. This is
///     <c>type ConfigPropertiesResult = | Properties of IReadOnlyDictionary&lt;string, string&gt; | HostWouldReject of string | NotReproducible of string</c>.
/// </summary>
public sealed class ConfigPropertiesResult
{
    private readonly int _discriminator;
    private readonly IReadOnlyDictionary<string, string>? _properties;
    private readonly string? _reason;

    private ConfigPropertiesResult(int discriminator, IReadOnlyDictionary<string, string>? properties, string? reason)
    {
        _discriminator = discriminator;
        _properties = properties;
        _reason = reason;
    }

    internal static ConfigPropertiesResult Properties(IReadOnlyDictionary<string, string> properties)
    {
        return new ConfigPropertiesResult(1, properties, null);
    }

    internal static ConfigPropertiesResult HostWouldReject(string reason)
    {
        return new ConfigPropertiesResult(2, null, reason);
    }

    internal static ConfigPropertiesResult NotReproducible(string reason)
    {
        return new ConfigPropertiesResult(3, null, reason);
    }

    /// <summary>
    ///     Exhaustive match on this discriminated union.
    /// </summary>
    /// <param name="withProperties">
    ///     If the host would read the file, call this with the properties it puts in the runtime's property bag from
    ///     it: what managed code reads back through <c>AppContext.GetData</c>, keyed ordinally as the runtime keys
    ///     them.
    /// </param>
    /// <param name="withHostWouldReject">
    ///     If the host would refuse to launch the application because of this file, call this with why.
    /// </param>
    /// <param name="withNotReproducible">
    ///     If what the host makes of this file is something this library does not reproduce exactly, call this with
    ///     why.
    /// </param>
    /// <returns>The result of the continuation which was called.</returns>
    public TRet Visit<TRet>(Func<IReadOnlyDictionary<string, string>, TRet> withProperties,
        Func<string, TRet> withHostWouldReject, Func<string, TRet> withNotReproducible)
    {
        return _discriminator switch
        {
            1 => withProperties.Invoke(_properties!),
            2 => withHostWouldReject.Invoke(_reason!),
            3 => withNotReproducible.Invoke(_reason!),
            _ => throw new InvalidOperationException($"unrecognised union discriminator {_discriminator}")
        };
    }

    /// <inheritdoc />
    public override string ToString()
    {
        return Visit(
            properties => $"Properties ({properties.Count})",
            reason => $"HostWouldReject: {reason}",
            reason => $"NotReproducible: {reason}");
    }
}

/// <summary>
///     The runtimeconfig.dev.json beside an application's runtimeconfig.json, which the .NET host reads first: either
///     there is none the host can read, or it has these contents.
/// </summary>
public sealed class DevRuntimeConfig
{
    private DevRuntimeConfig(byte[]? contents)
    {
        Contents = contents;
    }

    /// <summary>The file's contents, or null where there is none.</summary>
    internal byte[]? Contents { get; }

    /// <summary>
    ///     There is no runtimeconfig.dev.json, or the host cannot read the one there is (the host makes nothing of
    ///     either).
    /// </summary>
    public static DevRuntimeConfig Absent { get; } = new(null);

    /// <summary>A runtimeconfig.dev.json whose whole contents are <paramref name="contents" />, which are copied.</summary>
    public static DevRuntimeConfig Of(byte[] contents)
    {
        ArgumentNullException.ThrowIfNull(contents);
        return new DevRuntimeConfig([..contents]);
    }
}

/// <summary>
///     Helpers for the "configProperties" section of a runtimeconfig.json file: the runtime knobs which the .NET host
///     hands to the runtime at process startup, and which managed code reads back through <c>System.AppContext</c>.
/// </summary>
public static class ConfigProperties
{
    /// <summary>
    ///     Read the "configProperties" of an application's runtimeconfig.json and runtimeconfig.dev.json as the .NET
    ///     host on this platform reads them: the properties it hands the runtime, which managed code reads back
    ///     through <c>AppContext.GetData</c>.
    /// </summary>
    /// <param name="runtimeConfig">
    ///     The whole contents of the runtimeconfig.json, or null where there is none (which the host reads as no
    ///     options at all). This is not modified or kept.
    /// </param>
    /// <param name="devRuntimeConfig">The runtimeconfig.dev.json beside it, which the host reads first.</param>
    /// <param name="rollForwardVariable">
    ///     The value of the environment variable DOTNET_ROLL_FORWARD in the environment the application is launched
    ///     in, or null where it is unset (as it usually is). The host reads it with each framework reference, and
    ///     refuses the file where it names no roll-forward policy.
    /// </param>
    /// <remarks>
    ///     <para>
    ///         The file is read as hostfxr reads it (see <see cref="HostJson" />): as UTF-8 after an optional byte-order
    ///         mark, with comments allowed and anything after the first value ignored. Which hostfxr reads it depends
    ///         on what is installed when the application is launched, so this reproduces hostfxr 7 to 11, and answers
    ///         only where they agree.
    ///     </para>
    ///     <para>
    ///         Every value in the property bag is a string. A string property is its value, cut short at a NUL, since
    ///         the host hands the runtime C strings; anything else is written back out as compact JSON, escaping only
    ///         <c>"</c>, <c>\</c> and the C0 controls. A name is cut short at a NUL too, so two names which differ only
    ///         after one are one property. Where several properties share a name, in one file or across the two,
    ///         hostfxr 11 keeps the first (so the runtimeconfig.dev.json's) and hostfxr 7 to 10 keep the last (so the
    ///         runtimeconfig.json's), so this answers only where the two give the same string.
    ///     </para>
    ///     <para>
    ///         The host reads both files into one set of options: the runtimeconfig.dev.json first, then the
    ///         runtimeconfig.json. A runtimeconfig.json with no "runtimeOptions" is one it refuses. It reads the rest of
    ///         "runtimeOptions" as well, and refuses the application where that is wrong: a "rollForward" which names
    ///         no policy, a "rollForward" beside an "applyPatches" or a "rollForwardOnNoCandidateFx" anywhere in the
    ///         two files, an "additionalProbingPaths" which is neither a string nor an array, a framework named twice
    ///         in a "frameworks" (counting those read before it, from either file), "includedFrameworks" after
    ///         "framework" or "frameworks" (in either file), and, where there is a framework reference, a
    ///         DOTNET_ROLL_FORWARD which names no policy. Whether the host then finds the frameworks named is not
    ///         checked.
    ///     </para>
    ///     <para>
    ///         The host ignores a runtimeconfig.dev.json which it cannot parse, or whose options it would refuse in a
    ///         runtimeconfig.json; but it keeps what it read of those options before it stopped, its
    ///         "configProperties" among them, and that counts in reading the runtimeconfig.json.
    ///     </para>
    ///     <para>
    ///         hostpolicy, which comes with the runtime the application runs on, puts some properties in the property
    ///         bag itself, and refuses to launch an application whose runtimeconfig files set one of them:
    ///         <c>TRUSTED_PLATFORM_ASSEMBLIES</c>, <c>NATIVE_DLL_SEARCH_DIRECTORIES</c>,
    ///         <c>PLATFORM_RESOURCE_ROOTS</c>, <c>APP_CONTEXT_BASE_DIRECTORY</c>, <c>APP_CONTEXT_DEPS_FILES</c>,
    ///         <c>FX_DEPS_FILE</c>, <c>PROBING_DIRECTORIES</c> and <c>RUNTIME_IDENTIFIER</c>, compared exactly; and
    ///         <c>APP_PATHS</c>, where the property <c>Microsoft.NETCore.DotNetHostPolicy.SetAppPaths</c>, in any
    ///         casing of ASCII letters, is <c>true</c>, in any casing. This reproduces hostpolicy 7 to 11.
    ///     </para>
    ///     <para>
    ///         This is not the whole property bag: the host adds its own properties, and those of the frameworks the
    ///         application runs on.
    ///     </para>
    ///     <para>
    ///         What is not reproduced: a number the host holds as a double (one with a fraction or an exponent, or an
    ///         integer outside [<see cref="long.MinValue" />, <see cref="ulong.MaxValue" />]), which it writes out
    ///         with a formatting not modelled here; a property or name which is not UTF-8, which on Windows the host
    ///         refuses as it parses, and elsewhere the runtime decodes in a way not modelled here; a "configProperties"
    ///         which is not an object, on which the host's behaviour is undefined; the property <c>APP_PATHS</c>,
    ///         which from .NET 11 the runtime reads back from its binder, normalised; the property
    ///         <c>HOST_RUNTIME_CONTRACT</c>, which hostpolicy 8 on set themselves and hostpolicy 7 does not; the
    ///         properties <c>BUNDLE_PROBE</c>, <c>PINVOKE_OVERRIDE</c> and <c>HOSTPOLICY_EMBEDDED</c>, which for a
    ///         single-file application hostpolicy 7 and 8 set themselves and later ones do not; the property
    ///         <c>STARTUP_HOOKS</c>, before which the host puts <c>DOTNET_STARTUP_HOOKS</c> from the environment the
    ///         application is launched in; a value elsewhere in "runtimeOptions" of a type the host does not check for,
    ///         on which its behaviour is undefined; and a file which the generations of hostfxr read differently (such
    ///         as a framework reference with no "version", which hostfxr 7 to 9 read and later ones refuse), or which
    ///         nests deeper than <see cref="HostJson.MaxDepth" />.
    ///     </para>
    /// </remarks>
    public static ConfigPropertiesResult Parse(byte[]? runtimeConfig, DevRuntimeConfig devRuntimeConfig,
        string? rollForwardVariable)
    {
        return Parse(runtimeConfig, devRuntimeConfig, rollForwardVariable, HostJson.CurrentPlatform);
    }

    /// <summary>
    ///     <see cref="Parse(byte[], DevRuntimeConfig, string)" />, but as the .NET host on
    ///     <paramref name="platform" /> reads the files, rather than the host on this one. The answer depends on the
    ///     arguments alone, and on nothing about the machine or process this runs in.
    /// </summary>
    /// <param name="runtimeConfig">
    ///     The whole contents of the runtimeconfig.json, or null where there is none. This is not modified or kept.
    /// </param>
    /// <param name="devRuntimeConfig">The runtimeconfig.dev.json beside it, which the host reads first.</param>
    /// <param name="rollForwardVariable">
    ///     The value of the environment variable DOTNET_ROLL_FORWARD in the environment the application is launched
    ///     in, or null where it is unset.
    /// </param>
    /// <param name="platform">The platform the host runs on.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="platform" /> is not a platform.</exception>
    public static ConfigPropertiesResult Parse(byte[]? runtimeConfig, DevRuntimeConfig devRuntimeConfig,
        string? rollForwardVariable, HostPlatform platform)
    {
        ArgumentNullException.ThrowIfNull(devRuntimeConfig);
        if (platform is not (HostPlatform.Unix or HostPlatform.Windows))
            throw new ArgumentOutOfRangeException(nameof(platform), platform, "This is not a platform.");

        // The host's page size need not be this process's (an x64 host under Rosetta has 4 KiB pages where the arm64
        // one has 16 KiB), so read as if pages were the smallest any platform has: see FrameworkResolution.
        const int pageSize = HostJson.SmallestPageSize;

        // hostfxr's runtime_config_t::ensure_parsed: the dev file first, ignored where it cannot be parsed.
        HostJsonValue.Object? devRoot = null;
        if (devRuntimeConfig.Contents is { } devContents)
            switch (HostJson.Parse(devContents, platform, pageSize))
            {
                case HostJsonParse.Parsed parsed:
                    devRoot = parsed.Root;
                    break;
                case HostJsonParse.Rejected:
                    break;
                case HostJsonParse.Unknowable unknowable:
                    return ConfigPropertiesResult.NotReproducible(
                        $"Whether the host can read the runtimeconfig.dev.json is not known: {unknowable.Reason}");
                case var other:
                    throw new InvalidOperationException($"unrecognised parse outcome {other}");
            }

        HostJsonValue.Object? mainRoot = null;
        if (runtimeConfig is not null)
            switch (HostJson.Parse(runtimeConfig, platform, pageSize))
            {
                case HostJsonParse.Parsed parsed:
                    mainRoot = parsed.Root;
                    break;
                case HostJsonParse.Rejected rejected:
                    // The host has read the dev file by now, and its behaviour on that may already be undefined.
                    return RuntimeOptionsWalk.DevFileIsDefined(devRoot, rollForwardVariable)
                        ? ConfigPropertiesResult.HostWouldReject(
                            $"The host cannot read this runtimeconfig.json: {rejected.Reason}")
                        : ConfigPropertiesResult.NotReproducible(
                            $"The host cannot read this runtimeconfig.json ({rejected.Reason.TrimEnd('.')}), but its behaviour on the runtimeconfig.dev.json, which it reads first, is undefined.");
                case HostJsonParse.Unknowable unknowable:
                    return ConfigPropertiesResult.NotReproducible(unknowable.Reason);
                case var other:
                    throw new InvalidOperationException($"unrecognised parse outcome {other}");
            }

        switch (RuntimeOptionsWalk.Walk(devRoot, mainRoot, rollForwardVariable))
        {
            case OptionsWalk.Read read:
                return FromConfigProperties(read.Options.ConfigProperties);
            case OptionsWalk.Invalid invalid:
                return ConfigPropertiesResult.HostWouldReject(
                    $"The host refuses this runtimeconfig.json. {invalid.Reason}");
            case OptionsWalk.Undefined undefined:
                return ConfigPropertiesResult.NotReproducible(
                    $"The host's behaviour on these runtimeconfig files is undefined. {undefined.Reason}");
            case OptionsWalk.Unknowable unknowable:
                return ConfigPropertiesResult.NotReproducible(unknowable.Reason);
            case var other:
                throw new InvalidOperationException($"unrecognised walk outcome {other}");
        }
    }

    /// <summary>
    ///     The property bag hostfxr makes of <paramref name="configProperties" />, each <c>configProperties</c> it read,
    ///     in the order it read them.
    /// </summary>
    private static ConfigPropertiesResult FromConfigProperties(IReadOnlyList<HostJsonValue.Object> configProperties)
    {
        // The host keys its properties by name up to a NUL. hostfxr 7 to 10 assign each member in turn, so the last of
        // a name stands, across both files; hostfxr 11 skips a name it has already seen, so the first does. Nothing between matters.
        var names = new List<HostString>();
        var occurrences = new Dictionary<HostString, (HostJsonValue First, HostJsonValue Last, int Count)>();
        foreach (var member in configProperties.SelectMany(properties => properties.Members))
        {
            var name = member.Key.TruncatedAtNul();
            if (occurrences.TryGetValue(name, out var seen))
            {
                occurrences[name] = (seen.First, member.Value, seen.Count + 1);
            }
            else
            {
                names.Add(name);
                occurrences[name] = (member.Value, member.Value, 1);
            }
        }

        if (HostsOwn(names, occurrences) is { } hostsOwn) return hostsOwn;

        var properties = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            if (name.Text is not { } text)
                return ConfigPropertiesResult.NotReproducible(
                    $"The configProperties name {name} is not UTF-8. {NotUtf8}");

            // From .NET 11 the runtime answers AppContext.GetData("APP_PATHS") from its binder, which normalises the
            // list: measured, "/tmp:/bin:" comes back as "/tmp:/bin" from .NET 11 and unchanged from .NET 8 to 10.
            if (text == AppPathsName)
                return ConfigPropertiesResult.NotReproducible(
                    $"The runtimeconfig files set the property '{AppPathsName}'. From .NET 11 the runtime reads it back from its binder, which normalises the list of paths in a way this library does not model.");

            // hostpolicy puts DOTNET_STARTUP_HOOKS from the environment it is launched in before this, so the value
            // depends on more than the file.
            if (text == StartupHooksName)
                return ConfigPropertiesResult.NotReproducible(
                    $"The runtimeconfig files set the property '{StartupHooksName}'. Where the environment the application is launched in sets DOTNET_STARTUP_HOOKS, the host puts that before this value, so what the runtime sees depends on more than the files.");

            var (first, last, count) = occurrences[name];

            var (value, failure) = BagValue(first, text);
            if (failure is not null) return ConfigPropertiesResult.NotReproducible(failure);

            if (count > 1)
            {
                var (lastValue, lastFailure) = BagValue(last, text);
                if (lastFailure is not null) return ConfigPropertiesResult.NotReproducible(lastFailure);

                if (!string.Equals(value, lastValue, StringComparison.Ordinal))
                    return ConfigPropertiesResult.NotReproducible(
                        $"The runtimeconfig files set the property '{text}' {count} times, to different values. hostfxr 11 keeps the first (the runtimeconfig.dev.json's, if it sets it), which is '{value}', and hostfxr 7 to 10 keep the last (the runtimeconfig.json's, if it sets it), which is '{lastValue}', so the value depends on which hostfxr is installed.");
            }

            properties[text] = value!;
        }

        return ConfigPropertiesResult.Properties(new ReadOnlyDictionary<string, string>(properties));
    }

    /// <summary>
    ///     hostpolicy's <c>hostpolicy_context_t::initialize</c>, which puts its own properties in the property bag,
    ///     adds the runtimeconfig's after them, and then adds more of its own, refusing to launch the application where
    ///     <c>coreclr_property_bag_t::add</c> finds a name already there: the refusal, or the reason the outcome is not
    ///     reproduced, for the properties <paramref name="names" />, which occur as <paramref name="occurrences" />
    ///     says; or null where hostpolicy takes them.
    /// </summary>
    /// <remarks>
    ///     hostpolicy comes with the runtime the application runs on, which <see cref="Parse(byte[], DevRuntimeConfig, string)" /> does
    ///     not know, so this reproduces hostpolicy 7 to 11, and answers only where they agree. The refusal comes before
    ///     the runtime sees any property, so it stands whatever the runtime would have made of the others.
    /// </remarks>
    private static ConfigPropertiesResult? HostsOwn(IReadOnlyList<HostString> names,
        IReadOnlyDictionary<HostString, (HostJsonValue First, HostJsonValue Last, int Count)> occurrences)
    {
        var claimed = names.Where(name => HostOwnedNames.Any(name.Is)).Select(name => name.Text!).ToList();

        // hostpolicy reads the switch from the property bag, by a name it compares with strcasecmp. The last spelling
        // it visits decides, in the order of a hash table, so the switch is known to be on only where every spelling,
        // under every generation of hostfxr (which keep different ones of a repeated name), asks for it.
        var setsAppPaths = names.Any(name => name.Is(AppPathsName));
        var switches = names.Where(name => name.IsIgnoringAsciiCase(SetAppPathsName))
            .SelectMany(name => new[] { occurrences[name].First, occurrences[name].Last })
            .Select(AsksForAppPaths)
            .Distinct()
            .ToList();
        if (setsAppPaths && switches is [true]) claimed.Add(AppPathsName);

        if (claimed.Count > 0)
            return ConfigPropertiesResult.HostWouldReject(
                $"The runtimeconfig files set {string.Join(", ", claimed.Select(name => $"'{name}'"))}, which the host sets itself{(claimed.Contains(AppPathsName) ? $" ('{AppPathsName}' because '{SetAppPathsName}' is true)" : "")}. hostpolicy refuses to launch the application, with LibHostDuplicateProperty: \"It is invalid to specify values for properties populated by the hosting layer in the application's .runtimeconfig.json\".");

        if (names.Any(name => name.Is(HostRuntimeContractName)))
            return ConfigPropertiesResult.NotReproducible(
                $"The runtimeconfig files set the property '{HostRuntimeContractName}'. hostpolicy 8 on set it themselves, and refuse to launch the application; hostpolicy 7 hands it to the runtime. Which runs is decided by the runtime the application runs on.");

        if (names.FirstOrDefault(name => SingleFileHostNames.Any(name.Is)) is { } singleFile)
            return ConfigPropertiesResult.NotReproducible(
                $"The runtimeconfig files set the property '{singleFile}'. For a single-file application, hostpolicy 7 and 8 set it themselves (the static single-file host, at least), and refuse to launch the application; hostpolicy 9 on hand it to the runtime. Which runs is decided by how the application is deployed and the runtime it runs on.");

        if (setsAppPaths && switches.Contains(true))
            return ConfigPropertiesResult.NotReproducible(
                $"The runtimeconfig files set the property '{AppPathsName}', and spells '{SetAppPathsName}' so that whether it is true depends on the generation of hostfxr or on the order of hostpolicy's hash table. Where it is true, the host sets '{AppPathsName}' itself and refuses to launch the application.");

        return null;
    }

    /// <summary>
    ///     Whether hostpolicy reads <paramref name="value" />, the value of a spelling of the SetAppPaths switch, as
    ///     true: whether the string it is in the property bag is <c>true</c> to <c>strcasecmp</c>.
    /// </summary>
    private static bool AsksForAppPaths(HostJsonValue value)
    {
        // Anything other than a string or a boolean is written out as JSON which is not `true` in any casing.
        return value is HostJsonValue.Boolean { Value: true } ||
               value is HostJsonValue.String { Value: var s } && s.TruncatedAtNul().IsIgnoringAsciiCase("true");
    }

    /// <summary>
    ///     The names hostpolicy 7 to 11 put in the property bag before the runtimeconfig's properties, compared
    ///     exactly.
    /// </summary>
    private static readonly string[] HostOwnedNames =
    [
        "TRUSTED_PLATFORM_ASSEMBLIES", "NATIVE_DLL_SEARCH_DIRECTORIES", "PLATFORM_RESOURCE_ROOTS",
        "APP_CONTEXT_BASE_DIRECTORY", "APP_CONTEXT_DEPS_FILES", "FX_DEPS_FILE", "PROBING_DIRECTORIES",
        "RUNTIME_IDENTIFIER"
    ];

    /// <summary>
    ///     The names hostpolicy 7 and 8 add after the runtimeconfig's properties for a single-file application:
    ///     <c>BUNDLE_PROBE</c> for any, and the others from the static single-file host. hostpolicy 9 on add none of
    ///     them.
    /// </summary>
    private static readonly string[] SingleFileHostNames = ["BUNDLE_PROBE", "PINVOKE_OVERRIDE", "HOSTPOLICY_EMBEDDED"];

    /// <summary>The property hostpolicy 8 on add after the runtimeconfig's, and which hostpolicy 7 does not add.</summary>
    private const string HostRuntimeContractName = "HOST_RUNTIME_CONTRACT";

    /// <summary>The switch which makes hostpolicy add <see cref="AppPathsName" /> after the runtimeconfig's properties.</summary>
    private const string SetAppPathsName = "Microsoft.NETCore.DotNetHostPolicy.SetAppPaths";

    /// <summary>The property the runtime's binder reads as the application's paths.</summary>
    private const string AppPathsName = "APP_PATHS";

    /// <summary>The property hostpolicy merges with <c>DOTNET_STARTUP_HOOKS</c>.</summary>
    private const string StartupHooksName = "STARTUP_HOOKS";

    private const string NotUtf8 =
        "On Windows the host refuses such a file; elsewhere it hands the bytes to the runtime, which decodes them in a way this library does not model.";

    /// <summary>
    ///     The string the host puts in the property bag for <paramref name="value" />, the value of the property
    ///     <paramref name="name" />, or why it is not reproduced.
    /// </summary>
    private static (string? Value, string? Failure) BagValue(HostJsonValue value, string name)
    {
        byte[] bytes;
        if (value is HostJsonValue.String { Value: var s })
        {
            // The host copies the string out as a C string, which ends at a NUL, before the runtime decodes it.
            bytes = s.TruncatedAtNul().Bytes.ToArray();
        }
        else
        {
            var (written, real) = WriteHostValue(value);
            if (written is null)
                return (null,
                    $"The configProperties value of '{name}' holds the number {real}, which the host holds as a double. It writes a double out with rapidjson's dtoa, which this library does not model: for example, it writes 1.50 as \"1.5\" and 1e3 as \"1000.0\".");
            bytes = written;
        }

        if (!Utf8.IsValid(bytes))
            return (null, $"The configProperties value of '{name}' is not UTF-8. {NotUtf8}");

        return (Encoding.UTF8.GetString(bytes), null);
    }

    /// <summary>
    ///     <paramref name="value" /> written out as the host's rapidjson <c>Writer</c> writes it, as UTF-8; or, if it
    ///     holds a double, null and that double's token.
    /// </summary>
    /// <remarks>
    ///     The host writes as the runtime takes strings on its platform: UTF-8 on Unix, and UTF-16 on Windows, where
    ///     the escaping is the same, code unit for code unit, because nothing it escapes is above U+007F. This walks
    ///     the value without recursion, so any depth the reader accepts can be written.
    /// </remarks>
    private static (byte[]? Written, string? Real) WriteHostValue(HostJsonValue value)
    {
        var output = new MemoryStream();
        var open = new Stack<(HostJsonValue Container, int Next)>();
        HostJsonValue? pending = value;

        while (true)
        {
            switch (pending)
            {
                case null:
                    break;
                case HostJsonValue.Array:
                    output.WriteByte((byte)'[');
                    open.Push((pending, 0));
                    break;
                case HostJsonValue.Object:
                    output.WriteByte((byte)'{');
                    open.Push((pending, 0));
                    break;
                case HostJsonValue.Real real:
                    return (null, real.Token);
                case HostJsonValue.String { Value: var s }:
                    WriteHostString(s, output);
                    break;
                case HostJsonValue.Integer { Value: var i }:
                    output.Write(Encoding.ASCII.GetBytes(i.ToString(CultureInfo.InvariantCulture)));
                    break;
                case HostJsonValue.Boolean { Value: var b }:
                    output.Write(Encoding.ASCII.GetBytes(b ? "true" : "false"));
                    break;
                case HostJsonValue.Null:
                    output.Write("null"u8);
                    break;
                default:
                    throw new InvalidOperationException($"unrecognised JSON value {pending}");
            }

            pending = null;
            if (open.Count == 0) return (output.ToArray(), null);

            var (container, next) = open.Pop();
            switch (container)
            {
                case HostJsonValue.Array array when next == array.Items.Count:
                    output.WriteByte((byte)']');
                    break;
                case HostJsonValue.Array array:
                    if (next > 0) output.WriteByte((byte)',');
                    open.Push((container, next + 1));
                    pending = array.Items[next];
                    break;
                case HostJsonValue.Object obj when next == obj.Members.Count:
                    output.WriteByte((byte)'}');
                    break;
                case HostJsonValue.Object obj:
                    if (next > 0) output.WriteByte((byte)',');
                    open.Push((container, next + 1));
                    WriteHostString(obj.Members[next].Key, output);
                    output.WriteByte((byte)':');
                    pending = obj.Members[next].Value;
                    break;
                default:
                    throw new InvalidOperationException($"unrecognised JSON container {container}");
            }
        }
    }

    /// <summary>
    ///     <paramref name="value" /> as a quoted JSON string, escaped as rapidjson's <c>Writer</c> escapes it: <c>"</c>,
    ///     <c>\</c> and the C0 controls, by their short escapes where JSON has one and otherwise as <c>\u00XX</c> with
    ///     uppercase hex digits, and every other byte as itself. <c>Test/host-escape-sweep.json</c> holds the real
    ///     host's escaping of 291 code points.
    /// </summary>
    private static void WriteHostString(HostString value, MemoryStream output)
    {
        output.WriteByte((byte)'"');
        foreach (var b in value.Bytes)
            switch (b)
            {
                case (byte)'"':
                    output.Write("\\\""u8);
                    break;
                case (byte)'\\':
                    output.Write("\\\\"u8);
                    break;
                case (byte)'\b':
                    output.Write("\\b"u8);
                    break;
                case (byte)'\f':
                    output.Write("\\f"u8);
                    break;
                case (byte)'\n':
                    output.Write("\\n"u8);
                    break;
                case (byte)'\r':
                    output.Write("\\r"u8);
                    break;
                case (byte)'\t':
                    output.Write("\\t"u8);
                    break;
                case < 0x20:
                    output.Write(Encoding.ASCII.GetBytes("\\u" + b.ToString("X4", CultureInfo.InvariantCulture)));
                    break;
                default:
                    output.WriteByte(b);
                    break;
            }

        output.WriteByte((byte)'"');
    }
}
