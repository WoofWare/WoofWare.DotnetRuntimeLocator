namespace WoofWare.DotnetRuntimeLocator;

/// <summary>
///     One framework which hostfxr resolved for an application, as <c>DotnetRuntime.ResolveFrameworksForDll</c>
///     reports it.
/// </summary>
/// <param name="Name">
///     The framework's name, e.g. "Microsoft.AspNetCore.App". Its directory holds <c>&lt;Name&gt;.deps.json</c>.
/// </param>
/// <param name="Version">
///     The version hostfxr found on disk, e.g. "9.0.20", which is the name of <paramref name="Directory" />. This is
///     not the version any runtimeconfig.json asked for: hostfxr usually rolls forward from that.
/// </param>
/// <param name="Directory">
///     The framework's own directory, e.g. "/usr/share/dotnet/shared/Microsoft.AspNetCore.App/9.0.20".
/// </param>
public record ResolvedFramework(string Name, string Version, string Directory);
