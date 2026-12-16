{ treefmt-nix, pkgs, ... }:
let
  fmt = {
    projectRootFile = "flake.nix";

    # enable or disable formatters, see https://github.com/numtide/treefmt-nix#supported-programs
    programs = {
      nixpkgs-fmt.enable = true;
      prettier.enable = true;
      shfmt.enable = true;
      actionlint.enable = true;
    };

    # generated or captured output: byte-exact fixtures and rendered screenshots-as-HTML
    settings.global.excludes = [
      "UnitTest/Invoices/Fixtures/*"
      "docs/branding-screens/*"
      "*.lock"
      "*packages.lock.json"
    ];


  };
in
(treefmt-nix.lib.evalModule pkgs fmt).config.build.wrapper


