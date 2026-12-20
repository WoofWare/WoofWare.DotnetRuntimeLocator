{
  description = "Utilities to help you identify available .NET runtimes";

  inputs = {
    flake-utils.url = "github:numtide/flake-utils";
    nixpkgs.url = "github:NixOS/nixpkgs/nixpkgs-unstable";
  };

  outputs = {
    nixpkgs,
    flake-utils,
    ...
  }:
    flake-utils.lib.eachDefaultSystem (system: let
      pkgs = nixpkgs.legacyPackages.${system};
      pname = "WoofWare.DotnetRuntimeLocator";
      dotnet-sdk = pkgs.dotnetCorePackages.sdk_11_0;
      dotnet-runtime = pkgs.dotnetCorePackages.runtime_11_0;
      version = "0.1";
      # Installations of the .NET host whose JSON readers the tests compare with, alongside the one in dotnet-sdk:
      # each major version of hostfxr reads runtimeconfig files a little differently.
      testHosts = pkgs.lib.concatMapStringsSep ":" (runtime: "${runtime}/share/dotnet") [
        pkgs.dotnetCorePackages.runtime_8_0
        pkgs.dotnetCorePackages.runtime_9_0
        pkgs.dotnetCorePackages.runtime_10_0
      ];
      dotnetTool = dllOverride: toolName: toolVersion: hash:
        pkgs.stdenvNoCC.mkDerivation rec {
          name = toolName;
          version = toolVersion;
          nativeBuildInputs = [pkgs.makeWrapper];
          src = pkgs.fetchNuGet {
            pname = name;
            version = version;
            hash = hash;
            installPhase = ''mkdir -p $out/bin && cp -r tools/net6.0/any/* $out/bin'';
          };
          installPhase = let
            dll =
              if isNull dllOverride
              then name
              else dllOverride;
          in ''
            runHook preInstall
            mkdir -p "$out/lib"
            cp -r ./bin/* "$out/lib"
            makeWrapper "${dotnet-runtime}/bin/dotnet" "$out/bin/${name}" --add-flags "$out/lib/${dll}.dll"
            runHook postInstall
          '';
        };
    in {
      packages = let
        deps = builtins.fromJSON (builtins.readFile ./nix/deps.json);
      in {
        fantomas = dotnetTool null "fantomas" (builtins.fromJSON (builtins.readFile ./.config/dotnet-tools.json)).tools.fantomas.version (builtins.head (builtins.filter (elem: elem.pname == "fantomas") deps)).hash;
        default = pkgs.buildDotnetModule {
          inherit pname version dotnet-sdk dotnet-runtime;
          name = "WoofWare.DotnetRuntimeLocator";
          src = ./.;
          projectFile = "./WoofWare.DotnetRuntimeLocator/WoofWare.DotnetRuntimeLocator.csproj";
          testProjectFile = "./WoofWare.DotnetRuntimeLocator/Test/Test.fsproj";
          disabledTests = ["WoofWare.DotnetRuntimeLocator.Test.TestSurface.EnsureVersionIsMonotonic"];
          nugetDeps = ./nix/deps.json; # `nix build .#default.fetch-deps && ./result nix/deps.json`
          doCheck = true;
          WOOFWARE_TEST_DOTNET_HOSTS = testHosts;
        };
      };
      devShell = pkgs.mkShell {
        buildInputs = [dotnet-sdk];
        DOTNET_ROOT = "${dotnet-sdk}/share/dotnet";
        WOOFWARE_TEST_DOTNET_HOSTS = testHosts;
        packages = [
          pkgs.alejandra
          pkgs.lychee
          pkgs.shellcheck
          pkgs.xmlstarlet
        ];
      };
    });
}
