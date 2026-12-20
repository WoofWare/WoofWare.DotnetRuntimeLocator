using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;

namespace WoofWare.DotnetRuntimeLocator;

/// <summary>
///     Which of the .NET host's two builds of its JSON reader to reproduce. They differ in one respect: on Windows
///     the host converts every string to UTF-16 as it parses, and so refuses a document holding a string which is not
///     UTF-8; elsewhere it keeps a string's bytes as they are, whatever they are.
/// </summary>
internal enum HostPlatform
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
        Text = DecodeOrNull(bytes);
    }

    /// <summary>The string, or null when its bytes are not well-formed UTF-8 (which the host allows only on Unix).</summary>
    public string? Text { get; }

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
        return Text is not null && string.Equals(Text, name, StringComparison.Ordinal);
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

    private static string? DecodeOrNull(byte[] bytes)
    {
        try
        {
            return new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }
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
///     The JSON reader of the .NET host, which hostfxr and hostpolicy both use to read runtimeconfig files: the
///     host's <c>json_parser_t::parse_file</c>, which is rapidjson's recursive reader with the flags
///     <c>kParseStopWhenDoneFlag | kParseCommentsFlag</c>, reproduced byte for byte.
/// </summary>
/// <remarks>
///     <para>
///         The file is read as bytes. A UTF-8 byte-order mark is skipped; no other encoding is detected, so a UTF-16
///         file fails on its first byte. The input ends at the first NUL byte (rapidjson reads a C string) or at
///         the end of the file. Comments of both kinds are allowed wherever whitespace is, and the only whitespace
///         is space, tab, carriage return and line feed; a <c>//</c> comment ends only at a line feed. Parsing stops
///         as soon as the first value is complete, so anything after it is ignored. That value must be an object.
///         Member names are case-sensitive and duplicates are kept, in order.
///     </para>
///     <para>
///         A string may not hold a raw control character, may hold only the escapes JSON defines, and may not hold
///         an unpaired surrogate escape. On Windows its other bytes must be well-formed UTF-8; on Unix they are not
///         checked at all.
///     </para>
///     <para>
///         A number is held as an integer when it has no fraction or exponent and fits in
///         [<see cref="long.MinValue" />, <see cref="ulong.MaxValue" />], and as a double otherwise. rapidjson's
///         conversion to a double is reproduced exactly, because it decides whether a number is too big for a
///         double, which fails the whole document: so <c>1e309</c> fails, and so do <c>0e309</c> (its exponent
///         alone is too big) and a 310-digit integer however small an exponent follows it.
///     </para>
///     <para>
///         Two things are refused as unknowable rather than given an answer: nesting more than
///         <see cref="MaxDepth" /> deep, because rapidjson parses by recursion and at some depth the host runs out of
///         stack and crashes; and a parse which reads past the last byte of the file into a page of memory which may
///         not be mapped.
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
    ///     The smallest page size any host may run with. The host maps the file into memory, and rapidjson may read
    ///     past its last byte; the rest of that page reads as zero, but the page after it need not be mapped at all.
    /// </summary>
    private const int SmallestPageSize = 4096;

    /// <summary>
    ///     The longest file this will read. Far longer than any runtimeconfig, and short enough that no count rapidjson
    ///     keeps in an <c>int</c>, such as a number's exponent less its fraction digits, can overflow.
    /// </summary>
    private const int MaxFileLength = 100_000_000;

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

    /// <summary>
    ///     Read <paramref name="file" />, the whole contents of a runtimeconfig file, as the host's
    ///     <c>json_parser_t::parse_file</c> reads it on <paramref name="platform" />.
    /// </summary>
    public static HostJsonParse Parse(byte[] file, HostPlatform platform)
    {
        // parse_file maps the file into memory, and mapping zero bytes fails.
        if (file.Length == 0)
            return new HostJsonParse.Rejected("The file is empty, and the host cannot map an empty file to read it.");

        // rapidjson counts string lengths and exponents in 32-bit integers, which a file this large could overflow.
        if (file.Length > MaxFileLength)
            return new HostJsonParse.Unknowable(
                $"The file is {file.Length} bytes long. Past {MaxFileLength} bytes, rapidjson's 32-bit counts may overflow, and this library does not model that.");

        var reader = new Reader(file, platform);
        return reader.ParseDocument();
    }

    /// <summary>
    ///     One pass of rapidjson's reader over one file. Errors are sticky, as rapidjson's are: once one is set,
    ///     every method returns at once without reading further, and the first error is the answer.
    /// </summary>
    private sealed class Reader(byte[] file, HostPlatform platform)
    {
        /// <summary>Where the document starts, after any byte-order mark.</summary>
        private readonly int _start = file is [0xEF, 0xBB, 0xBF, ..] ? 3 : 0;

        private string? _error;

        /// <summary>The furthest index of <c>file</c> read, which may be past its end.</summary>
        private int _furthestRead = -1;

        private int _pos;

        /// <summary>Why parsing stopped with no answer at all, if it did.</summary>
        private string? _stoppedUnknowable;

        private bool Failed => _error is not null || _stoppedUnknowable is not null;

        public HostJsonParse ParseDocument()
        {
            _pos = _start;
            var root = ParseRoot();

            // Reading past the end of the file into a page which may not be mapped is a crash on some hosts, and
            // the parse result on others; whichever way the parse went, no answer can be given.
            var mapped = (file.Length + SmallestPageSize - 1) / SmallestPageSize * SmallestPageSize;
            if (_furthestRead >= mapped)
                return new HostJsonParse.Unknowable(
                    "The host would read past the end of the file, which is a whole number of pages long, into memory which may not be mapped.");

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
            return ParseValue(1);
        }

        private byte Peek()
        {
            if (_pos > _furthestRead) _furthestRead = _pos;
            return _pos < file.Length ? file[_pos] : (byte)0;
        }

        private byte Take()
        {
            var c = Peek();
            _pos++;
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

        /// <param name="depth">How many containers deep this value would be if it is one: the root is at 1.</param>
        private HostJsonValue? ParseValue(int depth)
        {
            switch (Peek())
            {
                case (byte)'n': return ParseLiteral("null", new HostJsonValue.Null());
                case (byte)'t': return ParseLiteral("true", new HostJsonValue.Boolean(true));
                case (byte)'f': return ParseLiteral("false", new HostJsonValue.Boolean(false));
                case (byte)'"':
                    var s = ParseString();
                    return s is null ? null : new HostJsonValue.String(s);
                case (byte)'{': return ParseObject(depth);
                case (byte)'[': return ParseArray(depth);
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

        private bool EnterContainer(int depth)
        {
            if (depth <= MaxDepth) return true;

            _stoppedUnknowable =
                $"The document nests more than {MaxDepth} deep. The host parses by recursion with no limit of its own, so whether it reads this or runs out of stack depends on the host; this library refuses to guess.";
            return false;
        }

        private HostJsonValue? ParseObject(int depth)
        {
            if (!EnterContainer(depth)) return null;
            Take();

            var members = new List<KeyValuePair<HostString, HostJsonValue>>();

            SkipWhitespaceAndComments();
            if (Failed) return null;

            if (Consume('}')) return new HostJsonValue.Object(members);

            while (true)
            {
                if (Peek() != '"')
                {
                    Error("Missing a name for object member.", _pos);
                    return null;
                }

                var name = ParseString();
                if (Failed) return null;

                SkipWhitespaceAndComments();
                if (Failed) return null;

                if (!Consume(':'))
                {
                    Error("Missing a colon after a name of object member.", _pos);
                    return null;
                }

                SkipWhitespaceAndComments();
                if (Failed) return null;

                var value = ParseValue(depth + 1);
                if (Failed) return null;

                members.Add(new KeyValuePair<HostString, HostJsonValue>(name!, value!));

                SkipWhitespaceAndComments();
                if (Failed) return null;

                switch (Peek())
                {
                    case (byte)',':
                        Take();
                        SkipWhitespaceAndComments();
                        if (Failed) return null;
                        break;
                    case (byte)'}':
                        Take();
                        return new HostJsonValue.Object(members);
                    default:
                        Error("Missing a comma or '}' after an object member.", _pos);
                        return null;
                }
            }
        }

        private HostJsonValue? ParseArray(int depth)
        {
            if (!EnterContainer(depth)) return null;
            Take();

            var items = new List<HostJsonValue>();

            SkipWhitespaceAndComments();
            if (Failed) return null;

            if (Consume(']')) return new HostJsonValue.Array(items);

            while (true)
            {
                var value = ParseValue(depth + 1);
                if (Failed) return null;
                items.Add(value!);

                SkipWhitespaceAndComments();
                if (Failed) return null;

                if (Consume(','))
                {
                    SkipWhitespaceAndComments();
                    if (Failed) return null;
                }
                else if (Consume(']'))
                {
                    return new HostJsonValue.Array(items);
                }
                else
                {
                    Error("Missing a comma or ']' after an array element.", _pos);
                    return null;
                }
            }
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
                        if (codepoint is >= 0xD800 and <= 0xDFFF)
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
                        d = i64;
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

                    d = i64;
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
                    d = use64Bit ? i64 : i;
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
