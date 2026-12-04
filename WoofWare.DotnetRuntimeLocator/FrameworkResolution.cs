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
    ///         Runtimeconfig files are read as hostfxr reads them, not as <see cref="DeserializeRuntimeConfig" />
    ///         does: property names are case-sensitive, the first of two equal names counts, and comments are allowed.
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
    ///         which sets a roll-forward setting or names frameworks (or, on Windows, sets a tfm); multi-level lookup,
    ///         which hostfxr may do on Windows for an application targeting a .NET before 7; two installed versions of
    ///         the chosen framework which differ only in build metadata; a version (requested, or installed for a
    ///         framework whose versions hostfxr ranks) with a numeric prerelease identifier wider than 32 bits; a link
    ///         whose target ends in `/` but is not a directory; a path (to the DLL, the `dotnet` binary or a
    ///         runtimeconfig) through more symbolic links than the lowest platform's realpath follows; and a few
    ///         malformed values on which hostfxr's behaviour is undefined, such as a framework name which is not a
    ///         string.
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
        // Validates the extension of the path the caller gave.
        RuntimeConfigPathForDll(dllPath);

        // hostfxr takes the application's realpath, and finds the runtimeconfig beside that, named after it less its
        // last extension (get_runtime_config_paths_from_app), whatever that extension is. The realpath comes first:
        // .NET's own file APIs collapse `..` without regard to links.
        var app = OperatingSystem.IsWindows() ? Path.GetFullPath(dllPath) : RealPath(dllPath);
        if (app is null || !File.Exists(app))
            throw new FileNotFoundException($"ResolveFrameworksForDll requires the DLL to exist: {dllPath}", dllPath);

        var appDirectory = Path.GetDirectoryName(app) ??
                           throw new ArgumentException($"dll path {dllPath} had no parent");
        var configFilePath = Path.Combine(appDirectory, $"{FileNameWithoutExtension(app)}.runtimeconfig.json");

        // hostfxr's pal::getenv reports an empty variable as unset.
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOTNET_ROLL_FORWARD_ON_NO_CANDIDATE_FX")))
            throw new NotSupportedException(
                "DOTNET_ROLL_FORWARD_ON_NO_CANDIDATE_FX is set. hostfxr takes the default roll-forward policy from it, and this library does not model that.");

        // The installation is listed by this process's hostfxr, which may not be the one the given `dotnet` loads, and
        // older ones ignore this variable.
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOTNET_DISABLE_RUNTIME_VERSIONS")))
            throw new NotSupportedException(
                "DOTNET_DISABLE_RUNTIME_VERSIONS is set. Whether hostfxr honours it depends on the hostfxr which `dotnet` loads, and this library lists the installation with its own process's hostfxr.");

        var appConfig = ReadConfigForResolution(configFilePath) switch
        {
            ConfigForResolution.Present present => present.Config,
            ConfigForResolution.Absent => throw new FileNotFoundException(
                $"ResolveFrameworksForDll requires the DLL's runtimeconfig.json, which does not exist: {configFilePath}",
                configFilePath),
            ConfigForResolution.Invalid invalid => throw new InvalidDataException(invalid.Reason),
            ConfigForResolution.Unsupported unsupported => throw new NotSupportedException(unsupported.Reason),
            var other => throw new InvalidOperationException($"unrecognised config outcome {other}")
        };

        // fx_muxer.cpp resolves frameworks only for a framework-dependent application: one whose runtimeconfig has a
        // `framework` or `frameworks` property, even an empty one.
        if (!appConfig.IsFrameworkDependent) return [];

        if (OperatingSystem.IsWindows() && MultilevelLookupMayApply(appConfig.Tfm))
            throw new NotSupportedException(
                $"The runtimeconfig at {configFilePath} targets '{appConfig.Tfm}', for which hostfxr on Windows may also search the global .NET installations (multi-level lookup), and this library does not model that. Setting DOTNET_MULTILEVEL_LOOKUP=0 turns it off.");

        // The muxer at this path finds its root from its own realpath, and .NET's FileInfo would collapse a `..`
        // without regard to links, inventorying some other directory. A path found rather than given is no different.
        var dotnetPath = dotnet ?? DotnetEnvironmentInfo.DefaultDotnetExePath();
        DotnetEnvironmentInfo env;
        if (dotnetPath == null)
        {
            // No `dotnet` found: as DotnetEnvironmentInfo.Get does, let hostfxr decide.
            env = DotnetEnvironmentInfo.GetSpecific(null);
        }
        else
        {
            var muxer = OperatingSystem.IsWindows() ? dotnetPath : RealPath(dotnetPath);
            if (muxer is null || !File.Exists(muxer))
                throw new FileNotFoundException($"The dotnet executable does not exist: {dotnetPath}", dotnetPath);
            env = DotnetEnvironmentInfo.GetSpecific(new FileInfo(muxer));
        }

        return new FrameworkWalk(env, configFilePath).Resolve(appConfig.References);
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

                // A target ending in `/` names a directory. glibc's realpath fails (ENOTDIR) when it is not one, and
                // macOS's resolves it anyway, so there is no one answer to give.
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
    ///     framework <paramref name="tfm" />: <c>runtime_config_t::get_is_multilevel_lookup_disabled</c> turns it off
    ///     from .NET 7, and an unset or 1-valued DOTNET_MULTILEVEL_LOOKUP leaves it on.
    /// </summary>
    private static bool MultilevelLookupMayApply(string? tfm)
    {
        var env = Environment.GetEnvironmentVariable("DOTNET_MULTILEVEL_LOOKUP");
        if (!string.IsNullOrEmpty(env) && !AtoiIsOne(env)) return false;

        // get_compat_major_version_from_tfm, where an unknown version disables multi-level lookup.
        if (string.IsNullOrEmpty(tfm)) return false;
        var start = tfm.StartsWith("netcoreapp", StringComparison.Ordinal) ? "netcoreapp".Length : "net".Length;
        if (start >= tfm.Length) return false;
        var end = start;
        while (end < tfm.Length && tfm[end] is >= '0' and <= '9') end++;
        // hostfxr also reads a major version running to the end of the string as unknown.
        if (end == start || end == tfm.Length) return false;
        // A longer run would overflow hostfxr's std::stoul and end the process; it is not a version below 7.
        if (end - start > 9) return false;
        return int.Parse(tfm.AsSpan(start, end - start)) < 7;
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
    private static ConfigForResolution ReadConfigForResolution(string path)
    {
        var devPath = path.Substring(0, path.Length - ".json".Length) + ".dev.json";

        // hostfxr reads the dev file first, and ignores it if it cannot parse it.
        if (TryReadHostJson(devPath, out var devDocument, out _) && devDocument is not null)
            using (devDocument)
            {
                if (FirstMember(devDocument.RootElement, "runtimeOptions") is { ValueKind: JsonValueKind.Object } devOptions)
                    // On Windows the tfm decides whether hostfxr may do multi-level lookup.
                    foreach (var name in OperatingSystem.IsWindows() ? DevResolutionProperties.Append("tfm") : DevResolutionProperties)
                        if (FirstMember(devOptions, name) is not null)
                            return new ConfigForResolution.Unsupported(
                                $"The runtimeconfig.dev.json at {devPath} sets `{name}`, which affects framework resolution, and this library does not model a runtimeconfig.dev.json.");
            }

        if (!TryReadHostJson(path, out var document, out var failure))
            return new ConfigForResolution.Invalid(failure!);

        // hostfxr's runtime_config_t::ensure_parsed: "Not existing is not an error."
        if (document is null) return new ConfigForResolution.Absent();

        using (document)
        {
            return ParseConfig(document.RootElement, path);
        }
    }

    /// <summary>
    ///     Read the file at <paramref name="path" /> as hostfxr's <c>json_parser_t::parse_file</c> reads it: UTF-8,
    ///     after an optional byte-order mark; comments allowed; anything after the first value ignored; and the value
    ///     an object.
    /// </summary>
    /// <param name="path">The file to read.</param>
    /// <param name="document">The parsed file, or null when there is no such file. The caller disposes it.</param>
    /// <param name="failure">Why hostfxr could not read the file, when this returns false.</param>
    /// <returns>False when the file exists and hostfxr could not read it.</returns>
    private static bool TryReadHostJson(string path, out JsonDocument? document, out string? failure)
    {
        document = null;
        failure = null;

        // hostfxr asks realpath whether the file exists, and reads a failure (a link to nothing, a component which is
        // not a directory) as the file not existing. realpath follows a link's `..` from the link's target; .NET's
        // ResolveLinkTarget collapses it lexically, so the path is resolved here as realpath resolves it. A path
        // through too many links, where realpath's ELOOP differs by platform, is refused by RealPath. Windows has no
        // such links to follow.
        var real = OperatingSystem.IsWindows() ? Path.GetFullPath(path) : RealPath(path);

        if (real is null) return true;

        // A directory satisfies realpath; then hostfxr fails to read it.
        if (Directory.Exists(real))
        {
            failure = $"hostfxr cannot read {path}, which is a directory.";
            return false;
        }

        if (!File.Exists(real)) return true;

        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(real);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            failure = $"hostfxr cannot read {path}: {e.Message}";
            return false;
        }

        var start = bytes is [0xEF, 0xBB, 0xBF, ..] ? 3 : 0;
        var reader = new Utf8JsonReader(bytes.AsSpan(start),
            // rapidjson sets no depth limit.
            new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, MaxDepth = int.MaxValue });

        JsonDocument parsed;
        try
        {
            // ParseValue reads one value and leaves the rest, as rapidjson's kParseStopWhenDoneFlag does.
            parsed = JsonDocument.ParseValue(ref reader);
        }
        catch (JsonException e)
        {
            // The reader stopped somewhere unknown, so look at the whole file for what the two readers treat
            // differently; if it holds none of it, hostfxr fails too.
            var divergence = ReaderDivergence(bytes, start, bytes.Length, path);
            if (divergence is not null) throw new NotSupportedException(divergence);

            failure = $"hostfxr cannot parse {path} as JSON: {e.Message}";
            return false;
        }

        // Only the bytes the value took count: hostfxr ignores whatever follows it.
        var consumedEnd = start + (int)reader.BytesConsumed;

        // rapidjson's input ends at a raw NUL. The value's closing brace is its last consumed byte, so a NUL among
        // those bytes cuts the value short, wherever it is (System.Text.Json skips one in a comment), and hostfxr
        // cannot parse the file.
        if (Array.IndexOf(bytes, (byte)0, start, consumedEnd - start) >= 0)
        {
            parsed.Dispose();
            failure = $"hostfxr cannot parse {path} as JSON: it holds a NUL byte, at which rapidjson's input ends.";
            return false;
        }

        var consumedDivergence = ReaderDivergence(bytes, start, consumedEnd, path);
        if (consumedDivergence is not null)
        {
            parsed.Dispose();
            throw new NotSupportedException(consumedDivergence);
        }

        if (parsed.RootElement.ValueKind != JsonValueKind.Object)
        {
            parsed.Dispose();
            failure = $"hostfxr cannot read {path}: it is not a JSON object.";
            return false;
        }

        if (FirstRapidJsonError(parsed.RootElement) is { } error)
        {
            parsed.Dispose();
            failure = $"hostfxr cannot parse {path} as JSON: {error}";
            return false;
        }

        document = parsed;
        return true;
    }

    /// <summary>
    ///     Why rapidjson and System.Text.Json may read <paramref name="bytes" /> between <paramref name="start" /> and
    ///     <paramref name="end" /> differently, or null if they read it alike.
    /// </summary>
    /// <remarks>
    ///     rapidjson on Unix does not check that the bytes are UTF-8, and on Windows converts them to UTF-16, where
    ///     System.Text.Json refuses to decode a string which is not UTF-8. A first token which is not UTF-8 (a UTF-16
    ///     file, say) both reject at once, so nothing after it is a divergence. rapidjson ends a <c>//</c> comment only at a line
    ///     feed, where System.Text.Json also ends it at a lone carriage return, and fails on U+2028 and U+2029 in it. A
    ///     lone carriage return can only be whitespace or in a comment, so every one counts; U+2028 and U+2029 count
    ///     wherever they are, which is wider than needed.
    /// </remarks>
    private static string? ReaderDivergence(byte[] bytes, int start, int end, string path)
    {
        var invalidUtf8 = FirstInvalidUtf8(bytes, start, end);
        if (invalidUtf8 >= 0)
        {
            var firstToken = start;
            while (firstToken < end && bytes[firstToken] is (byte)' ' or (byte)'\t' or (byte)'\n' or (byte)'\r')
                firstToken++;

            // Both readers fail on the first token, so nothing after it matters.
            if (invalidUtf8 == firstToken) return null;

            return
                $"The file {path} is not UTF-8. hostfxr's handling of that depends on the platform, and this library does not model it.";
        }

        for (var i = start; i < end; i++)
        {
            if (bytes[i] == (byte)'\r' && (i + 1 == end || bytes[i + 1] != (byte)'\n'))
                return
                    $"The file {path} holds a carriage return not followed by a line feed, which rapidjson and System.Text.Json read differently inside a comment.";

            if (bytes[i] == 0xE2 && i + 2 < end && bytes[i + 1] == 0x80 && bytes[i + 2] is 0xA8 or 0xA9)
                return
                    $"The file {path} holds U+2028 or U+2029, which rapidjson and System.Text.Json read differently inside a comment.";
        }

        return null;
    }

    /// <summary>
    ///     The index of the first byte of <paramref name="bytes" /> from <paramref name="start" /> up to
    ///     <paramref name="end" /> which is not part of well-formed UTF-8, or -1.
    /// </summary>
    private static int FirstInvalidUtf8(byte[] bytes, int start, int end)
    {
        var span = bytes.AsSpan(start, end - start);
        while (!span.IsEmpty)
        {
            var status = System.Text.Rune.DecodeFromUtf8(span, out _, out var consumed);
            if (status != System.Buffers.OperationStatus.Done) return end - span.Length;
            span = span.Slice(consumed);
        }

        return -1;
    }

    /// <summary>
    ///     Why rapidjson would reject <paramref name="element" />, which System.Text.Json accepted, or null: a number
    ///     too big for a double, or a string (or property name) holding an unpaired surrogate escape.
    /// </summary>
    /// <exception cref="NotSupportedException">
    ///     A number has an exponent large enough that rapidjson's own exponent limits, which are not modelled, may
    ///     decide.
    /// </exception>
    private static string? FirstRapidJsonError(JsonElement element)
    {
        // An explicit stack, so that a deeply nested file cannot exhaust ours.
        var pending = new Stack<JsonElement>();
        pending.Push(element);
        while (pending.Count > 0)
        {
            var next = pending.Pop();
            switch (next.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var property in next.EnumerateObject())
                    {
                        if (HasUnpairedSurrogate(property)) return "a property name holds an unpaired surrogate escape.";
                        pending.Push(property.Value);
                    }

                    break;
                case JsonValueKind.String:
                    if (HasUnpairedSurrogate(next)) return "a string holds an unpaired surrogate escape.";
                    break;
                case JsonValueKind.Array:
                    foreach (var item in next.EnumerateArray()) pending.Push(item);
                    break;
                case JsonValueKind.Number:
                    var raw = next.GetRawText();
                    var exponent = raw.IndexOfAny(['e', 'E']);
                    var exponentDigits = exponent < 0 ? "" : raw.Substring(exponent + 1).TrimStart('+', '-').TrimStart('0');
                    if (exponentDigits.Length > 3 || (exponentDigits.Length == 3 && int.Parse(exponentDigits) >= 300))
                        throw new NotSupportedException(
                            $"The number {raw} has an exponent large enough that rapidjson's exponent limits, which this library does not model, decide whether hostfxr accepts it.");
                    // rapidjson rejects a significand too big for a double before it applies any exponent.
                    var significandEnd = raw.IndexOfAny(['.', 'e', 'E']);
                    var significand = significandEnd < 0 ? raw : raw.Substring(0, significandEnd);
                    if (!double.TryParse(raw, System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out var value)
                        || double.IsInfinity(value)
                        || double.IsInfinity(double.Parse(significand, System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture)))
                        return $"the number {raw} is too big for a double.";
                    break;
            }
        }

        return null;
    }

    /// <summary>
    ///     Whether the string <paramref name="element" /> holds a surrogate escape without its pair.
    /// </summary>
    private static bool HasUnpairedSurrogate(JsonElement element)
    {
        try
        {
            return HasUnpairedSurrogate(element.GetString()!);
        }
        catch (InvalidOperationException)
        {
            // System.Text.Json refuses to decode an unpaired surrogate escape at all.
            return true;
        }
    }

    /// <summary>
    ///     Whether the name of <paramref name="property" /> holds a surrogate escape without its pair.
    /// </summary>
    private static bool HasUnpairedSurrogate(JsonProperty property)
    {
        try
        {
            return HasUnpairedSurrogate(property.Name);
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    private static bool HasUnpairedSurrogate(string s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
            {
                i++;
                continue;
            }

            if (char.IsSurrogate(s[i])) return true;
        }

        return false;
    }

    /// <summary>
    ///     The value of the first property of <paramref name="obj" /> named exactly <paramref name="name" />, as
    ///     rapidjson's <c>FindMember</c> finds it, or null if there is none.
    /// </summary>
    private static JsonElement? FirstMember(JsonElement obj, string name)
    {
        foreach (var property in obj.EnumerateObject())
            if (string.Equals(property.Name, name, StringComparison.Ordinal))
                return property.Value;

        return null;
    }

    /// <summary>
    ///     hostfxr's <c>runtime_config_t::parse_opts</c> over the runtimeconfig <paramref name="root" />, as far as it
    ///     concerns framework resolution.
    /// </summary>
    private static ConfigForResolution ParseConfig(JsonElement root, string path)
    {
        if (FirstMember(root, "runtimeOptions") is not { } options)
            return new ConfigForResolution.Invalid($"The runtimeconfig at {path} has no `runtimeOptions`.");

        if (options.ValueKind == JsonValueKind.Null)
            return new ConfigForResolution.Present(new HostRuntimeConfig(false, [], null));

        if (options.ValueKind != JsonValueKind.Object)
            return new ConfigForResolution.Invalid(
                $"The runtimeconfig at {path} has a `runtimeOptions` which is not an object.");

        // Below, a value of a type which hostfxr's rapidjson accessors do not expect is undefined behaviour there, so
        // it is refused rather than given a meaning.
        ConfigForResolution Undefined(string what)
        {
            return new ConfigForResolution.Unsupported(
                $"The runtimeconfig at {path} has {what}, on which hostfxr's behaviour is undefined.");
        }

        if (FirstMember(options, "configProperties") is { } properties
            && properties.ValueKind != JsonValueKind.Object)
            return Undefined("a `configProperties` which is not an object");

        if (FirstMember(options, "additionalProbingPaths") is { } probePaths)
        {
            if (probePaths.ValueKind == JsonValueKind.Array)
            {
                if (probePaths.EnumerateArray().Any(p => p.ValueKind != JsonValueKind.String))
                    return Undefined("an `additionalProbingPaths` entry which is not a string");
            }
            else if (probePaths.ValueKind != JsonValueKind.String)
            {
                return new ConfigForResolution.Invalid(
                    $"The runtimeconfig at {path} has an `additionalProbingPaths` which is neither a string nor an array.");
            }
        }

        var policy = RollForward.Minor;
        if (FirstMember(options, "rollForward") is { } rollForward)
        {
            if (rollForward.ValueKind != JsonValueKind.String)
                return Undefined("a `rollForward` which is not a string");

            // hostfxr reads strings up to a NUL.
            if (rollForward.GetString()!.Contains('\0')) return Undefined("a `rollForward` holding NUL");
            var parsed = ParseRollForwardName(rollForward.GetString()!);
            if (parsed is null)
                return new ConfigForResolution.Invalid(
                    $"The runtimeconfig at {path} has the `rollForward` '{rollForward.GetString()}', which is not a policy name.");

            policy = parsed.Value;
        }

        foreach (var unmodelled in new[] { "applyPatches", "rollForwardOnNoCandidateFx" })
            if (FirstMember(options, unmodelled) is not null)
                return new ConfigForResolution.Unsupported(
                    $"The runtimeconfig at {path} sets `{unmodelled}`, which hostfxr honours and this library does not model.");

        string? tfm = null;
        if (FirstMember(options, "tfm") is { } tfmValue)
        {
            if (tfmValue.ValueKind != JsonValueKind.String) return Undefined("a `tfm` which is not a string");
            if (tfmValue.GetString()!.Contains('\0')) return Undefined("a `tfm` holding NUL");
            tfm = tfmValue.GetString();
        }

        var frameworkDependent = false;
        var references = new List<FrameworkReference>();

        if (FirstMember(options, "framework") is { } single)
        {
            frameworkDependent = true;
            var (reference, failure) = ParseReference(single, policy, path, Undefined);
            if (failure is not null) return failure;
            references.Add(reference!);
        }

        if (FirstMember(options, "frameworks") is { } array)
        {
            frameworkDependent = true;
            if (array.ValueKind != JsonValueKind.Array) return Undefined("a `frameworks` which is not an array");

            foreach (var element in array.EnumerateArray())
            {
                var (reference, failure) = ParseReference(element, policy, path, Undefined);
                if (failure is not null) return failure;
                if (references.Any(r => string.Equals(r.Name, reference!.Name, StringComparison.Ordinal)))
                    return new ConfigForResolution.Invalid(
                        $"The runtimeconfig at {path} names framework '{reference!.Name}' more than once.");
                references.Add(reference!);
            }
        }

        if (FirstMember(options, "includedFrameworks") is { } included)
        {
            if (frameworkDependent)
                return new ConfigForResolution.Invalid(
                    $"The runtimeconfig at {path} has both `framework`/`frameworks` and `includedFrameworks`.");

            if (included.ValueKind != JsonValueKind.Array)
                return Undefined("an `includedFrameworks` which is not an array");

            var names = new List<string>();
            foreach (var element in included.EnumerateArray())
            {
                var (name, failure) = ParseNameAndVersion(element, path, Undefined);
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
    ///     The name of the framework reference <paramref name="element" />, checking that it has a string name and a
    ///     string version, as hostfxr's <c>parse_framework</c> does first.
    /// </summary>
    private static (string? Name, ConfigForResolution? Failure) ParseNameAndVersion(JsonElement element, string path,
        Func<string, ConfigForResolution> undefined)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return (null, undefined("a framework reference which is not an object"));

        if (FirstMember(element, "name") is not { } name)
            return (null,
                new ConfigForResolution.Invalid($"The runtimeconfig at {path} has a framework reference with no `name`."));
        if (name.ValueKind != JsonValueKind.String) return (null, undefined("a framework name which is not a string"));
        if (name.GetString()!.Contains('\0')) return (null, undefined("a framework name holding NUL"));
        // hostfxr puts the name into a path, so a name which is itself a path finds whatever directory it leads to.
        if (name.GetString()!.IndexOfAny(['/', '\\']) >= 0 || name.GetString() is "." or "..")
            return (null, new ConfigForResolution.Unsupported(
                $"The runtimeconfig at {path} names the framework '{name.GetString()}', which hostfxr reads as a path, and this library does not model that."));

        if (FirstMember(element, "version") is not { } version)
            return (null, new ConfigForResolution.Invalid(
                $"The runtimeconfig at {path} has no `version` for framework '{name.GetString()}'."));
        if (version.ValueKind != JsonValueKind.String)
            return (null, undefined("a framework version which is not a string"));
        if (version.GetString()!.Contains('\0')) return (null, undefined("a framework version holding NUL"));

        return (name.GetString(), null);
    }

    /// <summary>
    ///     The reference which hostfxr's <c>parse_framework</c> makes from <paramref name="element" />, in a
    ///     runtimeconfig whose own policy (or the default) is <paramref name="policy" />.
    /// </summary>
    private static (FrameworkReference? Reference, ConfigForResolution? Failure) ParseReference(JsonElement element,
        RollForward policy, string path, Func<string, ConfigForResolution> undefined)
    {
        var (name, failure) = ParseNameAndVersion(element, path, undefined);
        if (failure is not null) return (null, failure);

        var version = FirstMember(element, "version")!.Value.GetString()!;

        // hostfxr ignores a failure to parse the version, and goes on with an empty one.
        var parsedVersion = FxVersion.ParseOrNull(version);
        if (parsedVersion is null)
            return (null, undefined($"the framework version '{version}', which does not parse"));

        if (HasWidePrereleaseIdentifier(parsedVersion))
            return (null, new ConfigForResolution.Unsupported(WidePrereleaseRefusal(version)));

        foreach (var unmodelled in new[] { "rollForward", "applyPatches", "rollForwardOnNoCandidateFx" })
            if (FirstMember(element, unmodelled) is not null)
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

        return (FrameworkReference.Of(name!, new RequestedFramework(version, parsedVersion), effectivePolicy,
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
                    $"{installed.Name}.runtimeconfig.json"));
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
    /// <param name="Tfm">Its <c>tfm</c>, if it has one.</param>
    private sealed record HostRuntimeConfig(
        bool IsFrameworkDependent,
        IReadOnlyList<FrameworkReference> References,
        string? Tfm);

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
