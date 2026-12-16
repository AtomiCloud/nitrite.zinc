{ pkgs, packages }:
with packages;
{
  system = [
    atomiutils
  ];

  dev = [
    pls
    git
  ];

  infra = [
    infrautils
  ];

  main = [
    bun
    dotnet
    infisical
  ];

  lint = [
    # core
    treefmt
    gitlint
    shellcheck
    actionlint
    pre-commit
    sg
    infralint
    helmlint
  ];

  # helm (chart render, OCI publish): the CI chart and publish jobs need it
  ci = [
    infrautils
  ];

  releaser = [
    sg
  ];
}
