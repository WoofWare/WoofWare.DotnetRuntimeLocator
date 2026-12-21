namespace WoofWare.DotnetRuntimeLocator.Test

open System
open System.Diagnostics
open System.IO
open System.Reflection
open System.Runtime.InteropServices
open System.Text.Json.Nodes
open System.Text.RegularExpressions
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.DotnetRuntimeLocator

/// `DotnetRuntime.ResolveFrameworksForDll` against the real hostfxr. Each case lays out an application, and
/// usually a whole `dotnet` root, on disk; runs the real muxer on it with `COREHOST_TRACE=1`; and reads from the
/// trace the frameworks hostfxr resolved: its "Summary of all frameworks" lists them in hostfxr's order, each with
/// its name, the version found and its folder.
///
/// A synthetic root holds copies of the real `dotnet` muxer and of `host/fxr`, and framework directories which
/// hold only a `<name>.deps.json` (which is all hostfxr asks of a framework directory) and, optionally, a
/// `<name>.runtimeconfig.json`. hostfxr resolves the frameworks and then fails to find `libhostpolicy` in them,
/// but it writes its summary before that.
///
/// These run only off Windows. The comparison of directories needs both sides spelled alike, which here means
/// resolving symbolic links, and on Windows the host's spelling of a path can also differ by 8.3 short names.
[<TestFixture>]
[<NonParallelizable>]
[<Platform(Exclude = "Win")>]
module TestResolveFrameworks =

    let private netCore = "Microsoft.NETCore.App"
    let private aspNetCore = "Microsoft.AspNetCore.App"

    /// `path` with every symbolic link among its components resolved, so that two spellings of one directory
    /// compare equal.
    let rec private canonical (path : string) : string =
        let full = Path.GetFullPath path
        let parent = Path.GetDirectoryName full

        if isNull parent then
            full
        else

        let here = Path.Combine (canonical parent, Path.GetFileName full)
        let info = FileInfo here

        match info.LinkTarget with
        | null -> here
        | _ ->
            match info.ResolveLinkTarget true with
            | null -> here
            | target -> canonical target.FullName

    /// The root of the `dotnet` installation running these tests: the runtime directory is
    /// `<root>/shared/Microsoft.NETCore.App/<version>`.
    let private realRoot : string =
        let runtimeDir = DirectoryInfo (RuntimeEnvironment.GetRuntimeDirectory ())
        canonical runtimeDir.Parent.Parent.Parent.FullName

    let private realMuxer : string =
        let muxer = Path.Combine (realRoot, "dotnet")

        if not (File.Exists muxer) then
            failwith $"expected the dotnet muxer at %s{muxer}"

        muxer

    /// One framework hostfxr resolved: its name, the version it found, and its directory.
    type private Found = string * string * string

    type private HostOutcome =
        /// hostfxr resolved these frameworks, highest level first.
        | Resolved of Found list
        /// hostfxr failed before it resolved the frameworks, exiting with this code.
        | Failed of exitCode : int

    let private summaryLine =
        Regex (
            @"^\s*framework:'(?<name>[^']*)', lowest requested version='[^']*', found version='(?<found>[^']*)', .*, folder=(?<folder>.*)$"
        )

    /// What the real hostfxr resolves for `appDll`, when `muxer` runs it with `DOTNET_ROLL_FORWARD` and
    /// `DOTNET_ROLL_FORWARD_TO_PRERELEASE` set as given; and whether it restarted its walk on the way, which it does
    /// when a reference to an already resolved framework asks for more than the reference which resolved it.
    let private runHostTraced
        (muxer : string)
        (appDll : string)
        (rollForward : string option)
        (toPrerelease : string option)
        : HostOutcome * bool
        =
        let traceFile =
            Path.Combine (Path.GetTempPath (), "locator-trace-" + Path.GetRandomFileName ())

        try
            let psi = ProcessStartInfo (muxer, [ "exec" ; appDll ])
            psi.RedirectStandardOutput <- true
            psi.RedirectStandardError <- true
            psi.UseShellExecute <- false

            for name in
                [
                    "DOTNET_ROLL_FORWARD"
                    "DOTNET_ROLL_FORWARD_TO_PRERELEASE"
                    "DOTNET_ROLL_FORWARD_ON_NO_CANDIDATE_FX"
                    "DOTNET_DISABLE_RUNTIME_VERSIONS"
                    "DOTNET_ROOT"
                    "DOTNET_MULTILEVEL_LOOKUP"
                    "COREHOST_TRACE"
                    "COREHOST_TRACE_VERBOSITY"
                    "COREHOST_TRACEFILE"
                    // From .NET 10 these take precedence over the COREHOST_ names.
                    "DOTNET_HOST_TRACE"
                    "DOTNET_HOST_TRACE_VERBOSITY"
                    "DOTNET_HOST_TRACEFILE"
                ] do
                psi.Environment.Remove name |> ignore<bool>

            rollForward
            |> Option.iter (fun v -> psi.Environment.["DOTNET_ROLL_FORWARD"] <- v)

            toPrerelease
            |> Option.iter (fun v -> psi.Environment.["DOTNET_ROLL_FORWARD_TO_PRERELEASE"] <- v)

            psi.Environment.["COREHOST_TRACE"] <- "1"
            psi.Environment.["COREHOST_TRACE_VERBOSITY"] <- "4"
            psi.Environment.["COREHOST_TRACEFILE"] <- traceFile

            use proc = Process.Start psi
            let stdout = proc.StandardOutput.ReadToEndAsync ()
            let stderr = proc.StandardError.ReadToEndAsync ()

            if not (proc.WaitForExit (TimeSpan.FromMinutes 1.0)) then
                proc.Kill true
                failwith $"the host did not exit within a minute, running %s{appDll}"

            stdout.Wait ()
            stderr.Wait ()

            let lines = File.ReadAllLines traceFile

            let restarted =
                lines
                |> Array.exists (fun l -> l.Contains "--- Restarting all framework resolution")

            let outcome =
                match
                    lines
                    |> Array.tryFindIndex (fun l -> l.Contains "--- Summary of all frameworks:")
                with
                | Some index ->
                    lines
                    |> Seq.skip (index + 1)
                    |> Seq.map (fun l -> summaryLine.Match l)
                    |> Seq.takeWhile (fun m -> m.Success)
                    |> Seq.map (fun m -> m.Groups.["name"].Value, m.Groups.["found"].Value, m.Groups.["folder"].Value)
                    |> List.ofSeq
                    |> Resolved
                | None ->
                    // A self-contained application resolves no frameworks, so hostfxr writes no summary.
                    if lines |> Array.exists (fun l -> l.Contains "Executing as a self-contained app") then
                        Resolved []
                    else
                        Failed proc.ExitCode

            outcome, restarted
        finally
            if File.Exists traceFile then
                File.Delete traceFile

    let private runHost
        (muxer : string)
        (appDll : string)
        (rollForward : string option)
        (toPrerelease : string option)
        : HostOutcome
        =
        runHostTraced muxer appDll rollForward toPrerelease |> fst

    /// Run `f` with `DOTNET_ROLL_FORWARD` and `DOTNET_ROLL_FORWARD_TO_PRERELEASE` set as given (unset for
    /// `None`), restoring both afterwards.
    let private withHostEnv (rollForward : string option) (toPrerelease : string option) (f : unit -> 'a) : 'a =
        // The variables the host child runs without, too, so that both sides see the same environment.
        let settings =
            [
                "DOTNET_ROLL_FORWARD", rollForward
                "DOTNET_ROLL_FORWARD_TO_PRERELEASE", toPrerelease
                "DOTNET_ROLL_FORWARD_ON_NO_CANDIDATE_FX", None
                "DOTNET_DISABLE_RUNTIME_VERSIONS", None
            ]

        let previous =
            settings
            |> List.map (fun (name, _) -> name, Environment.GetEnvironmentVariable name)

        try
            for name, value in settings do
                Environment.SetEnvironmentVariable (name, Option.toObj value)

            f ()
        finally
            for name, value in previous do
                Environment.SetEnvironmentVariable (name, value)

    /// What `ResolveFrameworksForDll` answers for `appDll` against `muxer`'s installation.
    let private resolveOurs
        (muxer : string)
        (appDll : string)
        (rollForward : string option)
        (toPrerelease : string option)
        : Result<Found list, exn>
        =
        withHostEnv
            rollForward
            toPrerelease
            (fun () ->
                try
                    DotnetRuntime.ResolveFrameworksForDll (appDll, muxer)
                    |> Seq.map (fun f -> f.Name, f.Version, f.Directory)
                    |> List.ofSeq
                    |> Ok
                with e ->
                    Error e
            )

    // hostfxr's exit codes, as the low byte of its StatusCode.
    let private frameworkMissingFailure = 0x96
    let private invalidConfigFile = 0x93
    let private frameworkCompatFailure = 0x9c

    /// `FrameworkCompatRetry`, which hostfxr exits with when it gives up restarting its walk.
    let private frameworkCompatRetry = 0x9d

    /// Fail unless our answer is hostfxr's: the same frameworks in the same order, with the same names, versions
    /// and directories; or a failure where hostfxr failed, of the kind hostfxr reported.
    let private assertAgrees (host : HostOutcome) (ours : Result<Found list, exn>) : unit =
        match host, ours with
        | HostOutcome.Resolved expected, Ok actual ->
            let spell (name, version, dir) = name, version, canonical dir
            List.map spell actual |> shouldEqual (List.map spell expected)
        | HostOutcome.Failed code, Error e ->
            match e with
            | :? DirectoryNotFoundException when code = frameworkMissingFailure -> ()
            | :? InvalidDataException when
                code = invalidConfigFile
                || code = frameworkCompatFailure
                || code = frameworkCompatRetry
                ->
                ()
            | _ -> failwith $"hostfxr failed with exit code 0x%x{code}, and we failed with a mismatched %O{e}"
        | HostOutcome.Resolved expected, Error e -> failwith $"hostfxr resolved %A{expected}, but we threw %O{e}"
        | HostOutcome.Failed code, Ok actual ->
            failwith $"hostfxr failed with exit code 0x%x{code}, but we resolved %A{actual}"

    /// The contents of a framework directory's `<name>.runtimeconfig.json`.
    type private FrameworkConfig =
        | Absent
        /// Not JSON at all, which hostfxr reports as an invalid config.
        | Broken
        | Present of rollForward : string option * references : (string * string) list
        /// These exact contents.
        | Raw of string

    type private Installed =
        {
            Name : string
            Version : string
            Config : FrameworkConfig
        }

    /// How an application's runtimeconfig names its frameworks.
    type private AppFrameworks =
        /// The singular `framework` property.
        | Single of string * string
        /// The `frameworks` array, in this order.
        | Array of (string * string) list
        /// A self-contained application's `includedFrameworks`.
        | Included of (string * string) list
        /// No framework property at all.
        | NoFrameworks

    type private App =
        {
            RollForward : string option
            Frameworks : AppFrameworks
        }

    let private reference (name : string, version : string) : JsonNode =
        JsonObject (
            dict
                [
                    "name", JsonValue.Create name :> JsonNode
                    "version", JsonValue.Create version
                ]
        )

    let private runtimeConfig (rollForward : string option) (frameworks : (string * JsonNode) list) : string =
        let options = JsonObject ()
        options.["tfm"] <- JsonValue.Create "net8.0"

        rollForward
        |> Option.iter (fun r -> options.["rollForward"] <- JsonValue.Create r)

        for key, value in frameworks do
            options.[key] <- value

        let root = JsonObject ()
        root.["runtimeOptions"] <- options
        root.ToJsonString ()

    let private appConfig (app : App) : string =
        let array (refs : (string * string) list) : JsonNode =
            JsonArray (refs |> List.map reference |> Array.ofList)

        let frameworks =
            match app.Frameworks with
            | AppFrameworks.Single (name, version) -> [ "framework", reference (name, version) ]
            | AppFrameworks.Array refs -> [ "frameworks", array refs ]
            | AppFrameworks.Included refs -> [ "includedFrameworks", array refs ]
            | AppFrameworks.NoFrameworks -> []

        runtimeConfig app.RollForward frameworks

    let private frameworkConfig (config : FrameworkConfig) : string option =
        match config with
        | FrameworkConfig.Absent -> None
        | FrameworkConfig.Broken -> Some "{ this is not JSON"
        | FrameworkConfig.Raw contents -> Some contents
        | FrameworkConfig.Present (rollForward, refs) ->
            let frameworks =
                match refs with
                | [] -> []
                | [ single ] -> [ "framework", reference single ]
                | refs ->
                    [
                        "frameworks", JsonArray (refs |> List.map reference |> Array.ofList) :> JsonNode
                    ]

            Some (runtimeConfig rollForward frameworks)

    /// A directory, spelled without symbolic links, which is deleted on disposal.
    type private TempDir () =
        let path =
            let p =
                Path.Combine (Path.GetTempPath (), "locator-test-" + Path.GetRandomFileName ())

            Directory.CreateDirectory p |> ignore<DirectoryInfo>
            canonical p

        member _.Path = path

        interface IDisposable with
            member _.Dispose () = Directory.Delete (path, true)

    /// A `dotnet` root holding copies of the real muxer and `host/fxr`, whose frameworks and application
    /// `Populate` replaces.
    type private FakeRoot () =
        let dir = new TempDir ()

        let muxer =
            let m = Path.Combine (dir.Path, "dotnet")
            File.Copy (realMuxer, m)
            m

        do
            for fxr in Directory.GetDirectories (Path.Combine (realRoot, "host", "fxr")) do
                let target = Path.Combine (dir.Path, "host", "fxr", Path.GetFileName fxr)
                Directory.CreateDirectory target |> ignore<DirectoryInfo>

                for file in Directory.GetFiles fxr do
                    File.Copy (file, Path.Combine (target, Path.GetFileName file))

        let shared = Path.Combine (dir.Path, "shared")
        let appDir = Path.Combine (dir.Path, "app")

        member _.Muxer = muxer
        member _.AppDll = Path.Combine (appDir, "app.dll")

        /// Install exactly `installed` and write `app` as the application.
        member this.Populate (installed : Installed list) (app : App) : unit =
            this.PopulateRaw installed (Text.Encoding.UTF8.GetBytes (appConfig app))

        /// Install exactly `installed` and write an application whose runtimeconfig.json is `appConfig`.
        member _.PopulateRaw (installed : Installed list) (appConfig : byte[]) : unit =
            for d in [ shared ; appDir ] do
                if Directory.Exists d then
                    Directory.Delete (d, true)

                Directory.CreateDirectory d |> ignore<DirectoryInfo>

            for fx in installed do
                let fxDir = Path.Combine (shared, fx.Name, fx.Version)
                Directory.CreateDirectory fxDir |> ignore<DirectoryInfo>
                File.WriteAllText (Path.Combine (fxDir, fx.Name + ".deps.json"), "{}")

                frameworkConfig fx.Config
                |> Option.iter (fun c -> File.WriteAllText (Path.Combine (fxDir, fx.Name + ".runtimeconfig.json"), c))

            // hostfxr asks only that the application exists; it fails to find libhostpolicy before it would
            // read it.
            File.WriteAllText (Path.Combine (appDir, "app.dll"), "not an assembly")
            File.WriteAllBytes (Path.Combine (appDir, "app.runtimeconfig.json"), appConfig)

        /// Give the application, once populated, a runtimeconfig.dev.json holding `contents`.
        member _.WriteAppDevConfig (contents : string) : unit =
            File.WriteAllText (Path.Combine (appDir, "app.runtimeconfig.dev.json"), contents)

        /// Give the installed framework `name` at `version`, once populated, a runtimeconfig.dev.json holding
        /// `contents`.
        member _.WriteFrameworkDevConfig (name : string) (version : string) (contents : string) : unit =
            File.WriteAllText (Path.Combine (shared, name, version, name + ".runtimeconfig.dev.json"), contents)

        interface IDisposable with
            member _.Dispose () = (dir :> IDisposable).Dispose ()

    /// Both answers for `app` over `installed`, under the given environment variables.
    let private bothAnswers
        (root : FakeRoot)
        (installed : Installed list)
        (app : App)
        (rollForward : string option)
        (toPrerelease : string option)
        : (HostOutcome * bool) * Result<Found list, exn>
        =
        root.Populate installed app

        runHostTraced root.Muxer root.AppDll rollForward toPrerelease,
        resolveOurs root.Muxer root.AppDll rollForward toPrerelease

    /// Microsoft.NETCore.App and Microsoft.AspNetCore.App at each version, each ASP.NET Core naming the
    /// Microsoft.NETCore.App of its own version as its base, with `rollForward: LatestPatch`, as the real
    /// ASP.NET Core's runtimeconfig does.
    let private realisticPair (versions : string list) : Installed list =
        [
            for v in versions do
                {
                    Name = netCore
                    Version = v
                    Config = FrameworkConfig.Present (None, [])
                }

                {
                    Name = aspNetCore
                    Version = v
                    Config = FrameworkConfig.Present (Some "LatestPatch", [ netCore, v ])
                }
        ]

    /// The answer for `app` over `installed`, after checking that it is hostfxr's.
    let private agreedAnswer (installed : Installed list) (app : App) : (string * string * string) list =
        use root = new FakeRoot ()
        let (host, _), ours = bothAnswers root installed app None None
        assertAgrees host ours

        match ours with
        | Ok resolved ->
            // Directories relative to the root, so that the caller can state them.
            let shared = Path.Combine (Path.GetDirectoryName root.Muxer, "shared")

            resolved
            |> List.map (fun (name, version, dir) -> name, version, Path.GetRelativePath (shared, dir))
        | Error e -> failwith $"expected a resolution, got %O{e}"

    /// The SDK writes this for an ASP.NET Core application: both frameworks, Microsoft.NETCore.App first. hostfxr
    /// lists ASP.NET Core first nonetheless, because its runtimeconfig names Microsoft.NETCore.App as its base, and
    /// a base comes after every framework which names it.
    [<Test>]
    let ``an ASP.NET Core application lists ASP.NET Core ahead of its base`` () =
        let app =
            {
                RollForward = None
                Frameworks = AppFrameworks.Array [ netCore, "9.0.0" ; aspNetCore, "9.0.0" ]
            }

        agreedAnswer (realisticPair [ "9.0.1" ; "9.0.3" ]) app
        |> shouldEqual
            [
                aspNetCore, "9.0.3", Path.Combine (aspNetCore, "9.0.3")
                netCore, "9.0.3", Path.Combine (netCore, "9.0.3")
            ]

    /// An application which names only ASP.NET Core still gets Microsoft.NETCore.App, which it reaches only
    /// through ASP.NET Core's own runtimeconfig.
    [<Test>]
    let ``a framework's own runtimeconfig is followed to its base`` () =
        let app =
            {
                RollForward = None
                Frameworks = AppFrameworks.Single (aspNetCore, "9.0.0")
            }

        agreedAnswer (realisticPair [ "9.0.1" ; "9.0.3" ]) app
        |> shouldEqual
            [
                aspNetCore, "9.0.3", Path.Combine (aspNetCore, "9.0.3")
                netCore, "9.0.3", Path.Combine (netCore, "9.0.3")
            ]

    /// The version reported is the one found on disk, not the one any runtimeconfig asked for: here the
    /// application asks for 9.0.0, ASP.NET Core asks for 9.0.1, and hostfxr rolls both to 9.0.4.
    [<Test>]
    let ``the version reported is the one found`` () =
        let installed =
            [
                {
                    Name = aspNetCore
                    Version = "9.0.1"
                    Config = FrameworkConfig.Present (Some "LatestPatch", [ netCore, "9.0.1" ])
                }
                {
                    Name = netCore
                    Version = "9.0.1"
                    Config = FrameworkConfig.Present (None, [])
                }
                {
                    Name = netCore
                    Version = "9.0.4"
                    Config = FrameworkConfig.Present (None, [])
                }
            ]

        let app =
            {
                RollForward = None
                Frameworks = AppFrameworks.Single (aspNetCore, "9.0.0")
            }

        agreedAnswer installed app
        |> shouldEqual
            [
                aspNetCore, "9.0.1", Path.Combine (aspNetCore, "9.0.1")
                netCore, "9.0.4", Path.Combine (netCore, "9.0.4")
            ]

    /// hostfxr carries a "roll to highest" policy (LatestMinor, LatestMajor) from the reference which resolved a
    /// framework into every reference that framework's runtimeconfig makes. Here ASP.NET Core asks for
    /// Microsoft.NETCore.App 9.0.0 under the default policy, Minor, which alone would pick 9.0.1; carrying the
    /// application's LatestMajor makes it LatestMinor, which picks 9.1.1.
    [<Test>]
    let ``a roll-to-highest policy carries into a framework's base`` () =
        let installed =
            [
                {
                    Name = aspNetCore
                    Version = "9.0.1"
                    Config = FrameworkConfig.Present (None, [ netCore, "9.0.0" ])
                }
                {
                    Name = netCore
                    Version = "9.0.1"
                    Config = FrameworkConfig.Present (None, [])
                }
                {
                    Name = netCore
                    Version = "9.1.1"
                    Config = FrameworkConfig.Present (None, [])
                }
            ]

        let app =
            {
                RollForward = Some "LatestMajor"
                Frameworks = AppFrameworks.Single (aspNetCore, "9.0.0")
            }

        agreedAnswer installed app
        |> shouldEqual
            [
                aspNetCore, "9.0.1", Path.Combine (aspNetCore, "9.0.1")
                netCore, "9.1.1", Path.Combine (netCore, "9.1.1")
            ]

    /// Reconciling two references to one framework keeps a preference for releases if either has it. Here the
    /// application asks for Microsoft.NETCore.App 9.0.0, a release, and ASP.NET Core asks for 9.0.1-rc.1. The higher
    /// request wins, but it still searches the releases first, so it finds 9.1.0 rather than 9.0.1-rc.1.
    [<Test>]
    let ``a preference for releases survives reconciliation`` () =
        let installed =
            [
                {
                    Name = aspNetCore
                    Version = "9.0.0"
                    Config = FrameworkConfig.Present (None, [ netCore, "9.0.1-rc.1" ])
                }
                {
                    Name = netCore
                    Version = "9.0.1-rc.1"
                    Config = FrameworkConfig.Present (None, [])
                }
                {
                    Name = netCore
                    Version = "9.1.0"
                    Config = FrameworkConfig.Present (None, [])
                }
            ]

        let app =
            {
                RollForward = None
                Frameworks = AppFrameworks.Array [ netCore, "9.0.0" ; aspNetCore, "9.0.0" ]
            }

        agreedAnswer installed app
        |> shouldEqual
            [
                aspNetCore, "9.0.0", Path.Combine (aspNetCore, "9.0.0")
                netCore, "9.1.0", Path.Combine (netCore, "9.1.0")
            ]

    /// A framework directory without a runtimeconfig is a framework with no base, not an error.
    [<Test>]
    let ``a framework without a runtimeconfig has no base`` () =
        let installed =
            [
                {
                    Name = netCore
                    Version = "9.0.1"
                    Config = FrameworkConfig.Absent
                }
            ]

        let app =
            {
                RollForward = None
                Frameworks = AppFrameworks.Single (netCore, "9.0.0")
            }

        agreedAnswer installed app
        |> shouldEqual [ netCore, "9.0.1", Path.Combine (netCore, "9.0.1") ]

    /// The application's own directory is not a framework, so it is never in the answer.
    [<Test>]
    let ``the application's directory is not in the answer`` () =
        use root = new FakeRoot ()

        let app =
            {
                RollForward = None
                Frameworks = AppFrameworks.Array [ netCore, "9.0.0" ; aspNetCore, "9.0.0" ]
            }

        let (host, _), ours = bothAnswers root (realisticPair [ "9.0.3" ]) app None None
        assertAgrees host ours

        match ours with
        | Ok resolved ->
            let appDir = canonical (Path.GetDirectoryName root.AppDll)

            for _, _, dir in resolved do
                canonical dir |> shouldNotEqual appDir
        | Error e -> failwith $"expected a resolution, got %O{e}"

    /// The policies, as hostfxr spells them in a runtimeconfig or in DOTNET_ROLL_FORWARD.
    let private genPolicy : Gen<string> =
        Gen.elements
            [
                "Disable"
                "LatestPatch"
                "Minor"
                "LatestMinor"
                "Major"
                "LatestMajor"
            ]

    let private genOptionalPolicy : Gen<string option> =
        Gen.frequency [ 2, Gen.constant None ; 3, Gen.map Some genPolicy ]

    /// Versions from a space small enough that requests and installations often meet. No build metadata: two
    /// installed versions which differ only in it tie, and hostfxr breaks that tie by `readdir` order.
    let private genVersion : Gen<string> =
        gen {
            let! major = Gen.choose (8, 9)
            let! minor = Gen.choose (0, 1)
            let! patch = Gen.choose (0, 2)
            let! pre = Gen.frequency [ 6, Gen.constant "" ; 1, Gen.constant "-preview.1" ; 1, Gen.constant "-rc.1" ]
            return $"%d{major}.%d{minor}.%d{patch}%s{pre}"
        }

    let private names = [ netCore ; aspNetCore ; "Contoso.App" ]

    /// The versions installed for each of `names`, distinct within each name.
    let private genInstalledVersions : Gen<Map<string, string list>> =
        names
        |> List.map (fun name ->
            Gen.choose (0, 4)
            |> Gen.bind (fun n -> Gen.listOfLength n genVersion)
            |> Gen.map (fun versions -> name, List.distinct versions)
        )
        |> Gen.sequenceToList
        |> Gen.map Map.ofList

    /// A version to request of `name`: usually one which is installed, so that a good share of cases resolve.
    let private genRequest (installed : Map<string, string list>) (name : string) : Gen<string> =
        match installed.[name] with
        | [] -> genVersion
        | versions -> Gen.frequency [ 3, Gen.elements versions ; 1, genVersion ]

    /// Distinct names, in a random order, each with a version to request. The names are usually ones which are
    /// installed, so that a good share of cases resolve.
    let private genReferences
        (installed : Map<string, string list>)
        (minCount : int)
        (maxCount : int)
        : Gen<(string * string) list>
        =
        gen {
            let installedNames = names |> List.filter (fun name -> not installed.[name].IsEmpty)

            let! pool =
                if installedNames.IsEmpty then
                    Gen.constant names
                else
                    Gen.frequency [ 6, Gen.constant installedNames ; 1, Gen.constant names ]

            let! count = Gen.choose (min minCount pool.Length, min maxCount pool.Length)
            let! chosen = Gen.shuffle pool
            let chosen = List.ofArray chosen |> List.take count
            let! versions = chosen |> List.map (genRequest installed) |> Gen.sequenceToList
            return List.zip chosen versions
        }

    let private genFrameworkConfig (installed : Map<string, string list>) : Gen<FrameworkConfig> =
        Gen.frequency
            [
                2, Gen.constant FrameworkConfig.Absent
                1, Gen.constant FrameworkConfig.Broken
                12,
                gen {
                    let! rollForward = genOptionalPolicy
                    let! refs = genReferences installed 0 2
                    return FrameworkConfig.Present (rollForward, refs)
                }
            ]

    let private genInstalled (installed : Map<string, string list>) : Gen<Installed list> =
        [
            for KeyValue (name, versions) in installed do
                for version in versions do
                    genFrameworkConfig installed
                    |> Gen.map (fun config ->
                        {
                            Name = name
                            Version = version
                            Config = config
                        }
                    )
        ]
        |> Gen.sequenceToList

    let private genApp (installed : Map<string, string list>) : Gen<App> =
        gen {
            let! rollForward = genOptionalPolicy

            let! frameworks =
                Gen.frequency
                    [
                        4, genReferences installed 1 1 |> Gen.map (List.exactlyOne >> AppFrameworks.Single)
                        12, genReferences installed 1 3 |> Gen.map AppFrameworks.Array
                        1, Gen.constant (AppFrameworks.Array [])
                        1, genReferences installed 0 2 |> Gen.map AppFrameworks.Included
                        1, Gen.constant AppFrameworks.NoFrameworks
                    ]

            return
                {
                    RollForward = rollForward
                    Frameworks = frameworks
                }
        }

    /// The whole of hostfxr's walk over installations it is free to resolve however it likes: three frameworks
    /// whose runtimeconfigs name each other arbitrarily (cycles included), every roll-forward policy in the
    /// application's runtimeconfig, in each framework's and in DOTNET_ROLL_FORWARD, and prereleases with and
    /// without DOTNET_ROLL_FORWARD_TO_PRERELEASE. Our answer must be hostfxr's in every case, failures included.
    [<Test>]
    let ``every resolution agrees with hostfxr's`` () =
        use root = new FakeRoot ()
        let mutable resolved = 0
        let mutable restarted = 0

        let property
            (installed : Installed list, app : App, rollForward : string option, toPrerelease : string option)
            =
            let (host, hostRestarted), ours =
                bothAnswers root installed app rollForward toPrerelease

            match host with
            | HostOutcome.Resolved (_ :: _) -> resolved <- resolved + 1
            | HostOutcome.Resolved []
            | HostOutcome.Failed _ -> ()

            if hostRestarted then
                restarted <- restarted + 1

            try
                assertAgrees host ours
            with e ->
                failwith
                    $"Disagreement for DOTNET_ROLL_FORWARD=%A{rollForward}, DOTNET_ROLL_FORWARD_TO_PRERELEASE=%A{toPrerelease}\napp: %s{appConfig app}\ninstalled: %A{installed}\n%s{e.Message}"

        let gen =
            gen {
                let! versions = genInstalledVersions
                let! installed = genInstalled versions
                let! app = genApp versions
                let! rollForward = Gen.frequency [ 5, Gen.constant None ; 2, Gen.map Some genPolicy ]
                let! toPrerelease = Gen.frequency [ 4, Gen.constant None ; 1, Gen.constant (Some "1") ]
                return installed, app, rollForward, toPrerelease
            }

        Check.One (Config.QuickThrowOnFailure.WithMaxTest 500, Prop.forAll (Arb.fromGen gen) property)

        // A generator which made hostfxr fail every time would check nothing about the walk, and one which never
        // made it restart would check nothing about reconciliation.
        TestContext.Out.WriteLine $"non-empty resolutions: %d{resolved}; restarts: %d{restarted}"
        resolved |> shouldBeGreaterThan 150
        restarted |> shouldBeGreaterThan 25

    /// A real application in the real installation: this test assembly, which names Microsoft.NETCore.App.
    [<Test>]
    let ``this test assembly resolves as hostfxr resolves it`` () =
        let assy = Assembly.GetExecutingAssembly().Location
        let host = runHost realMuxer assy None None

        match host with
        | HostOutcome.Resolved (_ :: _) -> ()
        | other -> failwith $"expected hostfxr to resolve at least one framework, got %A{other}"

        assertAgrees host (resolveOurs realMuxer assy None None)

    /// Write `config` as the runtimeconfig of an application in a fresh directory, and check the real
    /// installation's hostfxr against us.
    let private agreesInRealInstallation (config : string) : Found list =
        use dir = new TempDir ()
        let appDll = Path.Combine (dir.Path, "app.dll")
        File.WriteAllText (appDll, "not an assembly")
        File.WriteAllText (Path.Combine (dir.Path, "app.runtimeconfig.json"), config)
        let host = runHost realMuxer appDll None None
        let ours = resolveOurs realMuxer appDll None None
        assertAgrees host ours

        match ours with
        | Ok resolved -> resolved
        | Error e -> failwith $"expected a resolution, got %O{e}"

    /// The runtimeconfig of a dotnet tool (Fantomas 7.0.0's, verbatim), which rolls forward by major version.
    [<Test>]
    let ``a dotnet tool's runtimeconfig resolves as hostfxr resolves it`` () =
        let config =
            """{
  "runtimeOptions": {
    "tfm": "net8.0",
    "rollForward": "Major",
    "framework": {
      "name": "Microsoft.NETCore.App",
      "version": "8.0.0"
    },
    "configProperties": {
      "System.GC.Server": true,
      "System.Reflection.Metadata.MetadataUpdater.IsSupported": false,
      "System.Runtime.Serialization.EnableUnsafeBinaryFormatterSerialization": false
    }
  }
}"""

        agreesInRealInstallation config |> shouldNotEqual []

    /// The highest major version of ASP.NET Core in the real installation, if it has one.
    let private realAspNetCoreMajor () : int option =
        DotnetEnvironmentInfo.GetSpecific(FileInfo realMuxer).Frameworks
        |> Seq.filter (fun f -> f.Name = aspNetCore)
        |> Seq.choose (fun f ->
            match Version.TryParse (f.Version.Split('-').[0]) with
            | true, v -> Some v.Major
            | false, _ -> None
        )
        |> Seq.sortDescending
        |> Seq.tryHead

    /// An ASP.NET Core application in the real installation, with the runtimeconfig the SDK writes for one.
    [<Test>]
    let ``an ASP.NET Core application in the real installation resolves as hostfxr resolves it`` () =
        match realAspNetCoreMajor () with
        | None -> Assert.Inconclusive "The installation running these tests has no Microsoft.AspNetCore.App."
        | Some major ->

        let config =
            $"""{{"runtimeOptions": {{"tfm": "net%d{major}.0", "frameworks": [
  {{"name": "Microsoft.NETCore.App", "version": "%d{major}.0.0"}},
  {{"name": "Microsoft.AspNetCore.App", "version": "%d{major}.0.0"}}
]}}}}"""

        agreesInRealInstallation config
        |> List.map (fun (name, _, _) -> name)
        |> shouldEqual [ aspNetCore ; netCore ]

    /// Write `config` as the runtimeconfig of an application in a fresh directory, and return what
    /// `ResolveFrameworksForDll` throws for it.
    let private refusal (config : string) (rollForwardOnNoCandidate : string option) : exn =
        use dir = new TempDir ()
        let appDll = Path.Combine (dir.Path, "app.dll")
        File.WriteAllText (appDll, "not an assembly")
        File.WriteAllText (Path.Combine (dir.Path, "app.runtimeconfig.json"), config)
        let name = "DOTNET_ROLL_FORWARD_ON_NO_CANDIDATE_FX"
        let previous = Environment.GetEnvironmentVariable name

        try
            Environment.SetEnvironmentVariable (name, Option.toObj rollForwardOnNoCandidate)

            try
                let resolved = DotnetRuntime.ResolveFrameworksForDll (appDll, realMuxer)
                failwith $"expected a refusal, got %A{resolved}"
            with e ->
                e
        finally
            Environment.SetEnvironmentVariable (name, previous)

    /// An application which the real installation resolves, whatever major version of Microsoft.NETCore.App
    /// it holds.
    let private netCoreReference : string =
        """{"runtimeOptions": {"tfm": "net8.0", "rollForward": "LatestMajor", "framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}"""

    /// hostfxr reads the major version out of the application's tfm, when it resolves the application's frameworks,
    /// with `std::stoul`, which throws when the digits overflow an `unsigned long`: nothing catches it, and the host
    /// aborts. hostfxr skips three characters ("net", or ten for "netcoreapp") without checking them, and reads a run
    /// of digits to the end of the tfm as no version at all. The tfm it reads is the runtimeconfig.json's, or failing
    /// that the runtimeconfig.dev.json's, since it reads both into one runtime config, the dev file first; though it
    /// stops reading the dev file's options, before its tfm, at an `additionalProbingPaths` which is neither a string
    /// nor an array. Each tfm is written as text with an optional `\x`-prefixed hex suffix, since it need not be UTF-8
    /// off Windows, and "-" is none; `devExtra` is more of the dev file's options.
    ///
    /// `expected` is "agree" where this library must agree with the host; "abort" where the host aborts and this
    /// library must refuse; "width" where whether the host aborts depends on whether it is 32- or 64-bit, which this
    /// library does not know, so it must refuse; and "undefined" where hostfxr's behaviour is undefined, and this
    /// library must refuse.
    [<TestCase("net8.0", "-", "", true, "agree")>]
    [<TestCase("net4294967295.0", "-", "", true, "agree")>]
    [<TestCase("net4294967296.0", "-", "", true, "width")>]
    [<TestCase("net18446744073709551615.0", "-", "", true, "width")>]
    [<TestCase("net18446744073709551616.0", "-", "", true, "abort")>]
    [<TestCase("net99999999999999999999999x", "-", "", true, "abort")>]
    [<TestCase("netcoreapp18446744073709551616.0", "-", "", true, "abort")>]
    [<TestCase("xyz18446744073709551616-", "-", "", true, "abort")>]
    [<TestCase("net0000000000000000000000000000008.0", "-", "", true, "agree")>]
    [<TestCase("net18446744073709551616", "-", "", true, "agree")>]
    [<TestCase("ne", "-", "", true, "agree")>]
    [<TestCase("net18446744073709551616\\xFF", "-", "", true, "abort")>]
    [<TestCase("net8.0\\xFF", "-", "", true, "agree")>]
    // A self-contained application resolves no frameworks, and never reads the major version.
    [<TestCase("net18446744073709551616.0", "-", "", false, "agree")>]
    [<TestCase("-", "net18446744073709551616.0", "", false, "agree")>]
    // The dev file's tfm, which counts only where the runtimeconfig.json has none.
    [<TestCase("-", "net18446744073709551616.0", "", true, "abort")>]
    [<TestCase("net8.0", "net18446744073709551616.0", "", true, "agree")>]
    [<TestCase("net8.0", "net11.0", "", true, "agree")>]
    [<TestCase("-", "net8.0", "", true, "agree")>]
    [<TestCase("-", "-", "", true, "agree")>]
    // ... and which hostfxr never reaches after an `additionalProbingPaths` it cannot read.
    [<TestCase("-", "net18446744073709551616.0", "\"additionalProbingPaths\": null, ", true, "agree")>]
    [<TestCase("-", "net18446744073709551616.0", "\"additionalProbingPaths\": 1, ", true, "agree")>]
    [<TestCase("-", "net18446744073709551616.0", "\"additionalProbingPaths\": \"/x\", ", true, "abort")>]
    [<TestCase("-", "net18446744073709551616.0", "\"additionalProbingPaths\": [\"/x\"], ", true, "abort")>]
    [<TestCase("-", "net18446744073709551616.0", "\"configProperties\": {\"a\": 1}, ", true, "abort")>]
    // hostfxr copies the tfm out up to any NUL.
    [<TestCase("net18446744073709551616\\u0000.0", "-", "", true, "agree")>]
    [<TestCase("-", "net18446744073709551616\\u0000.0", "", true, "agree")>]
    [<TestCase("net8.0", "net5.0\\u0000suffix", "", true, "agree")>]
    [<TestCase("net18446744073709551616.0\\u0000", "-", "", true, "abort")>]
    // hostfxr takes a string of each element, and an object of `configProperties`, without checking.
    [<TestCase("-", "net18446744073709551616.0", "\"additionalProbingPaths\": [1], ", true, "undefined")>]
    [<TestCase("-", "net18446744073709551616.0", "\"configProperties\": 1, ", true, "undefined")>]
    let ``a tfm whose major version overflows hostfxr's stoul is refused``
        (mainTfm : string, devTfm : string, devExtra : string, frameworkDependent : bool, expected : string)
        =
        if OperatingSystem.IsWindows () then
            Assert.Ignore
                "unsigned long is 32 bits on Windows, and a tfm is always UTF-8 there; these cases are for Unix"

        let ascii (s : string) = Text.Encoding.ASCII.GetBytes s

        let tfmMember (tfm : string) : byte[] =
            let bytes =
                match tfm.Split "\\x" with
                | [| text ; hex |] -> Array.append (ascii text) (Convert.FromHexString hex)
                | _ -> ascii tfm

            if tfm = "-" then
                [||]
            else
                Array.concat [ ascii "\"tfm\": \"" ; bytes ; ascii "\", " ]

        let framework =
            if frameworkDependent then
                ", \"framework\": {\"name\": \"Microsoft.NETCore.App\", \"version\": \"8.0.0\"}"
            else
                ""

        let config =
            Array.concat
                [
                    ascii "{\"runtimeOptions\": {"
                    tfmMember mainTfm
                    ascii ("\"rollForward\": \"LatestMajor\"" + framework + "}}")
                ]

        let devConfig =
            Array.concat
                [
                    ascii "{\"runtimeOptions\": {"
                    tfmMember devTfm
                    ascii devExtra
                    ascii "\"unused\": 1}}"
                ]

        use dir = new TempDir ()
        let appDll = Path.Combine (dir.Path, "app.dll")
        File.WriteAllText (appDll, "not an assembly")
        File.WriteAllBytes (Path.Combine (dir.Path, "app.runtimeconfig.json"), config)
        File.WriteAllBytes (Path.Combine (dir.Path, "app.runtimeconfig.dev.json"), devConfig)
        let ours = resolveOurs realMuxer appDll None None

        let refused (about : string) =
            match ours with
            | Error (:? NotSupportedException as e) -> e.Message |> shouldContainText about
            | other -> failwith $"expected a refusal, and we gave %A{other}"

        // The real host is this process's, and as wide.
        let hostAborts () =
            runHost realMuxer appDll None None = HostOutcome.Failed (128 + 6)

        match expected with
        | "agree" -> assertAgrees (runHost realMuxer appDll None None) ours
        | "abort" ->
            hostAborts () |> shouldEqual true
            refused "tfm"
        | "width" ->
            hostAborts () |> shouldEqual (IntPtr.Size = 4)
            refused "32"
        | "undefined" -> refused "undefined"
        | other -> failwith $"unknown expectation %s{other}"

    /// The major version hostfxr reads from a tfm, as `get_compat_major_version_from_tfm` reads it, with an
    /// `unsigned long` of either width: 32 bits on Windows, 64 on 64-bit Unix. -1 is an unknown version, and -2 an
    /// overflow.
    [<TestCase("net8.0", 32, 8L)>]
    [<TestCase("netcoreapp3.1", 32, 3L)>]
    [<TestCase("NETCOREAPP3.1", 32, -1L)>]
    [<TestCase("net00000000000000000000006.0", 32, 6L)>]
    [<TestCase("net4294967295.0", 32, 4294967295L)>]
    [<TestCase("net4294967296.0", 32, -2L)>]
    [<TestCase("net4294967296.0", 64, 4294967296L)>]
    [<TestCase("net18446744073709551616.0", 64, -2L)>]
    [<TestCase("net8", 64, -1L)>]
    [<TestCase("net.0", 64, -1L)>]
    [<TestCase("net", 64, -1L)>]
    [<TestCase("", 64, -1L)>]
    [<TestCase("abc7-x", 64, 7L)>]
    let ``hostfxr's major version of a tfm`` (tfm : string, bits : int, expected : int64) =
        let units = tfm |> Seq.map int |> Array.ofSeq

        let actual =
            match DotnetRuntime.CompatMajorVersion (ReadOnlySpan units, bits) with
            | :? DotnetRuntime.TfmMajorVersion.Known as k -> int64 k.Value
            | :? DotnetRuntime.TfmMajorVersion.Unknown -> -1L
            | :? DotnetRuntime.TfmMajorVersion.Overflows -> -2L
            | other -> failwith $"unrecognised %O{other}"

        actual |> shouldEqual expected

    /// hostfxr 10 can read past the end of a runtimeconfig whose length is a whole number of pages. The host's page
    /// size need not be this process's (an x64 host under Rosetta has 4 KiB pages where arm64 macOS has 16 KiB), so a
    /// file a whole number of 4 KiB long which the parse runs off the end of gets no answer, whatever this process's
    /// page size.
    [<Test>]
    let ``an unfinished runtimeconfig a whole number of 4 KiB long is refused whatever the page size`` () =
        let start =
            """{"runtimeOptions": {"tfm": "net8.0", "framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}, "pad": " """

        let config = start + String.replicate (4096 - start.Length) "x"
        config.Length |> shouldEqual 4096

        use dir = new TempDir ()
        let appDll = Path.Combine (dir.Path, "app.dll")
        File.WriteAllText (appDll, "not an assembly")
        File.WriteAllText (Path.Combine (dir.Path, "app.runtimeconfig.json"), config)

        match resolveOurs realMuxer appDll None None with
        | Error (:? NotSupportedException as e) -> e.Message |> shouldContainText "hostfxr 10"
        | other -> failwith $"expected a refusal, got %A{other}"

    /// Settings which hostfxr honours and which this library does not model are refused rather than ignored,
    /// because ignoring them would give an answer which is not hostfxr's.
    [<TestCase("""{"runtimeOptions": {"tfm": "net8.0", "applyPatches": false, "framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}""")>]
    [<TestCase("""{"runtimeOptions": {"tfm": "net8.0", "rollForwardOnNoCandidateFx": 2, "framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}""")>]
    [<TestCase("""{"runtimeOptions": {"tfm": "net8.0", "framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0", "rollForward": "Major"}}}""")>]
    [<TestCase("""{"runtimeOptions": {"tfm": "net8.0", "frameworks": [{"name": "Microsoft.NETCore.App", "version": "8.0.0", "applyPatches": false}]}}""")>]
    [<TestCase("""{"runtimeOptions": {"tfm": "net8.0", "frameworks": [{"name": "Microsoft.NETCore.App", "version": "8.0.0", "rollForwardOnNoCandidateFx": 1}]}}""")>]
    let ``an unmodelled roll-forward setting is refused`` (config : string) =
        match refusal config None with
        | :? NotSupportedException -> ()
        | e -> failwith $"expected NotSupportedException, got %O{e}"

    /// Microsoft.NETCore.App 8.0.1 and 9.0.1, and Microsoft.AspNetCore.App 9.0.1 on the latter: an installation
    /// in which a misread roll-forward policy picks a different version.
    let private twoMajors : Installed list =
        {
            Name = netCore
            Version = "8.0.1"
            Config = FrameworkConfig.Present (None, [])
        }
        :: realisticPair [ "9.0.1" ]

    /// Check `ResolveFrameworksForDll` against hostfxr for an application whose runtimeconfig.json holds exactly
    /// `appConfig`, over `installed`, with DOTNET_ROLL_FORWARD set as given.
    let private agreesForRawConfig
        (installed : Installed list)
        (appConfig : byte[])
        (rollForward : string option)
        : HostOutcome * Result<Found list, exn>
        =
        use root = new FakeRoot ()
        root.PopulateRaw installed appConfig
        let host = runHost root.Muxer root.AppDll rollForward None
        let ours = resolveOurs root.Muxer root.AppDll rollForward None
        assertAgrees host ours
        host, ours

    /// The names of the frameworks resolved, or the exception's type.
    let private outcomeOf (ours : Result<Found list, exn>) : Choice<string list, Type> =
        match ours with
        | Ok resolved ->
            resolved
            |> List.map (fun (name, version, _) -> $"%s{name} %s{version}")
            |> Choice1Of2
        | Error e -> Choice2Of2 (e.GetType ())

    /// hostfxr reads a runtimeconfig with rapidjson, not as `System.Text.Json` would: property names are
    /// case-sensitive, of two equal names the first counts, comments are allowed, anything after the first value is
    /// ignored, and `rollForward` must be exactly a policy name. Each has a `tfm`, so that hostfxr's not requiring one
    /// (which `a framework's runtimeconfig needs no tfm` pins) decides none of them. Each case states what hostfxr
    /// makes of one such file.
    [<TestCase("""{"runtimeOptions": {"tfm": "net8.0", "Framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}""",
               "",
               TestName = "a property in another case is ignored, here leaving the application self-contained")>]
    [<TestCase("""{"runtimeOptions": {"tfm": "net8.0", "RollForward": "LatestMajor", "framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}""",
               "Microsoft.NETCore.App 8.0.1",
               TestName = "a rollForward in another case is ignored")>]
    [<TestCase("""{"RuntimeOptions": {"tfm": "net8.0", "framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}""",
               "InvalidDataException",
               TestName = "a runtimeOptions in another case is not runtimeOptions")>]
    [<TestCase("""{"runtimeOptions": {"tfm": "net8.0", "rollForward": "LatestMajor", "rollForward": "Minor", "framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}""",
               "Microsoft.NETCore.App 9.0.1",
               TestName = "of two equal property names the first counts")>]
    [<TestCase("""/* lead */ {"runtimeOptions": { // a comment
"tfm": "net8.0",
"framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}""",
               "Microsoft.NETCore.App 8.0.1",
               TestName = "comments are allowed")>]
    [<TestCase("""{"runtimeOptions": {"tfm": "net8.0", "framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}} and then anything""",
               "Microsoft.NETCore.App 8.0.1",
               TestName = "anything after the first value is ignored")>]
    [<TestCase("""{"runtimeOptions": {"tfm": "net8.0", "rollForward": " Major ", "framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}""",
               "InvalidDataException",
               TestName = "a rollForward which is not exactly a policy name is invalid")>]
    [<TestCase("""{"runtimeOptions": {"tfm": "net8.0", "rollForward": "latestMAJOR", "framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}""",
               "Microsoft.NETCore.App 9.0.1",
               TestName = "a rollForward is a policy name in any case")>]
    [<TestCase("""{"runtimeOptions": {"tfm": "net8.0", "frameworks": [], "includedFrameworks": []}}""",
               "InvalidDataException",
               TestName = "frameworks and includedFrameworks together are invalid, even empty")>]
    [<TestCase("""{"runtimeOptions": {"tfm": "net8.0", "additionalProbingPaths": 42, "framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}""",
               "InvalidDataException",
               TestName = "an additionalProbingPaths which is neither a string nor an array is invalid")>]
    [<TestCase("""{"runtimeOptions": {"tfm": "net8.0", "includedFrameworks": [{"Name": "Microsoft.NETCore.App", "version": "8.0.0"}]}}""",
               "InvalidDataException",
               TestName = "an included framework without a name is invalid")>]
    [<TestCase("""{"runtimeOptions": {"tfm": "net8.0", "frameworks": [{"name": "Microsoft.AspNetCore.App", "version": "9.0.0"}, {"name": "Microsoft.AspNetCore.App", "version": "9.0.0"}]}}""",
               "InvalidDataException",
               TestName = "a framework named twice is invalid")>]
    [<TestCase("""{"runtimeOptions": {"tfm": "net8.0", "frameworks": []}}""",
               "",
               TestName = "an empty frameworks array resolves nothing")>]
    [<TestCase("""{"runtimeOptions": null}""", "", TestName = "a null runtimeOptions resolves nothing")>]
    [<TestCase("""{"runtimeOptions": {"tfm": "net8.0", "frameworks": [{"name": "Microsoft.AspNetCore.App", "version": "9.0.0"}, {"name": "Microsoft.NETCore.App", "version": "9.0.1", "rollForward2": "x"}]}}""",
               "Microsoft.AspNetCore.App 9.0.1,Microsoft.NETCore.App 9.0.1",
               TestName = "an unknown property is ignored")>]
    let ``a runtimeconfig is read as hostfxr reads it`` (config : string, expected : string) =
        let _, ours = agreesForRawConfig twoMajors (Text.Encoding.UTF8.GetBytes config) None

        let expected =
            match expected with
            | "" -> Choice1Of2 []
            | "InvalidDataException" -> Choice2Of2 typeof<InvalidDataException>
            | names -> Choice1Of2 (List.ofArray (names.Split ','))

        outcomeOf ours |> shouldEqual expected

    /// What `SelectForDll` lists for `appDll` against `muxer`'s installation after the application's own directory:
    /// each framework's name and version, read off its directory, in order; or what it throws. It always lists the
    /// application's directory first.
    let private selectOursInOrder (muxer : string) (appDll : string) : Result<string list, exn> =
        let dirs =
            try
                Ok (DotnetRuntime.SelectForDll (appDll, muxer))
            with e ->
                Error e

        match dirs with
        | Error e -> Error e
        | Ok dirs ->
            canonical dirs.[0] |> shouldEqual (canonical (Path.GetDirectoryName appDll))

            dirs
            |> Seq.skip 1
            |> Seq.map (fun dir ->
                let dir = canonical dir
                $"%s{Path.GetFileName (Path.GetDirectoryName dir)} %s{Path.GetFileName dir}"
            )
            |> List.ofSeq
            |> Ok

    /// `selectOursInOrder`, sorted and comma-separated; or the name of the type of what it throws.
    let private selectOurs (muxer : string) (appDll : string) : string =
        match selectOursInOrder muxer appDll with
        | Error e ->
            TestContext.Out.WriteLine $"SelectForDll threw: %s{e.Message}"
            e.GetType().Name
        | Ok frameworks -> frameworks |> List.sort |> String.concat ","

    /// hostfxr's frameworks for an outcome in which it resolved some, in `selectOurs`'s form.
    let private hostSelection (resolved : Found list) : string =
        resolved
        |> List.map (fun (name, version, _) -> $"%s{name} %s{version}")
        |> List.sort
        |> String.concat ","

    /// Microsoft.NETCore.App 8.0.1 and 9.0.1, and Microsoft.AspNetCore.App 9.0.1, none of them naming a base
    /// framework. `SelectForDll` resolves only the frameworks the application names, without following a framework's
    /// own runtimeconfig, so over this installation it must find what hostfxr finds.
    let private flatMajors : Installed list =
        [ netCore, "8.0.1" ; netCore, "9.0.1" ; aspNetCore, "9.0.1" ]
        |> List.map (fun (name, version) ->
            {
                Name = name
                Version = version
                Config = FrameworkConfig.Present (None, [])
            }
        )

    /// `SelectForDll` reads a runtimeconfig as hostfxr reads it. Each case states the outcome: the frameworks found,
    /// comma-separated, or the exception. Where hostfxr's behaviour is defined, the real hostfxr must agree; where it
    /// is undefined, `SelectForDll` must refuse with `NotSupportedException`.
    [<TestCase("""{"runtimeOptions": {"tfm": "net8.0", "Framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}""",
               "",
               TestName = "SelectForDll ignores a property in another case")>]
    [<TestCase("""{"runtimeOptions": {"tfm": "net8.0", "RollForward": "LatestMajor", "framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}""",
               "Microsoft.NETCore.App 8.0.1",
               TestName = "SelectForDll ignores a rollForward in another case")>]
    [<TestCase("""{"RuntimeOptions": {"tfm": "net8.0", "framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}""",
               "InvalidDataException",
               TestName = "SelectForDll does not take a runtimeOptions in another case")>]
    [<TestCase("""{"runtimeOptions": {"tfm": "net8.0", "rollForward": "LatestMajor", "rollForward": "Minor", "framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}""",
               "Microsoft.NETCore.App 9.0.1",
               TestName = "SelectForDll takes the first of two equal property names")>]
    [<TestCase("""/* lead */ {"runtimeOptions": { // a comment
"tfm": "net8.0",
"framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}""",
               "Microsoft.NETCore.App 8.0.1",
               TestName = "SelectForDll allows comments")>]
    [<TestCase("""{"runtimeOptions": {"tfm": "net8.0", "framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}} and then anything""",
               "Microsoft.NETCore.App 8.0.1",
               TestName = "SelectForDll ignores anything after the first value")>]
    [<TestCase("""{"runtimeOptions": {"tfm": "net8.0", "rollForward": " Major ", "framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}""",
               "InvalidDataException",
               TestName = "SelectForDll refuses a rollForward which is not exactly a policy name")>]
    [<TestCase("""{"runtimeOptions": {"tfm": "net8.0", "rollForward": "latestMAJOR", "framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}""",
               "Microsoft.NETCore.App 9.0.1",
               TestName = "SelectForDll reads a policy name in any case")>]
    [<TestCase("""{"runtimeOptions": {"tfm": "net8.0", "frameworks": [], "includedFrameworks": []}}""",
               "InvalidDataException",
               TestName = "SelectForDll refuses frameworks and includedFrameworks together")>]
    [<TestCase("""{"runtimeOptions": {"tfm": "net8.0", "additionalProbingPaths": 42, "framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}""",
               "InvalidDataException",
               TestName = "SelectForDll refuses an additionalProbingPaths which is neither a string nor an array")>]
    [<TestCase("""{"runtimeOptions": {"tfm": "net8.0", "frameworks": [{"name": "Microsoft.AspNetCore.App", "version": "9.0.0"}, {"name": "Microsoft.AspNetCore.App", "version": "9.0.0"}]}}""",
               "InvalidDataException",
               TestName = "SelectForDll refuses a framework named twice")>]
    [<TestCase("""{"runtimeOptions": {"tfm": "net8.0", "framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}, "frameworks": [{"name": "Microsoft.AspNetCore.App", "version": "9.0.0"}]}}""",
               "Microsoft.AspNetCore.App 9.0.1,Microsoft.NETCore.App 8.0.1",
               TestName = "SelectForDll resolves both framework and frameworks")>]
    [<TestCase("""{"runtimeOptions": {"tfm": "net8.0", "framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}, "frameworks": [{"name": "Microsoft.NETCore.App", "version": "9.0.0"}]}}""",
               "InvalidDataException",
               TestName = "SelectForDll refuses a framework named in both framework and frameworks")>]
    [<TestCase("""{"runtimeOptions": {"tfm": "net8.0", "frameworks": []}}""",
               "",
               TestName = "SelectForDll resolves nothing for an empty frameworks array")>]
    [<TestCase("""{"runtimeOptions": {"tfm": "net8.0"}}""",
               "",
               TestName = "SelectForDll resolves nothing for a runtimeconfig naming no framework")>]
    [<TestCase("""{"runtimeOptions": {"tfm": "net8.0", "includedFrameworks": [{"name": "Microsoft.NETCore.App", "version": "8.0.0"}]}}""",
               "",
               TestName = "SelectForDll resolves nothing for a self-contained application")>]
    [<TestCase("", "InvalidDataException", TestName = "SelectForDll refuses an empty runtimeconfig")>]
    [<TestCase("""{"runtimeOptions": null}""", "", TestName = "SelectForDll resolves nothing for a null runtimeOptions")>]
    // hostfxr refuses these files, so they are invalid, though this library does not model the settings in them.
    [<TestCase("""{"runtimeOptions": {"tfm": "net8.0", "rollForward": "Major", "applyPatches": true, "framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}""",
               "InvalidDataException",
               TestName = "SelectForDll refuses a rollForward beside an applyPatches")>]
    [<TestCase("""{"runtimeOptions": {"tfm": "net8.0", "applyPatches": true, "framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0", "rollForward": "Major"}}}""",
               "InvalidDataException",
               TestName = "SelectForDll refuses an applyPatches beside a reference's rollForward")>]
    [<TestCase("""{"runtimeOptions": {"tfm": "net8.0", "framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0", "rollForward": "Sideways"}}}""",
               "InvalidDataException",
               TestName = "SelectForDll refuses a reference's rollForward which names no policy")>]
    [<TestCase("""{"runtimeOptions": {"tfm": "net8.0", "rollForward": "LatestMajor\u0000 and the rest", "framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}""",
               "Microsoft.NETCore.App 9.0.1",
               TestName = "SelectForDll reads a rollForward up to a NUL")>]
    [<TestCase("""{"runtimeOptions": {"tfm": "net8.0", "includedFrameworks": [{"name": "a/b", "version": "1.0.0"}]}}""",
               "",
               TestName =
                   "SelectForDll resolves nothing for a self-contained application whatever its frameworks are named")>]
    [<TestCase("""{"runtimeOptions": {"tfm": "net8.0", "framework": {"name": "", "version": "8.0.0"}}}""",
               "NotSupportedException",
               TestName = "SelectForDll refuses a framework named by the empty string, which hostfxr reads as a path")>]
    // hostfxr 7 to 9 read these files, and 10 and 11 refuse them, or the other way about.
    [<TestCase("""{"runtimeOptions": {"tfm": "net8.0", "framework": {"name": "Microsoft.NETCore.App"}}}""",
               "NotSupportedException",
               TestName = "SelectForDll refuses a framework reference with no version")>]
    [<TestCase("""{"runtimeOptions": {"tfm": "net8.0", "frameworks": [{"name": "", "version": "8.0.0"}]}}""",
               "NotSupportedException",
               TestName = "SelectForDll refuses a framework with an empty name")>]
    // hostfxr's behaviour on these is undefined: it takes the value as a string, or as an object, unchecked.
    [<TestCase("""{"runtimeOptions": {"tfm": null, "framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}""",
               "NotSupportedException",
               TestName = "SelectForDll refuses a null tfm")>]
    [<TestCase("""{"runtimeOptions": {"tfm": "net8.0", "framework": {"name": null, "version": "8.0.0"}}}""",
               "NotSupportedException",
               TestName = "SelectForDll refuses a null framework name")>]
    [<TestCase("""{"runtimeOptions": {"tfm": "net8.0", "framework": {"name": "Microsoft.NETCore.App", "version": null}}}""",
               "NotSupportedException",
               TestName = "SelectForDll refuses a null framework version")>]
    [<TestCase("""{"runtimeOptions": {"tfm": "net8.0", "frameworks": [null]}}""",
               "NotSupportedException",
               TestName = "SelectForDll refuses a null framework reference")>]
    [<TestCase("""{"runtimeOptions": {"tfm": "net8.0", "configProperties": null, "framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}""",
               "NotSupportedException",
               TestName = "SelectForDll refuses a null configProperties")>]
    // hostfxr goes on with an empty version where it cannot parse one, which this library does not model.
    [<TestCase("""{"runtimeOptions": {"tfm": "net8.0", "framework": {"name": "Microsoft.NETCore.App", "version": "8.0"}}}""",
               "NotSupportedException",
               TestName = "SelectForDll refuses a framework version which does not parse")>]
    let ``SelectForDll reads a runtimeconfig as hostfxr reads it`` (config : string, expected : string) =
        use root = new FakeRoot ()
        root.PopulateRaw flatMajors (Text.Encoding.UTF8.GetBytes config)
        let ours = withHostEnv None None (fun () -> selectOurs root.Muxer root.AppDll)

        ours |> shouldEqual expected

        if expected <> nameof NotSupportedException then
            match runHost root.Muxer root.AppDll None None with
            | HostOutcome.Resolved resolved -> hostSelection resolved |> shouldEqual ours
            | HostOutcome.Failed code ->
                code |> shouldEqual invalidConfigFile
                ours |> shouldEqual (nameof InvalidDataException)

    /// `SelectForDll` against hostfxr over generated installations in which no framework names a base, for
    /// applications naming their frameworks every way a runtimeconfig can, under every roll-forward policy in the
    /// runtimeconfig and in DOTNET_ROLL_FORWARD. Where hostfxr resolves, `SelectForDll` lists the same frameworks;
    /// where hostfxr reports the runtimeconfig invalid, it refuses. Where some framework is missing, hostfxr fails,
    /// and `SelectForDll`, which lists only the frameworks it finds, must not throw.
    [<Test>]
    let ``SelectForDll agrees with hostfxr wherever no framework names a base`` () =
        use root = new FakeRoot ()
        let mutable resolved = 0

        let property
            (installed : Installed list, app : App, rollForward : string option, toPrerelease : string option)
            =
            root.Populate installed app
            let host = runHost root.Muxer root.AppDll rollForward toPrerelease

            let ours =
                withHostEnv rollForward toPrerelease (fun () -> selectOurs root.Muxer root.AppDll)

            try
                match host with
                | HostOutcome.Resolved frameworks ->
                    if not frameworks.IsEmpty then
                        resolved <- resolved + 1

                    ours |> shouldEqual (hostSelection frameworks)
                | HostOutcome.Failed code when code = invalidConfigFile ->
                    ours |> shouldEqual (nameof InvalidDataException)
                | HostOutcome.Failed code when code = frameworkMissingFailure ->
                    if ours.EndsWith "Exception" then
                        failwith $"hostfxr found a framework missing, and we threw %s{ours}"
                | HostOutcome.Failed code -> failwith $"hostfxr failed unexpectedly with exit code 0x%x{code}"
            with e ->
                failwith
                    $"Disagreement for DOTNET_ROLL_FORWARD=%A{rollForward}, DOTNET_ROLL_FORWARD_TO_PRERELEASE=%A{toPrerelease}\napp: %s{appConfig app}\ninstalled: %A{installed}\nhost: %A{host}\nours: %s{ours}\n%s{e.Message}"

        let gen =
            gen {
                let! versions = genInstalledVersions

                let installed =
                    [
                        for KeyValue (name, versions) in versions do
                            for version in versions do
                                {
                                    Name = name
                                    Version = version
                                    Config = FrameworkConfig.Present (None, [])
                                }
                    ]

                let! app = genApp versions
                let! rollForward = Gen.frequency [ 5, Gen.constant None ; 2, Gen.map Some genPolicy ]
                let! toPrerelease = Gen.frequency [ 4, Gen.constant None ; 1, Gen.constant (Some "1") ]
                return installed, app, rollForward, toPrerelease
            }

        Check.One (Config.QuickThrowOnFailure.WithMaxTest 200, Prop.forAll (Arb.fromGen gen) property)

        TestContext.Out.WriteLine $"non-empty resolutions: %d{resolved}"
        resolved |> shouldBeGreaterThan 50

    /// hostfxr reads a runtimeconfig as UTF-8 bytes, skipping a UTF-8 byte-order mark; it does not detect UTF-16.
    [<Test>]
    let ``a runtimeconfig is read as UTF-8`` () =
        let config =
            """{"runtimeOptions": {"tfm": "net8.0", "framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}"""

        let withUtf8Bom =
            Array.append [| 0xEFuy ; 0xBBuy ; 0xBFuy |] (Text.Encoding.UTF8.GetBytes config)

        agreesForRawConfig twoMajors withUtf8Bom None
        |> snd
        |> outcomeOf
        |> shouldEqual (Choice1Of2 [ "Microsoft.NETCore.App 8.0.1" ])

        let utf16 = Text.UnicodeEncoding(false, true).GetPreamble ()
        let withUtf16Bom = Array.append utf16 (Text.Encoding.Unicode.GetBytes config)

        agreesForRawConfig twoMajors withUtf16Bom None
        |> snd
        |> outcomeOf
        |> shouldEqual (Choice2Of2 typeof<InvalidDataException>)

    /// A framework's runtimeconfig without a `tfm` is as good as one with.
    [<Test>]
    let ``a framework's runtimeconfig needs no tfm`` () =
        let installed =
            [
                {
                    Name = netCore
                    Version = "9.0.1"
                    Config = FrameworkConfig.Raw """{"runtimeOptions": {}}"""
                }
                {
                    Name = aspNetCore
                    Version = "9.0.1"
                    Config =
                        FrameworkConfig.Raw
                            """{"runtimeOptions": {"rollForward": "LatestPatch", "framework": {"name": "Microsoft.NETCore.App", "version": "9.0.1"}}}"""
                }
            ]

        let config =
            """{"runtimeOptions": {"tfm": "net8.0", "framework": {"name": "Microsoft.AspNetCore.App", "version": "9.0.0"}}}"""

        agreesForRawConfig installed (Text.Encoding.UTF8.GetBytes config) None
        |> snd
        |> outcomeOf
        |> shouldEqual (Choice1Of2 [ "Microsoft.AspNetCore.App 9.0.1" ; "Microsoft.NETCore.App 9.0.1" ])

    /// hostfxr refuses to launch when DOTNET_ROLL_FORWARD is not a policy name, reporting the runtimeconfig as
    /// invalid.
    [<Test>]
    let ``a DOTNET_ROLL_FORWARD which is not a policy name is invalid`` () =
        let config =
            """{"runtimeOptions": {"tfm": "net8.0", "framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}"""

        agreesForRawConfig twoMajors (Text.Encoding.UTF8.GetBytes config) (Some "Majorly")
        |> snd
        |> outcomeOf
        |> shouldEqual (Choice2Of2 typeof<InvalidDataException>)

    /// With Disable, hostfxr asks the filesystem for the directory the requested version names. A request differing
    /// from the installed version only in case finds it on a case-insensitive filesystem and not on a case-sensitive
    /// one; either way, our answer must be hostfxr's.
    [<Test>]
    let ``Disable finds a version spelled in another case exactly when the filesystem does`` () =
        let installed =
            [
                {
                    Name = netCore
                    Version = "9.0.0-rc.1"
                    Config = FrameworkConfig.Present (None, [])
                }
            ]

        let config =
            """{"runtimeOptions": {"tfm": "net8.0", "rollForward": "Disable", "framework": {"name": "Microsoft.NETCore.App", "version": "9.0.0-RC.1"}}}"""

        agreesForRawConfig installed (Text.Encoding.UTF8.GetBytes config) None |> ignore

    /// hostfxr reads only the runtimeconfigs of the frameworks it reaches, so one it cannot read does not matter if
    /// it is never reached.
    [<Test>]
    let ``an unreadable runtimeconfig of a framework not reached does not matter`` () =
        use root = new FakeRoot ()

        let config =
            """{"runtimeOptions": {"tfm": "net8.0", "framework": {"name": "Microsoft.NETCore.App", "version": "9.0.0"}}}"""

        root.PopulateRaw (realisticPair [ "9.0.1" ]) (Text.Encoding.UTF8.GetBytes config)

        let unreadable =
            Path.Combine (
                Path.GetDirectoryName root.Muxer,
                "shared",
                aspNetCore,
                "9.0.1",
                aspNetCore + ".runtimeconfig.json"
            )

        File.SetUnixFileMode (unreadable, UnixFileMode.None)

        try
            let host = runHost root.Muxer root.AppDll None None
            let ours = resolveOurs root.Muxer root.AppDll None None
            assertAgrees host ours
            outcomeOf ours |> shouldEqual (Choice1Of2 [ "Microsoft.NETCore.App 9.0.1" ])
        finally
            File.SetUnixFileMode (unreadable, UnixFileMode.UserRead ||| UnixFileMode.UserWrite)

    /// hostfxr takes the application's realpath, and reads the runtimeconfig beside the file a symbolic link names,
    /// under that file's name.
    [<Test>]
    let ``a symbolic link to the DLL is followed`` () =
        use root = new FakeRoot ()

        let config =
            """{"runtimeOptions": {"tfm": "net8.0", "framework": {"name": "Microsoft.NETCore.App", "version": "9.0.0"}}}"""

        root.PopulateRaw (realisticPair [ "9.0.1" ]) (Text.Encoding.UTF8.GetBytes config)
        use elsewhere = new TempDir ()
        let link = Path.Combine (elsewhere.Path, "alias.dll")
        File.CreateSymbolicLink (link, root.AppDll) |> ignore<FileSystemInfo>

        let host = runHost root.Muxer link None None
        let ours = resolveOurs root.Muxer link None None
        assertAgrees host ours
        outcomeOf ours |> shouldEqual (Choice1Of2 [ "Microsoft.NETCore.App 9.0.1" ])

    [<Test>]
    let ``DOTNET_ROLL_FORWARD_ON_NO_CANDIDATE_FX is refused`` () =
        match refusal netCoreReference (Some "2") with
        | :? NotSupportedException -> ()
        | e -> failwith $"expected NotSupportedException, got %O{e}"

    /// hostfxr reads the application's runtimeconfig.dev.json and then its runtimeconfig.json into one set of options,
    /// and stamps each framework reference with the default roll-forward policy in force when it reads it. Each case is
    /// a runtimeconfig.json, a runtimeconfig.dev.json and what comes of them over `flatMajors`: the frameworks in
    /// order, or the exception. Except where that is `NotSupportedException`, the real hostfxr must agree.
    [<TestCase("""{"runtimeOptions": {"framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}""",
               """{"runtimeOptions": {"rollForward": "LatestMajor"}}""",
               "Microsoft.NETCore.App 9.0.1",
               TestName = "a dev rollForward is the default for the runtimeconfig.json's reference")>]
    [<TestCase("""{"runtimeOptions": {"rollForward": "LatestPatch", "framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}""",
               """{"runtimeOptions": {"rollForward": "LatestMajor"}}""",
               "Microsoft.NETCore.App 8.0.1",
               TestName = "a rollForward replaces the dev one")>]
    [<TestCase("""{"runtimeOptions": {"rollForward": "LatestMajor"}}""",
               """{"runtimeOptions": {"framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}""",
               "Microsoft.NETCore.App 8.0.1",
               TestName = "a rollForward does not reach a dev reference, read before it")>]
    [<TestCase("""{"runtimeOptions": {"framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}""",
               """{"runtimeOptions": {"framework": {"name": "Microsoft.AspNetCore.App", "version": "9.0.0"}}}""",
               "Microsoft.AspNetCore.App 9.0.1,Microsoft.NETCore.App 8.0.1",
               TestName = "a dev reference is resolved ahead of the runtimeconfig.json's")>]
    [<TestCase("""{"runtimeOptions": {"framework": {"name": "Microsoft.NETCore.App", "version": "9.0.0"}}}""",
               """{"runtimeOptions": {"rollForward": "Major", "framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}""",
               "Microsoft.NETCore.App 9.0.1",
               TestName = "one framework in both files is reconciled")>]
    [<TestCase("""{"runtimeOptions": {"rollForward": "LatestPatch", "framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}""",
               """{"runtimeOptions": {"rollForward": "LatestMajor", "framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}""",
               "Microsoft.NETCore.App 8.0.1",
               TestName = "one framework in both files takes the narrower range")>]
    [<TestCase("""{"runtimeOptions": {"framework": {"name": "Microsoft.NETCore.App", "version": "9.0.0"}}}""",
               """{"runtimeOptions": {"framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}""",
               "InvalidDataException",
               TestName = "one framework in both files which cannot be reconciled is invalid")>]
    // Each reference replaces the other, so that hostfxr restarts until it gives up.
    [<TestCase("""{"runtimeOptions": {"framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0+b"}}}""",
               """{"runtimeOptions": {"framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0+a"}}}""",
               "InvalidDataException",
               TestName = "one framework in both files, differing in build metadata, is invalid")>]
    [<TestCase("""{"runtimeOptions": {"framework": {"name": "Microsoft.NETCore.App", "version": "9.0.0"}}}""",
               """{"runtimeOptions": {"frameworks": [{"name": "Microsoft.NETCore.App", "version": "9.0.0"}, {"name": "Microsoft.AspNetCore.App", "version": "9.0.0"}]}}""",
               "Microsoft.AspNetCore.App 9.0.1,Microsoft.NETCore.App 9.0.1",
               TestName = "one framework in both files comes where the runtimeconfig.json names it")>]
    [<TestCase("""{"runtimeOptions": {"frameworks": [{"name": "Microsoft.NETCore.App", "version": "8.0.0"}]}}""",
               """{"runtimeOptions": {"framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}""",
               "InvalidDataException",
               TestName = "a frameworks array may not name a dev framework")>]
    [<TestCase("""{"runtimeOptions": {}}""",
               """{"runtimeOptions": {"framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}, "frameworks": [{"name": "Microsoft.NETCore.App", "version": "8.0.0"}]}}""",
               "Microsoft.NETCore.App 8.0.1",
               TestName = "a dev file which fails keeps the references it read first")>]
    [<TestCase("""{"runtimeOptions": {"includedFrameworks": []}}""",
               """{"runtimeOptions": {"framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}""",
               "InvalidDataException",
               TestName = "a dev framework rules out includedFrameworks")>]
    [<TestCase("""{"runtimeOptions": {"framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}""",
               """{"runtimeOptions": {"includedFrameworks": [{"name": "Microsoft.NETCore.App", "version": "8.0.0"}]}}""",
               "Microsoft.NETCore.App 8.0.1",
               TestName = "dev includedFrameworks do not make an application self-contained")>]
    [<TestCase("""{"runtimeOptions": {"rollForward": "Major", "framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}""",
               """{"runtimeOptions": {"applyPatches": true}}""",
               "InvalidDataException",
               TestName = "a dev applyPatches conflicts with a rollForward")>]
    [<TestCase("""{"runtimeOptions": {"framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}""",
               """{"runtimeOptions": {"applyPatches": true}}""",
               "NotSupportedException",
               TestName = "a dev applyPatches is refused")>]
    [<TestCase("""{"runtimeOptions": {"framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}""",
               """{"runtimeOptions": {"rollForwardOnNoCandidateFx": 2}}""",
               "NotSupportedException",
               TestName = "a dev rollForwardOnNoCandidateFx is refused")>]
    [<TestCase("""{"runtimeOptions": {}}""",
               """{"runtimeOptions": {"framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0", "rollForward": "Major"}}}""",
               "NotSupportedException",
               TestName = "a dev reference's own rollForward is refused")>]
    [<TestCase("""{"runtimeOptions": {"framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}""",
               """{"runtimeOptions": { /* a comment */ "rollForward": "LatestMajor"}}""",
               "Microsoft.NETCore.App 9.0.1",
               TestName = "a dev file may hold comments")>]
    [<TestCase("""{"runtimeOptions": {"framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}""",
               """{"runtimeOptions": {"rollForward": "LatestMajor"}, "runtimeOptions": {}}""",
               "Microsoft.NETCore.App 9.0.1",
               TestName = "of two equal names in a dev file the first counts")>]
    [<TestCase("""{"runtimeOptions": {"framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}""",
               """{"runtimeOptions": {"additionalProbingPaths": ["/nonexistent"]}}""",
               "Microsoft.NETCore.App 8.0.1",
               TestName = "a dev file as the SDK writes it changes nothing")>]
    let ``the runtimeconfig.dev.json counts in resolution`` (config : string, devConfig : string, expected : string) =
        use root = new FakeRoot ()
        root.PopulateRaw flatMajors (Text.Encoding.UTF8.GetBytes config)
        root.WriteAppDevConfig devConfig

        let resolved = resolveOurs root.Muxer root.AppDll None None

        match outcomeOf resolved with
        | Choice1Of2 frameworks -> String.concat "," frameworks
        | Choice2Of2 ty -> ty.Name
        |> shouldEqual expected

        // No framework names a base, so `SelectForDll` lists the same.
        match withHostEnv None None (fun () -> selectOursInOrder root.Muxer root.AppDll) with
        | Ok frameworks -> String.concat "," frameworks
        | Error e -> e.GetType().Name
        |> shouldEqual expected

        if expected <> nameof NotSupportedException then
            assertAgrees (runHost root.Muxer root.AppDll None None) resolved

    /// hostfxr reads a framework's runtimeconfig.dev.json too, even where it has no runtimeconfig.json: the frameworks
    /// it names are base frameworks, and its `rollForward` is their default.
    [<TestCase("-",
               """{"runtimeOptions": {"framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}""",
               "8.0.1",
               TestName = "a framework's dev file alone names a base")>]
    [<TestCase("""{"runtimeOptions": {"framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}""",
               """{"runtimeOptions": {"rollForward": "LatestMajor"}}""",
               "9.0.1",
               TestName = "a framework's dev file sets the policy for its base")>]
    let ``a framework's runtimeconfig.dev.json counts in resolution``
        (config : string, devConfig : string, expectedBase : string)
        =
        use root = new FakeRoot ()

        let contoso =
            {
                Name = "Contoso.App"
                Version = "9.0.1"
                Config =
                    if config = "-" then
                        FrameworkConfig.Absent
                    else
                        FrameworkConfig.Raw config
            }

        """{"runtimeOptions": {"tfm": "net8.0", "framework": {"name": "Contoso.App", "version": "9.0.0"}}}"""
        |> Text.Encoding.UTF8.GetBytes
        |> root.PopulateRaw (contoso :: flatMajors)

        root.WriteFrameworkDevConfig contoso.Name contoso.Version devConfig

        let ours = resolveOurs root.Muxer root.AppDll None None
        assertAgrees (runHost root.Muxer root.AppDll None None) ours

        outcomeOf ours
        |> shouldEqual (Choice1Of2 [ "Contoso.App 9.0.1" ; $"%s{netCore} %s{expectedBase}" ])

    /// A runtimeconfig.json or runtimeconfig.dev.json over `versions`, with any of a `rollForward`, a `framework`, a
    /// `frameworks` and, rarely, an `includedFrameworks`: more ways of naming frameworks than hostfxr allows.
    let private genOptions (versions : Map<string, string list>) : Gen<string> =
        let array (refs : (string * string) list) : JsonNode =
            JsonArray (refs |> List.map reference |> Array.ofList)

        let sometimes (present : int) (absent : int) (gen : Gen<string * JsonNode>) : Gen<(string * JsonNode) list> =
            Gen.frequency [ present, gen |> Gen.map List.singleton ; absent, Gen.constant [] ]

        gen {
            let! rollForward = genOptionalPolicy

            let! single =
                genReferences versions 1 1
                |> Gen.map (fun refs -> "framework", reference (List.exactlyOne refs))
                |> sometimes 1 1

            let! several =
                genReferences versions 0 2
                |> Gen.map (fun refs -> "frameworks", array refs)
                |> sometimes 1 2

            let! included =
                genReferences versions 0 1
                |> Gen.map (fun refs -> "includedFrameworks", array refs)
                |> sometimes 1 15

            return runtimeConfig rollForward (single @ several @ included)
        }

    /// Applications and installed frameworks which each have a runtimeconfig.dev.json as arbitrary as their
    /// runtimeconfig.json. `ResolveFrameworksForDll` must answer as hostfxr does; and so must `SelectForDll`, in
    /// hostfxr's order, where no framework names a base.
    [<TestCase true>]
    [<TestCase false>]
    let ``every resolution with runtimeconfig.dev.json files agrees with hostfxr's`` (frameworksNameBases : bool) =
        use root = new FakeRoot ()
        let mutable changedByDev = 0
        let mutable resolved = 0

        let property
            (
                installed : (Installed * string option) list,
                config : string,
                devConfig : string,
                rollForward : string option,
                toPrerelease : string option
            )
            =
            root.PopulateRaw (List.map fst installed) (Text.Encoding.UTF8.GetBytes config)

            let ours () =
                resolveOurs root.Muxer root.AppDll rollForward toPrerelease

            let withoutDev = ours ()

            root.WriteAppDevConfig devConfig

            for fx, dev in installed do
                dev |> Option.iter (root.WriteFrameworkDevConfig fx.Name fx.Version)

            let host = runHost root.Muxer root.AppDll rollForward toPrerelease
            let withDev = ours ()

            match host with
            | HostOutcome.Resolved (_ :: _) ->
                resolved <- resolved + 1

                if outcomeOf withDev <> outcomeOf withoutDev then
                    changedByDev <- changedByDev + 1
            | HostOutcome.Resolved []
            | HostOutcome.Failed _ -> ()

            try
                assertAgrees host withDev

                if not frameworksNameBases then
                    let selected =
                        withHostEnv rollForward toPrerelease (fun () -> selectOursInOrder root.Muxer root.AppDll)

                    match host, selected with
                    | HostOutcome.Resolved frameworks, Ok selected ->
                        selected
                        |> shouldEqual (frameworks |> List.map (fun (name, version, _) -> $"%s{name} %s{version}"))
                    // It lists the frameworks it finds. hostfxr may find one missing before it comes to two references
                    // which cannot both be satisfied.
                    | HostOutcome.Failed code, Ok _ -> code |> shouldEqual frameworkMissingFailure
                    | HostOutcome.Failed _, Error (:? InvalidDataException) -> ()
                    | _, Error e -> failwith $"SelectForDll threw %O{e}"
            with e ->
                failwith
                    $"Disagreement for DOTNET_ROLL_FORWARD=%A{rollForward}, DOTNET_ROLL_FORWARD_TO_PRERELEASE=%A{toPrerelease}\napp: %s{config}\ndev: %s{devConfig}\ninstalled: %A{installed}\nhost: %A{host}\n%s{e.Message}"

        let gen =
            gen {
                let! versions = genInstalledVersions

                let! installed =
                    if frameworksNameBases then
                        genInstalled versions
                        |> Gen.bind (
                            List.map (fun fx ->
                                Gen.frequency [ 1, genOptions versions |> Gen.map Some ; 2, Gen.constant None ]
                                |> Gen.map (fun dev -> fx, dev)
                            )
                            >> Gen.sequenceToList
                        )
                    else
                        [
                            for KeyValue (name, versions) in versions do
                                for version in versions do
                                    {
                                        Name = name
                                        Version = version
                                        Config = FrameworkConfig.Absent
                                    },
                                    None
                        ]
                        |> Gen.constant

                let! config = genOptions versions
                let! devConfig = genOptions versions
                let! rollForward = Gen.frequency [ 5, Gen.constant None ; 1, Gen.map Some genPolicy ]
                let! toPrerelease = Gen.frequency [ 4, Gen.constant None ; 1, Gen.constant (Some "1") ]
                return installed, config, devConfig, rollForward, toPrerelease
            }

        Check.One (Config.QuickThrowOnFailure.WithMaxTest 300, Prop.forAll (Arb.fromGen gen) property)

        TestContext.Out.WriteLine $"non-empty resolutions: %d{resolved}; changed by a dev file: %d{changedByDev}"
        resolved |> shouldBeGreaterThan 40
        changedByDev |> shouldBeGreaterThan 25

    /// `SelectForDll` reads the application as `ResolveFrameworksForDll` does, from where it finds it to the settings
    /// it refuses. Each case is a directory holding `app.runtimeconfig.json` and `app.runtimeconfig.dev.json` (each
    /// absent where "-"), with `DOTNET_ROLL_FORWARD_ON_NO_CANDIDATE_FX` set as given, and states what `SelectForDll`
    /// does with `app.dll` there: the frameworks it lists, or the exception.
    [<TestCase("-",
               """{"runtimeOptions": {"rollForward": "Major"}}""",
               "-",
               "FileNotFoundException",
               TestName = "SelectForDll finds no runtimeconfig.json whatever the dev file says")>]
    [<TestCase("""{"runtimeOptions": {"rollForward": "LatestMajor", "framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}""",
               """{"runtimeOptions": {"tfm": "net18446744073709551616.0"}}""",
               "-",
               "NotSupportedException",
               TestName = "SelectForDll refuses a tfm whose major version overflows hostfxr's stoul")>]
    [<TestCase("""{"runtimeOptions": {"tfm": "net18446744073709551616.0", "rollForward": "LatestMajor", "includedFrameworks": []}}""",
               "-",
               "-",
               "",
               TestName = "SelectForDll reads no tfm of an application which is not framework-dependent")>]
    [<TestCase("""{"runtimeOptions": {"tfm": "net8.0", "rollForward": "LatestMajor", "framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}""",
               "-",
               "2",
               "NotSupportedException",
               TestName = "SelectForDll refuses DOTNET_ROLL_FORWARD_ON_NO_CANDIDATE_FX")>]
    let ``SelectForDll reads the application as ResolveFrameworksForDll does``
        (config : string, devConfig : string, rollForwardOnNoCandidate : string, expected : string)
        =
        use dir = new TempDir ()
        let appDll = Path.Combine (dir.Path, "app.dll")
        File.WriteAllText (appDll, "not an assembly")

        for name, contents in [ "app.runtimeconfig.json", config ; "app.runtimeconfig.dev.json", devConfig ] do
            if contents <> "-" then
                File.WriteAllText (Path.Combine (dir.Path, name), contents)

        // withHostEnv clears DOTNET_ROLL_FORWARD_ON_NO_CANDIDATE_FX, and restores it afterwards.
        let ours =
            withHostEnv
                None
                None
                (fun () ->
                    if rollForwardOnNoCandidate <> "-" then
                        Environment.SetEnvironmentVariable (
                            "DOTNET_ROLL_FORWARD_ON_NO_CANDIDATE_FX",
                            rollForwardOnNoCandidate
                        )

                    selectOurs realMuxer appDll
                )

        ours |> shouldEqual expected

    /// `RuntimeConfigPathForDll` names the file `SelectForDll` reads, so it too follows a symbolic link to the DLL.
    [<Test>]
    let ``RuntimeConfigPathForDll follows a symbolic link to the DLL`` () =
        use target = new TempDir ()
        let dll = Path.Combine (target.Path, "real.dll")
        File.WriteAllText (dll, "not an assembly")
        use elsewhere = new TempDir ()
        let link = Path.Combine (elsewhere.Path, "alias.dll")
        File.CreateSymbolicLink (link, dll) |> ignore<FileSystemInfo>

        DotnetRuntime.RuntimeConfigPathForDll link
        |> canonical
        |> shouldEqual (Path.Combine (target.Path, "real.runtimeconfig.json"))

    /// A DLL which does not exist is named in its directory as realpath resolves that directory, so a `..` after a
    /// link steps up from where the link leads.
    [<Test>]
    let ``RuntimeConfigPathForDll resolves the directory of a DLL which does not exist`` () =
        use outer = new TempDir ()
        let sub = Path.Combine (outer.Path, "store", "sub")
        Directory.CreateDirectory sub |> ignore<DirectoryInfo>
        use elsewhere = new TempDir ()
        let current = Path.Combine (elsewhere.Path, "current")
        Directory.CreateSymbolicLink (current, sub) |> ignore<FileSystemInfo>

        DotnetRuntime.RuntimeConfigPathForDll (Path.Combine (current, "..", "missing.dll"))
        |> shouldEqual (Path.Combine (outer.Path, "store", "missing.runtimeconfig.json"))

    /// A DLL which does not exist, in a directory which does not exist, is named as given, however it is spelled.
    [<Test>]
    let ``RuntimeConfigPathForDll names a DLL in a missing directory as given`` () =
        use dir = new TempDir ()
        let link = Path.Combine (dir.Path, "link")

        Directory.CreateSymbolicLink (link, Path.Combine (dir.Path, "missing"))
        |> ignore<FileSystemInfo>

        DotnetRuntime.RuntimeConfigPathForDll (Path.Combine (link, "app.dll"))
        |> shouldEqual (Path.Combine (link, "app.runtimeconfig.json"))

        DotnetRuntime.RuntimeConfigPathForDll (Path.Combine (link, ".", "app.dll"))
        |> shouldEqual (Path.Combine (link, "app.runtimeconfig.json"))

    /// A link to a missing `missing/` leads nowhere on every platform, so a DLL so named does not exist, and is named
    /// as given.
    [<Test>]
    let ``RuntimeConfigPathForDll names a DLL linking to nothing with a trailing slash as given`` () =
        use dir = new TempDir ()
        let link = Path.Combine (dir.Path, "alias.dll")
        File.CreateSymbolicLink (link, "missing/") |> ignore<FileSystemInfo>

        DotnetRuntime.RuntimeConfigPathForDll link
        |> shouldEqual (Path.Combine (dir.Path, "alias.runtimeconfig.json"))

    /// `SelectForDll` finds the `dotnet` installation as hostfxr's muxer does, from the muxer's realpath, just as it
    /// finds the application.
    [<Test>]
    let ``SelectForDll finds the muxer through a symbolic link as hostfxr does`` () =
        use root = new FakeRoot ()

        let config =
            """{"runtimeOptions": {"tfm": "net8.0", "framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}"""

        root.PopulateRaw flatMajors (Text.Encoding.UTF8.GetBytes config)
        use elsewhere = new TempDir ()
        let current = Path.Combine (elsewhere.Path, "current")

        Directory.CreateSymbolicLink (current, Path.GetDirectoryName root.AppDll)
        |> ignore<FileSystemInfo>

        let appDll = Path.Combine (current, "..", "app", "app.dll")
        let muxer = Path.Combine (current, "..", "dotnet")

        match runHost root.Muxer root.AppDll None None with
        | HostOutcome.Resolved resolved -> hostSelection resolved |> shouldEqual "Microsoft.NETCore.App 8.0.1"
        | other -> failwith $"expected hostfxr to resolve, got %A{other}"

        withHostEnv None None (fun () -> DotnetRuntime.SelectForDll (appDll, muxer))
        |> Seq.skip 1
        |> Seq.map (fun dir -> Path.GetFileName (canonical dir))
        |> List.ofSeq
        |> shouldEqual [ "8.0.1" ]

    /// An application naming no framework needs no installation to answer for, so `SelectForDll` does not look for
    /// one, as `ResolveFrameworksForDll` does not.
    [<Test>]
    let ``SelectForDll needs no installation for an application naming no framework`` () =
        use dir = new TempDir ()
        let appDll = Path.Combine (dir.Path, "app.dll")
        File.WriteAllText (appDll, "not an assembly")

        File.WriteAllText (
            Path.Combine (dir.Path, "app.runtimeconfig.json"),
            """{"runtimeOptions": {"tfm": "net8.0", "includedFrameworks": []}}"""
        )

        withHostEnv None None (fun () -> selectOurs (Path.Combine (dir.Path, "no-such-dotnet")) appDll)
        |> shouldEqual ""

    /// hostfxr cannot read a FIFO: 7 to 9 cannot find its size, and 10 and later cannot map it. So a FIFO
    /// runtimeconfig.json is invalid and a FIFO runtimeconfig.dev.json is ignored, and here neither is opened, since
    /// opening a FIFO waits for a writer.
    [<TestCase true>]
    [<TestCase false>]
    let ``a runtimeconfig FIFO is read as hostfxr reads it`` (isDev : bool) =
        use dir = new TempDir ()
        let appDll = Path.Combine (dir.Path, "app.dll")
        File.WriteAllText (appDll, "not an assembly")
        let main = Path.Combine (dir.Path, "app.runtimeconfig.json")

        let fifo, contents =
            if isDev then
                File.WriteAllText (main, netCoreReference)
                // Read, this would be refused: a runtimeconfig.dev.json which affects resolution is not modelled.
                Path.Combine (dir.Path, "app.runtimeconfig.dev.json"),
                """{"runtimeOptions": {"rollForward": "Major"}}"""
            else
                main, netCoreReference

        use mkfifo = Process.Start ("mkfifo", [ fifo ])
        mkfifo.WaitForExit ()
        mkfifo.ExitCode |> shouldEqual 0

        /// Run `f`, giving up after `seconds`; a write the reader abandons fails, which is no matter here.
        let bounded (seconds : float) (f : unit -> unit) : bool =
            Threading.Tasks.Task
                .Run(fun () ->
                    try
                        f ()
                    with :? IOException ->
                        ()
                )
                .Wait (TimeSpan.FromSeconds seconds)

        // hostfxr opens the FIFO before it fails to read it, so it needs a writer.
        let writer =
            Threading.Tasks.Task.Run (fun () ->
                try
                    File.WriteAllText (fifo, contents)
                with :? IOException ->
                    ()
            )

        let host = runHost realMuxer appDll None None

        if not (writer.Wait (TimeSpan.FromSeconds 5.0)) then
            bounded 5.0 (fun () -> File.ReadAllText fifo |> ignore<string>) |> ignore<bool>

        let ours =
            Threading.Tasks.Task.Run (fun () ->
                resolveOurs realMuxer appDll None None, withHostEnv None None (fun () -> selectOurs realMuxer appDll)
            )

        let finished = ours.Wait (TimeSpan.FromSeconds 30.0)

        if not finished then
            // Give the read a writer, so that nothing is left waiting.
            bounded 5.0 (fun () -> File.WriteAllText (fifo, contents)) |> ignore<bool>

        finished |> shouldEqual true
        let resolved, selected = ours.Result
        assertAgrees host resolved

        if isDev then
            selected |> shouldContainText netCore
        else
            selected |> shouldEqual "InvalidDataException"

    /// A path ending in `/` names a directory, and a `dotnet` executable is not one: executing it fails (ENOTDIR).
    [<Test>]
    let ``a dotnet path ending in a slash is not a muxer`` () =
        use dir = new TempDir ()
        let appDll = Path.Combine (dir.Path, "app.dll")
        File.WriteAllText (appDll, "not an assembly")
        File.WriteAllText (Path.Combine (dir.Path, "app.runtimeconfig.json"), netCoreReference)

        for resolve in
            [
                fun () ->
                    DotnetRuntime.SelectForDll (appDll, realMuxer + "/")
                    |> ignore<Collections.Generic.IReadOnlyList<string>>
                fun () ->
                    DotnetRuntime.ResolveFrameworksForDll (appDll, realMuxer + "/")
                    |> ignore<Collections.Generic.IReadOnlyList<ResolvedFramework>>
            ] do
            Assert.Throws<FileNotFoundException> (fun () -> withHostEnv None None resolve)
            |> ignore<FileNotFoundException>

    /// The DLL need not exist for `SelectForDll`, and nor need what a symbolic link to it leads to: then the
    /// runtimeconfig is the one beside the path given, named after it.
    [<Test>]
    let ``SelectForDll reads the runtimeconfig beside a link to nothing`` () =
        use dir = new TempDir ()
        let link = Path.Combine (dir.Path, "alias.dll")

        File.CreateSymbolicLink (link, Path.Combine (dir.Path, "missing.dll"))
        |> ignore<FileSystemInfo>

        File.WriteAllText (Path.Combine (dir.Path, "alias.runtimeconfig.json"), netCoreReference)

        withHostEnv None None (fun () -> selectOurs realMuxer link)
        |> shouldContainText netCore

    /// As hostfxr does, `SelectForDll` follows a symbolic link to the DLL, and reads the runtimeconfig files beside
    /// the file it leads to, named after that file.
    [<Test>]
    let ``SelectForDll follows a symbolic link to the DLL`` () =
        use root = new FakeRoot ()

        let config =
            """{"runtimeOptions": {"tfm": "net8.0", "framework": {"name": "Microsoft.NETCore.App", "version": "9.0.0"}}}"""

        root.PopulateRaw flatMajors (Text.Encoding.UTF8.GetBytes config)
        use elsewhere = new TempDir ()
        let link = Path.Combine (elsewhere.Path, "alias.dll")
        File.CreateSymbolicLink (link, root.AppDll) |> ignore<FileSystemInfo>

        // Beside the link, and so read by neither hostfxr nor SelectForDll.
        File.WriteAllText (
            Path.Combine (elsewhere.Path, "alias.runtimeconfig.dev.json"),
            """{"runtimeOptions": {"rollForward": "LatestMajor"}}"""
        )

        match runHost root.Muxer link None None with
        | HostOutcome.Resolved resolved -> hostSelection resolved |> shouldEqual "Microsoft.NETCore.App 9.0.1"
        | other -> failwith $"expected hostfxr to resolve, got %A{other}"

        let dirs =
            withHostEnv None None (fun () -> DotnetRuntime.SelectForDll (link, root.Muxer))

        // The application's directory is the one the link leads to, which hostfxr makes its base directory.
        canonical dirs.[0]
        |> shouldEqual (canonical (Path.GetDirectoryName root.AppDll))

        dirs
        |> Seq.skip 1
        |> Seq.map (fun dir -> Path.GetFileName (canonical dir))
        |> List.ofSeq
        |> shouldEqual [ "9.0.1" ]

    /// realpath steps up from wherever the components before a `..` led, links resolved; it does not collapse
    /// `..` lexically.
    [<Test>]
    let ``a .. after a symbolic link steps up from the link's target`` () =
        use root = new FakeRoot ()

        let config =
            """{"runtimeOptions": {"tfm": "net8.0", "framework": {"name": "Microsoft.NETCore.App", "version": "9.0.0"}}}"""

        root.PopulateRaw (realisticPair [ "9.0.1" ]) (Text.Encoding.UTF8.GetBytes config)
        let appDir = Path.GetDirectoryName root.AppDll

        Directory.CreateDirectory (Path.Combine (appDir, "sub"))
        |> ignore<DirectoryInfo>

        use elsewhere = new TempDir ()

        Directory.CreateSymbolicLink (Path.Combine (elsewhere.Path, "sub"), Path.Combine (appDir, "sub"))
        |> ignore<FileSystemInfo>
        // Lexically this is elsewhere/app.dll, which does not exist; through the link it is the application.
        let viaLink = elsewhere.Path + "/sub/../app.dll"

        let host = runHost root.Muxer viaLink None None
        let ours = resolveOurs root.Muxer viaLink None None
        assertAgrees host ours
        outcomeOf ours |> shouldEqual (Choice1Of2 [ "Microsoft.NETCore.App 9.0.1" ])

    /// hostfxr names the runtimeconfig after the file a link leads to, less its last extension, whatever that is.
    [<Test>]
    let ``a link named .dll may lead to a file with another extension`` () =
        use root = new FakeRoot ()

        let config =
            """{"runtimeOptions": {"tfm": "net8.0", "framework": {"name": "Microsoft.NETCore.App", "version": "9.0.0"}}}"""

        root.PopulateRaw (realisticPair [ "9.0.1" ]) (Text.Encoding.UTF8.GetBytes config)
        let appDir = Path.GetDirectoryName root.AppDll
        File.Move (root.AppDll, Path.Combine (appDir, "app.bin"))
        use elsewhere = new TempDir ()
        let link = Path.Combine (elsewhere.Path, "alias.dll")

        File.CreateSymbolicLink (link, Path.Combine (appDir, "app.bin"))
        |> ignore<FileSystemInfo>

        let host = runHost root.Muxer link None None
        let ours = resolveOurs root.Muxer link None None
        assertAgrees host ours
        outcomeOf ours |> shouldEqual (Choice1Of2 [ "Microsoft.NETCore.App 9.0.1" ])

    /// rapidjson rejects a number too big for a double wherever it is, even in a property nobody reads. This one is
    /// spelled without an exponent; one with a large exponent is refused rather than modelled.
    [<Test>]
    let ``a number too big for a double is invalid`` () =
        let tooBig = "1" + String.replicate 400 "0"

        let config =
            $"""{{"runtimeOptions": {{"tfm": "net8.0", "unused": %s{tooBig}, "framework": {{"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}}}}"""

        agreesForRawConfig twoMajors (Text.Encoding.UTF8.GetBytes config) None
        |> snd
        |> outcomeOf
        |> shouldEqual (Choice2Of2 typeof<InvalidDataException>)

    /// rapidjson sets no depth limit, where System.Text.Json's default is 64.
    [<Test>]
    let ``deep nesting is not a parse failure`` () =
        let deep = String.replicate 75 "[" + String.replicate 75 "]"

        let config =
            $"""{{"runtimeOptions": {{"tfm": "net8.0", "unused": %s{deep}, "framework": {{"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}}}}"""

        agreesForRawConfig twoMajors (Text.Encoding.UTF8.GetBytes config) None
        |> snd
        |> outcomeOf
        |> shouldEqual (Choice1Of2 [ "Microsoft.NETCore.App 8.0.1" ])

    /// hostfxr breaks a tie between versions differing only in build metadata by `readdir` order, which the
    /// installation's listing does not preserve, so there is no answer to give.
    [<Test>]
    let ``a tie in build metadata is refused`` () =
        use root = new FakeRoot ()

        let installed =
            [ "9.0.1+a" ; "9.0.1+b" ]
            |> List.map (fun v ->
                {
                    Name = netCore
                    Version = v
                    Config = FrameworkConfig.Present (None, [])
                }
            )

        let config =
            """{"runtimeOptions": {"tfm": "net8.0", "framework": {"name": "Microsoft.NETCore.App", "version": "9.0.0"}}}"""

        root.PopulateRaw installed (Text.Encoding.UTF8.GetBytes config)

        match resolveOurs root.Muxer root.AppDll None None with
        | Error (:? NotSupportedException) -> ()
        | other -> failwith $"expected NotSupportedException, got %A{other}"

    /// hostfxr copies a framework's name and version out as C strings, so it reads each up to any NUL.
    [<Test>]
    let ``a framework's name and version are read up to a NUL`` () =
        use root = new FakeRoot ()

        let config =
            """{"runtimeOptions": {"tfm": "net8.0", "rollForward": "LatestMajor", "framework": {"name": "Microsoft.NETCore.App\u0000suffix", "version": "8.0.0\u0000suffix"}}}"""

        root.PopulateRaw flatMajors (Text.Encoding.UTF8.GetBytes config)
        let ours = resolveOurs root.Muxer root.AppDll None None

        match ours with
        | Ok frameworks -> frameworks |> List.map (fun (name, _, _) -> name) |> shouldEqual [ netCore ]
        | Error e -> failwith $"expected a resolution, got %O{e}"

        assertAgrees (runHost root.Muxer root.AppDll None None) ours

    /// Whether hostfxr honours DOTNET_DISABLE_RUNTIME_VERSIONS depends on its version, and the installation is listed
    /// by this process's hostfxr, which need not be the one `dotnet` loads.
    [<Test>]
    let ``DOTNET_DISABLE_RUNTIME_VERSIONS is refused`` () =
        use dir = new TempDir ()
        let appDll = Path.Combine (dir.Path, "app.dll")
        File.WriteAllText (appDll, "not an assembly")
        File.WriteAllText (Path.Combine (dir.Path, "app.runtimeconfig.json"), netCoreReference)
        let name = "DOTNET_DISABLE_RUNTIME_VERSIONS"
        let previous = Environment.GetEnvironmentVariable name

        try
            Environment.SetEnvironmentVariable (name, "1.2.3")

            Assert.Throws<NotSupportedException> (fun () ->
                DotnetRuntime.ResolveFrameworksForDll (appDll, realMuxer) |> ignore
            )
            |> ignore
        finally
            Environment.SetEnvironmentVariable (name, previous)

    /// realpath fails on a path through a component which does not exist, even if a `..` follows it, and hostfxr
    /// then reports the application missing.
    [<Test>]
    let ``a .. after a missing directory does not reach the application`` () =
        use root = new FakeRoot ()

        let config =
            """{"runtimeOptions": {"tfm": "net8.0", "framework": {"name": "Microsoft.NETCore.App", "version": "9.0.0"}}}"""

        root.PopulateRaw (realisticPair [ "9.0.1" ]) (Text.Encoding.UTF8.GetBytes config)
        let viaMissing = Path.GetDirectoryName root.AppDll + "/missing/../app.dll"

        match runHost root.Muxer viaMissing None None, resolveOurs root.Muxer viaMissing None None with
        | HostOutcome.Failed _, Error (:? FileNotFoundException) -> ()
        | host, ours -> failwith $"expected both to find no application, got %A{host} and %A{ours}"

    /// rapidjson rejects a string holding an unpaired surrogate escape, even in a property nobody reads.
    [<Test>]
    let ``an unpaired surrogate escape is invalid`` () =
        let config =
            """{"runtimeOptions": {"tfm": "net8.0", "unused": "\uD800", "framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}"""

        agreesForRawConfig twoMajors (Text.Encoding.UTF8.GetBytes config) None
        |> snd
        |> outcomeOf
        |> shouldEqual (Choice2Of2 typeof<InvalidDataException>)

    /// rapidjson refuses a positive exponent past 308 (less any fraction digits) as it reads it, before it looks at
    /// the significand, so even zero is too big for a double when spelled `0e309`.
    [<Test>]
    let ``a number with a large exponent is invalid even when it is zero`` () =
        let config =
            """{"runtimeOptions": {"tfm": "net8.0", "unused": 0e309, "framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}"""

        agreesForRawConfig twoMajors (Text.Encoding.UTF8.GetBytes config) None
        |> snd
        |> outcomeOf
        |> shouldEqual (Choice2Of2 typeof<InvalidDataException>)

    /// hostfxr takes the name after the last `/` or `\`, on every platform, to name the runtimeconfig.
    [<Test>]
    let ``a backslash in the DLL's name separates as hostfxr separates it`` () =
        use root = new FakeRoot ()

        let config =
            """{"runtimeOptions": {"tfm": "net8.0", "framework": {"name": "Microsoft.NETCore.App", "version": "9.0.0"}}}"""

        root.PopulateRaw (realisticPair [ "9.0.1" ]) (Text.Encoding.UTF8.GetBytes config)
        let appDir = Path.GetDirectoryName root.AppDll
        let odd = Path.Combine (appDir, "pre\\app.dll")
        File.Move (root.AppDll, odd)
        // A runtimeconfig under the whole name too, which hostfxr does not read.
        File.WriteAllText (
            Path.Combine (appDir, "pre\\app.runtimeconfig.json"),
            """{"runtimeOptions": {"tfm": "net8.0", "framework": {"name": "Microsoft.AspNetCore.App", "version": "9.0.0"}}}"""
        )

        let host = runHost root.Muxer odd None None
        let ours = resolveOurs root.Muxer odd None None
        assertAgrees host ours
        outcomeOf ours |> shouldEqual (Choice1Of2 [ "Microsoft.NETCore.App 9.0.1" ])

    /// On the exact path hostfxr asks only whether `<name>.deps.json` exists, and a directory of that name does.
    [<Test>]
    let ``Disable accepts any entry named as the deps.json`` () =
        use root = new FakeRoot ()

        let config =
            """{"runtimeOptions": {"tfm": "net8.0", "rollForward": "Disable", "framework": {"name": "Microsoft.NETCore.App", "version": "9.0.1"}}}"""

        root.PopulateRaw (realisticPair [ "9.0.1" ]) (Text.Encoding.UTF8.GetBytes config)

        let deps =
            Path.Combine (Path.GetDirectoryName root.Muxer, "shared", netCore, "9.0.1", netCore + ".deps.json")

        File.Delete deps
        Directory.CreateDirectory deps |> ignore<DirectoryInfo>

        let host = runHost root.Muxer root.AppDll None None
        let ours = resolveOurs root.Muxer root.AppDll None None
        assertAgrees host ours

    /// A link whose target runs through a missing directory leads nowhere, even if a `..` follows that directory.
    [<Test>]
    let ``a link through a missing directory does not reach the application`` () =
        use root = new FakeRoot ()

        let config =
            """{"runtimeOptions": {"tfm": "net8.0", "framework": {"name": "Microsoft.NETCore.App", "version": "9.0.0"}}}"""

        root.PopulateRaw (realisticPair [ "9.0.1" ]) (Text.Encoding.UTF8.GetBytes config)
        let appDir = Path.GetDirectoryName root.AppDll
        let sub = Path.Combine (appDir, "sub")
        // Inside `sub`, so that collapsing the target's `..` lexically from the wrong place would find it.
        let other = Path.Combine (sub, "other")
        Directory.CreateDirectory other |> ignore<DirectoryInfo>
        File.Move (root.AppDll, Path.Combine (other, "target.dll"))
        File.Move (Path.Combine (appDir, "app.runtimeconfig.json"), Path.Combine (other, "target.runtimeconfig.json"))
        let link = Path.Combine (sub, "app.dll")

        File.CreateSymbolicLink (link, "missing/../../other/target.dll")
        |> ignore<FileSystemInfo>

        match runHost root.Muxer link None None, resolveOurs root.Muxer link None None with
        | HostOutcome.Failed _, Error (:? FileNotFoundException) -> ()
        | host, ours -> failwith $"expected both to find no application, got %A{host} and %A{ours}"

    /// A framework's runtimeconfig which is a link to nothing does not exist to hostfxr, so the framework has no
    /// base.
    [<Test>]
    let ``a framework runtimeconfig linking to nothing is absent`` () =
        use root = new FakeRoot ()

        let config =
            """{"runtimeOptions": {"tfm": "net8.0", "framework": {"name": "Microsoft.NETCore.App", "version": "9.0.0"}}}"""

        let installed =
            [
                {
                    Name = netCore
                    Version = "9.0.1"
                    Config = FrameworkConfig.Absent
                }
            ]

        root.PopulateRaw installed (Text.Encoding.UTF8.GetBytes config)

        let fxConfig =
            Path.Combine (Path.GetDirectoryName root.Muxer, "shared", netCore, "9.0.1", netCore + ".runtimeconfig.json")

        File.CreateSymbolicLink (fxConfig, "nothing-here.json")
        |> ignore<FileSystemInfo>

        let host = runHost root.Muxer root.AppDll None None
        let ours = resolveOurs root.Muxer root.AppDll None None
        assertAgrees host ours
        outcomeOf ours |> shouldEqual (Choice1Of2 [ "Microsoft.NETCore.App 9.0.1" ])

    /// rapidjson rejects a significand too big for a double before applying the exponent which would bring it back.
    [<Test>]
    let ``a significand too big for a double is invalid even with a compensating exponent`` () =
        let number = String.replicate 310 "9" + "e-10"

        let config =
            $"""{{"runtimeOptions": {{"tfm": "net8.0", "unused": %s{number}, "framework": {{"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}}}}"""

        agreesForRawConfig twoMajors (Text.Encoding.UTF8.GetBytes config) None
        |> snd
        |> outcomeOf
        |> shouldEqual (Choice2Of2 typeof<InvalidDataException>)

    /// rapidjson ends a `//` comment only at a line feed, so a lone carriage return does not end one: here the
    /// `framework` property is inside the comment, and the application is self-contained.
    [<Test>]
    let ``a lone carriage return does not end a comment`` () =
        let config =
            "{\"runtimeOptions\": {\"tfm\": \"net8.0\" // c\r, \"framework\": {\"name\": \"Microsoft.NETCore.App\", \"version\": \"8.0.0\"}\n}}"

        agreesForRawConfig twoMajors (Text.Encoding.UTF8.GetBytes config) None
        |> snd
        |> outcomeOf
        |> shouldEqual (Choice1Of2 [])

    /// hostfxr reads a framework name as part of a path, so a name which is a path finds whatever it leads to.
    [<Test>]
    let ``a framework name which is a path is refused`` () =
        let config =
            """{"runtimeOptions": {"tfm": "net8.0", "rollForward": "LatestMajor", "framework": {"name": "./Microsoft.NETCore.App", "version": "8.0.0"}}}"""

        match refusal config None with
        | :? NotSupportedException -> ()
        | e -> failwith $"expected NotSupportedException, got %O{e}"

    /// hostfxr off Windows copies a string's bytes without checking that they are UTF-8, so a string which is not
    /// UTF-8, in a property nobody reads, does not matter. (On Windows it converts strings to UTF-16 as it parses, and
    /// such a file is invalid; these tests do not run there.)
    [<Test>]
    let ``a string which is not UTF-8 is read off Windows`` () =
        let before =
            Text.Encoding.UTF8.GetBytes """{"runtimeOptions": {"tfm": "net8.0", "unused": "x"""

        let after =
            Text.Encoding.UTF8.GetBytes """", "framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}"""

        agreesForRawConfig twoMajors (Array.concat [ before ; [| 0xFFuy |] ; after ]) None
        |> snd
        |> outcomeOf
        |> shouldEqual (Choice1Of2 [ "Microsoft.NETCore.App 8.0.1" ])

    /// A framework name which is not UTF-8 is part of a path hostfxr looks up byte for byte, which is not modelled.
    [<Test>]
    let ``a framework name which is not UTF-8 is refused`` () =
        use dir = new TempDir ()
        let appDll = Path.Combine (dir.Path, "app.dll")
        File.WriteAllText (appDll, "not an assembly")

        let before =
            Text.Encoding.UTF8.GetBytes
                """{"runtimeOptions": {"tfm": "net8.0", "framework": {"name": "Microsoft.NETCore.App"""

        let after = Text.Encoding.UTF8.GetBytes """", "version": "8.0.0"}}}"""

        File.WriteAllBytes (
            Path.Combine (dir.Path, "app.runtimeconfig.json"),
            Array.concat [ before ; [| 0xFFuy |] ; after ]
        )

        match
            withHostEnv
                None
                None
                (fun () ->
                    try
                        Ok (DotnetRuntime.ResolveFrameworksForDll (appDll, realMuxer))
                    with e ->
                        Error e
                )
        with
        | Error (:? NotSupportedException) -> ()
        | other -> failwith $"expected NotSupportedException, got %A{other}"

    /// hostfxr finds a runtimeconfig through realpath, which follows a link's `..` from the link's target rather
    /// than collapsing it lexically. Here ASP.NET Core's runtimeconfig is a link to `link/../config.json`, where
    /// `link` leads to `one/two`, so the file is `one/config.json`; reading it as absent would drop the base framework.
    [<Test>]
    let ``a runtimeconfig reached through a link and .. is found`` () =
        use root = new FakeRoot ()

        let installed =
            [
                {
                    Name = netCore
                    Version = "9.0.1"
                    Config = FrameworkConfig.Present (None, [])
                }
                {
                    Name = aspNetCore
                    Version = "9.0.1"
                    Config = FrameworkConfig.Absent
                }
            ]

        let config =
            """{"runtimeOptions": {"tfm": "net8.0", "framework": {"name": "Microsoft.AspNetCore.App", "version": "9.0.0"}}}"""

        root.PopulateRaw installed (Text.Encoding.UTF8.GetBytes config)

        let fxDir =
            Path.Combine (Path.GetDirectoryName root.Muxer, "shared", aspNetCore, "9.0.1")

        Directory.CreateDirectory (Path.Combine (fxDir, "one", "two"))
        |> ignore<DirectoryInfo>

        File.WriteAllText (
            Path.Combine (fxDir, "one", "config.json"),
            """{"runtimeOptions": {"rollForward": "LatestPatch", "framework": {"name": "Microsoft.NETCore.App", "version": "9.0.1"}}}"""
        )

        Directory.CreateSymbolicLink (Path.Combine (fxDir, "link"), "one/two")
        |> ignore<FileSystemInfo>

        File.CreateSymbolicLink (Path.Combine (fxDir, aspNetCore + ".runtimeconfig.json"), "link/../config.json")
        |> ignore<FileSystemInfo>

        let host = runHost root.Muxer root.AppDll None None
        let ours = resolveOurs root.Muxer root.AppDll None None
        assertAgrees host ours

        outcomeOf ours
        |> shouldEqual (Choice1Of2 [ "Microsoft.AspNetCore.App 9.0.1" ; "Microsoft.NETCore.App 9.0.1" ])

    /// rapidjson continues a `//` comment past U+2028 and U+2029 to the line feed.
    [<TestCase("\u2028")>]
    [<TestCase("\u2029")>]
    let ``a line or paragraph separator does not end a comment`` (separator : string) =
        use root = new FakeRoot ()

        let config =
            "{\"runtimeOptions\": {\"tfm\": \"net8.0\", // a comment"
            + separator
            + " still the comment\n\"framework\": {\"name\": \"Microsoft.NETCore.App\", \"version\": \"9.0.0\"}}}"

        root.PopulateRaw (realisticPair [ "9.0.1" ]) (Text.Encoding.UTF8.GetBytes config)

        let host = runHost root.Muxer root.AppDll None None
        let ours = resolveOurs root.Muxer root.AppDll None None
        assertAgrees host ours
        outcomeOf ours |> shouldEqual (Choice1Of2 [ "Microsoft.NETCore.App 9.0.1" ])

    /// hostfxr stops reading after the first value, so bytes after it, however malformed, do not matter.
    [<TestCase(0xFF)>]
    [<TestCase(0x0D)>]
    let ``bytes after the first value do not matter`` (trailing : int) =
        let config =
            """{"runtimeOptions": {"tfm": "net8.0", "framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}"""

        let bytes =
            Array.append (Text.Encoding.UTF8.GetBytes config) [| byte trailing ; byte ' ' |]

        agreesForRawConfig twoMajors bytes None
        |> snd
        |> outcomeOf
        |> shouldEqual (Choice1Of2 [ "Microsoft.NETCore.App 8.0.1" ])

    /// realpath follows `..` in the muxer's path from a link's target, as for the DLL's, so the installation is the
    /// one the muxer at that path actually is: here `current/../dotnet` with `current` leading into the root.
    [<Test>]
    let ``a .. after a link in the dotnet path finds the root it leads to`` () =
        use root = new FakeRoot ()

        let config =
            """{"runtimeOptions": {"tfm": "net8.0", "framework": {"name": "Microsoft.NETCore.App", "version": "9.0.0"}}}"""

        root.PopulateRaw (realisticPair [ "9.0.1" ]) (Text.Encoding.UTF8.GetBytes config)
        let rootDir = Path.GetDirectoryName root.Muxer

        Directory.CreateDirectory (Path.Combine (rootDir, "sub"))
        |> ignore<DirectoryInfo>

        use elsewhere = new TempDir ()

        Directory.CreateSymbolicLink (Path.Combine (elsewhere.Path, "current"), Path.Combine (rootDir, "sub"))
        |> ignore<FileSystemInfo>

        // Lexically this is elsewhere/dotnet, which does not exist; through the link it is the root's muxer.
        let viaLink = elsewhere.Path + "/current/../dotnet"

        let host = runHost root.Muxer root.AppDll None None
        let ours = resolveOurs viaLink root.AppDll None None
        assertAgrees host ours
        outcomeOf ours |> shouldEqual (Choice1Of2 [ "Microsoft.NETCore.App 9.0.1" ])

    /// rapidjson's input ends at a raw NUL. One inside the first value (here in a block comment, which
    /// System.Text.Json skips) cuts that value short, so hostfxr finds the runtimeconfig invalid. The escape `\u0000`
    /// in a string, and a NUL after the value, are no such thing.
    [<Test>]
    let ``a raw NUL inside the first value is invalid`` () =
        let withNul (before : string) (after : string) =
            Array.concat
                [
                    Text.Encoding.UTF8.GetBytes before
                    [| 0uy |]
                    Text.Encoding.UTF8.GetBytes after
                ]

        let inComment =
            withNul
                """{"runtimeOptions": {"tfm": "net8.0", /* a"""
                """b */ "framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}"""

        agreesForRawConfig twoMajors inComment None
        |> snd
        |> outcomeOf
        |> shouldEqual (Choice2Of2 typeof<InvalidDataException>)

        let afterValue =
            withNul
                """{"runtimeOptions": {"tfm": "net8.0", "framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}"""
                ""

        agreesForRawConfig twoMajors afterValue None
        |> snd
        |> outcomeOf
        |> shouldEqual (Choice1Of2 [ "Microsoft.NETCore.App 8.0.1" ])

        let escaped =
            Text.Encoding.UTF8.GetBytes
                """{"runtimeOptions": {"tfm": "net8.0", "unused": "a\u0000b", "framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}"""

        agreesForRawConfig twoMajors escaped None
        |> snd
        |> outcomeOf
        |> shouldEqual (Choice1Of2 [ "Microsoft.NETCore.App 8.0.1" ])

    /// realpath gives up (ELOOP) after a platform's limit of links in one resolution, counted across the whole path:
    /// 32 on macOS (MAXSYMLINKS in sys/param.h), 40 on Linux. Past the lower limit this refuses; below it, it
    /// resolves as hostfxr does.
    [<Test>]
    let ``too many links in one path are refused`` () =
        use root = new FakeRoot ()

        let config =
            """{"runtimeOptions": {"tfm": "net8.0", "framework": {"name": "Microsoft.NETCore.App", "version": "9.0.0"}}}"""

        root.PopulateRaw (realisticPair [ "9.0.1" ]) (Text.Encoding.UTF8.GetBytes config)
        let appDir = Path.GetDirectoryName root.AppDll

        // Each link leads back to the application's directory, so `l1/l2/.../ln/app.dll` is the application, reached
        // through n links.
        for i in 1..45 do
            Directory.CreateSymbolicLink (Path.Combine (appDir, $"l%d{i}"), ".")
            |> ignore<FileSystemInfo>

        let through (n : int) =
            appDir
            + "/"
            + String.Join ("/", [ 1..n ] |> List.map (fun i -> $"l%d{i}"))
            + "/app.dll"

        let few = through 20
        let host = runHost root.Muxer few None None
        let ours = resolveOurs root.Muxer few None None
        assertAgrees host ours
        outcomeOf ours |> shouldEqual (Choice1Of2 [ "Microsoft.NETCore.App 9.0.1" ])

        let many = through 45

        match runHost root.Muxer many None None, resolveOurs root.Muxer many None None with
        | HostOutcome.Failed _, Error (:? NotSupportedException) -> ()
        | host, ours -> failwith $"expected hostfxr to find no application and us to refuse, got %A{host} and %A{ours}"

    /// The `dotnet` found without being given (here through WOOFWARE_DOTNET_LOCATOR_DOTNET_EXE) is resolved as
    /// realpath resolves it, exactly as one given explicitly is.
    [<Test>]
    let ``a discovered dotnet path is resolved as an explicit one is`` () =
        use root = new FakeRoot ()

        let config =
            """{"runtimeOptions": {"tfm": "net8.0", "framework": {"name": "Microsoft.NETCore.App", "version": "9.0.0"}}}"""

        root.PopulateRaw (realisticPair [ "9.0.1" ]) (Text.Encoding.UTF8.GetBytes config)
        let rootDir = Path.GetDirectoryName root.Muxer

        Directory.CreateDirectory (Path.Combine (rootDir, "sub"))
        |> ignore<DirectoryInfo>

        use elsewhere = new TempDir ()

        Directory.CreateSymbolicLink (Path.Combine (elsewhere.Path, "current"), Path.Combine (rootDir, "sub"))
        |> ignore<FileSystemInfo>

        let viaLink = elsewhere.Path + "/current/../dotnet"
        let host = runHost root.Muxer root.AppDll None None
        let name = "WOOFWARE_DOTNET_LOCATOR_DOTNET_EXE"
        let previous = Environment.GetEnvironmentVariable name

        let ours =
            try
                Environment.SetEnvironmentVariable (name, viaLink)

                withHostEnv
                    None
                    None
                    (fun () ->
                        try
                            DotnetRuntime.ResolveFrameworksForDll root.AppDll
                            |> Seq.map (fun f -> f.Name, f.Version, f.Directory)
                            |> List.ofSeq
                            |> Ok
                        with e ->
                            Error e
                    )
            finally
                Environment.SetEnvironmentVariable (name, previous)

        assertAgrees host ours
        outcomeOf ours |> shouldEqual (Choice1Of2 [ "Microsoft.NETCore.App 9.0.1" ])

    /// hostfxr truncates a numeric prerelease identifier to 32 bits before comparing, where FxVersion compares it at
    /// full width. So a version with a wider identifier, installed or requested, is refused rather than ranked.
    [<Test>]
    let ``a prerelease identifier wider than 32 bits is refused`` () =
        use root = new FakeRoot ()

        let installed =
            [ "1.0.0-2" ; "1.0.0-4294967297" ]
            |> List.map (fun v ->
                {
                    Name = netCore
                    Version = v
                    Config = FrameworkConfig.Present (None, [])
                }
            )

        let requesting (version : string) =
            Text.Encoding.UTF8.GetBytes (
                $"""{{"runtimeOptions": {{"tfm": "net8.0", "framework": {{"name": "Microsoft.NETCore.App", "version": "%s{version}"}}}}}}"""
            )

        // hostfxr reads 4294967297 as 1, ranks 1.0.0-4294967297 below 1.0.0-2, and takes it; full width takes 1.0.0-2.
        root.PopulateRaw installed (requesting "1.0.0-0")

        match runHost root.Muxer root.AppDll None None, resolveOurs root.Muxer root.AppDll None None with
        | HostOutcome.Resolved (_ :: _), Error (:? NotSupportedException) -> ()
        | host, ours -> failwith $"expected hostfxr to resolve and us to refuse, got %A{host} and %A{ours}"

        root.PopulateRaw [ List.head installed ] (requesting "1.0.0-4294967297")

        match resolveOurs root.Muxer root.AppDll None None with
        | Error (:? NotSupportedException) -> ()
        | other -> failwith $"expected NotSupportedException for a wide requested identifier, got %A{other}"

    /// A link target ending in `/` names a directory. When it is a regular file, glibc's realpath fails (ENOTDIR),
    /// while macOS's resolves it anyway: measured here, hostfxr on macOS runs the application. With no single answer,
    /// such a path is refused.
    [<Test>]
    let ``a link target with a trailing slash naming a file is refused`` () =
        use root = new FakeRoot ()

        let config =
            """{"runtimeOptions": {"tfm": "net8.0", "framework": {"name": "Microsoft.NETCore.App", "version": "9.0.0"}}}"""

        root.PopulateRaw (realisticPair [ "9.0.1" ]) (Text.Encoding.UTF8.GetBytes config)
        let appDir = Path.GetDirectoryName root.AppDll
        File.Move (root.AppDll, Path.Combine (appDir, "real.dll"))
        File.Move (Path.Combine (appDir, "app.runtimeconfig.json"), Path.Combine (appDir, "real.runtimeconfig.json"))
        let link = Path.Combine (appDir, "app.dll")
        File.CreateSymbolicLink (link, "real.dll/") |> ignore<FileSystemInfo>

        match resolveOurs root.Muxer link None None with
        | Error (:? NotSupportedException) -> ()
        | other -> failwith $"expected NotSupportedException, got %A{other}"

    [<Test>]
    let ``a missing DLL is reported`` () =
        use dir = new TempDir ()
        File.WriteAllText (Path.Combine (dir.Path, "app.runtimeconfig.json"), netCoreReference)

        Assert.Throws<FileNotFoundException> (fun () ->
            DotnetRuntime.ResolveFrameworksForDll (Path.Combine (dir.Path, "app.dll"), realMuxer)
            |> ignore
        )
        |> ignore

    [<Test>]
    let ``a missing runtimeconfig is reported`` () =
        use dir = new TempDir ()
        File.WriteAllText (Path.Combine (dir.Path, "app.dll"), "not an assembly")

        Assert.Throws<FileNotFoundException> (fun () ->
            DotnetRuntime.ResolveFrameworksForDll (Path.Combine (dir.Path, "app.dll"), realMuxer)
            |> ignore
        )
        |> ignore
