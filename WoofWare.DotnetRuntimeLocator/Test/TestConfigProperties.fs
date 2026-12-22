namespace WoofWare.DotnetRuntimeLocator.Test

open System
open System.Diagnostics
open System.IO
open System.Text.Json
open System.Threading
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.DotnetRuntimeLocator
open WoofWare.DotnetRuntimeLocator.Test.HostTestSupport

/// `ConfigProperties.Parse`: what the .NET host puts in the runtime's property bag from a runtimeconfig.json's
/// `configProperties`.
///
/// The oracle is the real host. `the real hosts put in the property bag what Parse says they do` launches a probe
/// application under every installed hostfxr, with a generated runtimeconfig.json beside it, and compares what the
/// probe finds in its property bag with what `Parse` says. Most expectations written out by hand below were
/// measured the same way.
[<TestFixture>]
module TestConfigProperties =

    let private utf8 (s : string) : byte[] = Text.Encoding.UTF8.GetBytes s

    /// `ConfigPropertiesResult` as an F# value, which compares structurally.
    type private Read =
        | Properties of Map<string, string>
        | HostWouldReject of string
        | NotReproducible of string

    let private ofResult (result : ConfigPropertiesResult) : Read =
        result.Visit (
            (fun properties -> properties |> Seq.map (fun kvp -> kvp.Key, kvp.Value) |> Map.ofSeq |> Properties),
            (fun reason -> HostWouldReject reason),
            (fun reason -> NotReproducible reason)
        )

    let private readAs (platform : HostPlatform) (file : byte[]) : Read =
        ConfigProperties.Parse (file, DevRuntimeConfig.Absent, null, platform)
        |> ofResult

    /// What both platforms make of `file`, which must agree.
    let private read (file : byte[]) : Read =
        let unix = readAs HostPlatform.Unix file
        readAs HostPlatform.Windows file |> shouldEqual unix
        unix

    let private readOk (json : string) : Map<string, string> =
        match read (utf8 json) with
        | Properties p -> p
        | other -> failwith $"expected properties, but got %A{other}"

    let private notReproducible (json : string) : string =
        match read (utf8 json) with
        | NotReproducible reason -> reason
        | other -> failwith $"expected NotReproducible, but got %A{other}"

    let private rejected (json : string) : string =
        match read (utf8 json) with
        | HostWouldReject reason -> reason
        | other -> failwith $"expected HostWouldReject, but got %A{other}"

    /// A runtimeconfig.json as the SDK writes it, with this `configProperties` body. It rolls forward to the latest
    /// runtime, so that the real hosts can launch it whatever runtime they have.
    let private document (configProperties : string) : string =
        $$"""
        {
          "runtimeOptions": {
            "tfm": "net8.0",
            "rollForward": "LatestMajor",
            "framework": { "name": "Microsoft.NETCore.App", "version": "8.0.0" },
            "configProperties": {{configProperties}}
          }
        }
        """

    /// One property, `P`, with this value.
    let private single (value : string) : string = document $"{{ \"P\": %s{value} }}"

    // ------------------------------------------------------------------
    // Values, as measured.
    // ------------------------------------------------------------------

    /// Measured on hostfxr 8, 9, 10 and 11: a top-level string is passed through decoded, and everything else is
    /// written back out as compact JSON.
    let private measured : (string * string) list =
        [
            "\"hello world\"", "hello world"
            "\"he said \\\"hi\\\"\"", "he said \"hi\""
            "\"a\\\\b\\tc\\nd\"", "a\\b\tc\nd"
            "\"\"", ""
            "\"\\ud83d\\udc36 pawprint\"", "\U0001F436 pawprint"
            "\"a\\u0000b\"", "a"
            "\"\\u0000\"", ""
            "\"é<&>\"", "é<&>"
            "true", "true"
            "false", "false"
            "null", "null"
            "50", "50"
            "-7", "-7"
            "9007199254740993", "9007199254740993"
            "0", "0"
            "-0", "0"
            "-9223372036854775808", "-9223372036854775808"
            "18446744073709551615", "18446744073709551615"
            """[1, "two", true]""", """[1,"two",true]"""
            """{"a": 1, "b": "c"}""", """{"a":1,"b":"c"}"""
            """{ "a" : [ { "b" : "é" } ] }""", """{"a":[{"b":"é"}]}"""
            "[-0, {\"k\": -0}]", """[0,{"k":0}]"""
            "[]", "[]"
            "{}", "{}"
            """{"k": 1, "k": 2}""", """{"k":1,"k":2}"""
            """["é<&>"]""", """["é<&>"]"""
            """{"é<&>": 1}""", """{"é<&>":1}"""
            """["a\"b"]""", """["a\"b"]"""
            """["a\\b"]""", """["a\\b"]"""
            """["a\nb"]""", """["a\nb"]"""
            """["a\u000Bb"]""", """["a\u000Bb"]"""
            """["a\u0001b"]""", """["a\u0001b"]"""
            """["a\u0000b"]""", """["a\u0000b"]"""
            """["a\/b"]""", """["a/b"]"""
            // The host does not escape these, so the expectation holds the characters themselves.
            """["a\u007Fb"]""", "[\"a\u007Fb\"]"
            """["\u2028\u2029\u00A0"]""", "[\"\u2028\u2029\u00A0\"]"
            """["😀"]""", """["😀"]"""
        ]

    /// This test assembly's own runtimeconfig.json, as the SDK wrote it. Which properties the SDK writes is its
    /// business, so this asserts only the one it puts in every runtimeconfig.json.
    [<Test>]
    let ``this test assembly's runtimeconfig is read`` () =
        let assembly = Reflection.Assembly.GetExecutingAssembly ()

        let path =
            IO.Path.Combine (
                IO.Path.GetDirectoryName assembly.Location,
                $"%s{assembly.GetName().Name}.runtimeconfig.json"
            )

        readOk (IO.File.ReadAllText path)
        |> Map.tryFind "System.Runtime.Serialization.EnableUnsafeBinaryFormatterSerialization"
        |> shouldEqual (Some "false")

    [<Test>]
    let ``values are what the host was measured to make of them`` () =
        for value, expected in measured do
            readOk (single value) |> shouldEqual (Map.ofList [ "P", expected ])

    /// The escaping of a string inside an array, replayed against every code point it was measured at: the fixture
    /// holds what `AppContext.GetData` returned in a real process for `["<one character>"]`.
    [<Test>]
    let ``every measured code point is escaped exactly as the real host escaped it`` () =
        let fixture =
            Assembly.getEmbeddedResource (Reflection.Assembly.GetExecutingAssembly ()) "host-escape-sweep.json"
            |> JsonDocument.Parse

        let observations =
            fixture.RootElement.GetProperty("observations").EnumerateObject () |> List.ofSeq

        observations.Length |> shouldEqual 291

        let failures =
            observations
            |> List.choose (fun observation ->
                let codePoint = Convert.ToInt32 (observation.Name, 16)
                let expected = observation.Value.GetString ()
                let value = JsonSerializer.Serialize [| Char.ConvertFromUtf32 codePoint |]

                match read (utf8 (single value)) with
                | Properties p when p = Map.ofList [ "P", expected ] -> None
                | other -> Some (observation.Name, expected, other)
            )

        failures |> shouldEqual []

    /// The host holds these as doubles, and writes a double back out with rapidjson's dtoa, which is not modelled:
    /// measured, it writes `1.50` as "1.5", `1e3` as "1000.0" and `18446744073709551616` as
    /// "18446744073709552000.0".
    [<TestCase "1.5">]
    [<TestCase "1.50">]
    [<TestCase "1.0">]
    [<TestCase "-0.0">]
    [<TestCase "1e3">]
    [<TestCase "1E+2">]
    [<TestCase "1e-400">]
    [<TestCase "18446744073709551616">]
    [<TestCase "-9223372036854775809">]
    [<TestCase "[\"a\", 1.5]">]
    [<TestCase "{\"k\": 1.5}">]
    [<TestCase "[[[1.5]]]">]
    let ``a double is not reproduced, and the reason names the property`` (value : string) =
        let reason =
            notReproducible (document $"{{ \"Fine\": 1, \"Some.Property\": %s{value}, \"AlsoFine\": true }}")

        reason |> shouldContainText "Some.Property"

    [<TestCase "1e400">]
    [<TestCase "-1e400">]
    [<TestCase "0e309">]
    let ``a number too big for a double fails the whole file`` (value : string) =
        rejected (single value) |> ignore<string>

        rejected (document $"{{ \"P\": %s{value}, \"P\": \"shadowed\" }}")
        |> ignore<string>

    // ------------------------------------------------------------------
    // Names.
    // ------------------------------------------------------------------

    [<Test>]
    let ``names are decoded, and cut short at a NUL`` () =
        readOk (document "{ \"\\u0072ight\": 1, \"Key\\u0000suffix\": \"keyed\", \"é\": 2 }")
        |> shouldEqual (Map.ofList [ "right", "1" ; "Key", "keyed" ; "é", "2" ])

    /// hostfxr 8 to 10 keep the last of several properties of one name, and hostfxr 11 the first
    /// (dotnet/runtime#128383); measured on each. Which hostfxr runs the application is not known here, so they
    /// are reproduced only where they agree.
    [<Test>]
    let ``of several properties of one name, hostfxr 11 keeps the first and earlier hosts the last`` () =
        readOk (document """{ "P": "same", "Q": 1, "P": "same" }""")
        |> shouldEqual (Map.ofList [ "P", "same" ; "Q", "1" ])

        // The values need only render the same.
        readOk (document """{ "P": 1, "P": "1" }""")
        |> shouldEqual (Map.ofList [ "P", "1" ])

        // Neither generation keeps a middle one.
        readOk (document """{ "P": "a", "P": 1.5, "P": "b\u0000c", "P": "a" }""")
        |> shouldEqual (Map.ofList [ "P", "a" ])

        notReproducible (document """{ "P": "first", "P": "last" }""")
        |> shouldContainText "P"

        notReproducible (document """{ "P": 1.5, "P": "final" }""") |> ignore<string>
        notReproducible (document """{ "P": "final", "P": 1.5 }""") |> ignore<string>

    [<Test>]
    let ``names which are the same once cut short at a NUL are one name`` () =
        readOk (document "{ \"K\\u0000x\": \"v\", \"K\\u0000y\": \"v\", \"K\": \"v\" }")
        |> shouldEqual (Map.ofList [ "K", "v" ])

        notReproducible (document "{ \"K\\u0000x\": \"one\", \"K\\u0000y\": \"two\" }")
        |> ignore<string>

        notReproducible (document "{ \"K\": \"one\", \"K\\u0000y\": \"two\" }")
        |> ignore<string>

    /// From .NET 11 the runtime reads `APP_PATHS` back from its binder, which normalises it.
    [<Test>]
    let ``APP_PATHS is not reproduced, though other spellings of it are ordinary properties`` () =
        notReproducible (document """{ "APP_PATHS": "/tmp:/bin:" }""")
        |> shouldContainText "APP_PATHS"

        notReproducible (document "{ \"APP_PATHS\\u0000x\": \"/tmp\" }")
        |> ignore<string>

        readOk (document """{ "app_paths": "a", "APP_PATHS_": "b" }""")
        |> shouldEqual (Map.ofList [ "app_paths", "a" ; "APP_PATHS_", "b" ])

    /// The host puts `DOTNET_STARTUP_HOOKS` from its environment before `STARTUP_HOOKS`.
    [<Test>]
    let ``STARTUP_HOOKS is not reproduced, though other spellings of it are ordinary properties`` () =
        notReproducible (document """{ "STARTUP_HOOKS": "/hook.dll" }""")
        |> shouldContainText "DOTNET_STARTUP_HOOKS"

        readOk (document """{ "startup_hooks": "a" }""")
        |> shouldEqual (Map.ofList [ "startup_hooks", "a" ])

    // ------------------------------------------------------------------
    // The names the host sets itself.
    // ------------------------------------------------------------------

    /// The names hostpolicy 7 to 11 put in the property bag before the runtimeconfig's properties, so that
    /// `coreclr_property_bag_t::add` fails for a runtimeconfig.json which sets one, and the host exits with
    /// `LibHostDuplicateProperty`.
    let private hostOwnedNames =
        [
            "TRUSTED_PLATFORM_ASSEMBLIES"
            "NATIVE_DLL_SEARCH_DIRECTORIES"
            "PLATFORM_RESOURCE_ROOTS"
            "APP_CONTEXT_BASE_DIRECTORY"
            "APP_CONTEXT_DEPS_FILES"
            "FX_DEPS_FILE"
            "PROBING_DIRECTORIES"
            "RUNTIME_IDENTIFIER"
        ]

    /// The switch which makes hostpolicy set `APP_PATHS` itself.
    let private setAppPaths = "Microsoft.NETCore.DotNetHostPolicy.SetAppPaths"

    [<Test>]
    let ``a property the hosting layer owns is refused`` () =
        for name in hostOwnedNames do
            rejected (document $"{{ \"%s{name}\": \"forged\" }}") |> shouldContainText name

    [<Test>]
    let ``the hosting layer's names are compared case-sensitively, as the host compares them`` () =
        readOk (document """{ "trusted_platform_assemblies": "not the real one" }""")
        |> shouldEqual (Map.ofList [ "trusted_platform_assemblies", "not the real one" ])

    [<Test>]
    let ``a name the hosting layer owns is cut short at a NUL like any other`` () =
        rejected (document "{ \"FX_DEPS_FILE\\u0000x\": \"forged\" }")
        |> shouldContainText "FX_DEPS_FILE"

    /// hostpolicy refuses the file before the runtime sees any property, so what the runtime would have made of the
    /// rest does not matter.
    [<Test>]
    let ``a name the hosting layer owns is refused whatever else is not reproduced`` () =
        rejected (
            document
                """{ "STARTUP_HOOKS": "h", "P": 1.5, "APP_PATHS": "/a", "TRUSTED_PLATFORM_ASSEMBLIES": "forged" }"""
        )
        |> shouldContainText "TRUSTED_PLATFORM_ASSEMBLIES"

    /// hostpolicy 8 on add `HOST_RUNTIME_CONTRACT` after the runtimeconfig's properties, and refuse a file which sets
    /// it; hostpolicy 7 hands it to the runtime.
    [<Test>]
    let ``HOST_RUNTIME_CONTRACT is not reproduced, as hostpolicy 7 takes it and later ones refuse it`` () =
        notReproducible (document """{ "HOST_RUNTIME_CONTRACT": "0x1" }""")
        |> shouldContainText "HOST_RUNTIME_CONTRACT"

    /// For a single-file bundle, hostpolicy 7 and 8 add `BUNDLE_PROBE`, and the static single-file host also
    /// `PINVOKE_OVERRIDE` and `HOSTPOLICY_EMBEDDED`, after the runtimeconfig's properties, refusing a file which sets
    /// one; hostpolicy 9 on hand these to the runtime another way. `Parse` knows neither how the application is
    /// deployed nor which runtime it runs on.
    [<TestCase("BUNDLE_PROBE")>]
    [<TestCase("PINVOKE_OVERRIDE")>]
    [<TestCase("HOSTPOLICY_EMBEDDED")>]
    let ``what single-file hosts set themselves is not reproduced`` (name : string) =
        notReproducible (document $"{{ \"%s{name}\": \"0\" }}")
        |> shouldContainText name

        // A name every host owns is refused all the same.
        rejected (document $"{{ \"%s{name}\": \"0\", \"FX_DEPS_FILE\": \"forged\" }}")
        |> shouldContainText "FX_DEPS_FILE"

    /// hostpolicy reads the switch, by a case-insensitive name, from the property bag, so from what the value is
    /// written out as; asked for, it adds `APP_PATHS` after the runtimeconfig's properties, and refuses a file which
    /// sets `APP_PATHS` too. Otherwise `APP_PATHS` is the runtimeconfig's, which is not reproduced.
    [<TestCase("\"true\"", "HostWouldReject")>]
    [<TestCase("\"TRUE\"", "HostWouldReject")>]
    [<TestCase("true", "HostWouldReject")>]
    [<TestCase("\"true\\u0000 and more\"", "HostWouldReject")>]
    [<TestCase("\"false\"", "NotReproducible")>]
    [<TestCase("false", "NotReproducible")>]
    [<TestCase("\"yes\"", "NotReproducible")>]
    [<TestCase("\" true\"", "NotReproducible")>]
    [<TestCase("1", "NotReproducible")>]
    [<TestCase("[true]", "NotReproducible")>]
    let ``APP_PATHS is the hosting layer's only where SetAppPaths asks for it`` (value : string, expected : string) =
        for name in
            [
                setAppPaths
                setAppPaths.ToLowerInvariant ()
                setAppPaths.ToUpperInvariant ()
            ] do
            let file = document $"{{ \"APP_PATHS\": \"/a\", \"%s{name}\": %s{value} }}"

            match read (utf8 file), expected with
            | HostWouldReject reason, "HostWouldReject" -> reason |> shouldContainText "APP_PATHS"
            | NotReproducible reason, "NotReproducible" -> reason |> shouldContainText "APP_PATHS"
            | other, _ -> failwith $"for %s{name}, expected %s{expected}, but got %A{other}"

    [<Test>]
    let ``SetAppPaths without APP_PATHS is an ordinary property`` () =
        readOk (document $"{{ \"%s{setAppPaths}\": \"true\" }}")
        |> shouldEqual (Map.ofList [ setAppPaths, "true" ])

    /// hostpolicy visits the properties in the order of a hash table, and the last spelling of the switch it visits
    /// decides; hostfxr 11 keeps the first of a name and hostfxr 7 to 10 the last.
    [<Test>]
    let ``where whether SetAppPaths asks depends on the host, APP_PATHS is not reproduced`` () =
        let spellings =
            $"{{ \"APP_PATHS\": \"/a\", \"%s{setAppPaths}\": \"true\", \"%s{setAppPaths.ToLowerInvariant ()}\": \"false\" }}"

        notReproducible (document spellings) |> shouldContainText "APP_PATHS"

        for first, last in [ "true", "false" ; "false", "true" ] do
            let generations =
                $"{{ \"APP_PATHS\": \"/a\", \"%s{setAppPaths}\": \"%s{first}\", \"%s{setAppPaths}\": \"%s{last}\" }}"

            notReproducible (document generations) |> shouldContainText "APP_PATHS"

    [<Test>]
    let ``SetAppPaths asked for in every spelling makes APP_PATHS the hosting layer's`` () =
        let file =
            $"{{ \"APP_PATHS\": \"/a\", \"%s{setAppPaths}\": \"true\", \"%s{setAppPaths.ToLowerInvariant ()}\": true }}"

        rejected (document file) |> shouldContainText "APP_PATHS"

    // ------------------------------------------------------------------
    // The runtimeconfig.dev.json, which the host reads first.
    // ------------------------------------------------------------------

    /// What both platforms make of this runtimeconfig.json and runtimeconfig.dev.json (each None where there is none),
    /// which must agree.
    let private readPair (main : string option) (dev : string option) : Read =
        let dev =
            match dev with
            | None -> DevRuntimeConfig.Absent
            | Some dev -> DevRuntimeConfig.Of (utf8 dev)

        let readOn platform =
            ConfigProperties.Parse (main |> Option.map utf8 |> Option.toObj, dev, null, platform)
            |> ofResult

        let unix = readOn HostPlatform.Unix
        readOn HostPlatform.Windows |> shouldEqual unix
        unix

    /// A runtimeconfig.dev.json with this `configProperties` body and nothing else.
    let private devDocument (configProperties : string) : string =
        $$"""{ "runtimeOptions": { "configProperties": {{configProperties}} } }"""

    [<Test>]
    let ``the runtimeconfig.dev.json's properties and the runtimeconfig.json's are one property bag`` () =
        readPair
            (Some (document """{ "M": "main", "S": "same" }"""))
            (Some (devDocument """{ "D": "dev", "S": "same" }"""))
        |> shouldEqual (Properties (Map.ofList [ "D", "dev" ; "M", "main" ; "S", "same" ]))

    /// hostfxr 11 keeps the first of a name, so the runtimeconfig.dev.json's; hostfxr 7 to 10 the last.
    [<Test>]
    let ``where the two files set a property differently, which one stands depends on hostfxr`` () =
        match readPair (Some (document """{ "S": "main" }""")) (Some (devDocument """{ "S": "dev" }""")) with
        | NotReproducible reason -> reason |> shouldContainText "runtimeconfig.dev.json's"
        | other -> failwith $"expected NotReproducible, but got %A{other}"

    [<Test>]
    let ``a runtimeconfig.dev.json alone supplies properties`` () =
        readPair None (Some (devDocument """{ "D": "dev" }"""))
        |> shouldEqual (Properties (Map.ofList [ "D", "dev" ]))

        readPair None None |> shouldEqual (Properties Map.empty)

    /// `ensure_parsed` ignores the result of `ensure_dev_config_parsed`.
    [<TestCase("}{ not json")>]
    [<TestCase("{}")>]
    [<TestCase("""{ "runtimeOptions": [] }""")>]
    [<TestCase("""{ "runtimeOptions": null }""")>]
    [<TestCase("""{ "runtimeOptions": { "configProperties": { "D": "dev" } } } trailing""")>]
    let ``a runtimeconfig.dev.json which the host cannot use is ignored`` (dev : string) =
        let expected =
            if dev.EndsWith "trailing" then
                Map.ofList [ "D", "dev" ; "P", "v" ]
            else
                Map.ofList [ "P", "v" ]

        readPair (Some (single "\"v\"")) (Some dev) |> shouldEqual (Properties expected)

    /// `parse_opts` reads `configProperties` first, and hostfxr keeps what it read of a runtimeconfig.dev.json which
    /// fails afterwards.
    [<Test>]
    let ``a runtimeconfig.dev.json the host refuses keeps the properties it read first`` () =
        readPair
            (Some (single "\"v\""))
            (Some """{ "runtimeOptions": { "configProperties": { "D": "dev" }, "rollForward": "Sideways" } }""")
        |> shouldEqual (Properties (Map.ofList [ "D", "dev" ; "P", "v" ]))

    [<Test>]
    let ``the runtimeconfig.dev.json's properties are checked like the runtimeconfig.json's`` () =
        match readPair (Some (single "\"v\"")) (Some (devDocument """{ "D": 1.5 }""")) with
        | NotReproducible reason -> reason |> shouldContainText "'D'"
        | other -> failwith $"expected NotReproducible, but got %A{other}"

        // A value which is not reproduced is still a property, so the name is still the host's.
        for value in [ "\"/forged\"" ; "[]" ; "1.5" ] do
            match
                readPair (Some (single "\"v\"")) (Some (devDocument $"{{ \"APP_CONTEXT_BASE_DIRECTORY\": %s{value} }}"))
            with
            | HostWouldReject reason -> reason |> shouldContainText "APP_CONTEXT_BASE_DIRECTORY"
            | other -> failwith $"expected HostWouldReject for %s{value}, but got %A{other}"

    [<Test>]
    let ``the APP_PATHS pair split across the two files is refused`` () =
        let switch = $"{{ \"%s{setAppPaths}\": \"true\" }}"
        let paths = """{ "APP_PATHS": "/a" }"""

        for main, dev in [ switch, paths ; paths, switch ] do
            match readPair (Some (document main)) (Some (devDocument dev)) with
            | HostWouldReject reason -> reason |> shouldContainText "APP_PATHS"
            | other -> failwith $"expected HostWouldReject, but got %A{other}"

    [<Test>]
    let ``a runtimeconfig.json the host cannot parse is refused, unless the runtimeconfig.dev.json is undefined`` () =
        match readPair (Some "}{") (Some (devDocument """{ "D": "dev" }""")) with
        | HostWouldReject _ -> ()
        | other -> failwith $"expected HostWouldReject, but got %A{other}"

        match readPair (Some "}{") (Some """{ "runtimeOptions": { "rollForward": 1 } }""") with
        | NotReproducible _ -> ()
        | other -> failwith $"expected NotReproducible, but got %A{other}"

        // The generations hold different references after this dev file, but neither is undefined, and both then
        // refuse the runtimeconfig.json.
        match readPair (Some "}{") (Some """{ "runtimeOptions": { "framework": { "name": "A" } } }""") with
        | HostWouldReject _ -> ()
        | other -> failwith $"expected HostWouldReject, but got %A{other}"


    /// hostfxr 7 to 9 keep a reference with no version; hostfxr 10 on fail the runtimeconfig.dev.json there, which is
    /// ignored, so both go on to read the runtimeconfig.json holding different references.
    [<Test>]
    let ``where the generations end up holding different options, the reason says which`` () =
        match readPair (Some (document "{}")) (Some """{ "runtimeOptions": { "framework": { "name": "A" } } }""") with
        | NotReproducible reason ->
            reason |> shouldContainText "both read"
            reason |> shouldContainText "'A'"
        | other -> failwith $"expected NotReproducible, but got %A{other}"

    [<Test>]
    let ``a runtimeconfig.dev.json which the host may or may not read is not reproduced`` () =
        // Unfinished at what may be a page boundary for some host: see HostJson.
        let dev = Array.append (Array.create 4095 (byte ' ')) (utf8 "{")

        match
            ConfigProperties.Parse (utf8 (single "\"v\""), DevRuntimeConfig.Of dev, null, HostPlatform.Unix)
            |> ofResult
        with
        | NotReproducible reason -> reason |> shouldContainText "runtimeconfig.dev.json"
        | other -> failwith $"expected NotReproducible, but got %A{other}"

    // ------------------------------------------------------------------
    // The file around the properties.
    // ------------------------------------------------------------------

    [<Test>]
    let ``a file with no configProperties has no properties`` () =
        readOk """{ "runtimeOptions": { "tfm": "net8.0" } }""" |> shouldEqual Map.empty
        readOk """{ "runtimeOptions": {} }""" |> shouldEqual Map.empty
        readOk (document "{}") |> shouldEqual Map.empty

    /// `runtime_config_t::parse_opts` returns success at once for a null `runtimeOptions`.
    [<Test>]
    let ``a null runtimeOptions has no properties`` () =
        readOk """{ "runtimeOptions": null }""" |> shouldEqual Map.empty

    /// `runtime_config_t::ensure_parsed` fails a runtimeconfig.json with no `runtimeOptions`, and `parse_opts` one
    /// whose `runtimeOptions` is neither an object nor null.
    [<Test>]
    let ``the host refuses a file whose runtimeOptions is missing or not an object`` () =
        rejected "{}" |> shouldContainText "runtimeOptions"
        rejected """{ "notRuntimeOptions": {} }""" |> ignore<string>
        rejected """{ "runtimeOptions": [] }""" |> ignore<string>
        rejected """{ "runtimeOptions": "no" }""" |> ignore<string>
        rejected """{ "runtimeOptions": 1 }""" |> ignore<string>

    /// `parse_opts` calls `GetObject` on `configProperties` without checking what it is, which on anything but an
    /// object is undefined behaviour in rapidjson.
    [<TestCase "null">]
    [<TestCase "[]">]
    [<TestCase "\"no\"">]
    [<TestCase "1">]
    [<TestCase "true">]
    let ``a configProperties which is not an object is not reproduced`` (value : string) =
        notReproducible (document value) |> shouldContainText "configProperties"

    /// rapidjson's `FindMember` finds the first member of a name.
    [<Test>]
    let ``the first runtimeOptions and the first configProperties are the ones read`` () =
        readOk
            """{ "runtimeOptions": { "configProperties": { "P": "first" } },
                 "runtimeOptions": { "configProperties": { "P": "second" } } }"""
        |> shouldEqual (Map.ofList [ "P", "first" ])

        readOk
            """{ "runtimeOptions": { "configProperties": { "P": "first" },
                                     "configProperties": { "P": "second" } } }"""
        |> shouldEqual (Map.ofList [ "P", "first" ])

        readOk """{ "runtimeOptions": null, "runtimeOptions": { "configProperties": { "P": "v" } } }"""
        |> shouldEqual Map.empty

    [<Test>]
    let ``the file is read as the host's JSON reader reads it`` () =
        readOk (document "{ /* why */ \"P\": \"v\" // trailing\n }")
        |> shouldEqual (Map.ofList [ "P", "v" ])

        readOk (document """{ "P": "v" }""" + """ {"another": "document"} not even json""")
        |> shouldEqual (Map.ofList [ "P", "v" ])

        readOk """{ "\u0072untimeOptions": { "\u0063onfigProperties": { "P": "v" } } }"""
        |> shouldEqual (Map.ofList [ "P", "v" ])

        match read (Array.append [| 0xEFuy ; 0xBBuy ; 0xBFuy |] (utf8 (single "\"v\""))) with
        | Properties p -> p |> shouldEqual (Map.ofList [ "P", "v" ])
        | other -> failwith $"%A{other}"

        rejected "" |> ignore<string>
        rejected "not json at all" |> ignore<string>
        rejected """{ "runtimeOptions": """ |> ignore<string>
        rejected (document """{ "P": "v", }""") |> ignore<string>
        rejected "[]" |> ignore<string>

        for encoding in [ Text.Encoding.Unicode ; Text.Encoding.UTF32 ] do
            match read (Array.append (encoding.GetPreamble ()) (encoding.GetBytes (single "\"v\""))) with
            | HostWouldReject _ -> ()
            | other -> failwith $"%A{other}"

    /// Where the generations of the host's JSON reader read a file differently, which hostfxr is installed decides
    /// what happens. hostfxr 7 and 8 accept a lone low surrogate escape, and later ones refuse it.
    [<Test>]
    let ``a file the generations of the host's reader read differently is not reproduced`` () =
        notReproducible (single "\"\\udc00\"") |> ignore<string>

    // ------------------------------------------------------------------
    // Bytes which are not UTF-8.
    // ------------------------------------------------------------------

    /// `C0 AF`, an overlong encoding of `/`.
    let private notUtf8 : byte[] = [| 0xC0uy ; 0xAFuy |]

    let private withRaw (before : string) (raw : byte[]) (after : string) : byte[] =
        Array.concat [ utf8 before ; raw ; utf8 after ]

    /// On Windows the host refuses a string which is not UTF-8 as it parses. Elsewhere it hands the bytes on, and
    /// the runtime replaces them in a way not modelled here: measured, it makes two U+FFFD of `ED A0 80`, where
    /// .NET's decoder makes three.
    [<Test>]
    let ``a property which is not UTF-8 is refused on Windows and not reproduced elsewhere`` () =
        let cases =
            [
                withRaw "{ \"runtimeOptions\": { \"configProperties\": { \"P\": \"a" notUtf8 "b\" } } }"
                withRaw "{ \"runtimeOptions\": { \"configProperties\": { \"P\": [\"a" notUtf8 "b\"] } } }"
                withRaw "{ \"runtimeOptions\": { \"configProperties\": { \"P\": {\"a" notUtf8 "b\": 1} } } }"
                withRaw "{ \"runtimeOptions\": { \"configProperties\": { \"P" notUtf8 "\": \"v\" } } }"
            ]

        for file in cases do
            match readAs HostPlatform.Unix file with
            | NotReproducible _ -> ()
            | other -> failwith $"%A{other}"

            match readAs HostPlatform.Windows file with
            | HostWouldReject _ -> ()
            | other -> failwith $"%A{other}"

    [<Test>]
    let ``bytes which are not UTF-8 matter only where they reach the property bag`` () =
        let cases =
            [
                // In a section nothing reads.
                withRaw
                    "{ \"runtimeOptions\": { \"ignored\": { \"k\": \""
                    notUtf8
                    "\" }, \"configProperties\": { \"P\": \"v\" } } }"
                // In the name of a member nothing reads.
                withRaw "{ \"ignored" notUtf8 "\": 1, \"runtimeOptions\": { \"configProperties\": { \"P\": \"v\" } } }"
                // After a NUL, where the host's C string has already ended.
                withRaw "{ \"runtimeOptions\": { \"configProperties\": { \"P\": \"v\\u0000" notUtf8 "\" } } }"
                withRaw "{ \"runtimeOptions\": { \"configProperties\": { \"P\\u0000" notUtf8 "\": \"v\" } } }"
                // In a property shadowed for every generation.
                withRaw
                    "{ \"runtimeOptions\": { \"configProperties\": { \"P\": \"v\", \"P\": \""
                    notUtf8
                    "\", \"P\": \"v\" } } }"
            ]

        for file in cases do
            readAs HostPlatform.Unix file
            |> shouldEqual (Properties (Map.ofList [ "P", "v" ]))

    // ------------------------------------------------------------------
    // Depth.
    // ------------------------------------------------------------------

    let private nested (depth : int) : string =
        String.replicate depth "[" + "1" + String.replicate depth "]"

    [<Test>]
    let ``a value nested as deep as the reader goes is written out, on a small stack`` () =
        // The value sits three below the root: the root, runtimeOptions and configProperties.
        let depth = HostJson.MaxDepth - 3
        let mutable result = None

        // An exception escaping the thread would take the test process down with it.
        let thread =
            Thread (
                (fun () ->
                    result <-
                        try
                            Some (Ok (read (utf8 (single (nested depth)))))
                        with e ->
                            Some (Error (string e))
                ),
                128 * 1024
            )

        thread.Start ()
        thread.Join ()

        result
        |> shouldEqual (Some (Ok (Properties (Map.ofList [ "P", nested depth ]))))

    [<Test>]
    let ``a value nested deeper than the reader goes is not reproduced`` () =
        notReproducible (single (nested HostJson.MaxDepth)) |> ignore<string>
        notReproducible (single (nested 100_000)) |> ignore<string>

    // ------------------------------------------------------------------
    // Properties.
    // ------------------------------------------------------------------

    /// How the host writes a string inside an array or object: escaping `"`, `\` and the C0 controls, and nothing
    /// else. This restates the policy, so on its own it would be circular; the measured code points above and the
    /// real hosts below are what pin it down.
    let private hostQuote (s : string) : string =
        let builder = Text.StringBuilder ()
        builder.Append '"' |> ignore

        for c in s do
            match c with
            | '"' -> builder.Append "\\\"" |> ignore
            | '\\' -> builder.Append "\\\\" |> ignore
            | '\b' -> builder.Append "\\b" |> ignore
            | '\f' -> builder.Append "\\f" |> ignore
            | '\n' -> builder.Append "\\n" |> ignore
            | '\r' -> builder.Append "\\r" |> ignore
            | '\t' -> builder.Append "\\t" |> ignore
            | c when c < ' ' -> builder.Append $"\\u%04X{int c}" |> ignore
            | c -> builder.Append c |> ignore

        builder.Append '"' |> ignore
        builder.ToString ()

    /// How the host writes a value out, or None where it holds a double.
    let rec private hostWrite (json : Json) : string option =
        match json with
        | JNull -> Some "null"
        | JBool true -> Some "true"
        | JBool false -> Some "false"
        | JInt i -> Some (i.ToString Globalization.CultureInfo.InvariantCulture)
        | JReal _ -> None
        | JString s -> Some (hostQuote s)
        | JArray items ->
            let written = items |> List.map hostWrite

            if List.forall Option.isSome written then
                written |> List.map Option.get |> String.concat "," |> sprintf "[%s]" |> Some
            else
                None
        | JObject members ->
            let written =
                members
                |> List.map (fun (k, v) -> hostWrite v |> Option.map (fun v -> hostQuote k + ":" + v))

            if List.forall Option.isSome written then
                written |> List.map Option.get |> String.concat "," |> sprintf "{%s}" |> Some
            else
                None

    let private cut (s : string) : string = s.Split('\000').[0]

    /// What the property bag holds for a property of this value, or None where it is not modelled.
    let private bagValue (json : Json) : string option =
        match json with
        | JString s -> Some (cut s)
        | other -> hostWrite other

    /// What `Parse` should make of a `configProperties` object with these members: Some properties, or None if it
    /// cannot say. A name is cut at a NUL, and where several share a name, hostfxr 11 keeps the first and earlier
    /// hosts the last, so they must agree.
    let private expected (members : (string * Json) list) : Map<string, string> option =
        let each =
            members
            |> List.groupBy (fst >> cut)
            |> List.map (fun (name, occurrences) ->
                let first = bagValue (snd (List.head occurrences))
                let last = bagValue (snd (List.last occurrences))

                match first, last with
                | Some a, Some b when a = b -> Some (name, a)
                | _ -> None
            )

        if List.forall Option.isSome each then
            each |> List.map Option.get |> Map.ofList |> Some
        else
            None

    /// Property names, colliding often.
    let private genName : Gen<string> =
        Gen.frequency [ 3, genText ; 2, Gen.elements [ "k" ; "k\000a" ; "k\000b" ; "K" ; "" ] ]

    /// These members, and some of them again with the value they had before.
    let private withRepeats (genMembers : Gen<(string * Json) list>) : Gen<(string * Json) list> =
        gen {
            let! members = genMembers
            let! repeats = Gen.listOf (Gen.choose (0, 1000))

            return
                match members with
                | [] -> []
                | _ -> members @ (repeats |> List.map (fun i -> members.[i % members.Length]))
        }

    let private documentOf (space : unit -> string) (escapeAll : bool) (members : (string * Json) list) : byte[] =
        let options =
            JObject
                [
                    "tfm", JString "net8.0"
                    "rollForward", JString "LatestMajor"
                    "framework", JObject [ "name", JString "Microsoft.NETCore.App" ; "version", JString "8.0.0" ]
                    "configProperties", JObject members
                ]

        utf8 (render space escapeAll (JObject [ "runtimeOptions", options ]))

    [<Test>]
    let ``Parse agrees with a model of the host on generated properties`` () =
        let property (members : (string * Json) list, seed : int, escapeAll : bool) : unit =
            let random = Random seed
            let space () = spaces.[random.Next spaces.Length]
            let file = documentOf space escapeAll members

            match expected members, read file with
            | Some e, Properties actual -> actual |> shouldEqual e
            | None, NotReproducible _ -> ()
            | e, actual -> failwith $"expected %A{e} but got %A{actual}"

        let gen =
            Gen.zip3
                (withRepeats (Gen.listOf (Gen.zip genName genJson)))
                (ArbMap.defaults |> ArbMap.generate<int>)
                (ArbMap.defaults |> ArbMap.generate<bool>)

        Check.One (Config.QuickThrowOnFailure.WithMaxTest 1000, Prop.forAll (Arb.fromGen gen) property)

    [<Test>]
    let ``Parse answers every file, however broken`` () =
        let base' = utf8 (single """[1, "two", {"k": null}, -0, 1.5]""")

        let genFile =
            gen {
                let! cuts = Gen.choose (0, base'.Length)
                let! position = Gen.choose (0, base'.Length)
                let! noise = ArbMap.defaults |> ArbMap.generate<byte[]>

                return
                    Array.concat
                        [
                            base'.[.. position - 1]
                            noise
                            base'.[min base'.Length (position + cuts % 8) ..]
                        ]
            }

        let property (file : byte[], windows : bool) : unit =
            readAs (if windows then HostPlatform.Windows else HostPlatform.Unix) file
            |> ignore<Read>

        let gen = Gen.zip genFile (ArbMap.defaults |> ArbMap.generate<bool>)
        Check.One (Config.QuickThrowOnFailure.WithMaxTest 2000, Prop.forAll (Arb.fromGen gen) property)

    [<Test>]
    let ``Parse given no platform reads as this platform's host does`` () =
        let file =
            withRaw "{ \"runtimeOptions\": { \"configProperties\": { \"P\": \"a" notUtf8 "b\" } } }"

        let expected = readAs HostJson.CurrentPlatform file

        ConfigProperties.Parse (file, DevRuntimeConfig.Absent, null)
        |> ofResult
        |> shouldEqual expected

    /// The runtimeconfig.dev.json is read as the given platform's host reads it, too: here, on Windows the host cannot
    /// read it, and so ignores it.
    [<Test>]
    let ``the platform decides how the runtimeconfig.dev.json is read`` () =
        let dev =
            withRaw "{ \"runtimeOptions\": { \"configProperties\": { \"Q\": \"a" notUtf8 "b\" } } }"
            |> DevRuntimeConfig.Of

        let readOn platform =
            ConfigProperties.Parse (utf8 (single "\"v\""), dev, null, platform) |> ofResult

        readOn HostPlatform.Windows
        |> shouldEqual (Properties (Map.ofList [ "P", "v" ]))

        match readOn HostPlatform.Unix with
        | NotReproducible _ -> ()
        | other -> failwith $"expected NotReproducible, but got %A{other}"

    [<Test>]
    let ``a platform which is not one is an argument error`` () =
        Assert.Throws<ArgumentOutOfRangeException> (fun () ->
            ConfigProperties.Parse (utf8 (single "\"v\""), DevRuntimeConfig.Absent, null, enum<HostPlatform> 2)
            |> ignore<ConfigPropertiesResult>
        )
        |> ignore<ArgumentOutOfRangeException>

    // ------------------------------------------------------------------
    // The real hosts.
    // ------------------------------------------------------------------

    /// The names the host puts in the property bag itself, whatever the runtimeconfig.json says.
    let private hostNames =
        set
            [
                "TRUSTED_PLATFORM_ASSEMBLIES"
                "NATIVE_DLL_SEARCH_DIRECTORIES"
                "PLATFORM_RESOURCE_ROOTS"
                "APP_CONTEXT_BASE_DIRECTORY"
                "APP_CONTEXT_DEPS_FILES"
                "FX_DEPS_FILE"
                "PROBING_DIRECTORIES"
                "RUNTIME_IDENTIFIER"
                "HOST_RUNTIME_CONTRACT"
            ]

    /// The real hosts which can run HostPropertyProbe, which targets .NET 8.
    let private probeHosts : Lazy<OracleHost list> =
        lazy
            (oracleHosts.Force ()
             |> List.filter (fun host -> int (host.HostFxrVersion.Split('.').[0]) >= 8))

    /// HostPropertyProbe, which prints its property bag.
    let private probe : string =
        Path.Combine (AppContext.BaseDirectory, "HostPropertyProbe.dll")

    let private fromHex (hex : string) : string =
        if hex = "-" then
            ""
        else
            hex
            |> Seq.chunkBySize 4
            |> Seq.map (fun units -> char (Convert.ToInt32 (String units, 16)))
            |> Array.ofSeq
            |> String

    /// What the real host `muxer` puts in the property bag of an application with this runtimeconfig.json, besides
    /// the properties it sets itself; or None if it does not launch the application.
    /// What the probe found: the major version of the runtime the host chose, and the property bag, less the
    /// properties the host sets itself.
    type private Launched =
        {
            Runtime : int
            Bag : Map<string, string>
        }

    /// What the real host `muxer` does with an application with this runtimeconfig.json, launched with these
    /// environment variables and none of the host's own: what the probe found, or the code the host exited with.
    let rec private launchOrExit
        (muxer : string)
        (environment : (string * string) list)
        (file : byte[])
        : Result<Launched, int>
        =
        launchWithDevOrExit muxer environment file None

    /// `launchOrExit`, with this runtimeconfig.dev.json beside the runtimeconfig.json, if there is one.
    and private launchWithDevOrExit
        (muxer : string)
        (environment : (string * string) list)
        (file : byte[])
        (dev : byte[] option)
        : Result<Launched, int>
        =
        let dir =
            Path.Combine (Path.GetTempPath (), "locator-properties-" + Path.GetRandomFileName ())

        Directory.CreateDirectory dir |> ignore<DirectoryInfo>

        try
            let app = Path.Combine (dir, "app.dll")
            File.Copy (probe, app)
            File.WriteAllBytes (Path.Combine (dir, "app.runtimeconfig.json"), file)

            match dev with
            | Some dev -> File.WriteAllBytes (Path.Combine (dir, "app.runtimeconfig.dev.json"), dev)
            | None -> ()

            let psi = ProcessStartInfo (muxer, [ "exec" ; app ])
            psi.RedirectStandardOutput <- true
            psi.RedirectStandardError <- true
            psi.UseShellExecute <- false

            for name in psi.Environment.Keys |> Seq.toList do
                if name.StartsWith "DOTNET_" || name.StartsWith "COREHOST_" then
                    psi.Environment.Remove name |> ignore<bool>

            for name, value in environment do
                psi.Environment.[name] <- value

            use proc = Process.Start psi
            let stdout = proc.StandardOutput.ReadToEndAsync ()
            let stderr = proc.StandardError.ReadToEndAsync ()

            if not (proc.WaitForExit (TimeSpan.FromMinutes 1.0)) then
                proc.Kill true
                failwith "the host did not exit within a minute"

            stdout.Wait ()
            stderr.Wait ()

            if proc.ExitCode <> 0 then
                if stdout.Result <> "" then
                    failwith $"the probe failed after printing, with %i{proc.ExitCode}:\n%s{stderr.Result}"

                Error proc.ExitCode
            else
                match
                    stdout.Result.Split ('\n', StringSplitOptions.RemoveEmptyEntries)
                    |> List.ofArray
                with
                | runtime :: properties when runtime.StartsWith "runtime " ->
                    let bag =
                        properties
                        |> Seq.map (fun line ->
                            match line.Split ' ' with
                            | [| name ; value |] -> fromHex name, fromHex value
                            | _ -> failwith $"unrecognised probe output: %s{line}"
                        )
                        |> Seq.filter (fun (name, _) -> not (hostNames.Contains name))
                        |> Map.ofSeq

                    Ok
                        {
                            Runtime = int (runtime.Substring "runtime ".Length)
                            Bag = bag
                        }
                | _ -> failwith $"unrecognised probe output:\n%s{stdout.Result}"
        finally
            Directory.Delete (dir, true)

    /// What the real host `muxer` does with an application with this runtimeconfig.json, launched with these
    /// environment variables and none of the host's own; or None if it does not launch the application.
    let private launch (muxer : string) (environment : (string * string) list) (file : byte[]) : Launched option =
        launchOrExit muxer environment file |> Result.toOption

    /// The property bag of an application with this runtimeconfig.json, launched by the real host `muxer`, less the
    /// properties the host sets itself; or None if it does not launch the application.
    let private hostBag (muxer : string) (file : byte[]) : Map<string, string> option =
        launch muxer [] file |> Option.map _.Bag

    /// Values with no doubles in them, which are not reproduced, so that a document is checked against the hosts.
    let private genOracleValue : Gen<Json> =
        let rec noReals (json : Json) : Json =
            match json with
            | JReal _ -> JInt Int128.Zero
            | JArray items -> JArray (List.map noReals items)
            | JObject members -> JObject (members |> List.map (fun (k, v) -> k, noReals v))
            | other -> other

        Gen.map noReals genJson

    /// Members whose names are distinct, so that most documents are reproduced, but for some repeated with the value
    /// they had before.
    let private genOracleMembers : Gen<(string * Json) list> =
        Gen.zip genText genOracleValue
        |> Gen.listOf
        |> Gen.map (List.mapi (fun i (name, value) -> $"%i{i}:%s{name}", value))
        |> withRepeats

    [<Test>]
    [<Platform(Exclude = "Win")>]
    let ``the real hosts put in the property bag what Parse says they do`` () =
        let hosts = probeHosts.Force ()

        let documents =
            Gen.zip3
                genOracleMembers
                (ArbMap.defaults |> ArbMap.generate<int>)
                (ArbMap.defaults |> ArbMap.generate<bool>)
            |> Gen.map (fun (members, seed, escapeAll) ->
                let random = Random seed
                documentOf (fun () -> spaces.[random.Next spaces.Length]) escapeAll members
            )
            |> Gen.sampleWithSize 20 60
            // The probe itself, which sets nothing, and a file the host refuses.
            |> Array.append [| documentOf (fun () -> "") false [] ; utf8 """{ "runtimeOptions": [] }""" |]

        let outcomes =
            documents
            |> Array.Parallel.map (fun file ->
                let ours = readAs HostPlatform.Unix file

                for host in hosts do
                    let theirs = hostBag host.Muxer file

                    let agrees =
                        match ours, theirs with
                        | Properties p, Some bag -> p = bag
                        | HostWouldReject _, None -> true
                        | NotReproducible _, _ -> true
                        | _ -> false

                    if not agrees then
                        failwith
                            $"for the document\n%s{Text.Encoding.UTF8.GetString file}\nhostfxr %s{host.HostFxrVersion} gave %A{theirs} and Parse %A{ours}"

                ours
            )

        // Guard against generated documents of which nothing can be said. The rest are mostly empty or not reproduced
        // because they name one property twice.
        let reproduced =
            outcomes
            |> Seq.filter (
                function
                | Properties p -> not p.IsEmpty
                | _ -> false
            )
            |> Seq.length

        reproduced |> shouldBeGreaterThan (outcomes.Length / 2)

    /// The values written out by hand above are what every real host makes of them.
    [<Test>]
    [<Platform(Exclude = "Win")>]
    let ``the real hosts make of each measured value what it says`` () =
        let members = measured |> List.mapi (fun i (value, _) -> $"\"M%i{i}\": %s{value}")

        let file = utf8 (document ("{" + String.concat ", " members + "}"))

        let expected =
            measured |> List.mapi (fun i (_, bag) -> $"M%i{i}", bag) |> Map.ofList

        for host in probeHosts.Force () do
            match hostBag host.Muxer file with
            | Some bag -> (host.HostFxrVersion, bag) |> shouldEqual (host.HostFxrVersion, expected)
            | None -> failwith $"hostfxr %s{host.HostFxrVersion} did not launch the probe"

    /// The reason the duplicates above are not reproduced: the generations keep different ones.
    [<Test>]
    [<Platform(Exclude = "Win")>]
    let ``the real hosts keep the first of a name from hostfxr 11 and the last before it`` () =
        let file =
            utf8 (
                document "{ \"P\": \"first\", \"P\": \"middle\", \"P\": \"last\", \"K\\u0000x\": 1, \"K\\u0000y\": 2 }"
            )

        notReproducible (Text.Encoding.UTF8.GetString file)
        |> shouldContainText "hostfxr 11 keeps the first"

        for host in probeHosts.Force () do
            let expected =
                if host.Reader = HostJsonReader.Net11 then
                    Map.ofList [ "P", "first" ; "K", "1" ]
                else
                    Map.ofList [ "P", "last" ; "K", "2" ]

            (host.HostFxrVersion, hostBag host.Muxer file)
            |> shouldEqual (host.HostFxrVersion, Some expected)

    /// The reason `APP_PATHS` is not reproduced.
    [<Test>]
    [<Platform(Exclude = "Win")>]
    let ``the .NET 11 runtime normalises APP_PATHS and earlier runtimes do not`` () =
        let file = utf8 (document """{ "APP_PATHS": "/tmp:/bin:" }""")

        for host in probeHosts.Force () do
            match launch host.Muxer [] file with
            | Some launched ->
                let expected = if launched.Runtime >= 11 then "/tmp:/bin" else "/tmp:/bin:"

                (launched.Runtime, launched.Bag)
                |> shouldEqual (launched.Runtime, Map.ofList [ "APP_PATHS", expected ])
            | None -> failwith $"hostfxr %s{host.HostFxrVersion} did not launch the probe"

    /// The reason `STARTUP_HOOKS` is not reproduced. The hooks are never run: the runtime is told not to.
    [<Test>]
    [<Platform(Exclude = "Win")>]
    let ``the real hosts put DOTNET_STARTUP_HOOKS before STARTUP_HOOKS`` () =
        let file =
            utf8 (document """{ "STARTUP_HOOKS": "ConfigHook", "System.StartupHookProvider.IsSupported": false }""")

        for host in probeHosts.Force () do
            let bag (environment : (string * string) list) =
                match launch host.Muxer environment file with
                | Some launched -> launched.Bag.TryFind "STARTUP_HOOKS"
                | None -> failwith $"hostfxr %s{host.HostFxrVersion} did not launch the probe"

            (host.HostFxrVersion, bag [])
            |> shouldEqual (host.HostFxrVersion, Some "ConfigHook")

            (host.HostFxrVersion, bag [ "DOTNET_STARTUP_HOOKS", "EnvHook" ])
            |> shouldEqual (host.HostFxrVersion, Some "EnvHook:ConfigHook")

    // ------------------------------------------------------------------
    // The rest of runtimeOptions, which decides whether the host reads the file at all.
    // ------------------------------------------------------------------

    /// The code the host exits with when it finds the runtimeconfig.json invalid: the low byte of
    /// `StatusCode::InvalidConfigFile`.
    let private invalidConfigFile = 0x93

    /// The code the host exits with when the runtimeconfig.json sets a property the host sets itself: the low byte of
    /// `StatusCode::LibHostDuplicateProperty`.
    let private duplicateProperty = 0xA1

    /// The code the host exits with when it finds no framework to satisfy a reference: the low byte of
    /// `StatusCode::FrameworkMissingFailure`.
    let private frameworkMissing = 0x96

    /// The code the host exits with when it finds no hostpolicy to load (as for a framework-dependent application
    /// which names no framework): the low byte of `StatusCode::CoreHostLibMissingFailure`.
    let private hostLibMissing = 0x83

    /// The spellings of the SetAppPaths switch in `properties`, with which hostpolicy may put `APP_PATHS` in the
    /// property bag itself.
    let private mayAddAppPaths (properties : Map<string, string>) : bool =
        not (properties.ContainsKey "APP_PATHS")
        && properties.Keys
           |> Seq.exists (fun name -> String.Equals (name, setAppPaths, StringComparison.OrdinalIgnoreCase))

    /// Whether what a real host did with a file agrees with what `Parse` says: the properties, where it launched the
    /// probe; a refusal of the file, where it exits with `invalidConfigFile`; and, where `Parse` says the properties,
    /// a failure other than a refusal of the file, such as not finding a framework, which `Parse` does not speak to.
    let private agreesWithHost (ours : Read) (theirs : Result<Launched, int>) : bool =
        match ours, theirs with
        | Properties p, Ok launched ->
            // Asked to by the runtimeconfig, the host sets APP_PATHS itself, which is not the runtimeconfig's.
            let bag =
                if mayAddAppPaths p then
                    launched.Bag.Remove "APP_PATHS"
                else
                    launched.Bag

            p = bag
        | Properties _, Error code -> code <> invalidConfigFile && code <> duplicateProperty
        // hostpolicy looks for a duplicate property only once hostfxr has found the frameworks and loaded it, so a
        // host which fails before then exits with `FrameworkMissingFailure` or `CoreHostLibMissingFailure`.
        | HostWouldReject reason, Error code when reason.Contains "LibHostDuplicateProperty" ->
            code = duplicateProperty || code = frameworkMissing || code = hostLibMissing
        | HostWouldReject _, Error code -> code = invalidConfigFile
        | HostWouldReject _, Ok _ -> false
        | NotReproducible _, _ -> true

    /// A runtimeconfig.json setting `P` to `v`, with these other members of `runtimeOptions`.
    let private withOptions (members : string) : byte[] =
        let comma = if members = "" then "" else ", "
        utf8 $"""{{ "runtimeOptions": {{ "configProperties": {{ "P": "v" }}%s{comma}%s{members} }} }}"""

    let private netCore =
        "{ \"name\": \"Microsoft.NETCore.App\", \"version\": \"8.0.0\" }"

    /// `runtime_config_t::parse_opts` and `parse_framework`, which fail the file (so that the host refuses to launch
    /// the application) on a `rollForward` which names no policy, on settings of both the `rollForward` kind and the
    /// legacy kind (`applyPatches`, `rollForwardOnNoCandidateFx`) anywhere in one file, on an `additionalProbingPaths`
    /// which is neither a string nor an array, on a framework named twice, and on `includedFrameworks` beside
    /// `framework` or `frameworks`. A value of a type the host's accessors do not expect is undefined behaviour there.
    /// `DOTNET_ROLL_FORWARD` (the third argument; empty for unset) is read for each framework reference, and fails
    /// the file where it names no policy. Each case is checked against every real host.
    [<TestCase("\"rollForward\": \"LatestMajor\", \"framework\": NETCORE", "", "Properties")>]
    [<TestCase("\"rollForward\": \"latestMAJOR\", \"framework\": NETCORE", "", "Properties")>]
    [<TestCase("\"rollForward\": \"LatestMajor\\u0000 is cut short\", \"framework\": NETCORE", "", "Properties")>]
    [<TestCase("\"additionalProbingPaths\": \"/nowhere\", \"rollForward\": \"LatestMajor\", \"framework\": NETCORE",
               "",
               "Properties")>]
    [<TestCase("\"additionalProbingPaths\": [\"/a\", \"/b\"], \"rollForward\": \"LatestMajor\", \"framework\": NETCORE",
               "",
               "Properties")>]
    [<TestCase("\"applyPatches\": true, \"rollForwardOnNoCandidateFx\": 2, \"framework\": NETCORE", "", "Properties")>]
    [<TestCase("\"rollForward\": \"LatestMajor\", \"framework\": { \"name\": \"Microsoft.NETCore.App\", \"version\": \"8.0.0\", \"rollForward\": \"LatestMajor\" }",
               "",
               "Properties")>]
    [<TestCase("\"rollForward\": \"LatestMajor\", \"framework\": { \"name\": \"Microsoft.NETCore.App\", \"version\": \"not a version\" }",
               "",
               "Properties")>]
    [<TestCase("\"framework\": NETCORE", "LatestMajor", "Properties")>]
    [<TestCase("\"includedFrameworks\": [NETCORE]", "Sideways", "Properties")>]
    [<TestCase("\"rollForward\": \"LatestMajor\", \"framework\": NETCORE, \"frameworks\": []", "", "Properties")>]
    [<TestCase("\"tfm\": \"net8.0\"", "", "Properties")>]
    [<TestCase("\"rollForward\": \"Sideways\", \"framework\": NETCORE", "", "HostWouldReject")>]
    [<TestCase("\"rollForward\": \"LatestMajor\", \"applyPatches\": true, \"framework\": NETCORE", "", "HostWouldReject")>]
    [<TestCase("\"rollForward\": \"LatestMajor\", \"rollForwardOnNoCandidateFx\": 2, \"framework\": NETCORE",
               "",
               "HostWouldReject")>]
    [<TestCase("\"applyPatches\": true, \"framework\": { \"name\": \"Microsoft.NETCore.App\", \"version\": \"8.0.0\", \"rollForward\": \"LatestMajor\" }",
               "",
               "HostWouldReject")>]
    [<TestCase("\"rollForward\": \"LatestMajor\", \"framework\": { \"name\": \"Microsoft.NETCore.App\", \"version\": \"8.0.0\", \"rollForward\": \"Sideways\" }",
               "",
               "HostWouldReject")>]
    [<TestCase("\"additionalProbingPaths\": 1, \"rollForward\": \"LatestMajor\", \"framework\": NETCORE",
               "",
               "HostWouldReject")>]
    [<TestCase("\"additionalProbingPaths\": null, \"rollForward\": \"LatestMajor\", \"framework\": NETCORE",
               "",
               "HostWouldReject")>]
    [<TestCase("\"rollForward\": \"LatestMajor\", \"framework\": NETCORE, \"frameworks\": [NETCORE]",
               "",
               "HostWouldReject")>]
    [<TestCase("\"framework\": NETCORE, \"includedFrameworks\": []", "", "HostWouldReject")>]
    [<TestCase("\"framework\": NETCORE", "Sideways", "HostWouldReject")>]
    [<TestCase("\"includedFrameworks\": [{ \"name\": \"A\", \"version\": \"1.0.0\" }, { \"name\": \"A\", \"version\": \"2.0.0\" }]",
               "",
               "HostWouldReject")>]
    [<TestCase("\"includedFrameworks\": [{ \"version\": \"1.0.0\" }]", "", "HostWouldReject")>]
    [<TestCase("\"rollForward\": \"LatestMajor\", \"frameworks\": [{ \"version\": \"8.0.0\" }]", "", "HostWouldReject")>]
    // The first failure in hostfxr's order decides, even where something after it would be undefined.
    [<TestCase("\"additionalProbingPaths\": 1, \"rollForward\": 1", "", "HostWouldReject")>]
    [<TestCase("\"rollForward\": \"Sideways\", \"tfm\": 8", "", "HostWouldReject")>]
    [<TestCase("\"rollForward\": 1, \"framework\": NETCORE", "", "NotReproducible")>]
    [<TestCase("\"applyPatches\": \"yes\", \"framework\": NETCORE", "", "NotReproducible")>]
    [<TestCase("\"rollForwardOnNoCandidateFx\": \"1\", \"framework\": NETCORE", "", "NotReproducible")>]
    [<TestCase("\"rollForwardOnNoCandidateFx\": 4294967296, \"framework\": NETCORE", "", "NotReproducible")>]
    [<TestCase("\"tfm\": 8", "", "NotReproducible")>]
    [<TestCase("\"framework\": \"Microsoft.NETCore.App\"", "", "NotReproducible")>]
    [<TestCase("\"frameworks\": {}", "", "NotReproducible")>]
    [<TestCase("\"additionalProbingPaths\": [\"/a\", 1]", "", "NotReproducible")>]
    [<TestCase("\"framework\": { \"name\": 1, \"version\": \"8.0.0\" }", "", "NotReproducible")>]
    let ``the host reads the file only where the rest of runtimeOptions allows``
        (members : string, rollForward : string, expected : string)
        =
        let file = withOptions (members.Replace ("NETCORE", netCore))
        let rollForward = if rollForward = "" then null else rollForward

        let ours =
            ConfigProperties.Parse (file, DevRuntimeConfig.Absent, rollForward, HostPlatform.Unix)
            |> ofResult

        let kind =
            match ours with
            | Properties _ -> "Properties"
            | HostWouldReject _ -> "HostWouldReject"
            | NotReproducible _ -> "NotReproducible"

        kind |> shouldEqual expected

        // A host whose behaviour is undefined, or differs by generation, may do anything, so it is not launched.
        if expected <> "NotReproducible" && not (OperatingSystem.IsWindows ()) then
            let environment =
                Option.ofObj rollForward
                |> Option.map (fun v -> "DOTNET_ROLL_FORWARD", v)
                |> Option.toList

            for host in probeHosts.Force () do
                let theirs = launchOrExit host.Muxer environment file

                if not (agreesWithHost ours theirs) then
                    failwith $"hostfxr %s{host.HostFxrVersion} gave %A{theirs} and Parse %A{ours}"

    /// A runtimeconfig.dev.json with these members of `runtimeOptions`, and a property `D`.
    let private devWithOptions (members : string) : byte[] =
        let comma = if members = "" then "" else ", "
        utf8 $"""{{ "runtimeOptions": {{ "configProperties": {{ "D": "dev" }}%s{comma}%s{members} }} }}"""

    /// hostfxr reads the runtimeconfig.dev.json and then the runtimeconfig.json into one `runtime_config_t`, so what
    /// the first sets counts in reading the second: `mark_specified_setting`, the frameworks read (a `frameworks` may
    /// not name one again, though a lone `framework` may), and whether there was a `framework` or `frameworks`
    /// before an `includedFrameworks`. This holds even of a runtimeconfig.dev.json which itself fails. Each case is
    /// checked against every real host.
    [<TestCase("\"rollForward\": \"Major\"", "\"applyPatches\": true, \"framework\": NETCORE", "HostWouldReject")>]
    [<TestCase("\"applyPatches\": true", "\"rollForward\": \"LatestMajor\", \"framework\": NETCORE", "HostWouldReject")>]
    [<TestCase("\"rollForward\": \"Major\", \"applyPatches\": true",
               "\"applyPatches\": true, \"framework\": NETCORE",
               "HostWouldReject")>]
    [<TestCase("\"rollForward\": \"Major\", \"applyPatches\": true",
               "\"rollForward\": \"LatestMajor\", \"framework\": NETCORE",
               "Properties")>]
    [<TestCase("\"rollForward\": \"Sideways\"", "\"applyPatches\": true, \"framework\": NETCORE", "Properties")>]
    [<TestCase("\"frameworks\": [NETCORE]",
               "\"rollForward\": \"LatestMajor\", \"frameworks\": [NETCORE]",
               "HostWouldReject")>]
    [<TestCase("\"frameworks\": [NETCORE]", "\"rollForward\": \"LatestMajor\", \"framework\": NETCORE", "Properties")>]
    [<TestCase("\"framework\": NETCORE", "\"rollForward\": \"LatestMajor\", \"framework\": NETCORE", "Properties")>]
    [<TestCase("\"framework\": NETCORE", "\"includedFrameworks\": []", "HostWouldReject")>]
    [<TestCase("\"frameworks\": []", "\"includedFrameworks\": []", "HostWouldReject")>]
    [<TestCase("\"framework\": { \"name\": \"Microsoft.NETCore.App\", \"version\": \"8.0.0\", \"rollForward\": \"Sideways\" }",
               "\"includedFrameworks\": []",
               "HostWouldReject")>]
    [<TestCase("\"includedFrameworks\": [{ \"name\": \"A\", \"version\": \"1.0.0\" }]",
               "\"includedFrameworks\": [{ \"name\": \"A\", \"version\": \"2.0.0\" }]",
               "HostWouldReject")>]
    [<TestCase("\"includedFrameworks\": [{ \"name\": \"A\", \"version\": \"1.0.0\" }]",
               "\"includedFrameworks\": [{ \"name\": \"B\", \"version\": \"2.0.0\" }]",
               "Properties")>]
    [<TestCase("\"tfm\": \"net8.0\"", "\"rollForward\": \"LatestMajor\", \"framework\": NETCORE", "Properties")>]
    [<TestCase("\"rollForward\": 1", "\"rollForward\": \"LatestMajor\", \"framework\": NETCORE", "NotReproducible")>]
    [<TestCase("\"framework\": { \"name\": \"Microsoft.NETCore.App\" }",
               "\"rollForward\": \"LatestMajor\", \"framework\": NETCORE",
               "NotReproducible")>]
    let ``what the runtimeconfig.dev.json sets counts in reading the runtimeconfig.json``
        (devMembers : string, mainMembers : string, expected : string)
        =
        let dev = devWithOptions (devMembers.Replace ("NETCORE", netCore))
        let main = withOptions (mainMembers.Replace ("NETCORE", netCore))

        let ours =
            ConfigProperties.Parse (main, DevRuntimeConfig.Of dev, null, HostPlatform.Unix)
            |> ofResult

        match ours, expected with
        | Properties p, "Properties" -> p |> shouldEqual (Map.ofList [ "D", "dev" ; "P", "v" ])
        | HostWouldReject _, "HostWouldReject"
        | NotReproducible _, "NotReproducible" -> ()
        | other, _ -> failwith $"expected %s{expected}, but got %A{other}"

        if expected <> "NotReproducible" && not (OperatingSystem.IsWindows ()) then
            for host in probeHosts.Force () do
                let theirs = launchWithDevOrExit host.Muxer [] main (Some dev)

                if not (agreesWithHost ours theirs) then
                    failwith $"hostfxr %s{host.HostFxrVersion} gave %A{theirs} and Parse %A{ours}"

    /// hostfxr 7 to 9 read a framework reference's `name` and `version` only if they are there, and refuse an empty
    /// name in an array; from 10 they refuse a reference missing either, and take an empty name. Where the two differ,
    /// the file is not reproduced.
    [<TestCase("\"rollForward\": \"LatestMajor\", \"framework\": { \"name\": \"Microsoft.NETCore.App\" }")>]
    [<TestCase("\"rollForward\": \"LatestMajor\", \"framework\": { \"version\": \"8.0.0\" }")>]
    [<TestCase("\"includedFrameworks\": [{ \"name\": \"A\" }]")>]
    [<TestCase("\"rollForward\": \"LatestMajor\", \"frameworks\": [{ \"name\": \"\", \"version\": \"8.0.0\" }]")>]
    let ``what the generations of hostfxr make of a framework reference differently is not reproduced``
        (members : string)
        =
        let file = withOptions members

        match
            ConfigProperties.Parse (file, DevRuntimeConfig.Absent, null, HostPlatform.Unix)
            |> ofResult
        with
        | NotReproducible reason -> reason |> shouldContainText "hostfxr 7 to 9"
        | other -> failwith $"expected NotReproducible, but got %A{other}"

        if not (OperatingSystem.IsWindows ()) then
            let refuses =
                probeHosts.Force ()
                |> List.map (fun host ->
                    let major = int (host.HostFxrVersion.Split('.').[0])
                    major >= 10, launchOrExit host.Muxer [] file = Error invalidConfigFile
                )
                |> List.distinct

            // Each generation agrees with itself, and the two disagree.
            for generation in refuses |> List.map fst |> List.distinct do
                refuses
                |> List.filter (fun (g, _) -> g = generation)
                |> List.length
                |> shouldEqual 1

            if refuses.Length = 2 then
                refuses |> List.map snd |> List.distinct |> List.length |> shouldEqual 2

    /// Members of `runtimeOptions` other than `configProperties`, from which the generated documents below are drawn:
    /// most are fine, so that many documents are launched, and each kind of failure is there.
    let private genOptionMembers : Gen<string list> =
        /// A member which is usually absent or fine, and sometimes one of the ways it can be wrong.
        let optionMember (fine : string list) (wrong : string list) : Gen<string option> =
            Gen.frequency
                [
                    yield 5, Gen.constant None
                    if not fine.IsEmpty then
                        yield 5, Gen.elements fine |> Gen.map Some
                    yield 1, Gen.elements wrong |> Gen.map Some
                ]

        let reference (extra : string) =
            "{ \"name\": \"Microsoft.NETCore.App\", \"version\": \"8.0.0\"" + extra + " }"

        let framework (reference : string) = "\"framework\": " + reference

        [
            optionMember
                [
                    "\"rollForward\": \"LatestMajor\""
                    "\"rollForward\": \"latestmajor\""
                    "\"rollForward\": \"LatestMajor\\u0000x\""
                ]
                [ "\"rollForward\": \"Sideways\"" ; "\"rollForward\": 1" ]
            optionMember [] [ "\"applyPatches\": true" ; "\"applyPatches\": \"x\"" ]
            optionMember
                []
                [
                    "\"rollForwardOnNoCandidateFx\": 2"
                    "\"rollForwardOnNoCandidateFx\": \"2\""
                ]
            optionMember
                [
                    "\"additionalProbingPaths\": \"/p\""
                    "\"additionalProbingPaths\": [\"/p\"]"
                ]
                [ "\"additionalProbingPaths\": 1" ; "\"additionalProbingPaths\": [\"/p\", 2]" ]
            optionMember [ "\"tfm\": \"net8.0\"" ] [ "\"tfm\": 8" ]
            Gen.frequency
                [
                    1, Gen.constant None
                    8, Gen.constant (Some (framework (reference "")))
                    2,
                    Gen.elements
                        [
                            framework (reference ", \"rollForward\": \"LatestMajor\"")
                            framework (reference ", \"rollForward\": \"Sideways\"")
                            framework (reference ", \"applyPatches\": false")
                            framework "{ \"name\": \"Microsoft.NETCore.App\" }"
                            framework "\"Microsoft.NETCore.App\""
                        ]
                    |> Gen.map Some
                ]
            optionMember
                [ "\"frameworks\": []" ]
                [
                    "\"frameworks\": [" + reference "" + "]"
                    "\"frameworks\": [{ \"name\": \"\", \"version\": \"8.0.0\" }]"
                    "\"frameworks\": {}"
                ]
            optionMember
                []
                [
                    "\"includedFrameworks\": []"
                    "\"includedFrameworks\": [{ \"name\": \"A\", \"version\": \"1.0.0\" }]"
                    "\"includedFrameworks\": [{ \"name\": \"A\" }]"
                ]
        ]
        |> Gen.sequenceToList
        |> Gen.map (List.choose id)
        |> Gen.bind Gen.shuffle
        |> Gen.map List.ofArray

    /// Over generated `runtimeOptions`, and with `DOTNET_ROLL_FORWARD` unset, valid or not, every real host either
    /// refuses the file exactly where `Parse` says it does, or puts in the property bag what `Parse` says.
    [<Test>]
    [<Platform(Exclude = "Win")>]
    let ``the real hosts refuse a file exactly where Parse says they do`` () =
        let hosts = probeHosts.Force ()

        let cases =
            Gen.zip
                genOptionMembers
                (Gen.frequency
                    [
                        6, Gen.constant None
                        1, Gen.constant (Some "LatestMajor")
                        1, Gen.constant (Some "latestMAJOR")
                        1, Gen.constant (Some "Sideways")
                    ])
            // A fixed seed, so that the guards below hold or fail the same way each run.
            |> Gen.sampleWithSeed (Rnd (20261221UL, 0x9E3779B97F4A7C15UL)) 20 60

        let outcomes =
            cases
            |> Array.Parallel.map (fun (members, rollForward) ->
                let file = withOptions (String.Join (", ", members))

                let ours =
                    ConfigProperties.Parse (file, DevRuntimeConfig.Absent, Option.toObj rollForward, HostPlatform.Unix)
                    |> ofResult

                let environment =
                    rollForward |> Option.map (fun v -> "DOTNET_ROLL_FORWARD", v) |> Option.toList

                // Any outcome agrees with NotReproducible, so a host is launched only where it can disagree.
                let hosts =
                    match ours with
                    | NotReproducible _ -> []
                    | _ -> hosts

                for host in hosts do
                    let theirs = launchOrExit host.Muxer environment file

                    if not (agreesWithHost ours theirs) then
                        failwith
                            $"for the document\n%s{Text.Encoding.UTF8.GetString file}\nwith DOTNET_ROLL_FORWARD %A{rollForward}, hostfxr %s{host.HostFxrVersion} gave %A{theirs} and Parse %A{ours}"

                ours
            )

        // Guard against a generator from which nothing can be learned: some of each kind of answer.
        let count predicate =
            outcomes |> Seq.filter predicate |> Seq.length

        count (
            function
            | Properties p -> not p.IsEmpty
            | _ -> false
        )
        |> shouldBeGreaterThan 10

        count (
            function
            | HostWouldReject _ -> true
            | _ -> false
        )
        |> shouldBeGreaterThan 5

    // ------------------------------------------------------------------
    // The names the host sets itself, against the real hosts.
    // ------------------------------------------------------------------

    /// Each refusal and non-refusal above is what every real host does: it exits with `LibHostDuplicateProperty`
    /// exactly where `Parse` says the host refuses the file.
    [<Test>]
    [<Platform(Exclude = "Win")>]
    let ``the real hosts refuse a name they own exactly where Parse says they do`` () =
        let cases =
            [
                for name in hostOwnedNames do
                    yield $"{{ \"%s{name}\": \"forged\" }}", true

                yield "{ \"FX_DEPS_FILE\\u0000x\": \"forged\" }", true
                yield """{ "trusted_platform_assemblies": "not the real one" }""", false

                for value, refused in
                    [
                        "\"true\"", true
                        "\"TRUE\"", true
                        "true", true
                        "\"true\\u0000x\"", true
                        "\"false\"", false
                        "\" true\"", false
                        "1", false
                    ] do
                    yield $"{{ \"APP_PATHS\": \"/a\", \"%s{setAppPaths.ToLowerInvariant ()}\": %s{value} }}", refused

                yield $"{{ \"%s{setAppPaths}\": \"true\" }}", false
            ]

        for body, refused in cases do
            let file = utf8 (document body)

            let ours =
                match
                    ConfigProperties.Parse (file, DevRuntimeConfig.Absent, null, HostPlatform.Unix)
                    |> ofResult
                with
                | HostWouldReject _ -> true
                | _ -> false

            ours |> shouldEqual refused

            for host in probeHosts.Force () do
                let theirs = launchOrExit host.Muxer [] file = Error duplicateProperty

                if theirs <> refused then
                    failwith $"for %s{body}, hostfxr %s{host.HostFxrVersion} refused it: %b{theirs}; Parse: %b{ours}"

    /// The reason `HOST_RUNTIME_CONTRACT` is not reproduced: the hosts here, all 8 or later, refuse it. (hostpolicy 7,
    /// which adds no such property, cannot run the probe.)
    [<Test>]
    [<Platform(Exclude = "Win")>]
    let ``the real hosts from 8 refuse HOST_RUNTIME_CONTRACT`` () =
        let file = utf8 (document """{ "HOST_RUNTIME_CONTRACT": "0x1" }""")

        for host in probeHosts.Force () do
            (host.HostFxrVersion, launchOrExit host.Muxer [] file)
            |> shouldEqual (host.HostFxrVersion, Error duplicateProperty)

    /// Over generated `configProperties` drawing on the names the host sets itself, the switch, and its spellings, every
    /// real host refuses the file exactly where `Parse` says it does, or puts in the property bag what `Parse` says.
    [<Test>]
    [<Platform(Exclude = "Win")>]
    let ``the real hosts refuse the names they own exactly where Parse says they do`` () =
        let hosts = probeHosts.Force ()

        let genMember : Gen<string * string> =
            Gen.frequency
                [
                    6, Gen.elements [ "\"P\"", "\"v\"" ; "\"Q\"", "1" ; "\"trusted_platform_assemblies\"", "\"x\"" ]
                    2,
                    Gen.elements hostOwnedNames
                    |> Gen.map (fun name -> $"\"%s{name}\"", "\"forged\"")
                    3, Gen.constant ("\"APP_PATHS\"", "\"/a\"")
                    4,
                    Gen.zip
                        (Gen.elements
                            [
                                setAppPaths
                                setAppPaths.ToLowerInvariant ()
                                setAppPaths.ToUpperInvariant ()
                            ])
                        (Gen.elements [ "\"true\"" ; "true" ; "\"TRUE\"" ; "\"false\"" ; "1" ])
                    |> Gen.map (fun (name, value) -> $"\"%s{name}\"", value)
                ]

        let documents =
            Gen.listOf genMember
            |> Gen.map (fun members ->
                members
                |> List.map (fun (name, value) -> name + ": " + value)
                |> String.concat ", "
                |> fun body -> utf8 (document ("{ " + body + " }"))
            )
            // A fixed seed, so that the guards below hold or fail the same way each run.
            |> Gen.sampleWithSeed (Rnd (20261222UL, 0x9E3779B97F4A7C15UL)) 6 50

        let outcomes =
            documents
            |> Array.Parallel.map (fun file ->
                let ours = readAs HostPlatform.Unix file

                let hosts =
                    match ours with
                    | NotReproducible _ -> []
                    | _ -> hosts

                for host in hosts do
                    let theirs = launchOrExit host.Muxer [] file

                    if not (agreesWithHost ours theirs) then
                        failwith
                            $"for the document\n%s{Text.Encoding.UTF8.GetString file}\nhostfxr %s{host.HostFxrVersion} gave %A{theirs} and Parse %A{ours}"

                ours
            )

        let count predicate =
            outcomes |> Seq.filter predicate |> Seq.length

        count (
            function
            | Properties p -> not p.IsEmpty
            | _ -> false
        )
        |> shouldBeGreaterThan 5

        count (
            function
            | HostWouldReject _ -> true
            | _ -> false
        )
        |> shouldBeGreaterThan 10

    /// Over generated runtimeconfig.dev.json and runtimeconfig.json pairs, each with generated `runtimeOptions` and
    /// properties which sometimes share names, every real host refuses the application exactly where `Parse` says it
    /// does, or puts in the property bag what `Parse` says.
    [<Test>]
    [<Platform(Exclude = "Win")>]
    let ``the real hosts read a runtimeconfig.dev.json and a runtimeconfig.json as Parse says they do`` () =
        let hosts = probeHosts.Force ()

        // Mostly names of their own, so that many pairs are read; sometimes a name both set, alike or not, or the
        // host's own.
        let genProperties : Gen<string> =
            Gen.frequency
                [
                    8, Gen.elements [ "\"A\": \"a\"" ; "\"B\": 1" ; "\"E\": [true]" ]
                    2, Gen.constant "\"C\": \"c\""
                    1, Gen.constant "\"C\": \"other\""
                    1, Gen.constant "\"FX_DEPS_FILE\": \"x\""
                ]
            |> Gen.listOf
            |> Gen.map (fun members -> "{ " + String.concat ", " members + " }")

        let genFile (frameworkWeight : int) : Gen<byte[]> =
            Gen.zip3
                genProperties
                genOptionMembers
                (Gen.frequency [ 4, Gen.constant false ; frameworkWeight, Gen.constant true ])
            |> Gen.map (fun (properties, members, withFramework) ->
                // Rolling forward, so that every host finds the framework, and reaches hostpolicy.
                let members =
                    if withFramework then
                        "\"rollForward\": \"LatestMajor\"" :: "\"framework\": " + netCore :: members
                        |> List.distinctBy (fun m -> m.Split(':').[0])
                    else
                        members

                let members = "\"configProperties\": " + properties :: members
                utf8 ("{ \"runtimeOptions\": { " + String.concat ", " members + " } }")
            )

        let cases =
            Gen.zip (genFile 1) (genFile 4)
            // A fixed seed, so that the guards below hold or fail the same way each run.
            |> Gen.sampleWithSeed (Rnd (20261223UL, 0x9E3779B97F4A7C15UL)) 6 120

        let outcomes =
            cases
            |> Array.Parallel.map (fun (dev, main) ->
                let ours =
                    ConfigProperties.Parse (main, DevRuntimeConfig.Of dev, null, HostPlatform.Unix)
                    |> ofResult

                let hosts =
                    match ours with
                    | NotReproducible _ -> []
                    | _ -> hosts

                for host in hosts do
                    let theirs = launchWithDevOrExit host.Muxer [] main (Some dev)

                    if not (agreesWithHost ours theirs) then
                        failwith
                            $"for the runtimeconfig.dev.json\n%s{Text.Encoding.UTF8.GetString dev}\nand runtimeconfig.json\n%s{Text.Encoding.UTF8.GetString main}\nhostfxr %s{host.HostFxrVersion} gave %A{theirs} and Parse %A{ours}"

                ours
            )


        let count predicate =
            outcomes |> Seq.filter predicate |> Seq.length

        count (
            function
            | Properties p -> p.Count >= 2
            | _ -> false
        )
        |> shouldBeGreaterThan 10

        count (
            function
            | HostWouldReject _ -> true
            | _ -> false
        )
        |> shouldBeGreaterThan 10

    /// The real hosts refuse a runtimeconfig.json they cannot parse, after a runtimeconfig.dev.json which leaves the
    /// generations holding different references but is not undefined to either.
    [<Test>]
    [<Platform(Exclude = "Win")>]
    let ``the real hosts refuse an unparseable runtimeconfig.json after a dev file the generations read differently``
        ()
        =
        for host in probeHosts.Force () do
            let theirs =
                launchWithDevOrExit
                    host.Muxer
                    []
                    (utf8 "}{")
                    (Some (utf8 """{ "runtimeOptions": { "framework": { "name": "A" } } }"""))

            (host.HostFxrVersion, theirs)
            |> shouldEqual (host.HostFxrVersion, Error invalidConfigFile)
