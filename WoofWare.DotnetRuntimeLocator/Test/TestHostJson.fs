namespace WoofWare.DotnetRuntimeLocator.Test

open System
open System.Diagnostics
open System.IO
open System.Runtime.InteropServices
open System.Text.Json
open System.Text.RegularExpressions
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.DotnetRuntimeLocator

/// The host's JSON reader, `HostJson`, which reads runtimeconfig files as the .NET host's rapidjson does.
///
/// The oracle for most of this is the real host. `the reader agrees with the real host on generated documents`
/// runs the real muxer on an application whose runtimeconfig.json holds a generated document, and reads from its
/// trace whether the host parsed it and, if not, rapidjson's error message and the offset it reported. Ours must
/// match both exactly.
[<TestFixture>]
module TestHostJson =

    let private utf8 (s : string) : byte[] = Text.Encoding.UTF8.GetBytes s

    /// A parsed value as an F# value, which (unlike `HostJsonValue`, whose lists compare by reference) compares
    /// structurally. A string which is not UTF-8 is kept as its description.
    type private Tree =
        | TNull
        | TBool of bool
        | TInt of Int128
        | TReal of string
        | TString of string
        | TArray of Tree list
        | TObject of (string * Tree) list

    let rec private tree (value : HostJsonValue) : Tree =
        match value with
        | :? HostJsonValue.Null -> TNull
        | :? HostJsonValue.Boolean as b -> TBool b.Value
        | :? HostJsonValue.Integer as i -> TInt i.Value
        | :? HostJsonValue.Real as r -> TReal r.Token
        | :? HostJsonValue.String as s -> TString (string<HostString> s.Value)
        | :? HostJsonValue.Array as a -> a.Items |> Seq.map tree |> List.ofSeq |> TArray
        | :? HostJsonValue.Object as o ->
            o.Members
            |> Seq.map (fun kvp -> string<HostString> kvp.Key, tree kvp.Value)
            |> List.ofSeq
            |> TObject
        | other -> failwith $"unrecognised value %O{other}"

    /// What the host made of a file.
    type private Outcome =
        | Parsed
        /// rapidjson's error message, and the offset it reported.
        | ParseError of message : string * offset : int
        | NotAnObject
        /// The host failed before parsing: hostfxr 7 to 9 cannot get the size of some files.
        | CouldNotRead
        | Unknowable

    /// A page size, for examples which do not depend on it.
    let private pageSize = 4096

    let private outcomeOfParse (parse : HostJsonParse) : Outcome =
        match parse with
        | :? HostJsonParse.Parsed -> Outcome.Parsed
        | :? HostJsonParse.Unknowable -> Outcome.Unknowable
        | :? HostJsonParse.Rejected as r ->
            let m = Regex.Match (r.Reason, @"^(?<message>.*) \(at offset (?<offset>\d+)\)$")

            if m.Success then
                Outcome.ParseError (m.Groups.["message"].Value, int m.Groups.["offset"].Value)
            elif r.Reason.Contains "where the host expects a JSON object" then
                Outcome.NotAnObject
            elif r.Reason.Contains "could not get the size of the file" then
                Outcome.CouldNotRead
            else
                failwith $"unexpected rejection: %s{r.Reason}"
        | other -> failwith $"unrecognised parse outcome %O{other}"

    /// What every generation of the host's reader makes of `file`, if they agree.
    let private ourOutcome (platform : HostPlatform) (file : byte[]) : Outcome =
        HostJson.Parse (file, platform, pageSize) |> outcomeOfParse

    /// What one generation of the host's reader makes of `file`.
    let private ourOutcomeAs (reader : HostJsonReader) (platform : HostPlatform) (file : byte[]) : Outcome =
        HostJson.ParseAs (file, platform, reader, pageSize) |> outcomeOfParse

    let private parseOk (platform : HostPlatform) (file : byte[]) : HostJsonValue.Object =
        match HostJson.Parse (file, platform, pageSize) with
        | :? HostJsonParse.Parsed as p -> p.Root
        | other -> failwith $"expected a parse, got %O{other}"

    /// A real `dotnet` installation to compare with: its muxer, and the generation of the host's reader its hostfxr
    /// has.
    type private OracleHost =
        {
            Muxer : string
            HostFxrVersion : string
            Reader : HostJsonReader
        }

    /// The installation at `root`, whose muxer runs the highest hostfxr in its host/fxr.
    let private oracleHost (root : string) : OracleHost =
        let muxer =
            Path.Combine (
                root,
                (if OperatingSystem.IsWindows () then
                     "dotnet.exe"
                 else
                     "dotnet")
            )

        if not (File.Exists muxer) then
            failwith $"expected a dotnet muxer at %s{muxer}"

        let version =
            Directory.GetDirectories (Path.Combine (root, "host", "fxr"))
            |> Array.map Path.GetFileName
            |> Array.maxBy (fun v -> Version.Parse (v.Split('-').[0]))

        let reader =
            match int (version.Split('.').[0]) with
            | 7
            | 8 -> HostJsonReader.Net7To8
            | 9 -> HostJsonReader.Net9
            | 10 -> HostJsonReader.Net10
            | 11 -> HostJsonReader.Net11
            | _ -> failwith $"hostfxr %s{version} at %s{root} is no generation of the host's reader which is modelled"

        {
            Muxer = muxer
            HostFxrVersion = version
            Reader = reader
        }

    /// The installation running these tests, and those named in WOOFWARE_TEST_DOTNET_HOSTS, which the development
    /// shell sets to installations of the other generations of the host's reader.
    let private oracleHosts : Lazy<OracleHost list> =
        lazy
            let running =
                DirectoryInfo(RuntimeEnvironment.GetRuntimeDirectory ())
                    .Parent.Parent.Parent.FullName

            let others =
                match Environment.GetEnvironmentVariable "WOOFWARE_TEST_DOTNET_HOSTS" with
                | null -> []
                | roots ->
                    roots.Split (Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                    |> List.ofArray

            running :: others |> List.map oracleHost

    /// hostfxr 10 and 11 report a parse failure one way, and hostfxr 7 to 9 another.
    let private parseFailure =
        Regex
            @"JSON parsing exception: (?<message>.*) \[offset (?<offset>\d+): line \d+, column \d+\]|A JSON parsing exception occurred in \[.*?\], offset (?<offset>\d+) \(line \d+, column \d+\): (?<message>.*)"

    /// What the real host `muxer` makes of `file` as an application's runtimeconfig.json, read from its trace.
    let private hostOutcome (muxer : string) (file : byte[]) : Outcome =
        let dir =
            Path.Combine (Path.GetTempPath (), "locator-hostjson-" + Path.GetRandomFileName ())

        Directory.CreateDirectory dir |> ignore<DirectoryInfo>

        try
            let appDll = Path.Combine (dir, "app.dll")
            File.WriteAllText (appDll, "not an assembly")
            File.WriteAllBytes (Path.Combine (dir, "app.runtimeconfig.json"), file)
            let traceFile = Path.Combine (dir, "trace.txt")

            let psi = ProcessStartInfo (muxer, [ "exec" ; appDll ])
            psi.RedirectStandardOutput <- true
            psi.RedirectStandardError <- true
            psi.UseShellExecute <- false

            for name in
                [
                    "COREHOST_TRACE"
                    "COREHOST_TRACE_VERBOSITY"
                    "COREHOST_TRACEFILE"
                    "DOTNET_HOST_TRACE"
                    "DOTNET_HOST_TRACE_VERBOSITY"
                    "DOTNET_HOST_TRACEFILE"
                ] do
                psi.Environment.Remove name |> ignore<bool>

            psi.Environment.["COREHOST_TRACE"] <- "1"
            psi.Environment.["COREHOST_TRACEFILE"] <- traceFile

            use proc = Process.Start psi
            let stdout = proc.StandardOutput.ReadToEndAsync ()
            let stderr = proc.StandardError.ReadToEndAsync ()

            if not (proc.WaitForExit (TimeSpan.FromMinutes 1.0)) then
                proc.Kill true
                failwith "the host did not exit within a minute"

            stdout.Wait ()
            stderr.Wait ()

            let trace = File.ReadAllText traceFile
            let m = parseFailure.Match trace
            // Every host logs this once it has read the runtimeconfig, whether or not it then found it valid; without
            // it, the host stopped somewhere this oracle does not understand.
            let finished =
                trace.Contains (
                    // The host logs the path with symbolic links resolved, so look for this run's directory by name.
                    Path.GetFileName dir
                    + string Path.DirectorySeparatorChar
                    + "app.runtimeconfig.json] is valid=["
                )

            if not finished then
                failwith $"the host never finished reading the runtimeconfig:\n%s{trace}"
            elif m.Success then
                Outcome.ParseError (m.Groups.["message"].Value.TrimEnd (), int m.Groups.["offset"].Value)
            elif trace.Contains "Expected a JSON object" then
                Outcome.NotAnObject
            elif trace.Contains "Failed to get size of file [" then
                Outcome.CouldNotRead
            elif
                trace.Contains "Failed to parse file ["
                || trace.Contains "Cannot use file stream"
            then
                failwith $"could not read the host's verdict from its trace:\n%s{trace}"
            else
                Outcome.Parsed
        finally
            Directory.Delete (dir, true)

    /// Off Windows, check that every real host's outcome for `file` is what its generation of the reader says.
    let private assertEveryHostAgrees (file : byte[]) : unit =
        if not (OperatingSystem.IsWindows ()) then
            for host in oracleHosts.Force () do
                hostOutcome host.Muxer file
                |> shouldEqual (ourOutcomeAs host.Reader HostPlatform.Unix file)

    /// `file` legibly: printable ASCII as itself, everything else as an escape.
    let private describe (file : byte[]) : string =
        file
        |> Array.map (fun b ->
            if b >= 0x20uy && b < 0x7Fuy && b <> byte '\\' then
                string (char b)
            else
                $"\\x%02X{b}"
        )
        |> String.concat ""

    // ------------------------------------------------------------------
    // Generated documents, for comparison with the real host.
    // ------------------------------------------------------------------

    let private genFrom (pieces : string list) : Gen<byte[]> = Gen.elements pieces |> Gen.map utf8

    let private genBytes (pieces : byte[] list) : Gen<byte[]> = Gen.elements pieces

    /// Whitespace and comments, mostly well-formed, so that most documents get far enough to exercise the rest of
    /// the grammar; the malformed ones, and the comments which swallow what follows them, are rarer.
    let private genSpace : Gen<byte[]> =
        Gen.frequency
            [
                10, Gen.constant [||]
                5, genFrom [ " " ; "\n" ; "\r\n" ; "\t" ; "\r" ; "   " ]
                3,
                genFrom
                    [
                        "/* c */"
                        "/**/"
                        "/***/"
                        "/* * / */"
                        "// c\n"
                        "//\n"
                        "// c\r\n"
                        "/* \r */"
                        "//   x\n"
                        "/* é */"
                        " /* a */ // b\n "
                    ]
                1, genFrom [ "// c\r" ; "/* c" ; "/ " ; "/* \u0000 */" ; "//" ; "/*/" ; "/" ]
            ]

    let private genStringPiece : Gen<byte[]> =
        Gen.frequency
            [
                12,
                genFrom
                    [
                        "a"
                        "Z0"
                        " "
                        "é"
                        "€"
                        "\U0001F600"
                        " "
                        "\u007F"
                        "\\\""
                        "\\\\"
                        "\\/"
                        "\\b"
                        "\\f"
                        "\\n"
                        "\\r"
                        "\\t"
                        "\\u0041"
                        "\\u00e9"
                        "\\u00E9"
                        "\\u0000"
                        "\\uD83D\\uDE00"
                        "\\u2028"
                        "{}[],:"
                    ]
                2,
                genFrom
                    [
                        "\\uD800"
                        "\\uDC00"
                        "\\uD800\\u0041"
                        "\\uD800x"
                        "\\uDBFF\\uDBFF"
                        "\\uDC00\\uDC00"
                        "\\uDC00\\uD800"
                        "\\uZZZZ"
                        "\\u12"
                        "\\x"
                        "\\'"
                        "\\U0041"
                        "\t"
                        "\n"
                        "\u0001"
                        "\u001F"
                    ]
                2,
                genBytes
                    [
                        [| 0x80uy |]
                        [| 0xC0uy ; 0xAFuy |]
                        [| 0xEDuy ; 0xA0uy ; 0x80uy |]
                        [| 0xFFuy |]
                        [| 0xF4uy ; 0x90uy ; 0x80uy ; 0x80uy |]
                        [| 0xE2uy |]
                        [| 0xC3uy |]
                    ]
                1, genBytes [ [| 0uy |] ]
            ]

    let private genString : Gen<byte[]> =
        gen {
            let! pieces = Gen.listOf genStringPiece |> Gen.resize 6
            let! closed = Gen.frequency [ 30, Gen.constant true ; 1, Gen.constant false ]

            return
                Array.concat
                    [
                        utf8 "\""
                        yield! pieces
                        if closed then utf8 "\"" else [||]
                    ]
        }

    let private genDigits (minLength : int) (maxLength : int) : Gen<string> =
        gen {
            let! length = Gen.choose (minLength, maxLength)
            let! digits = Gen.arrayOfLength length (Gen.choose (0, 9))
            return digits |> Array.map string<int> |> String.concat ""
        }

    /// Numbers, concentrating on the boundaries rapidjson treats specially: the 32- and 64-bit integer limits, the
    /// fast path at 2^53, 17 significant digits, the double's range, and its exponent checks.
    let private genNumber : Gen<string> =
        let fixedNumbers =
            [
                "0"
                "-0"
                "1"
                "-1"
                "42"
                "2147483647"
                "2147483648"
                "-2147483648"
                "-2147483649"
                "4294967295"
                "4294967296"
                "9007199254740993"
                "9223372036854775807"
                "9223372036854775808"
                "-9223372036854775808"
                "-9223372036854775809"
                "18446744073709551615"
                "18446744073709551616"
                "1.5"
                "-0.0"
                "0.1"
                "1e3"
                "1E+3"
                "1e-3"
                "1e308"
                "1e309"
                "10e308"
                "0.1e309"
                "0e309"
                "0e400"
                "1.7976931348623157e308"
                "1.7976931348623158e308"
                "1.7976931348623159e308"
                "17976931348623157e292"
                "1e-400"
                "0.0000000000000000000001e330"
                String.replicate 310 "9"
                String.replicate 310 "9" + "e-10"
                "1" + String.replicate 400 "0" + "e-700"
                // A 309-digit integer just below double's maximum, which overflows if the host fuses d * 10 + digit
                // into a multiply-add and does not otherwise.
                "179769313486231521476439160239662677901371738857609880552963466423513631909460120353987211494791430433306887008284311343530124711893968695610010220948918690327106620522661563351980387388427837750338079838644533833682933109482471201291045864499390416830586034626223253153716971019106446070501014816613625302451"
            ]

        let malformed =
            [
                "-"
                "01"
                "1."
                "1.e3"
                ".5"
                "+1"
                "1e"
                "1e+"
                "-a"
                "Infinity"
                "NaN"
                "0x10"
                "--1"
            ]

        let constructed =
            gen {
                let! minus = Gen.elements [ "" ; "" ; "-" ]

                let! integer =
                    Gen.frequency
                        [
                            3, Gen.constant "0"
                            10, genDigits 1 25 |> Gen.map (fun d -> "1" + d)
                            1, genDigits 300 320 |> Gen.map (fun d -> "1" + d)
                        ]

                let! fraction =
                    Gen.frequency
                        [
                            3, Gen.constant ""
                            2, genDigits 1 30 |> Gen.map (fun d -> "." + d)
                            1, genDigits 1 30 |> Gen.map (fun d -> "." + String.replicate 25 "0" + d)
                        ]

                let! exponent =
                    Gen.frequency
                        [
                            3, Gen.constant ""
                            2,
                            gen {
                                let! e = Gen.elements [ "e" ; "E" ]
                                let! sign = Gen.elements [ "" ; "+" ; "-" ]
                                let! digits = Gen.oneof [ genDigits 1 3 ; Gen.elements [ "308" ; "309" ; "0308" ] ]
                                return e + sign + digits
                            }
                        ]

                return minus + integer + fraction + exponent
            }

        /// Numbers within a few units in the last place of double's maximum, with the decimal point anywhere: the
        /// overflow check is the one place the double's exact value matters, and where the point falls decides
        /// how many digits each of rapidjson's stages (integer, the fraction's 2^53 fast path, then 17 significant
        /// digits) accumulates.
        let nearMaximum =
            gen {
                let maximum =
                    "17976931348623157081452742373170435679807056752584499659891747680315726078002853876058955863276687817154045895351438246423432132688946418276846754670353751698604991057655128207624549009038932894407586850845513394230458323690322294816580855933212334827479"

                let! length = Gen.choose (16, 24)
                let! changeCount = Gen.choose (0, 3)

                let! changes = Gen.listOfLength changeCount (Gen.zip (Gen.choose (14, length - 1)) (Gen.choose (0, 9)))

                let digits =
                    let chars = maximum.Substring(0, length).ToCharArray ()

                    for position, digit in changes do
                        chars.[position] <- char (int '0' + digit)

                    String chars

                let! split = Gen.choose (1, min (length - 1) 12)
                let! shift = Gen.elements [ 0 ; 0 ; 0 ; -1 ; 1 ]
                return $"%s{digits.Substring (0, split)}.%s{digits.Substring split}e%d{308 - (split - 1) + shift}"
            }

        Gen.frequency
            [
                4, Gen.elements fixedNumbers
                1, Gen.elements malformed
                6, constructed
                2, nearMaximum
            ]

    let rec private genValue (size : int) : Gen<byte[]> =
        let leaves =
            Gen.frequency
                [
                    3, genFrom [ "null" ; "true" ; "false" ]
                    1, genFrom [ "nul" ; "tru" ; "fals" ; "nulll" ; "True" ; "undefined" ; "'x'" ]
                    6, genNumber |> Gen.map utf8
                    6, genString
                ]

        if size <= 0 then
            leaves
        else

        let smaller = genValue (size / 3)

        let separated (opening : string) (closing : string) (items : Gen<byte[]>) =
            gen {
                let! items = Gen.listOf items |> Gen.resize 4
                let! before = genSpace
                let! after = genSpace

                let! separator = Gen.frequency [ 20, Gen.constant "," ; 1, Gen.elements [ "" ; ",," ; ";" ] ]

                let! trailing = Gen.frequency [ 20, Gen.constant "" ; 1, Gen.constant "," ]
                let! closed = Gen.frequency [ 30, Gen.constant true ; 1, Gen.constant false ]

                return
                    Array.concat
                        [
                            utf8 opening
                            before
                            Array.concat (
                                List.mapi
                                    (fun i item -> if i = 0 then item else Array.append (utf8 separator) item)
                                    items
                            )
                            utf8 trailing
                            after
                            if closed then utf8 closing else [||]
                        ]
            }

        let member' =
            gen {
                let! key = Gen.frequency [ 20, genString ; 1, genFrom [ "1" ; "key" ; "'k'" ; "" ] ]

                let! s1 = genSpace
                let! colon = Gen.frequency [ 20, Gen.constant ":" ; 1, Gen.elements [ "" ; "=" ; "::" ] ]
                let! s2 = genSpace
                let! value = smaller
                let! s3 = genSpace
                return Array.concat [ key ; s1 ; utf8 colon ; s2 ; value ; s3 ]
            }

        Gen.frequency
            [
                3, leaves
                1, separated "[" "]" (Gen.map2 Array.append smaller genSpace)
                2, separated "{" "}" member'
            ]

    /// A runtimeconfig-shaped document with a generated value inside it; sometimes a byte-order mark before it and
    /// content after it, and sometimes a generated value in place of the whole document.
    let private genDocument : Gen<byte[]> =
        gen {
            // A byte-order mark, and the stray pieces of one which hostfxr 11 skips and the others do not.
            let! bom =
                Gen.frequency
                    [
                        16, Gen.constant [||]
                        2, Gen.constant [| 0xEFuy ; 0xBBuy ; 0xBFuy |]
                        1,
                        genBytes
                            [
                                [| 0xEFuy ; 0xBBuy ; 0xBFuy ; 0xEFuy ; 0xBBuy ; 0xBFuy |]
                                [| 0xEFuy ; 0xBBuy ; 0xBFuy ; 0xBBuy |]
                                [| 0xEFuy ; 0xBBuy ; 0xBFuy ; 0xEFuy ; 0xBFuy |]
                                [| 0xEFuy ; 0xBBuy |]
                                [| 0xBFuy |]
                                [| 0xEFuy ; 0xBBuy ; 0xBEuy |]
                            ]
                    ]

            let! spaces = Gen.listOfLength 9 genSpace
            let! value = Gen.sized (fun size -> genValue (min size 30))

            let! trailing =
                Gen.frequency
                    [
                        5, Gen.constant [||]
                        1, genFrom [ " {\"another\": 1}" ; " not JSON" ; "\u0000junk" ; "}" ]
                        1, genBytes [ [| 0xFFuy |] ; [| 0x0Duy |] ]
                    ]

            let! wholeValue = Gen.frequency [ 15, Gen.constant false ; 1, Gen.constant true ]

            let s i = List.item i spaces

            let body =
                if wholeValue then
                    Array.concat [ s 0 ; value ; s 1 ]
                else
                    Array.concat
                        [
                            s 0
                            utf8 "{"
                            s 1
                            utf8 "\"runtimeOptions\""
                            s 2
                            utf8 ":"
                            s 3
                            utf8 "{"
                            s 4
                            utf8 "\"probe\""
                            s 5
                            utf8 ":"
                            s 6
                            value
                            s 7
                            utf8 "}"
                            s 8
                            utf8 "}"
                        ]

            return Array.concat [ bom ; body ; trailing ]
        }

    /// Every generation of the host's reader has a real host to compare with. Off Windows, the development shell
    /// provides them; run the tests inside it.
    [<Test>]
    [<Platform(Exclude = "Win")>]
    let ``there is a real host for every generation of the reader`` () =
        oracleHosts.Force ()
        |> List.map _.Reader
        |> List.distinct
        |> List.sort
        |> shouldEqual (List.ofSeq HostJson.Readers)

    [<Test>]
    [<Platform(Exclude = "Win")>]
    let ``each generation of the reader agrees with its real host on generated documents`` () =
        for host in oracleHosts.Force () do
            let outcomes = Collections.Generic.List<Outcome> ()

            let property (file : byte[]) : unit =
                // The page size where this runs, which is where the real host runs.
                let ours =
                    HostJson.ParseAs (file, HostPlatform.Unix, host.Reader, Environment.SystemPageSize)
                    |> outcomeOfParse

                if ours <> Outcome.Unknowable then
                    let theirs = hostOutcome host.Muxer file
                    outcomes.Add theirs

                    if ours <> theirs then
                        failwith
                            $"for the document\n%s{describe file}\nhostfxr %s{host.HostFxrVersion}'s outcome was %A{theirs} and that of %A{host.Reader} was %A{ours}"

            Check.One (Config.QuickThrowOnFailure.WithMaxTest 400, Prop.forAll (Arb.fromGen genDocument) property)

            // Guard against a generator which only ever produces one outcome, which would make the comparison
            // vacuous.
            let parsed = outcomes |> Seq.filter ((=) Outcome.Parsed) |> Seq.length

            let failed =
                outcomes
                |> Seq.filter (
                    function
                    | Outcome.ParseError _ -> true
                    | _ -> false
                )
                |> Seq.length

            parsed |> shouldBeGreaterThan (outcomes.Count / 10)
            failed |> shouldBeGreaterThan (outcomes.Count / 10)

    /// The reader answers only where every generation gives the same answer.
    [<Test>]
    let ``the reader answers only where every generation agrees`` () =
        let property (file : byte[], windows : bool) : unit =
            let platform = if windows then HostPlatform.Windows else HostPlatform.Unix

            let each =
                HostJson.Readers
                |> Seq.map (fun r -> HostJson.ParseAs (file, platform, r, pageSize))
                |> List.ofSeq

            match HostJson.Parse (file, platform, pageSize) with
            | :? HostJsonParse.Parsed as p ->
                for e in each do
                    match e with
                    | :? HostJsonParse.Parsed as q -> tree q.Root |> shouldEqual (tree p.Root)
                    | other -> failwith $"answered %O{p} where one generation says %O{other}"
            | :? HostJsonParse.Rejected ->
                for e in each do
                    (e :? HostJsonParse.Rejected) |> shouldEqual true
            | :? HostJsonParse.Unknowable ->
                let agreeing =
                    (each |> List.forall (fun e -> e :? HostJsonParse.Rejected))
                    || (each
                        |> List.forall (fun e ->
                            match e, each.Head with
                            | (:? HostJsonParse.Parsed as a), (:? HostJsonParse.Parsed as b) ->
                                tree a.Root = tree b.Root
                            | _ -> false
                        ))

                agreeing |> shouldEqual false
            | other -> failwith $"unrecognised parse outcome %O{other}"

        let gen = Gen.zip genDocument (ArbMap.defaults |> ArbMap.generate<bool>)
        Check.One (Config.QuickThrowOnFailure.WithMaxTest 2000, Prop.forAll (Arb.fromGen gen) property)

    // ------------------------------------------------------------------
    // Properties which need no host.
    // ------------------------------------------------------------------

    /// A well-formed JSON value, for the properties below.
    type private Json =
        | JNull
        | JBool of bool
        | JInt of Int128
        | JReal of string
        | JString of string
        | JArray of Json list
        | JObject of (string * Json) list

    let private genText : Gen<string> =
        ArbMap.defaults
        |> ArbMap.generate<char>
        |> Gen.filter (Char.IsSurrogate >> not)
        |> Gen.listOf
        |> Gen.map (fun chars -> String (Array.ofList chars))
        |> fun g ->
            Gen.frequency
                [
                    4, g
                    1, Gen.map (fun s -> s + "\U0001F600") g
                    1, Gen.elements [ "runtimeOptions" ; "a" ; "" ]
                ]

    let private genJson : Gen<Json> =
        let rec go (size : int) : Gen<Json> =
            let leaves =
                [
                    Gen.constant JNull
                    ArbMap.defaults |> ArbMap.generate<bool> |> Gen.map JBool
                    ArbMap.defaults
                    |> ArbMap.generate<int64>
                    |> Gen.map (Int128.op_Implicit >> JInt)
                    ArbMap.defaults
                    |> ArbMap.generate<uint64>
                    |> Gen.map (Int128.op_Implicit >> JInt)
                    Gen.elements
                        [
                            "1.5"
                            "-0.0"
                            "1e3"
                            "2E-7"
                            "18446744073709551616"
                            "-9223372036854775809"
                        ]
                    |> Gen.map JReal
                    genText |> Gen.map JString
                ]

            if size <= 0 then
                Gen.oneof leaves
            else
                let smaller = go (size / 2)

                Gen.oneof (
                    leaves
                    @ [
                        Gen.listOf smaller |> Gen.map JArray
                        // Repeated keys too: the reader keeps every member, in order.
                        Gen.zip (Gen.oneof [ genText ; Gen.elements [ "k" ; "k" ] ]) smaller
                        |> Gen.listOf
                        |> Gen.map JObject
                    ]
                )

        Gen.sized go

    let rec private expectedTree (json : Json) : Tree =
        match json with
        | JNull -> TNull
        | JBool b -> TBool b
        | JInt i -> TInt i
        | JReal r -> TReal r
        | JString s -> TString s
        | JArray items -> items |> List.map expectedTree |> TArray
        | JObject members -> members |> List.map (fun (k, v) -> k, expectedTree v) |> TObject

    let rec private hostValue (json : Json) : HostJsonValue =
        match json with
        | JNull -> HostJsonValue.Null () :> HostJsonValue
        | JBool b -> HostJsonValue.Boolean b
        | JInt i -> HostJsonValue.Integer i
        | JReal r -> HostJsonValue.Real r
        | JString s -> HostJsonValue.String (HostString (utf8 s))
        | JArray items -> HostJsonValue.Array (items |> List.map hostValue)
        | JObject members ->
            members
            |> List.map (fun (k, v) -> Collections.Generic.KeyValuePair (HostString (utf8 k), hostValue v))
            |> HostJsonValue.Object
            :> HostJsonValue

    /// Every value which differs from `json` in one place: a container's contents reversed, a member renamed, a
    /// value replaced.
    let rec private variants (json : Json) : Json list =
        let replaced =
            match json with
            | JNull -> [ JBool false ; JArray [] ; JString "" ]
            | _ -> [ JNull ]

        let within =
            match json with
            | JArray items ->
                [
                    yield JArray (List.rev items)
                    for i, item in List.indexed items do
                        for v in variants item do
                            yield JArray (List.updateAt i v items)
                ]
            | JObject members ->
                [
                    yield JObject (List.rev members)
                    for i, (k, value) in List.indexed members do
                        yield JObject (List.updateAt i (k + "x", value) members)

                        for v in variants value do
                            yield JObject (List.updateAt i (k, v) members)
                ]
            | _ -> []

        replaced @ within

    /// `Parse` compares what the generations of the reader parse by a canonical encoding, which must be equal
    /// exactly when the values are.
    [<Test>]
    let ``two values share a canonical encoding exactly when they are the same`` () =
        let genPair =
            gen {
                let! a = genJson
                let! choice = Gen.choose (0, 2)

                match choice with
                | 0 -> return a, a
                | 1 ->
                    let! b = Gen.elements (variants a)
                    return a, b
                | _ ->
                    let! b = genJson
                    return a, b
            }

        let property (a : Json, b : Json) =
            let same =
                (HostJson.Canonical (hostValue a))
                    .AsSpan()
                    .SequenceEqual (HostJson.Canonical (hostValue b))

            same |> shouldEqual (expectedTree a = expectedTree b)

        Check.One (Config.QuickThrowOnFailure.WithMaxTest 2000, Prop.forAll (Arb.fromGen genPair) property)

    let private relaxed =
        JsonSerializerOptions (Encoder = Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping)

    /// Render `json`, with `space` between every pair of tokens, quoting strings either way JSON allows: escaping
    /// everything non-ASCII, or almost nothing.
    let rec private render (space : unit -> string) (escapeAll : bool) (json : Json) : string =
        let quote (s : string) =
            if escapeAll then
                JsonSerializer.Serialize s
            else
                JsonSerializer.Serialize (s, relaxed)

        let go = render space escapeAll

        match json with
        | JNull -> "null"
        | JBool true -> "true"
        | JBool false -> "false"
        | JInt i -> i.ToString (Globalization.CultureInfo.InvariantCulture)
        | JReal r -> r
        | JString s -> quote s
        | JArray items ->
            let s = space ()
            let inner = items |> List.map (fun i -> s + go i + space ()) |> String.concat ","
            "[" + space () + inner + "]"
        | JObject members ->
            let inner =
                members
                |> List.map (fun (k, v) -> space () + quote k + space () + ":" + space () + go v + space ())
                |> String.concat ","

            "{" + space () + inner + "}"

    let private spaces =
        [|
            ""
            " "
            "\n"
            "\r\n"
            "\t"
            "/* c */"
            "// c\n"
            "/**/"
            " // \r   \n"
        |]

    /// Any well-formed document parses to the value it describes, whatever whitespace and comments sit between its
    /// tokens and however its strings are escaped: duplicates kept, member order kept, integers held as integers
    /// and everything with a fraction, an exponent or too many digits held as a double.
    [<Test>]
    let ``a well-formed document parses to what it says, however it is spaced and escaped`` () =
        let property (members : (string * Json) list, seed : int, escapeAll : bool) : bool =
            let random = Random seed
            let space () = spaces.[random.Next spaces.Length]
            let root = JObject members
            let file = utf8 (render space escapeAll root)

            let unix = parseOk HostPlatform.Unix file |> tree
            let windows = parseOk HostPlatform.Windows file |> tree
            unix = expectedTree root && windows = unix

        let gen =
            Gen.zip3
                (Gen.zip genText genJson |> Gen.listOf)
                (ArbMap.defaults |> ArbMap.generate<int>)
                (ArbMap.defaults |> ArbMap.generate<bool>)

        Check.One (Config.QuickThrowOnFailure.WithMaxTest 500, Prop.forAll (Arb.fromGen gen) property)

    /// On Windows the host decodes every string as UTF-8 as it parses, refusing the document at the first sequence
    /// which is not well-formed; on Unix it copies the bytes. .NET's strict UTF-8 decoder is the oracle for
    /// well-formedness, so this checks the port of rapidjson's decoder against it, offsets included.
    [<Test>]
    let ``on Windows a string must be UTF-8, and on Unix it need not be`` () =
        let genContent =
            Gen.frequency [ 1, Gen.choose (0x20, 0x7E) ; 3, Gen.choose (0x80, 0xFF) ]
            |> Gen.filter (fun b -> b <> int '"' && b <> int '\\')
            |> Gen.map byte
            |> Gen.arrayOf

        let property (content : byte[]) : bool =
            let prefix = utf8 "{\"k\":\""
            let file = Array.concat [ prefix ; content ; utf8 "\"}" ]

            let firstInvalid =
                let mutable span = ReadOnlySpan<byte> content
                let mutable index = 0
                let mutable result = -1

                while result < 0 && not span.IsEmpty do
                    let status, _, consumed = Text.Rune.DecodeFromUtf8 span

                    if status = Buffers.OperationStatus.Done then
                        index <- index + consumed
                        span <- span.Slice consumed
                    else
                        result <- index

                result

            let unix = parseOk HostPlatform.Unix file
            let unixString = (unix.FirstMember "k" :?> HostJsonValue.String).Value

            match ourOutcome HostPlatform.Windows file with
            | Outcome.Parsed ->
                let windows = parseOk HostPlatform.Windows file

                firstInvalid < 0
                && (windows.FirstMember "k" :?> HostJsonValue.String).Value = unixString
            | Outcome.ParseError ("Invalid encoding in string.", offset) ->
                firstInvalid >= 0
                && offset = prefix.Length + firstInvalid
                && isNull unixString.Text
            | _ -> false

        Check.One (Config.QuickThrowOnFailure.WithMaxTest 2000, Prop.forAll (Arb.fromGen genContent) property)

    // ------------------------------------------------------------------
    // Examples.
    // ------------------------------------------------------------------

    let private outcomeOf (s : string) : Outcome = ourOutcome HostPlatform.Unix (utf8 s)

    [<Test>]
    let ``comments are allowed wherever whitespace is`` () =
        parseOk HostPlatform.Unix (utf8 "/* a */ { // b\n \"k\" /**/ : /* c */ 1 // d\n } ")
        |> tree
        |> shouldEqual (TObject [ "k", TInt (Int128.op_Implicit 1) ])

    [<Test>]
    let ``trailing commas are not allowed`` () =
        outcomeOf """{"k": 1,}"""
        |> shouldEqual (Outcome.ParseError ("Missing a name for object member.", 8))

        outcomeOf """{"k": [1,]}"""
        |> shouldEqual (Outcome.ParseError ("Invalid value.", 9))

    /// kParseStopWhenDoneFlag: anything after the first value is not read at all, however malformed.
    [<Test>]
    let ``content after the root value is ignored`` () =
        parseOk HostPlatform.Unix (Array.append (utf8 """{"k": 1} {"another": "document"} ]]""") [| 0xFFuy |])
        |> tree
        |> shouldEqual (TObject [ "k", TInt (Int128.op_Implicit 1) ])

    [<Test>]
    let ``the root must be an object`` () =
        outcomeOf "[]" |> shouldEqual Outcome.NotAnObject
        outcomeOf "\"s\"" |> shouldEqual Outcome.NotAnObject
        outcomeOf "1" |> shouldEqual Outcome.NotAnObject

    [<Test>]
    let ``an empty file is refused`` () =
        match HostJson.Parse ([||], HostPlatform.Unix, pageSize) with
        | :? HostJsonParse.Rejected as r -> r.Reason |> shouldContainText "empty"
        | other -> failwith $"expected a rejection, got %O{other}"

    /// parse_file skips exactly a UTF-8 byte-order mark, and detects no other encoding.
    [<Test>]
    let ``a UTF-8 byte-order mark is skipped and other encodings are refused`` () =
        let document = """{"k": "v"}"""

        parseOk HostPlatform.Unix (Array.append [| 0xEFuy ; 0xBBuy ; 0xBFuy |] (utf8 document))
        |> tree
        |> shouldEqual (TObject [ "k", TString "v" ])

        for encoding in [ Text.Encoding.Unicode ; Text.Encoding.BigEndianUnicode ; Text.Encoding.UTF32 ] do
            let file = Array.append (encoding.GetPreamble ()) (encoding.GetBytes document)

            match ourOutcome HostPlatform.Unix file with
            | Outcome.ParseError _ -> ()
            | other -> failwith $"expected %s{encoding.EncodingName} to be refused, got %A{other}"

    /// rapidjson reads a C string, so a raw NUL ends the input wherever it is: inside the root it cuts the document
    /// short, and after it nothing changes. The escape `\u0000` is no such thing.
    [<Test>]
    let ``a raw NUL ends the input`` () =
        let withNul (before : string) (after : string) =
            Array.concat [ utf8 before ; [| 0uy |] ; utf8 after ]

        ourOutcome HostPlatform.Unix (withNul "{\"k\": /* a" "b */ 1}")
        |> shouldEqual (Outcome.ParseError ("Unspecific syntax error.", 10))

        ourOutcome HostPlatform.Unix (withNul "{\"k\": 1}" "garbage")
        |> shouldEqual Outcome.Parsed

        let escaped = parseOk HostPlatform.Unix (utf8 """{"k": "a\u0000b"}""")
        let value = (escaped.FirstMember "k" :?> HostJsonValue.String).Value
        value.ContainsNul |> shouldEqual true
        string<HostString> (value.TruncatedAtNul ()) |> shouldEqual "a"

    /// A `\u` escape of a surrogate must be a high surrogate followed at once by an escaped low one; except that
    /// hostfxr 7 and 8 take an escaped low surrogate on its own as it is. So a file holding one is read differently
    /// by different hosts, and no answer is given for it.
    [<TestCase("\\uD83D\\uDE00", true, true)>]
    [<TestCase("\\uD800", false, false)>]
    [<TestCase("\\uD800x", false, false)>]
    [<TestCase("\\uD800\\u0041", false, false)>]
    [<TestCase("\\uDBFF\\uDBFF", false, false)>]
    [<TestCase("\\uDC00", true, false)>]
    [<TestCase("\\uDC00\\uDC00", true, false)>]
    [<TestCase("\\uDC00\\uD800", false, false)>]
    let ``surrogate escapes must pair`` (escaped : string, parsesBefore9 : bool, parsesFrom9 : bool) =
        let file = utf8 $"""{{"k": "a%s{escaped}"}}"""

        for reader in HostJson.Readers do
            let parses =
                if reader = HostJsonReader.Net7To8 then
                    parsesBefore9
                else
                    parsesFrom9

            match ourOutcomeAs reader HostPlatform.Unix file with
            | Outcome.Parsed -> parses |> shouldEqual true
            | Outcome.ParseError ("The surrogate pair in string is invalid.", _) -> parses |> shouldEqual false
            | other -> failwith $"unexpected outcome %A{other}"

        let expected =
            match parsesBefore9, parsesFrom9 with
            | true, true -> Outcome.Parsed
            | false, false -> ourOutcomeAs HostJsonReader.Net11 HostPlatform.Unix file
            | _ -> Outcome.Unknowable

        ourOutcome HostPlatform.Unix file |> shouldEqual expected
        assertEveryHostAgrees file

    /// rapidjson's FindMember finds the first member of a name, compares names exactly (case and all), and decodes
    /// escapes in names as in values.
    [<Test>]
    let ``member lookup is exact, first-wins and sees through escapes`` () =
        let root =
            parseOk HostPlatform.Unix (utf8 """{"rab": 1, "rab": 2, "RAB": 3, "rab\u0000": 4}""")

        root.Members.Count |> shouldEqual 4
        root.FirstMember "rab" |> tree |> shouldEqual (TInt (Int128.op_Implicit 1))
        root.FirstMember "RAB" |> tree |> shouldEqual (TInt (Int128.op_Implicit 3))
        root.FirstMember "Rab" |> shouldEqual null

    /// rapidjson sets no depth limit of its own; it parses by recursion, so the host's stack sets one, and past a
    /// depth no build tool comes near this refuses rather than guess where that is. Deep nesting must come back as
    /// an answer, not a stack overflow here.
    [<Test>]
    let ``nesting is read to a depth and refused beyond it`` () =
        let nested (depth : int) =
            // The root object is one level, so this value is depth - 1 more.
            utf8 (
                "{\"k\": "
                + String.replicate (depth - 1) "["
                + String.replicate (depth - 1) "]"
                + "}"
            )

        ourOutcome HostPlatform.Unix (nested 200) |> shouldEqual Outcome.Parsed

        ourOutcome HostPlatform.Unix (nested HostJson.MaxDepth)
        |> shouldEqual Outcome.Parsed

        ourOutcome HostPlatform.Unix (nested (HostJson.MaxDepth + 1))
        |> shouldEqual Outcome.Unknowable

        ourOutcome HostPlatform.Unix (nested 1_000_000)
        |> shouldEqual Outcome.Unknowable

    /// hostfxr 10 maps the file into memory and parses it as a C string, so when a parse runs off the end of a file
    /// whose length is a whole number of pages, it reads memory which may not be mapped. The other generations do
    /// not: hostfxr 7 to 9 read a copy with a NUL after it, and hostfxr 11 reads with a bound.
    [<Test>]
    let ``hostfxr 10 running off the end of a file a whole number of pages long is unknowable`` () =
        let unterminated (length : int) =
            let start = utf8 "{\"k\": \""
            Array.append start (Array.create (length - start.Length) (byte 'a'))

        let missingQuote (offset : int) =
            Outcome.ParseError ("Missing a closing quotation mark in string.", offset)

        for reader in HostJson.Readers do
            let expected =
                if reader = HostJsonReader.Net10 then
                    Outcome.Unknowable
                else
                    missingQuote 4096

            HostJson.ParseAs (unterminated 4096, HostPlatform.Unix, reader, 4096)
            |> outcomeOfParse
            |> shouldEqual expected

            // With bigger pages, the same file ends partway through one.
            HostJson.ParseAs (unterminated 4096, HostPlatform.Unix, reader, 16384)
            |> outcomeOfParse
            |> shouldEqual (missingQuote 4096)

            HostJson.ParseAs (unterminated 4095, HostPlatform.Unix, reader, 4096)
            |> outcomeOfParse
            |> shouldEqual (missingQuote 4095)

        HostJson.Parse (unterminated 4096, HostPlatform.Unix, 4096)
        |> outcomeOfParse
        |> shouldEqual Outcome.Unknowable

        HostJson.Parse (unterminated 4096, HostPlatform.Unix, 16384)
        |> outcomeOfParse
        |> shouldEqual (missingQuote 4096)

        // A complete document never reads past its closing brace, so its length does not matter.
        let complete = utf8 ("{\"k\": \"" + String.replicate (4096 - 9) "a" + "\"}")
        complete.Length |> shouldEqual 4096
        ourOutcome HostPlatform.Unix complete |> shouldEqual Outcome.Parsed

    /// The deepest nesting the reader vouches for is read, and the generations compared, on a thread with .NET's
    /// default stack size.
    [<Test>]
    let ``nesting to the deepest vouched for is read on an ordinary stack`` () =
        let file =
            utf8 (
                "{\"k\": "
                + String.replicate (HostJson.MaxDepth - 1) "{\"k\": "
                + "1"
                + String.replicate (HostJson.MaxDepth - 1) "}"
                + "}"
            )

        let mutable outcome = None

        let thread =
            Threading.Thread (
                (fun () -> outcome <- Some (HostJson.Parse (file, HostPlatform.Unix, pageSize))),
                1536 * 1024
            )

        thread.Start ()
        thread.Join ()

        match outcome with
        | Some (:? HostJsonParse.Parsed) -> ()
        | other -> failwith $"expected a parse, got %O{other}"

    /// However little stack the caller has left, the reader gives an answer rather than overflowing it: where it runs
    /// short, it says so.
    [<TestCase(96)>]
    [<TestCase(160)>]
    [<TestCase(256)>]
    let ``the reader does not overflow a small stack`` (kib : int) =
        let file =
            utf8 (String.replicate HostJson.MaxDepth "[" + String.replicate HostJson.MaxDepth "]")

        let mutable outcome = None

        let thread =
            Threading.Thread (
                (fun () -> outcome <- Some (HostJson.Parse (file, HostPlatform.Unix, pageSize))),
                kib * 1024
            )

        thread.Start ()
        thread.Join ()

        match outcome with
        | Some (:? HostJsonParse.Rejected as r) -> r.Reason |> shouldContainText "expects a JSON object"
        | Some (:? HostJsonParse.Unknowable as u) -> u.Reason |> shouldContainText "stack"
        | other -> failwith $"unexpected outcome %O{other}"

    /// rapidjson converts a 64-bit unsigned integer to a double with the C++ compiler's conversion, which rounds once,
    /// to nearest with ties to even; .NET's own parsing of the decimal is the oracle for that.
    [<Test>]
    let ``64-bit unsigned integers are converted to the nearest double`` () =
        let genHigh =
            gen {
                let! high = Gen.choose (0, Int32.MaxValue) |> Gen.map uint64
                let! low = Gen.choose (0, Int32.MaxValue) |> Gen.map uint64
                // Bits 0 to 10 are those a double of 2^63 or more cannot hold: force them to a tie, or just past one.
                let! lowBits =
                    Gen.elements [ None ; Some 0x400UL ; Some 0x401UL ; Some 0x3FFUL ; Some 0UL ; Some 0x7FFUL ]

                let value = (1UL <<< 63) ||| (high <<< 32) ||| low

                return
                    match lowBits with
                    | None -> value
                    | Some bits -> (value &&& ~~~ 0x7FFUL) ||| bits
            }

        let gen =
            Gen.frequency
                [
                    1, ArbMap.defaults |> ArbMap.generate<uint64>
                    3, genHigh
                    1, Gen.elements [ 0UL ; 1UL ; (1UL <<< 63) - 1UL ; 1UL <<< 63 ; UInt64.MaxValue ]
                ]

        let property (value : uint64) =
            HostJson.ToDouble value
            |> shouldEqual (
                Double.Parse (
                    value.ToString (Globalization.CultureInfo.InvariantCulture),
                    Globalization.CultureInfo.InvariantCulture
                )
            )

        Check.One (Config.QuickThrowOnFailure.WithMaxTest 10000, Prop.forAll (Arb.fromGen gen) property)

    /// hostfxr 11 reads through rapidjson's EncodedInputStream, which skips each of EF, BB and BF that comes next,
    /// after the host has already skipped a whole byte-order mark. The other generations skip only the one whole
    /// byte-order mark.
    [<TestCase("EF BB BF EF BB BF")>]
    [<TestCase("EF BB BF BB BF")>]
    [<TestCase("EF BB BF EF BF")>]
    [<TestCase("BF")>]
    [<TestCase("BB")>]
    let ``hostfxr 11 skips stray pieces of a byte-order mark`` (prefix : string) =
        let file =
            Array.append (Convert.FromHexString (prefix.Replace (" ", ""))) (utf8 """{"k": 1}""")

        for reader in HostJson.Readers do
            match ourOutcomeAs reader HostPlatform.Unix file with
            | Outcome.Parsed -> reader |> shouldEqual HostJsonReader.Net11
            | Outcome.ParseError ("Invalid value.", 0) -> reader |> shouldNotEqual HostJsonReader.Net11
            | other -> failwith $"unexpected outcome %A{other} for %A{reader}"

        ourOutcome HostPlatform.Unix file |> shouldEqual Outcome.Unknowable
        assertEveryHostAgrees file

    /// hostfxr 7 to 9 read three bytes to look for a byte-order mark whenever a file starts with EF; when the file is
    /// shorter than that, the read leaves their stream failed, and they cannot get the file's size.
    [<TestCase("EF", "Invalid value.", 1)>]
    [<TestCase("EF BB", "Invalid value.", 2)>]
    let ``hostfxr 7 to 9 cannot read a file which is the start of a byte-order mark``
        (bytes : string, hostfxr10 : string, hostfxr11Offset : int)
        =
        let file = Convert.FromHexString (bytes.Replace (" ", ""))

        ourOutcomeAs HostJsonReader.Net7To8 HostPlatform.Unix file
        |> shouldEqual Outcome.CouldNotRead

        ourOutcomeAs HostJsonReader.Net9 HostPlatform.Unix file
        |> shouldEqual Outcome.CouldNotRead

        ourOutcomeAs HostJsonReader.Net10 HostPlatform.Unix file
        |> shouldEqual (Outcome.ParseError (hostfxr10, 0))

        ourOutcomeAs HostJsonReader.Net11 HostPlatform.Unix file
        |> shouldEqual (Outcome.ParseError ("The document is empty.", hostfxr11Offset))

        HostJson.Parse (file, HostPlatform.Unix, pageSize) :? HostJsonParse.Rejected
        |> shouldEqual true

        assertEveryHostAgrees file

    /// On Windows, hostfxr 7 to 9 read the file through a text-mode stream, which may stop at a Ctrl-Z. A parse which
    /// reaches one is unknowable; one which finishes first is not.
    [<Test>]
    let ``on Windows a Ctrl-Z which hostfxr 7 to 9 reach is unknowable`` () =
        let reached = utf8 "{\"k\": 1 /* \u001A */}"
        let notReached = utf8 "{\"k\": 1} \u001A"

        for reader in HostJson.Readers do
            let expected =
                if reader = HostJsonReader.Net7To8 || reader = HostJsonReader.Net9 then
                    Outcome.Unknowable
                else
                    Outcome.Parsed

            ourOutcomeAs reader HostPlatform.Windows reached |> shouldEqual expected
            ourOutcomeAs reader HostPlatform.Unix reached |> shouldEqual Outcome.Parsed

            ourOutcomeAs reader HostPlatform.Windows notReached
            |> shouldEqual Outcome.Parsed

        ourOutcome HostPlatform.Windows reached |> shouldEqual Outcome.Unknowable
        ourOutcome HostPlatform.Unix reached |> shouldEqual Outcome.Parsed

    /// The numbers whose classification decides whether a document parses at all: rapidjson's double conversion,
    /// reproduced. The near-maximum 309-digit integer is one which fused multiply-add would overflow and unfused
    /// arithmetic does not; the host is built without contraction, and measured on osx-arm64 it parses.
    [<TestCase("1e308", true)>]
    [<TestCase("1e309", false)>]
    [<TestCase("10e308", false)>]
    [<TestCase("0e309", false)>]
    [<TestCase("0.0e309", true)>]
    [<TestCase("1e-400", true)>]
    [<TestCase("1.7976931348623157e308", true)>]
    [<TestCase("1.7976931348623159e308", false)>]
    [<TestCase("179769313486231521476439160239662677901371738857609880552963466423513631909460120353987211494791430433306887008284311343530124711893968695610010220948918690327106620522661563351980387388427837750338079838644533833682933109482471201291045864499390416830586034626223253153716971019106446070501014816613625302451",
               true)>]
    // Numbers which rapidjson reads in three stages (integer part, then the fraction while it fits in 2^53, then
    // up to 17 significant digits as a double), and which land on either side of the maximum according to exactly
    // how many digits each stage takes.
    [<TestCase("1797693.13486231580e302", true)>]
    [<TestCase("17976.931348623158081452e304", true)>]
    [<TestCase("17976931.34862315908e301", false)>]
    [<TestCase("179769.31348623159041e303", false)>]
    // An integer part of 2^63 or more, which .NET 8's JIT on x64 converts to a double by rounding twice.
    [<TestCase("1797693134862315414400e287", true)>]
    let ``numbers too big for a double fail the document`` (number : string, parses : bool) =
        let file = $"""{{"k": %s{number}}}"""

        match outcomeOf file with
        | Outcome.Parsed -> parses |> shouldEqual true
        | Outcome.ParseError ("Number too big to be stored in double.", 6) -> parses |> shouldEqual false
        | other -> failwith $"unexpected outcome %A{other}"

        assertEveryHostAgrees (utf8 file)

    [<TestCase("-0", "0")>]
    [<TestCase("-9223372036854775808", "-9223372036854775808")>]
    [<TestCase("18446744073709551615", "18446744073709551615")>]
    let ``integers are held as integers`` (token : string, expected : string) =
        parseOk HostPlatform.Unix (utf8 $"""{{"k": %s{token}}}""")
        |> tree
        |> shouldEqual (
            TObject
                [
                    "k", TInt (Int128.Parse (expected, Globalization.CultureInfo.InvariantCulture))
                ]
        )

    [<TestCase("18446744073709551616")>]
    [<TestCase("-9223372036854775809")>]
    [<TestCase("1.0")>]
    [<TestCase("1e0")>]
    let ``other numbers are held as doubles`` (token : string) =
        parseOk HostPlatform.Unix (utf8 $"""{{"k": %s{token}}}""")
        |> tree
        |> shouldEqual (TObject [ "k", TReal token ])
