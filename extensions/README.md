# Extensions

The extensions this repository ships, each its own solution and none of them in
`Solo.slnx`. Deleting a folder here leaves core building and its tests passing;
that is the point.

| Folder | Package | Solution |
|---|---|---|
| [AI](AI) | Solo AI, packaged as `solo-mcp` — the MCP server, and the reference extension | `Solo.AI.slnx` |
| [Roadmap](Roadmap) | `solo-roadmap` — timelines | `Solo.Roadmap.slnx` |

Both build the way a third-party extension does: the server half against the
`HunterAhlquist.Solo.Extensibility` package, the client half against
`HunterAhlquist.Solo.Shared`, never a project in `src/`. Those packages are on
nuget.org, but [nuget.config](nuget.config) makes what `build/pack-contract.sh`
writes to `artifacts/nuget` their one source here, so an extension in this
repository builds against the contract beside it and not a published one:

```sh
build/pack-contract.sh                      # again after changing the contract
dotnet test extensions/AI/Solo.AI.slnx
build/pack-ai-extension.sh                 # → artifacts/solo-mcp-<version>.zip
```

The test projects are the exception to "nothing from `src/`". They load the
package into the real host, so they reference `Solo.Api` and the harnesses
core's own tests use (`tests/Solo.Api.Testing`, `tests/Solo.Client.Testing`).

CI packs the contract, runs both solutions' tests and builds both packages on
every pull request; see `.github/workflows/ci.yml`. Writing a new one:
[docs/writing-extensions.md](../docs/writing-extensions.md).
