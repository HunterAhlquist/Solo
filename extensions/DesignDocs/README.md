# Design Docs

Project vaults with collaborative Markdown, task links, images, sketches, concept art, and
Obsidian ZIP import/export. Complete offline downloads include notes, sketches, images, and,
if chosen, the original files of concept art.
Requires Solo client contract 1.18 or later. Concept art also needs the instance's file storage.
Offline startup also requires the updated Solo client. The foreground agent saves locally and synchronizes queued changes across pages.

Read the [user guide](../../site/guide/design-docs.md),
[sketch guide](../../site/guide/design-docs-sketches.md), and
[transfer guide](../../site/guide/design-docs-import-export.md) for features and limits.

## Build and install

From the repository root:

```sh
build/pack-contract.sh
build/pack-extension.sh DesignDocs
dotnet test extensions/DesignDocs/Solo.DesignDocs.slnx
```

The build writes `artifacts/solo-design-docs-<version>.zip`.
Copy that package into Solo's extensions directory. Restart Solo.
For local development, `build/dev-design-docs.sh` creates a development package.
Set `Extensions__DevelopmentDirectories__0` to its printed path. Restart the host after changes.

The extension owns the `ext_design_docs` PostgreSQL schema.
Removing the package keeps its data. The host's purge action deletes that schema.
Core has no dependency on Design Docs.

`GET notes/{key}/picture?name=…` gives another extension what a note shows where it has an embed.
Images and concept art are passed on as they are stored. A sketch is drawn on the server: `js/server/sketch.js`,
bundled into the assembly and run by Jint, reads its document with the client's own code, and
`Drawing/SketchPainter.cs` draws the strokes as `js/sketch/render.js` does. Both are tested against
`Solo.DesignDocs.Tests/Fixtures/sketch.json`, so change them together. `npm run build` makes what
the assembly embeds; the packaging script runs it.

Three clients show concept art: `js/media/art*.js` in this package, the desktop shell's file bridge
(`src/Solo.Desktop/main/edit-files.js`) for **Edit in app**, and the native app (`src/Solo.iOS`), which
has its own code. See the [concept art plan](../../docs/plans/concept-art-plan.md) for the design and what is not tested.
See the [design record](../../docs/plans/design-docs-plan.md#implementation-summary) for sync invariants and pending device checks.
See [preview builds](../../docs/prereleases.md) for isolated release channels.
