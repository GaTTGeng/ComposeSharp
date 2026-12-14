# Multi-file merge semantics

`ComposeFileLoader.LoadMerged` processes files in the supplied order. The first file supplies the base document; each later file is an overlay. All paths in the resulting project, including `env_file`, are resolved from the first Compose file's directory.

This is an incremental Compose merge implementation, not full Compose Specification compatibility.

| YAML shape or field | Rule |
| --- | --- |
| Scalars, `null`, and changes between YAML shapes | Later value replaces the earlier value. |
| Mappings | Keys are merged recursively; a later scalar value for a matching key replaces the earlier value. This covers mapping-form `environment`, `labels`, build arguments, and top-level resource definitions. |
| Standard lists | Base entries are retained and overlay entries are appended. Matching scalar entries are retained once. |
| `depends_on` | Lists follow standard list merging. Long-form mappings merge recursively by dependency name and option; switching between a list and a mapping replaces the earlier form. |
| `environment` and `labels` list form | Entries are matched by the text before `=`; the later entry replaces a matching earlier entry. |
| `volumes`, `secrets`, and `configs` service lists | Entries with the same container target replace the earlier entry; entries with new targets are appended. |
| `ports` service lists | Target ranges are expanded before merging. Entries with the same normalized host IP, published port, target and protocol replace the earlier entry, including equivalent short and long forms; distinct entries are appended. The last declaration for each key replaces the entire entry at its first position, including repeats in the base file or a newly introduced list. Diagnostic indices refer to the expanded, deduplicated merged list. |
| `command`, `entrypoint`, and `healthcheck.test` | The later list replaces the earlier list. |

A service volume replaces the entire earlier mount at that target, even across short and long syntax. Relative bind sources introduced by an overlay resolve against the first file, not the overlay. Drive colons are preserved on either side of the separator. Use long syntax for ambiguous Windows paths: `a:/data` means volume `a` mounted at `/data`, while `C:\data` alone is an anonymous volume target.

Top-level `volumes`, `networks`, `secrets`, and `configs` are mappings, so resource names are accumulated and matching definitions merge recursively. An external volume's `name` can be replaced without changing the logical mount source. The final declaration must not combine `external: true` with inherited driver options, driver or labels.

Compose merge tags such as `!reset` and `!override` are not supported. The loader rejects a file containing a YAML tag with an error that names that source file instead of silently applying a different interpretation. `extends`, `include`, and other Compose constructs retain their existing loader support status; this document only defines multi-file overlays.

## Volume list examples

For two or more files, supported service `volumes` entries use the [Compose target key](https://github.com/compose-spec/compose-spec/blob/6b3a2a93e77c30ded1aa8264307e74d1208a6eae/13-merge.md#unique-resources) within each document and across documents. The last mount for a target occupies its first position. The loader records provenance after normalizing each list, so errors refer to the contributing file and the merged index. Neither `Load` nor `LoadMerged` with just one file accepts duplicate mount targets. Overlap with the separate service `tmpfs` shorthand is still an error.

The [volume merge tests](../tests/ComposeSharp.Tests/VolumeMergeTests.cs) compare the modeled fields against Docker Compose v5.8.1. Run from the [volume fixture directory](../tests/ComposeSharp.Tests/Fixtures/volume-merge) without starting containers:

```sh
docker compose -p example -f base.yaml -f overlays/dev.yaml config --format json
docker compose -p example -f base.yaml -f overlays/dev.yaml -f last.yaml config --format json
```

In the first result, `app` mounts `current` at `/data` with `nocopy`, followed by `/logs` and `/anonymous`. The new `worker` list has a 4096-byte tmpfs at `/cache` followed by a read-only volume at `/logs`. The last file replaces `/data` with a read-only mount of `logs` without inheriting `nocopy`, and appends `/extra` to `worker`. Top-level volume definitions are not pruned when a service mount is replaced.

## Port list examples

With two or more files the loader applies the [Compose port uniqueness key](https://github.com/compose-spec/compose-spec/blob/6b3a2a93e77c30ded1aa8264307e74d1208a6eae/13-merge.md#unique-resources) before recording each document's provenance. A later declaration can therefore change a binding's descriptive `name` without leaving the old binding in the model. An omitted publication and explicit `0` are distinct keys: the first only exposes the target and the second asks Docker for a host port. Both survive a merge; an expose-only entry does not cancel a separate publication. A different protocol or host address is a distinct key; normal conflict validation still applies. This subset does not merge individual port attributes. `Load` and `LoadMerged` with only one file still retain declarations as written, expanding ranges.

The [port tests](../tests/ComposeSharp.Tests/PortMappingTests.cs) compare supported fields against Docker Compose v5.8.1 configuration output. To reproduce without starting containers, run these commands from [the fixture directory](../tests/ComposeSharp.Tests/Fixtures/port-merge):

```sh
docker compose -p example -f base.yaml -f overlay.yaml config --format json
docker compose -p example -f base.yaml -f overlay.yaml -f last.yaml config --format json
```

The first output has `app` ports 80/tcp (name `final`), 81/tcp and 80/udp. The new `worker` list starts with 90/tcp (name `dashboard`) followed by 91/tcp. The third file changes `final` to `revised` and appends 92/tcp to `worker`. These comparisons omit the CLI's default `mode`, which the loader does not support.
