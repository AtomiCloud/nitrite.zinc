# Vendored Bitnami Helm charts

Unmodified copies of the Bitnami charts that `infra/root_chart` depends on, so CI and
`helm dependency build` never pull from Docker Hub (`oci://registry-1.docker.io/bitnamicharts`).
GitHub-hosted runners pull Docker Hub anonymously from shared IPs and get throttled
(429 / 401), which broke CI.

| Chart | Version | Used as (alias) | Upstream OCI digest |
|---|---|---|---|
| postgresql | 15.5.16 | `maindb` | `sha256:af1497eb3c07281e0b334dca62fd95cbf1dc98df79174a9b55fc404552fe5fad` |
| minio | 14.6.20 | `mainstorage` | `sha256:fcec233378fc97417fbe85fa8cc620a93ff001c5010124bea5f8861550e16fe8` |
| redis | 19.6.1 | `streamcache`, `streamcachepv` | `sha256:0d077ee5947e26645e3bc05e3d6e6bd62e24e3082cf5df43d89664099336a78d` |

Source: `helm pull oci://registry-1.docker.io/bitnamicharts/<chart> --version <version>`,
unpacked as-is (each directory is the chart root). Do not edit these files; to update,
pull the new version, replace the directory, and bump `Chart.yaml` + `Chart.lock`.

**Licence:** Apache License 2.0 (each chart's `Chart.yaml` `annotations.licenses: Apache-2.0`;
Bitnami charts, Copyright Broadcom, Inc. and/or its subsidiaries). The licence text is in
`LICENSE` next to this file. Redistribution of unmodified copies is allowed under its terms.

Excluded from formatting, helm-docs and linting (`nix/pre-commit.nix`, `.helmdocsignore`) so
the copies stay byte-identical to upstream.
