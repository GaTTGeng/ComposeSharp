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
| `ports` service lists | Target ranges are expanded before merging. Entries with the same normalized host IP, published port, target and protocol replace the earlier entry, including equivalent short and long forms; distinct entries are appended. Matching entries replace as a whole rather than merging their attributes. Diagnostic indices refer to the expanded merged list. |
| `command`, `entrypoint`, and `healthcheck.test` | The later list replaces the earlier list. |

A service volume replaces the entire earlier mount at that target, even across short and long syntax. Relative bind sources introduced by an overlay resolve against the first file, not the overlay. Drive colons are preserved on either side of the separator. Use long syntax for ambiguous Windows paths: `a:/data` means volume `a` mounted at `/data`, while `C:\data` alone is an anonymous volume target.

Top-level `volumes`, `networks`, `secrets`, and `configs` are mappings, so resource names are accumulated and matching definitions merge recursively. An external volume's `name` can be replaced without changing the logical mount source. The final declaration must not combine `external: true` with inherited driver options, driver or labels.

Compose merge tags such as `!reset` and `!override` are not supported. The loader rejects a file containing a YAML tag with an error that names that source file instead of silently applying a different interpretation. `extends`, `include`, and other Compose constructs retain their existing loader support status; this document only defines multi-file overlays.
