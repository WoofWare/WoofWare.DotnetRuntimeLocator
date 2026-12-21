using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;

namespace HostPropertyProbe;

/// <summary>
///     Prints every property the host put in this process's property bag, as the runtime holds it, for the tests
///     to compare with what the library says the host does. The tests launch it with a runtimeconfig.json of their
///     own beside it.
/// </summary>
/// <remarks>
///     <c>AppContext</c> has no public way to list its properties, so this reads the store
///     <c>AppContext.Setup</c> fills from the host, having first asked <c>AppContext.GetData</c> for the properties
///     the runtime keeps out of it. Each property is a line of two fields separated by a space, the
///     name and the value, each written as its UTF-16 code units in hex, so that no character, a lone surrogate
///     included, can be lost or confused on the way out.
/// </remarks>
internal static class Program
{
    private static int Main()
    {
        // From .NET 11, the runtime keeps these out of the store, and fetches them when they are first asked for,
        // which puts them in it.
        foreach (var name in KnownHostProperties) AppContext.GetData(name);

        var field = typeof(AppContext).GetField("s_dataStore", BindingFlags.NonPublic | BindingFlags.Static)
                    ?? throw new InvalidOperationException("AppContext has no s_dataStore field on this runtime");
        var store = (Dictionary<string, object?>?)field.GetValue(null)
                    ?? throw new InvalidOperationException("AppContext.s_dataStore is null");

        var output = new StringBuilder();
        output.Append("runtime ").Append(Environment.Version.Major).Append('\n');
        foreach (var (name, value) in store.OrderBy(kvp => kvp.Key, StringComparer.Ordinal))
        {
            if (value is not string text)
                throw new InvalidOperationException($"property {name} holds a {value?.GetType().Name ?? "null"}");
            output.Append(Hex(name)).Append(' ').Append(Hex(text)).Append('\n');
        }

        Console.Out.Write(output.ToString());
        return 0;
    }

    /// <summary>CoreLib's <c>AppContext.IsKnownHostProperty</c>.</summary>
    private static readonly string[] KnownHostProperties =
    [
        "TRUSTED_PLATFORM_ASSEMBLIES", "NATIVE_DLL_SEARCH_DIRECTORIES", "PLATFORM_RESOURCE_ROOTS", "APP_PATHS"
    ];

    private static string Hex(string s) =>
        s.Length == 0 ? "-" : string.Concat(s.Select(c => ((int)c).ToString("X4")));
}
