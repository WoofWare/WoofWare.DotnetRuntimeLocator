namespace WoofWare.DotnetRuntimeLocator.Test

open System
open System.IO
open System.Runtime.InteropServices
open System.Text.Json
open FsCheck
open FsCheck.FSharp
open WoofWare.DotnetRuntimeLocator

/// What more than one test fixture needs: the real hosts the tests compare with, and well-formed JSON to give them.
module HostTestSupport =

    /// A real `dotnet` installation to compare with: its muxer, and the generation of the host's reader its hostfxr
    /// has.
    type OracleHost =
        {
            Muxer : string
            HostFxrVersion : string
            Reader : HostJsonReader
        }

    /// The installation at `root`, whose muxer runs the highest hostfxr in its host/fxr.
    let oracleHost (root : string) : OracleHost =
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
    let oracleHosts : Lazy<OracleHost list> =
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

    /// A well-formed JSON value, for the properties below.
    type Json =
        | JNull
        | JBool of bool
        | JInt of Int128
        | JReal of string
        | JString of string
        | JArray of Json list
        | JObject of (string * Json) list

    let genText : Gen<string> =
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

    let genJson : Gen<Json> =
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

    let relaxed =
        JsonSerializerOptions (Encoder = Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping)

    /// Render `json`, with `space` between every pair of tokens, quoting strings either way JSON allows: escaping
    /// everything non-ASCII, or almost nothing.
    let rec render (space : unit -> string) (escapeAll : bool) (json : Json) : string =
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

    let spaces =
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
