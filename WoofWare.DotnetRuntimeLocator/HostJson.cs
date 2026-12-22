// Parts of this file are ported from RapidJSON, which is under the MIT licence: see THIRD-PARTY-NOTICES.md.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Text.Unicode;

namespace WoofWare.DotnetRuntimeLocator;

/// <summary>
///     The platform a .NET host runs on, as far as it decides how the host reads a runtimeconfig file. On Windows the
///     host converts every string to UTF-16 as it parses, and so refuses a file holding a string which is not UTF-8,
///     and its older versions may end the file at a Ctrl-Z; elsewhere it keeps a string's bytes as they are, whatever
///     they are.
/// </summary>
public enum HostPlatform
{
    /// <summary>Linux, macOS and the other Unixes: strings are copied byte for byte.</summary>
    Unix,

    /// <summary>Windows: strings are decoded as UTF-8, and a document holding one which is not is refused.</summary>
    Windows
}

/// <summary>
///     A JSON string as the host holds it once parsed: escapes decoded, and on Unix any bytes which are not UTF-8
///     kept exactly as they were.
/// </summary>
internal sealed class HostString : IEquatable<HostString>
{
    private readonly byte[] _bytes;

    /// <param name="bytes">The decoded string, as UTF-8 where it is UTF-8 at all. This takes ownership.</param>
    internal HostString(byte[] bytes)
    {
        _bytes = bytes;
    }

    /// <summary>
    ///     The string, or null when its bytes are not well-formed UTF-8 (which the host allows only on Unix). This is
    ///     decoded afresh each time, rather than held, because most strings in a document are never asked for.
    /// </summary>
    public string? Text => Utf8.IsValid(_bytes) ? Encoding.UTF8.GetString(_bytes) : null;

    /// <summary>The string's bytes, as the host holds them on Unix.</summary>
    public ReadOnlySpan<byte> Bytes => _bytes;

    /// <summary>Whether this holds a NUL, at which the host's C strings stop.</summary>
    public bool ContainsNul => Array.IndexOf(_bytes, (byte)0) >= 0;

    public bool Equals(HostString? other)
    {
        return other is not null && _bytes.AsSpan().SequenceEqual(other._bytes);
    }

    /// <summary>
    ///     Whether this is exactly <paramref name="name" />, as rapidjson's <c>FindMember</c> compares a member name:
    ///     same length and same contents, so a NUL counts like any other character.
    /// </summary>
    public bool Is(string name)
    {
        // A string is the same as this exactly when its UTF-8 is these bytes, if it has UTF-8 (no lone surrogate).
        Debug.Assert(Utf8.IsValid(Encoding.UTF8.GetBytes(name)) && Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(name)) == name,
            "a member name looked up is well-formed UTF-16");
        return Encoding.UTF8.GetByteCount(name) == _bytes.Length && Encoding.UTF8.GetBytes(name).AsSpan().SequenceEqual(_bytes);
    }

    /// <summary>
    ///     Whether this is <paramref name="ascii" /> but for the case of ASCII letters, as <c>strcasecmp</c> compares
    ///     in the C locale: byte by byte, folding <c>A</c> to <c>Z</c> and nothing else.
    /// </summary>
    public bool IsIgnoringAsciiCase(string ascii)
    {
        Debug.Assert(ascii.All(char.IsAscii), "the string compared with is ASCII");
        if (ascii.Length != _bytes.Length) return false;
        for (var i = 0; i < _bytes.Length; i++)
            if (FoldAscii(_bytes[i]) != FoldAscii((byte)ascii[i]))
                return false;
        return true;

        static byte FoldAscii(byte b)
        {
            return b is >= (byte)'A' and <= (byte)'Z' ? (byte)(b + ('a' - 'A')) : b;
        }
    }

    /// <summary>
    ///     This string up to its first NUL: what the host keeps when it copies the string out of the document as a
    ///     C string. Bytes after a NUL may be all that stopped it being UTF-8, so this is cut before decoding.
    /// </summary>
    public HostString TruncatedAtNul()
    {
        var nul = Array.IndexOf(_bytes, (byte)0);
        return nul < 0 ? this : new HostString(_bytes.AsSpan(0, nul).ToArray());
    }

    public override bool Equals(object? obj)
    {
        return obj is HostString other && Equals(other);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.AddBytes(_bytes);
        return hash.ToHashCode();
    }

    public override string ToString()
    {
        return Text ?? $"<not UTF-8: {Convert.ToHexString(_bytes)}>";
    }
}

/// <summary>
///     One generation of the .NET host's JSON reader. hostfxr reads runtimeconfig files with its own copy of rapidjson
///     and its own <c>json_parser_t</c>, and both have changed between major versions; these are the generations from
///     hostfxr 7 to hostfxr 11, each the same across every servicing release of its versions.
/// </summary>
internal enum HostJsonReader
{
    /// <summary>
    ///     hostfxr 7 and 8: rapidjson d87b698 reading a NUL-terminated copy of the file, which it reads through a
    ///     <c>std::ifstream</c>. That rapidjson accepts the escape of a lone low surrogate. On Windows the stream is
    ///     in text mode.
    /// </summary>
    Net7To8,

    /// <summary>hostfxr 9: as hostfxr 7 and 8, but with rapidjson 3f73eda, which refuses a lone low surrogate.</summary>
    Net9,

    /// <summary>
    ///     hostfxr 10: rapidjson 24b5e7a reading the file mapped into memory, with no NUL after it; reading past the
    ///     file's end reads the rest of its last page, and then whatever follows that page.
    /// </summary>
    Net10,

    /// <summary>
    ///     hostfxr 11: rapidjson 24b5e7a reading the mapped file with a bound, through a stream which skips any of the
    ///     bytes EF, BB and BF which start what remains after the byte-order mark.
    /// </summary>
    Net11
}

/// <summary>
///     A JSON value as the host's rapidjson document holds it. This is
///     <c>type HostJsonValue = | Null | True | False | Integer of Int128 | Real of string | String of HostString |
///     Array of HostJsonValue list | Object of (HostString * HostJsonValue) list</c>.
/// </summary>
internal abstract record HostJsonValue
{
    private HostJsonValue()
    {
    }

    /// <summary>A short description of this value's kind, for diagnostics.</summary>
    public abstract string Kind { get; }

    /// <summary><c>null</c>.</summary>
    public sealed record Null : HostJsonValue
    {
        public override string Kind => "null";
    }

    /// <summary><c>true</c> or <c>false</c>.</summary>
    public sealed record Boolean(bool Value) : HostJsonValue
    {
        public override string Kind => "boolean";
    }

    /// <summary>
    ///     A number rapidjson holds as an integer: one with no fraction and no exponent, in
    ///     [<see cref="long.MinValue" />, <see cref="ulong.MaxValue" />].
    /// </summary>
    public sealed record Integer(Int128 Value) : HostJsonValue
    {
        public override string Kind => "integer";
    }

    /// <summary>
    ///     A number rapidjson holds as a double, spelled as the document spells it. Its value is not modelled.
    /// </summary>
    public sealed record Real(string Token) : HostJsonValue
    {
        public override string Kind => "non-integer number";
    }

    /// <summary>A string.</summary>
    public sealed record String(HostString Value) : HostJsonValue
    {
        public override string Kind => "string";
    }

    /// <summary>An array.</summary>
    public sealed record Array(IReadOnlyList<HostJsonValue> Items) : HostJsonValue
    {
        public override string Kind => "array";
    }

    /// <summary>An object, with its members in document order, duplicates and all.</summary>
    public sealed record Object(IReadOnlyList<KeyValuePair<HostString, HostJsonValue>> Members) : HostJsonValue
    {
        public override string Kind => "object";

        /// <summary>
        ///     The value of the first member named exactly <paramref name="name" />, as rapidjson's <c>FindMember</c>
        ///     finds it, or null if there is none.
        /// </summary>
        public HostJsonValue? FirstMember(string name)
        {
            foreach (var member in Members)
                if (member.Key.Is(name))
                    return member.Value;

            return null;
        }
    }
}

/// <summary>
///     What the host makes of a runtimeconfig file's bytes. This is
///     <c>type HostJsonParse = | Parsed of HostJsonValue.Object | Rejected of string | Unknowable of string</c>.
/// </summary>
internal abstract record HostJsonParse
{
    private HostJsonParse()
    {
    }

    /// <summary>The host reads the file as this object.</summary>
    public sealed record Parsed(HostJsonValue.Object Root) : HostJsonParse;

    /// <summary>The host refuses the file, for this reason: it fails to parse, or is not a JSON object.</summary>
    public sealed record Rejected(string Reason) : HostJsonParse;

    /// <summary>
    ///     Whether the host can read the file at all depends on something this library does not know, such as how
    ///     the host was compiled or how much stack it has, for this reason.
    /// </summary>
    public sealed record Unknowable(string Reason) : HostJsonParse;
}

/// <summary>
///     The JSON reader of the .NET host, which hostfxr uses to read runtimeconfig files: the host's
///     <c>json_parser_t::parse_file</c>, which is rapidjson's recursive reader with the flags
///     <c>kParseStopWhenDoneFlag | kParseCommentsFlag</c>, reproduced byte for byte for each generation of it in
///     <see cref="HostJsonReader" />.
/// </summary>
/// <remarks>
///     <para>
///         The file is read as bytes. A UTF-8 byte-order mark is skipped; no other encoding is detected, so a UTF-16
///         file fails on its first byte. The input ends at the first NUL byte or at the end of the file. Comments of both kinds are allowed wherever whitespace is, and the only whitespace
///         is space, tab, carriage return and line feed; a <c>//</c> comment ends only at a line feed. Parsing stops
///         as soon as the first value is complete, so anything after it is ignored. That value must be an object.
///         Member names are case-sensitive and duplicates are kept, in order.
///     </para>
///     <para>
///         A string may not hold a raw control character, may hold only the escapes JSON defines, and may not hold
///         an unpaired surrogate escape (except that hostfxr 7 and 8 allow a lone low one). On Windows its other
///         bytes must be well-formed UTF-8; on Unix they are not checked at all.
///     </para>
///     <para>
///         A number is held as an integer when it has no fraction or exponent and fits in
///         [<see cref="long.MinValue" />, <see cref="ulong.MaxValue" />], and as a double otherwise. rapidjson's
///         conversion to a double is reproduced exactly, because it decides whether a number is too big for a
///         double, which fails the whole document: so <c>1e309</c> fails, and so do <c>0e309</c> (its exponent
///         alone is too big) and a 310-digit integer however small an exponent follows it.
///     </para>
///     <para>
///         Some things are refused as unknowable rather than given an answer: nesting more than
///         <see cref="MaxDepth" /> deep, because rapidjson parses by recursion and at some depth the host runs out of
///         stack and crashes; for hostfxr 10, a parse which reads past the last byte of the file into a page of memory
///         which may not be mapped; and for hostfxr 7 to 9 on Windows, a parse which reaches a Ctrl-Z (0x1A), which
///         the text-mode stream they read the file through may take as the end of the file. (That stream also turns
///         each CR LF into LF, which changes no outcome, only the offsets in error messages, which are not modelled.)
///     </para>
///     <para>
///         <see cref="Parse" /> answers only where every generation gives the same answer, because which hostfxr
///         reads a file depends on what is installed when the application is launched.
///     </para>
/// </remarks>
internal static class HostJson
{
    /// <summary>
    ///     The deepest nesting this will vouch for. rapidjson has no limit of its own and parses recursively, so the
    ///     real limit is the host's stack: measured on osx-arm64 with .NET 11, 100,000 levels parse and 200,000
    ///     crash the host (SIGSEGV), and a Windows main thread has an eighth of that stack. This is far below
    ///     either, and far above anything a build tool writes: the SDK's runtimeconfig files are four deep.
    /// </summary>
    internal const int MaxDepth = 1000;

    /// <summary>
    ///     The longest file this will read. Far longer than any runtimeconfig, and short enough that no count rapidjson
    ///     keeps in an <c>int</c>, such as a number's exponent less its fraction digits, can overflow.
    /// </summary>
    private const int MaxFileLength = 100_000_000;

    /// <summary>The smallest page size of any platform .NET runs on, of which every other is a whole number.</summary>
    internal const int SmallestPageSize = 4096;

    /// <summary>
    ///     rapidjson's <c>escape</c> table: what each character after a backslash stands for, or 0 if it is not a
    ///     single-character escape.
    /// </summary>
    private static readonly byte[] Escapes = BuildEscapes();

    /// <summary>The exact powers of ten from 1e0 to 1e308, as rapidjson's <c>internal::Pow10</c> table holds them.</summary>
    private static readonly double[] PowersOfTen = Enumerable.Range(0, 309)
        .Select(n => double.Parse("1e" + n.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture))
        .ToArray();

    /// <summary>
    ///     rapidjson's <c>UTF8::GetRange</c> table, from Björn Höhrmann's UTF-8 decoder: the class of each byte.
    /// </summary>
    private static readonly byte[] Utf8Range =
    [
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0x10, 0x10, 0x10, 0x10, 0x10, 0x10, 0x10, 0x10, 0x10, 0x10, 0x10, 0x10, 0x10, 0x10, 0x10, 0x10,
        0x40, 0x40, 0x40, 0x40, 0x40, 0x40, 0x40, 0x40, 0x40, 0x40, 0x40, 0x40, 0x40, 0x40, 0x40, 0x40,
        0x20, 0x20, 0x20, 0x20, 0x20, 0x20, 0x20, 0x20, 0x20, 0x20, 0x20, 0x20, 0x20, 0x20, 0x20, 0x20,
        0x20, 0x20, 0x20, 0x20, 0x20, 0x20, 0x20, 0x20, 0x20, 0x20, 0x20, 0x20, 0x20, 0x20, 0x20, 0x20,
        8, 8, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2,
        10, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 4, 3, 3, 11, 6, 6, 6, 5, 8, 8, 8, 8, 8, 8, 8, 8, 8, 8, 8
    ];

    /// <summary>The platform this process runs on, which is the host build a caller here would launch.</summary>
    internal static HostPlatform CurrentPlatform =>
        OperatingSystem.IsWindows() ? HostPlatform.Windows : HostPlatform.Unix;

    private static byte[] BuildEscapes()
    {
        var table = new byte[256];
        table['"'] = (byte)'"';
        table['/'] = (byte)'/';
        table['\\'] = (byte)'\\';
        table['b'] = (byte)'\b';
        table['f'] = (byte)'\f';
        table['n'] = (byte)'\n';
        table['r'] = (byte)'\r';
        table['t'] = (byte)'\t';
        return table;
    }

    /// <summary>The generations of the host's reader, oldest first.</summary>
    internal static readonly IReadOnlyList<HostJsonReader> Readers = Enum.GetValues<HostJsonReader>();

    /// <summary>
    ///     Read <paramref name="file" />, the whole contents of a runtimeconfig file, as every generation of the host's
    ///     <c>json_parser_t::parse_file</c> reads it on <paramref name="platform" />, and give their answer if they
    ///     agree. If they do not, which hostfxr reads the file decides what happens, and the answer is
    ///     <see cref="HostJsonParse.Unknowable" />.
    /// </summary>
    /// <param name="file">The file's bytes.</param>
    /// <param name="platform">The platform the host runs on.</param>
    /// <param name="pageSize">
    ///     The size of a page of memory where the host runs, which decides where hostfxr 10 can safely read past the
    ///     end of the file.
    /// </param>
    public static HostJsonParse Parse(byte[] file, HostPlatform platform, int pageSize)
    {
        // The generations read identically until the parse reaches a point where they differ, so one pass which
        // reaches none of those points is every generation's answer.
        var (newest, divergent) = ParseTracked(file, platform, HostJsonReader.Net11, pageSize);
        if (!divergent) return newest;

        // Otherwise read the file with each generation in turn. The first parsed document is kept until a second
        // arrives, and then only as its canonical encoding; once some generation rejects the file and another parses
        // it, they disagree whatever the documents, and none need be kept.
        HostJsonValue? firstTree = null;
        byte[]? reference = null;
        var sawParse = false;
        var sawRejection = false;
        var sawDifferentParse = false;
        var verdicts = new List<(HostJsonReader Reader, string Verdict)>();

        foreach (var reader in Readers)
        {
            var outcome = reader == HostJsonReader.Net11 ? newest : ParseAs(file, platform, reader, pageSize);
            switch (outcome)
            {
                case HostJsonParse.Unknowable:
                    return outcome;
                case HostJsonParse.Rejected rejected:
                    sawRejection = true;
                    firstTree = null;
                    reference = null;
                    verdicts.Add((reader, $"reject it ({rejected.Reason})"));
                    break;
                case HostJsonParse.Parsed parsed when sawRejection:
                    sawParse = true;
                    verdicts.Add((reader, "parse it"));
                    break;
                case HostJsonParse.Parsed parsed when !sawParse:
                    sawParse = true;
                    firstTree = parsed.Root;
                    verdicts.Add((reader, "parse it"));
                    break;
                case HostJsonParse.Parsed parsed:
                    if (reference is null)
                    {
                        reference = Canonical(firstTree!);
                        firstTree = null;
                    }

                    var same = Canonical(parsed.Root).AsSpan().SequenceEqual(reference);
                    sawDifferentParse |= !same;
                    verdicts.Add((reader, same ? "parse it" : "parse it to a different value"));
                    break;
                default:
                    throw new InvalidOperationException($"unrecognised parse outcome {outcome}");
            }
        }

        var agree = sawParse ? !sawRejection && !sawDifferentParse : sawRejection;
        if (agree) return newest;

        var described = verdicts
            .GroupBy(v => v.Verdict)
            .Select(g => $"{Describe(g.Select(v => v.Reader).ToList())} {g.Key}");

        return new HostJsonParse.Unknowable(
            $"The .NET host's JSON reader has changed between versions, and its versions read this file differently, so what happens depends on which hostfxr is installed: {string.Join("; ", described)}.");
    }

    /// <summary>
    ///     An encoding of <paramref name="root" /> which two values share exactly when they are the same value: the
    ///     same kinds, contents, member names and order. It is built without recursion, so any depth the reader
    ///     accepts can be encoded.
    /// </summary>
    internal static byte[] Canonical(HostJsonValue root)
    {
        using var output = new MemoryStream();
        var buffer = new byte[16];

        void WriteBytes(byte tag, ReadOnlySpan<byte> bytes)
        {
            output.WriteByte(tag);
            BinaryPrimitives.WriteInt32LittleEndian(buffer, bytes.Length);
            output.Write(buffer, 0, 4);
            output.Write(bytes);
        }

        // Values still to write, and the closing marks of containers, in reverse order.
        var pending = new Stack<object>();
        pending.Push(root);

        while (pending.Count > 0)
            switch (pending.Pop())
            {
                case byte closing:
                    output.WriteByte(closing);
                    break;
                case HostString key:
                    WriteBytes((byte)'k', key.Bytes);
                    break;
                case HostJsonValue.Null:
                    output.WriteByte((byte)'n');
                    break;
                case HostJsonValue.Boolean b:
                    output.WriteByte(b.Value ? (byte)'t' : (byte)'f');
                    break;
                case HostJsonValue.Integer i:
                    output.WriteByte((byte)'i');
                    BinaryPrimitives.WriteInt128LittleEndian(buffer, i.Value);
                    output.Write(buffer);
                    break;
                case HostJsonValue.Real r:
                    WriteBytes((byte)'r', Encoding.ASCII.GetBytes(r.Token));
                    break;
                case HostJsonValue.String str:
                    WriteBytes((byte)'s', str.Value.Bytes);
                    break;
                case HostJsonValue.Array a:
                    output.WriteByte((byte)'[');
                    pending.Push((byte)']');
                    for (var index = a.Items.Count - 1; index >= 0; index--) pending.Push(a.Items[index]);
                    break;
                case HostJsonValue.Object o:
                    output.WriteByte((byte)'{');
                    pending.Push((byte)'}');
                    for (var index = o.Members.Count - 1; index >= 0; index--)
                    {
                        pending.Push(o.Members[index].Value);
                        pending.Push(o.Members[index].Key);
                    }

                    break;
                case var other:
                    throw new InvalidOperationException($"unrecognised value {other}");
            }

        return output.ToArray();
    }

    /// <summary>
    ///     <paramref name="value" /> as the nearest double, ties to even, which is how the host's C++ converts a
    ///     64-bit unsigned integer. .NET 8's JIT on x64 without AVX-512 converts one of 2^63 or more by converting it
    ///     as signed and adding 2^64, which rounds twice and can differ; so this converts as the C++ compiler's own
    ///     code does, halving the value but keeping the bit halving loses as a sticky bit, so that the signed
    ///     conversion's single rounding is the right one, and then doubling, which is exact.
    /// </summary>
    internal static double ToDouble(ulong value)
    {
        if (value < 1UL << 63) return (long)value;
        return (long)((value >> 1) | (value & 1)) * 2.0;
    }

    /// <summary>A generation of readers, or several, as the hostfxr versions they are.</summary>
    private static string Describe(IReadOnlyList<HostJsonReader> readers)
    {
        static string Versions(HostJsonReader reader)
        {
            return reader switch
            {
                HostJsonReader.Net7To8 => "7 and 8",
                HostJsonReader.Net9 => "9",
                HostJsonReader.Net10 => "10",
                HostJsonReader.Net11 => "11",
                _ => throw new ArgumentOutOfRangeException(nameof(reader), reader, null)
            };
        }

        return "hostfxr " + string.Join(", ", readers.Select(Versions));
    }

    /// <summary>
    ///     Read <paramref name="file" />, the whole contents of a runtimeconfig file, as one generation of the host's
    ///     <c>json_parser_t::parse_file</c>, <paramref name="reader" />, reads it on <paramref name="platform" />.
    /// </summary>
    /// <param name="file">The file's bytes.</param>
    /// <param name="platform">The platform the host runs on.</param>
    /// <param name="reader">The generation of the host's reader.</param>
    /// <param name="pageSize">The size of a page of memory where the host runs.</param>
    public static HostJsonParse ParseAs(byte[] file, HostPlatform platform, HostJsonReader reader, int pageSize)
    {
        return ParseTracked(file, platform, reader, pageSize).Outcome;
    }

    /// <summary>
    ///     As <see cref="ParseAs" />, and also whether the parse reached any point where the generations of the
    ///     host's reader differ. Where it reached none, every generation reads the file as this one does.
    /// </summary>
    private static (HostJsonParse Outcome, bool Divergent) ParseTracked(
        byte[] file,
        HostPlatform platform,
        HostJsonReader reader,
        int pageSize)
    {
        Debug.Assert(pageSize > 0 && (pageSize & (pageSize - 1)) == 0, "a page size is a power of two");

        // hostfxr 10 and 11 map the file into memory, and mapping zero bytes fails; hostfxr 7 to 9 read nothing, and
        // rapidjson finds the document empty.
        if (file.Length == 0)
            return (new HostJsonParse.Rejected("The file is empty."), false);

        // rapidjson counts string lengths and exponents in 32-bit integers, which a file this large could overflow.
        if (file.Length > MaxFileLength)
            return (
                new HostJsonParse.Unknowable(
                    $"The file is {file.Length} bytes long. Past {MaxFileLength} bytes, rapidjson's 32-bit counts may overflow, and this library does not model that."),
                false);

        // hostfxr 7 to 9 look for a byte-order mark by reading three bytes from their std::ifstream whenever the file
        // starts with EF. In a shorter file that read fails, which leaves the stream failed, so that it cannot then
        // tell them the file's size.
        if (reader is HostJsonReader.Net7To8 or HostJsonReader.Net9 && file is [0xEF] or [0xEF, _])
            return (
                new HostJsonParse.Rejected(
                    $"{Describe([reader])} could not get the size of the file: it starts with EF, as a byte-order mark does, but is too short to hold one, and reading one leaves the host's file stream failed."),
                true);

        var parse = new Reader(file, platform, reader, pageSize);
        var outcome = parse.ParseDocument();
        return (outcome, parse.Divergent);
    }

    /// <summary>
    ///     One pass of rapidjson's reader over one file. Errors are sticky, as rapidjson's are: once one is set,
    ///     every method returns at once without reading further, and the first error is the answer.
    /// </summary>
    private sealed class Reader(byte[] file, HostPlatform platform, HostJsonReader reader, int pageSize)
    {
        /// <summary>
        ///     Where the document starts, after any byte-order mark, which every generation skips (only when it is
        ///     whole) before it gives the rest to rapidjson.
        /// </summary>
        private readonly int _start = file is [0xEF, 0xBB, 0xBF, ..] ? 3 : 0;

        private string? _error;

        /// <summary>The furthest index of <c>file</c> read, which may be past its end.</summary>
        private int _furthestRead = -1;

        private int _pos;

        /// <summary>Whether the parse decoded the escape of a lone low surrogate.</summary>
        private bool _divergentSurrogate;

        /// <summary>Why parsing stopped with no answer at all, if it did.</summary>
        private string? _stoppedUnknowable;

        private bool Failed => _error is not null || _stoppedUnknowable is not null;

        /// <summary>
        ///     Whether this parse reached a point where the generations of the host's reader differ, so that another
        ///     generation might have read the file differently. Set by <see cref="ParseDocument" />.
        /// </summary>
        public bool Divergent { get; private set; }

        public HostJsonParse ParseDocument()
        {
            _pos = _start;

            // A piece of a byte-order mark where the document starts: hostfxr 11 skips it, and the others take it as
            // the start of the document (or, in a file too short to hold a whole mark, cannot read the file at all).
            if (Peek() is 0xEF or 0xBB or 0xBF) Divergent = true;

            // hostfxr 11's rapidjson reads through an EncodedInputStream<UTF8>, whose constructor skips each of the
            // bytes EF, BB and BF in turn if it comes next.
            if (reader == HostJsonReader.Net11)
                foreach (var b in (ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])
                    if (Peek() == b)
                        Take();

            var root = ParseRoot();

            // At the end of the file, the generations differ in what they read next: hostfxr 10 may read past its
            // mapping, and hostfxr 11 stays at the end where the others read on past their NUL.
            if (_furthestRead >= file.Length) Divergent = true;
            if (_divergentSurrogate) Divergent = true;

            // On Windows, hostfxr 7 to 9 may end the file at a Ctrl-Z.
            if (platform == HostPlatform.Windows)
            {
                var ctrlZ = System.Array.IndexOf(file, (byte)0x1A, _start);
                if (ctrlZ >= 0 && _furthestRead >= ctrlZ) Divergent = true;
            }

            // hostfxr 10 parses the mapped file as a C string, and the file has no NUL after it. Past its end, the
            // rest of its last page reads as zero; reading past that page is a crash on some hosts, and the parse
            // result on others, so whichever way the parse went, no answer can be given.
            if (reader == HostJsonReader.Net10)
            {
                var mapped = (file.Length + pageSize - 1) / pageSize * pageSize;
                if (_furthestRead >= mapped)
                    return new HostJsonParse.Unknowable(
                        $"hostfxr 10 would read past the end of the file, which is a whole number of {pageSize}-byte pages long, into memory which may not be mapped.");
            }

            // hostfxr 7 to 9 read the file through a std::ifstream, which on Windows is in text mode, and the C
            // runtime's text mode may end the file at a Ctrl-Z. Where the parse never reaches one, it cannot matter.
            if (platform == HostPlatform.Windows && reader is HostJsonReader.Net7To8 or HostJsonReader.Net9)
            {
                var ctrlZ = System.Array.IndexOf(file, (byte)0x1A, _start);
                if (ctrlZ >= 0 && _furthestRead >= ctrlZ)
                    return new HostJsonParse.Unknowable(
                        $"{Describe([reader])} on Windows would read the file as text, and reach a Ctrl-Z (at offset {ctrlZ - _start}), which may end it there.");
            }

            if (_stoppedUnknowable is not null) return new HostJsonParse.Unknowable(_stoppedUnknowable);
            if (_error is not null) return new HostJsonParse.Rejected(_error);

            // json_parser_t::parse_raw_data, after a successful parse.
            if (root is not HostJsonValue.Object obj)
                return new HostJsonParse.Rejected(
                    $"The file holds a JSON {root!.Kind} where the host expects a JSON object.");

            return new HostJsonParse.Parsed(obj);
        }

        private HostJsonValue? ParseRoot()
        {
            SkipWhitespaceAndComments();
            if (Failed) return null;

            if (Peek() == 0)
            {
                Error("The document is empty.", _pos);
                return null;
            }

            // kParseStopWhenDoneFlag: nothing after the first value is read.
            return ParseValue();
        }

        private byte Peek()
        {
            if (_pos > _furthestRead) _furthestRead = _pos;
            return _pos < file.Length ? file[_pos] : (byte)0;
        }

        private byte Take()
        {
            var c = Peek();
            // hostfxr 11's rapidjson reads a MemoryStream, which stays at its end; the others read a C string, and
            // can be made to read past its NUL.
            if (reader != HostJsonReader.Net11 || _pos < file.Length) _pos++;
            return c;
        }

        private bool Consume(char expect)
        {
            if (Peek() != expect) return false;
            _pos++;
            return true;
        }

        private static bool IsDigit(byte c)
        {
            return c is >= (byte)'0' and <= (byte)'9';
        }

        /// <summary>Record rapidjson's error, unless an earlier one stands.</summary>
        private void Error(string message, int offset)
        {
            if (Failed) return;
            // rapidjson counts offsets from the start of what it parses, which is after any byte-order mark.
            _error = $"{message} (at offset {offset - _start})";
        }

        private void SkipWhitespace()
        {
            while (Peek() is (byte)' ' or (byte)'\n' or (byte)'\r' or (byte)'\t') _pos++;
        }

        private void SkipWhitespaceAndComments()
        {
            SkipWhitespace();

            while (Consume('/'))
            {
                if (Consume('*'))
                {
                    while (true)
                    {
                        if (Peek() == 0)
                        {
                            Error("Unspecific syntax error.", _pos);
                            return;
                        }

                        if (Consume('*'))
                        {
                            if (Consume('/')) break;
                        }
                        else
                        {
                            Take();
                        }
                    }
                }
                else if (Consume('/'))
                {
                    while (Peek() != 0 && Take() != '\n')
                    {
                    }
                }
                else
                {
                    Error("Unspecific syntax error.", _pos);
                    return;
                }

                SkipWhitespace();
            }
        }

        /// <summary>A container whose end has not been read yet.</summary>
        private abstract class OpenContainer
        {
            /// <summary>The character which ends it.</summary>
            public abstract char End { get; }

            /// <summary>rapidjson's error where a value in it is followed by neither a comma nor its end.</summary>
            public abstract string MissingComma { get; }

            /// <summary>Add the value which has just been read.</summary>
            public abstract void Add(HostJsonValue value);

            /// <summary>The finished container. Nothing may be added after this.</summary>
            public abstract HostJsonValue Finish();
        }

        private sealed class OpenObject : OpenContainer
        {
            private readonly List<KeyValuePair<HostString, HostJsonValue>> _members = [];

            /// <summary>The name of the member whose value comes next, once it has been read.</summary>
            public HostString? Name { private get; set; }

            public override char End => '}';
            public override string MissingComma => "Missing a comma or '}' after an object member.";

            public override void Add(HostJsonValue value)
            {
                Debug.Assert(Name is not null, "a member's name is read before its value");
                _members.Add(new KeyValuePair<HostString, HostJsonValue>(Name, value));
                Name = null;
            }

            public override HostJsonValue Finish()
            {
                return new HostJsonValue.Object(_members);
            }
        }

        private sealed class OpenArray : OpenContainer
        {
            private readonly List<HostJsonValue> _items = [];

            public override char End => ']';
            public override string MissingComma => "Missing a comma or ']' after an array element.";

            public override void Add(HostJsonValue value)
            {
                _items.Add(value);
            }

            public override HostJsonValue Finish()
            {
                return new HostJsonValue.Array(_items);
            }
        }

        /// <summary>
        ///     Read one value, and everything in it. The host does this by recursion; this keeps the containers it is
        ///     inside on the heap instead, so that the answer does not depend on how much stack the caller has left.
        /// </summary>
        private HostJsonValue? ParseValue()
        {
            var open = new Stack<OpenContainer>();

            while (true)
            {
                HostJsonValue? value;
                if (Peek() is (byte)'{' or (byte)'[')
                {
                    if (open.Count == MaxDepth)
                    {
                        _stoppedUnknowable =
                            $"The document nests more than {MaxDepth} deep. The host parses by recursion with no limit of its own, so whether it reads this or runs out of stack depends on the host; this library refuses to guess.";
                        return null;
                    }

                    OpenContainer container = Take() == '{' ? new OpenObject() : new OpenArray();

                    SkipWhitespaceAndComments();
                    if (Failed) return null;

                    if (!Consume(container.End))
                    {
                        if (!ParseMemberName(container)) return null;
                        open.Push(container);
                        continue;
                    }

                    value = container.Finish();
                }
                else
                {
                    value = ParseScalar();
                    if (Failed) return null;
                }

                // Put the finished value in the container it is in, and finish each container which ends after it.
                while (true)
                {
                    if (!open.TryPeek(out var container)) return value;
                    container.Add(value!);

                    SkipWhitespaceAndComments();
                    if (Failed) return null;

                    if (Consume(','))
                    {
                        SkipWhitespaceAndComments();
                        if (Failed) return null;
                        if (!ParseMemberName(container)) return null;
                        break;
                    }

                    if (!Consume(container.End))
                    {
                        Error(container.MissingComma, _pos);
                        return null;
                    }

                    value = open.Pop().Finish();
                }
            }
        }

        /// <summary>
        ///     Where <paramref name="container" /> is an object, read up to the value of its next member. Returns
        ///     whether the parse can go on.
        /// </summary>
        private bool ParseMemberName(OpenContainer container)
        {
            if (container is not OpenObject obj) return true;

            if (Peek() != '"')
            {
                Error("Missing a name for object member.", _pos);
                return false;
            }

            obj.Name = ParseString();
            if (Failed) return false;

            SkipWhitespaceAndComments();
            if (Failed) return false;

            if (!Consume(':'))
            {
                Error("Missing a colon after a name of object member.", _pos);
                return false;
            }

            SkipWhitespaceAndComments();
            return !Failed;
        }

        /// <summary>Read a value which is not a container.</summary>
        private HostJsonValue? ParseScalar()
        {
            switch (Peek())
            {
                case (byte)'n': return ParseLiteral("null", new HostJsonValue.Null());
                case (byte)'t': return ParseLiteral("true", new HostJsonValue.Boolean(true));
                case (byte)'f': return ParseLiteral("false", new HostJsonValue.Boolean(false));
                case (byte)'"':
                    var s = ParseString();
                    return s is null ? null : new HostJsonValue.String(s);
                default: return ParseNumber();
            }
        }

        private HostJsonValue? ParseLiteral(string literal, HostJsonValue value)
        {
            Take();
            for (var i = 1; i < literal.Length; i++)
                if (!Consume(literal[i]))
                {
                    Error("Invalid value.", _pos);
                    return null;
                }

            return value;
        }

        /// <summary>rapidjson's <c>ParseHex4</c>.</summary>
        private uint ParseHex4(int escapeOffset)
        {
            uint codepoint = 0;
            for (var i = 0; i < 4; i++)
            {
                var c = Peek();
                uint digit;
                if (c is >= (byte)'0' and <= (byte)'9') digit = (uint)(c - '0');
                else if (c is >= (byte)'A' and <= (byte)'F') digit = (uint)(c - 'A' + 10);
                else if (c is >= (byte)'a' and <= (byte)'f') digit = (uint)(c - 'a' + 10);
                else
                {
                    Error("Incorrect hex digit after \\u escape in string.", escapeOffset);
                    return 0;
                }

                codepoint = (codepoint << 4) + digit;
                Take();
            }

            return codepoint;
        }

        /// <summary>rapidjson's <c>ParseString</c> and <c>ParseStringToStream</c>.</summary>
        private HostString? ParseString()
        {
            Take();
            var output = new List<byte>();

            while (true)
            {
                var c = Peek();
                if (c == '\\')
                {
                    var escapeOffset = _pos;
                    Take();
                    var e = Peek();
                    if (Escapes[e] != 0)
                    {
                        Take();
                        output.Add(Escapes[e]);
                    }
                    else if (e == 'u')
                    {
                        Take();
                        var codepoint = ParseHex4(escapeOffset);
                        if (Failed) return null;
                        // A lone low surrogate, which hostfxr 7 and 8 accept and the others refuse.
                        if (codepoint is >= 0xDC00 and <= 0xDFFF) _divergentSurrogate = true;
                        // hostfxr 7 and 8's rapidjson checks only a high surrogate, and takes a low one as it is.
                        var surrogateChecked = reader == HostJsonReader.Net7To8
                            ? codepoint is >= 0xD800 and <= 0xDBFF
                            : codepoint is >= 0xD800 and <= 0xDFFF;
                        if (surrogateChecked)
                        {
                            if (codepoint > 0xDBFF || !Consume('\\') || !Consume('u'))
                            {
                                Error("The surrogate pair in string is invalid.", escapeOffset);
                                return null;
                            }

                            var low = ParseHex4(escapeOffset);
                            if (Failed) return null;
                            if (low is < 0xDC00 or > 0xDFFF)
                            {
                                Error("The surrogate pair in string is invalid.", escapeOffset);
                                return null;
                            }

                            codepoint = (((codepoint - 0xD800) << 10) | (low - 0xDC00)) + 0x10000;
                        }

                        EncodeUtf8(output, codepoint);
                    }
                    else
                    {
                        Error("Invalid escape character in string.", escapeOffset);
                        return null;
                    }
                }
                else if (c == '"')
                {
                    Take();
                    return new HostString(output.ToArray());
                }
                else if (c < 0x20)
                {
                    Error(c == 0 ? "Missing a closing quotation mark in string." : "Invalid encoding in string.", _pos);
                    return null;
                }
                else if (platform == HostPlatform.Unix)
                {
                    // Transcoder<UTF8, UTF8> copies a byte without looking at it.
                    output.Add(Take());
                }
                else
                {
                    var offset = _pos;
                    if (!DecodeUtf8(out var codepoint))
                    {
                        Error("Invalid encoding in string.", offset);
                        return null;
                    }

                    EncodeUtf8(output, codepoint);
                }
            }
        }

        /// <summary>
        ///     rapidjson's <c>UTF8::Decode</c>, which takes every byte its lead byte calls for before it judges them,
        ///     even a NUL or a closing quote.
        /// </summary>
        private bool DecodeUtf8(out uint codepoint)
        {
            var c = Take();
            if ((c & 0x80) == 0)
            {
                codepoint = c;
                return true;
            }

            var type = Utf8Range[c];
            codepoint = type >= 32 ? 0u : (0xFFu >> type) & c;
            var result = true;
            uint cp = codepoint;

            void Copy()
            {
                c = Take();
                cp = (cp << 6) | (c & 0x3Fu);
            }

            void Trans(int mask)
            {
                result &= (Utf8Range[c] & mask) != 0;
            }

            void Tail()
            {
                Copy();
                Trans(0x70);
            }

            switch (type)
            {
                case 2:
                    Tail();
                    break;
                case 3:
                    Tail();
                    Tail();
                    break;
                case 4:
                    Copy();
                    Trans(0x50);
                    Tail();
                    break;
                case 5:
                    Copy();
                    Trans(0x10);
                    Tail();
                    Tail();
                    break;
                case 6:
                    Tail();
                    Tail();
                    Tail();
                    break;
                case 10:
                    Copy();
                    Trans(0x20);
                    Tail();
                    break;
                case 11:
                    Copy();
                    Trans(0x60);
                    Tail();
                    Tail();
                    break;
                default:
                    result = false;
                    break;
            }

            codepoint = cp;
            return result;
        }

        private static void EncodeUtf8(List<byte> output, uint codepoint)
        {
            if (codepoint <= 0x7F)
            {
                output.Add((byte)codepoint);
            }
            else if (codepoint <= 0x7FF)
            {
                output.Add((byte)(0xC0 | (codepoint >> 6)));
                output.Add((byte)(0x80 | (codepoint & 0x3F)));
            }
            else if (codepoint <= 0xFFFF)
            {
                output.Add((byte)(0xE0 | (codepoint >> 12)));
                output.Add((byte)(0x80 | ((codepoint >> 6) & 0x3F)));
                output.Add((byte)(0x80 | (codepoint & 0x3F)));
            }
            else
            {
                Debug.Assert(codepoint <= 0x10FFFF);
                output.Add((byte)(0xF0 | (codepoint >> 18)));
                output.Add((byte)(0x80 | ((codepoint >> 12) & 0x3F)));
                output.Add((byte)(0x80 | ((codepoint >> 6) & 0x3F)));
                output.Add((byte)(0x80 | (codepoint & 0x3F)));
            }
        }

        /// <summary>
        ///     rapidjson's <c>ParseNumber</c> without <c>kParseFullPrecisionFlag</c>, so with
        ///     <c>StrtodNormalPrecision</c>. Its double arithmetic is IEEE 754 binary64 with each operation rounded on
        ///     its own, as C#'s is: the runtime builds the host with <c>-ffp-contract=off</c> (or MSVC's
        ///     <c>/fp:precise</c>), so no <c>d * 10 + digit</c> is fused into one multiply-add. That matters only
        ///     near <see cref="double.MaxValue" />, where it decides whether a number overflows; measured on
        ///     osx-arm64, where the hardware could fuse, the host takes the unfused answer.
        /// </summary>
        private HostJsonValue? ParseNumber()
        {
            var startOffset = _pos;
            var minus = Consume('-');

            uint i = 0;
            ulong i64 = 0;
            var use64Bit = false;
            var significandDigit = 0;

            if (Peek() == '0')
            {
                Take();
            }
            else if (Peek() is >= (byte)'1' and <= (byte)'9')
            {
                i = (uint)(Take() - '0');

                // 2^31 = 2147483648 for a negative number, 2^32 - 1 = 4294967295 otherwise.
                var (limit, lastDigit) = minus ? (214748364u, (byte)'8') : (429496729u, (byte)'5');
                while (IsDigit(Peek()))
                {
                    if (i >= limit && (i != limit || Peek() > lastDigit))
                    {
                        i64 = i;
                        use64Bit = true;
                        break;
                    }

                    i = i * 10 + (uint)(Take() - '0');
                    significandDigit++;
                }
            }
            else
            {
                Error("Invalid value.", _pos);
                return null;
            }

            var useDouble = false;
            double d = 0;

            if (use64Bit)
            {
                // 2^63 = 9223372036854775808 for a negative number, 2^64 - 1 = 18446744073709551615 otherwise.
                var (limit, lastDigit) = minus ? (0x0CCCCCCCCCCCCCCCul, (byte)'8') : (0x1999999999999999ul, (byte)'5');
                while (IsDigit(Peek()))
                {
                    if (i64 >= limit && (i64 != limit || Peek() > lastDigit))
                    {
                        d = ToDouble(i64);
                        useDouble = true;
                        break;
                    }

                    i64 = i64 * 10 + (ulong)(Take() - '0');
                    significandDigit++;
                }
            }

            // "Force double for big integer"
            if (useDouble)
                while (IsDigit(Peek()))
                {
                    d = d * 10 + (Take() - '0');
                }

            var expFrac = 0;
            if (Consume('.'))
            {
                if (!IsDigit(Peek()))
                {
                    Error("Miss fraction part in number.", _pos);
                    return null;
                }

                if (!useDouble)
                {
                    if (!use64Bit) i64 = i;

                    while (IsDigit(Peek()))
                    {
                        // 2^53 - 1, for the fast path.
                        if (i64 > 0x1FFFFFFFFFFFFFul) break;

                        i64 = i64 * 10 + (ulong)(Take() - '0');
                        --expFrac;
                        if (i64 != 0) significandDigit++;
                    }

                    d = ToDouble(i64);
                    useDouble = true;
                }

                while (IsDigit(Peek()))
                    if (significandDigit < 17)
                    {
                        d = d * 10.0 + (Take() - '0');
                        --expFrac;
                        if (d > 0.0) significandDigit++;
                    }
                    else
                    {
                        Take();
                    }
            }

            var exp = 0;
            if (Consume('e') || Consume('E'))
            {
                if (!useDouble)
                {
                    d = use64Bit ? ToDouble(i64) : i;
                    useDouble = true;
                }

                var expMinus = false;
                if (Consume('+'))
                {
                }
                else if (Consume('-'))
                {
                    expMinus = true;
                }

                if (!IsDigit(Peek()))
                {
                    Error("Miss exponent in number.", _pos);
                    return null;
                }

                exp = Take() - '0';
                if (expMinus)
                {
                    // rapidjson's guard against -exp + expFrac underflowing an int.
                    var maxExp = (expFrac + 2147483639) / 10;
                    while (IsDigit(Peek()))
                    {
                        exp = exp * 10 + (Take() - '0');
                        if (exp > maxExp)
                            while (IsDigit(Peek()))
                                Take();
                    }

                    exp = -exp;
                }
                else
                {
                    var maxExp = 308 - expFrac;
                    while (IsDigit(Peek()))
                    {
                        exp = exp * 10 + (Take() - '0');
                        if (exp > maxExp)
                        {
                            Error("Number too big to be stored in double.", startOffset);
                            return null;
                        }
                    }
                }
            }

            if (!useDouble)
            {
                Int128 magnitude = use64Bit ? i64 : i;
                return new HostJsonValue.Integer(minus ? -magnitude : magnitude);
            }

            if (StrtodNormalPrecision(d, exp + expFrac) > double.MaxValue)
            {
                Error("Number too big to be stored in double.", startOffset);
                return null;
            }

            var token = Encoding.ASCII.GetString(file, startOffset, _pos - startOffset);
            return new HostJsonValue.Real(token);
        }

        /// <summary>rapidjson's <c>internal::StrtodNormalPrecision</c>.</summary>
        private static double StrtodNormalPrecision(double d, int p)
        {
            if (p < -308)
            {
                d = FastPath(d, -308);
                d = FastPath(d, p + 308);
            }
            else
            {
                d = FastPath(d, p);
            }

            return d;
        }

        /// <summary>rapidjson's <c>internal::FastPath</c>.</summary>
        private static double FastPath(double significand, int exp)
        {
            if (exp < -308) return 0.0;
            // rapidjson's exponent checks keep exp at most 308, so its table lookup is in bounds.
            Debug.Assert(exp <= 308);
            if (exp >= 0) return significand * PowersOfTen[exp];
            return significand / PowersOfTen[-exp];
        }
    }
}
