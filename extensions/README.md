# Extensions

The extensions this repository ships, each its own solution and none of them in
`Solo.slnx`. Deleting a folder here leaves core building and its tests passing;
that is the point.

| Folder | Package | Solution |
|---|---|---|
| [AI](AI) | Solo AI, packaged as `solo-mcp` — the MCP server, and the reference extension | `Solo.AI.slnx` |
| [Roadmap](Roadmap) | `solo-roadmap` — timelines | `Solo.Roadmap.slnx` |
| [DesignDocs](DesignDocs) | `solo-design-docs` — notes, sketches and concept art | `Solo.DesignDocs.slnx` |

All of them build the way a third-party extension does: the server half against the
`HunterAhlquist.Solo.Extensibility` package, the client half against
`HunterAhlquist.Solo.Shared`, never a project in `src/`. Those packages are on
nuget.org, but [nuget.config](nuget.config) makes what `build/pack-contract.sh`
writes to `artifacts/nuget` their one source here, so an extension in this
repository builds against the contract beside it and not a published one:

```sh
build/pack-contract.sh                      # again after changing the contract
dotnet test extensions/AI/Solo.AI.slnx
build/pack-extension.sh AI                  # → artifacts/solo-mcp-<version>.zip
```

`build/pack-extension.sh <Name>` packs any of them, `<Name>` being its folder
here. Design Docs embeds scripts that the packing step bundles, so pack it
before running its tests.

Three files in this folder apply to every extension under it:

| File | What it holds |
|---|---|
| [nuget.config](nuget.config) | where the contract packages come from |
| [Directory.Packages.props](Directory.Packages.props) | package versions: the root file's, plus the contract version and the libraries only an extension uses |
| [Directory.Build.props](Directory.Build.props) | reads each extension's version from its `extension.json`, which is the one place it is written |

So a release of an extension is a version bump in its `extension.json` and
nothing else. A new extension here is a folder `<Name>` with `Solo.<Name>`
(holding the manifest), `Solo.<Name>.Client` and a solution; the pack script
and CI find it by that shape.

The test projects are the exception to "nothing from `src/`". They load the
package into the real host, so they reference `Solo.Api` and the harnesses
core's own tests use (`tests/Solo.Api.Testing`, `tests/Solo.Client.Testing`).

CI packs the contract, runs every solution's tests and builds every package on
every pull request; see `.github/workflows/ci.yml`. Writing a new one:
[docs/writing-extensions.md](../docs/writing-extensions.md) is the recipe, and
[site/extensions/](../site/extensions/) the reference for each seam.
