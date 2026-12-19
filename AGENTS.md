# Working on WoofWare.DotnetRuntimeLocator

Check runtime discovery with `Example`. The CI workflow publishes the example for Linux and Windows, so consider both platforms when changing path handling.

Run these checks from the repository root.

```sh
nix develop -c dotnet build
nix develop -c dotnet test
```
