# Releases

One tag releases the whole train. Pushing `v<version>` runs
[ci.yml](../.github/workflows/ci.yml) for the server image and the extension
packages and [release-desktop.yml](../.github/workflows/release-desktop.yml) for
the installers, and both attach to **one** GitHub release for that tag. Exactly
one release exists per train, so marking it latest is unambiguous and nothing
gets buried behind a sibling release of the same commit.

```sh
git tag -a v1.18.0 -m "Solo 1.18.0"
git push origin v1.18.0
```

A stable tag has to be on `main`; every release workflow refuses one that
isn't ([build/verify-on-main.sh](../build/verify-on-main.sh)).
`preview-v<version>` is the same train published as a prerelease and may sit on
an unmerged branch — see [prereleases.md](prereleases.md).

The SDK rides along only when the train moved it. A stable `v*` tag also runs
[release-sdk.yml](../.github/workflows/release-sdk.yml), which compares the
contract version in `build/contract-package.props` and the templates version in
`templates/Solo.Templates.csproj` with what nuget.org lists and publishes
whichever nuget.org is behind on, contract first; a release that carries a
version nuget.org already has publishes nothing. The `sdk-v*` and
`templates-v*` tags still publish on their own, for a contract released apart
from the app. Either way the push waits on the `nuget` environment's approval,
because a NuGet push is permanent.

## Release notes

The release's notes are the `## Latest` section of [CHANGELOG.md](../CHANGELOG.md).
Changes are written there as they land, because the version is not known until
the tag is pushed. Both workflows read the section from the tagged commit
(`build/changelog.sh notes`) and set it as the release body — the same text
from either, so whichever runs second changes nothing. A tag pushed with an
empty or missing section gets GitHub's generated pull-request list instead,
with a warning in the run.

Nothing commits back to `main` at release time: `main` is protected, and the
workflow token can't be put on a bypass list. Instead the next change runs
`build/changelog.sh sync` before adding its entry. When the newest stable `v*`
tag is newer than the newest released section, it renames `## Latest` to that
tag and the tag's date and opens a fresh `## Latest` above it; a missing
header is restored the same way. Prerelease tags don't count, since the same
changes ship again as stable.

## Only what changed gets built

Each component is diffed against the previous `v*` tag the commit descends
from, over the inputs that can actually change it:

| Component | Rebuilt when these changed |
|---|---|
| Server image | `Dockerfile`, `.dockerignore`, `Directory.Packages.props`, and the project-reference closure `Solo.Api` publishes |
| Desktop installers | `src/Solo.Desktop`, `src/Solo.Client`, `src/Solo.Shared`, `Directory.Packages.props`, `Icons/`, the desktop workflow |
| Each extension package | that extension's two projects, `build/pack-extension.sh`, the three files every extension builds with (`extensions/nuget.config`, `extensions/Directory.Packages.props`, `extensions/Directory.Build.props`), `Directory.Packages.props`, and the contract (`src/Solo.Extensibility`, `src/Solo.Shared`) |

A component whose inputs are untouched is not built and not attached. A
test-only or docs-only commit therefore releases nothing but notes; an extension
that didn't change does not get a second identical zip on a new release.

[build/release-inputs.sh](../build/release-inputs.sh) decides this for all
three, in both workflows, and [its test](../build/test-release-inputs.sh) pins
each row above. The tag it measures from comes from
[build/previous-release.sh](../build/previous-release.sh). The extensions are
found rather than listed: every folder under `extensions/` is one, with its
manifest at `Solo.<Name>/extension.json`, so a new extension is diffed, tested,
packed and attached with no change to the workflow. A folder there without that
manifest fails the run. Passed over, the extension would be neither tested nor
packaged, and the release would carry its previous package forward.

A package is named `solo-<id>-<version>.zip` from its manifest, so two
extensions that would make the same name fail the run too: one package would
replace the other in the release. That is two folders with one id, and also two
ids with one name between them, since a hyphen can belong to the id or to the
version (`tool` at `kit-1.0`, `tool-kit` at `1.0`). The id and the version are
read by [build/extension-manifest.sh](../build/extension-manifest.sh), which
the pack script names the package with as well, and which refuses a manifest
that gives either more than once. When the release is assembled, each package's
name is checked once more against the manifest inside it.

Those checks are about names. Whether a package is one a server would install
is asked of the server's own code, by
[tests/Solo.Extension.PackageCheck](../tests/Solo.Extension.PackageCheck):
`ExtensionPackageLoader` has to load the zip, and its version has to be one the
updater's `SemanticVersion` can read, which is a narrower thing than what the
loader accepts (`1.2.3.4` loads, and no server would ever be offered it).
`build/pack-extension.sh` runs it on every package it makes and deletes one
that fails, so a package that is there to upload has passed. The scripts hold
no second copy of those rules to go stale.

That a server could install a package does not mean any server is offered it:
an update is offered only when the feed's version is above the one the server
runs. So when the release is assembled, each rebuilt package's version is
compared with the entry it replaces:

- above it, the package is an update;
- the same, and nobody who has the extension is offered this build. That is as
  meant when only something shared was rebuilt, and a mistake when the
  extension itself changed without its version being raised. The script cannot
  tell which, so the run says so in a notice and goes on;
- below it, and the release fails: the newest manifest would offer less than
  the one before it.

By then the image has been pushed, so a release that failed there would be
half made. The last case is therefore also asked before anything is built:
`build/extension-version-gate.sh` runs in the first job of every run, the one
all the others wait for.

- On every run, pull requests included, it compares each extension's
  `extension.json` with the one at the previous release's tag, matched by id so
  that a renamed folder is still the same extension. That needs nothing but the
  checkout, and it stops a lowered version before it reaches `main`.
- On a tag it also fetches the manifest the release will be merged over, with
  the script the release job uses (`build/release-baseline.sh`), and makes that
  job's comparison with that job's function. The tag and what was published
  from it should agree, since `extension.json` is an input to its own package;
  this is for when they don't, so that what passes the first job is what
  assembly would pass. It compares every extension where assembly compares the
  ones it rebuilt, which is the same thing unless an extension's sources sit
  below what was published for it, and that is worth stopping for.

Desktop Release runs the same command in its own first job. It builds nothing
an extension's version could change, but it writes to the same release from
the same tag and waits for nothing in `ci.yml`: without it, a tag `ci.yml`
refused would still get a release, with the installers and a manifest carried
forward. A tag that fails the check publishes nothing from either. The check at
assembly stays where it was, with nothing left for it to find.

A refused tag stays where it was pushed, with no release, and would then be the
previous tag of the next one: the nearest stable tag in the history, with the
lowered version in it and no manifest to compare with, so that the next tag
passed whatever it held. The gate therefore refuses a tag whose previous tag
has no published manifest, and names it. **After a tag is refused, delete it,
on origin and in your clone**, before tagging again:

```
git push origin :refs/tags/<tag> && git tag -d <tag>
```

The same goes for a stable tag whose release never happened for any other
reason. Until it is gone from origin, a pull request is still measured against
it, since a pull request has only the checkout, and can pass a version the next
tag will be refused for.

The clone matters because `build/changelog.sh sync` reads the clone's tags. With
the refused tag still there it would date the Latest section as a release that
never happened, and the tag that does ship would take its notes from whatever
was written after. `sync` refuses a tag that origin does not have, so a tag left
behind in a clone stops it and is named; another clone that fetched the tag
needs the same `git tag -d`. If `sync` ran while the refused tag was still on
origin, it has dated the section already: rename that `## <tag> (<date>)`
header back to `## Latest` and remove the empty Latest above it.

Refusing a tag in the first job only works while the workflows keep their
shape, so that is [linted](../build/test-release-first-job.sh) for both: the
check is a step of that job and is given the tag, every other job needs that
job, and the release jobs, which run under `always()` to get past a skipped or
failed build, ask for that job's result by name and not only for its outputs.

What this does not cover is the two workflows that upload the iPhone, iPad and
Mac builds to TestFlight. They take nothing from an extension and write nothing
to the release, so a tag refused here still uploads its builds there.

`Directory.Packages.props` holds the version of every package the product is
built with, so changing it rebuilds all three kinds of component. The packages
only tests use are in `tests/TestPackages.props`, which is an input to nothing:
updating a test library releases nothing. `extensions/Directory.Packages.props`
is shared, so updating a library one extension uses rebuilds the others' packages
too, at the versions they already had; that is a second zip with the same
contents, and nothing is offered it as an update. The release says so in a
notice for each.

The first `v*` tag has no earlier one to measure against, so it builds and
attaches everything. That is also what establishes the complete manifest every
later release carries forward from.

## `release-manifest.json`

Because a release holds only the parts that changed, its assets are an
incomplete picture of the product: release N can hold new extension packages
while the current installers still live in release N-2. Every release carries a
`release-manifest.json` that closes that gap.

**The newest release's manifest always describes every component at its current
version, and every entry names the release whose assets it points at.** An entry
for something this train didn't rebuild is carried forward untouched, download
URL included, so it keeps resolving.

An extension deleted from `extensions/` is the one entry that is not carried
forward. Nothing rebuilds it, so nothing would ever replace or remove its last
entry, and every later manifest would describe it as part of the product. The
release job tells [build/release-manifest.mjs](../build/release-manifest.mjs)
which extensions the repository holds, and an entry for any other id leaves the
manifest with a notice in the run's log. A server that still has the extension
installed finds no entry for it and offers no update, which is what it did
before. Its packages stay on the releases that published them.

```json
{
  "schema": 1,
  "release": { "tag": "v1.18.0", "version": "1.18.0", "prerelease": false, "published": "…" },
  "server":  { "version": "1.17.0", "release": "v1.17.0", "image": "ghcr.io/hunterahlquist/solo:1.17.0", "contract": "1.11.1" },
  "desktop": { "version": "1.18.0", "release": "v1.18.0", "contract": "1.11.1",
               "channels": { "win": "…/latest.yml", "linux": "…/latest-linux.yml" },
               "installers": [ { "platform": "win", "asset": "…", "url": "…", "size": 0, "sha512": "…", "primary": true } ] },
  "extensions": [
    { "id": "design-docs", "version": "1.3.0", "release": "v1.18.0", "asset": "solo-design-docs-1.3.0.zip",
      "url": "…", "size": 0, "sha512": "…", "soloApiVersion": ">=1.10 <2.0", "soloClientVersion": ">=1.11 <2.0" }
  ]
}
```

It is one file because the three updaters this exists for all read the same
thing, at `/releases/latest/download/release-manifest.json`
([updates.md](updates.md) is the consuming side):

- **The server indicator.** The instance compares `server.version` with its own
  build and shows a super admin the release, with `server.image` to pull.
- **Extension updates.** For each installed extension the instance compares
  `extensions[].version` with what's on disk and, on confirmation, fetches
  `extensions[].url` and checks it against `extensions[].sha512`.
  `soloApiVersion` is checked against `ContractVersion.Current` before the
  update is offered, so a package the host could not load is never downloaded.
- **Desktop updates.** `desktop.channels` are the electron-updater channel
  files, described below.

A third-party extension publishes the same shape on its own GitHub release, with
only an `extensions` entry, so the host reads one format whoever built the
package — see [updates.md](updates.md#publishing-updates-for-a-third-party-extension).
A package names its own feed as `updates` in its `extension.json`.

`schema` is the version of this contract. Add fields freely; bump it only when
an existing field changes meaning.

Both workflows merge into the one manifest on the release, serialised by a
concurrency group they share. Whichever gets there first seeds it from the
previous release, so neither has to run for the result to be complete.
[build/release-manifest.mjs](../build/release-manifest.mjs) does the merge; it
reads each extension's entry out of the `extension.json` inside the package
rather than having the workflow restate it.

## The desktop update feed

The installers carry a `generic` electron-updater feed pointing at
`https://github.com/hunterahlquist/Solo/releases/latest/download/`, baked in at
packaging time as `app-update.yml`.

Two constraints shaped that, and both are easy to undo by accident:

- **It cannot be the `github` provider.** That provider rebuilds every download
  URL from the release tag it found the feed on, so a feed served from release N
  can only reference assets in release N. This train deliberately leaves
  installers in the release that built them, so the URLs have to be absolute —
  which only a generic feed's are.
- **The newest release must always carry a channel file.** electron-updater
  refuses to look past the newest release; a 404 there is a broken update check,
  not a "no update". So when a train doesn't rebuild the installers, the release
  job copies the previous release's `latest*.yml` onto the new release verbatim.
  They're a few hundred bytes each and their URLs already point at the release
  that holds the matching installers, so nothing is uploaded twice.

[build/updater-feed.mjs](../build/updater-feed.mjs) writes those files from the
uploaded bytes rather than letting electron-builder generate them, for the
absolute URLs.

**The release workflow no longer builds the shell for macOS**: it packages
Windows and Linux, and a Mac is left to the native app (`src/Solo.iOS`), which
the `mac` job builds, signs with the Developer ID certificate, has notarized,
and attaches as `Solo-<version>-mac.dmg`
([build/apple/package-mac-direct.sh](../build/apple/package-mac-direct.sh)). That image is
in none of the feeds and not in the manifest: nothing updates from it. It is
handed to the release job under its own artifact name and kept out of the
folder the feeds are written from, where `updater-feed.mjs` would take any
`.dmg` for the shell's and point installed copies of the shell at it. The
shell is still installed on Macs, though, and those copies go on reading
`latest-mac.yml` off the newest release, so the rule above holds for them too.
The release job hands the last `latest-mac.yml` from release to release
("Carry the last macOS feed forward"): it names the last macOS build by
absolute URL, in the release that still holds it, so an installed copy is told
it is up to date, or is offered that last build, and never meets a 404. The
manifest's `desktop` entry no longer lists a mac channel or installer, because
no release builds one. Dropping that step would break the update check of every
Electron copy on a Mac while everything else still looked fine.

`package.json` keeps its mac targets, so the shell still builds for a Mac
locally. Should a release build it again: macOS updates install from a **zip**,
not the `.dmg` (Squirrel.Mac cannot use a disk image), so both have to be built
and the feed has to name the zip, which `build/updater-feed.mjs` insists on; and
`scripts/after-all-artifact-build.mjs` re-encodes the `.dmg` as ULMO *after*
electron-builder has hashed it, so any digest taken during packaging is stale.

Preview builds get no feed: they're prereleases, which the `releases/latest`
redirect skips, so the feed they'd read describes the stable app. Previews are
installed by hand.

## Installer names

Every installer is named explicitly in
[electron-builder.config.cjs](../src/Solo.Desktop/electron-builder.config.cjs),
free of spaces and brackets, because **GitHub rewrites a space in a release
asset's name to a dot**: `Solo (Preview) Setup 1.18.0.exe` arrives as
`Solo.Preview..Setup.1.18.0.exe`, and every URL the feed wrote for it points at
nothing. The default names derive from `productName`, which is `Solo (Preview)`
on the preview channel. `scripts/check-app-identity.mjs` enforces this, and
`build/updater-feed.mjs` refuses a name with a space in it.

## What a release holds

| Asset | From |
|---|---|
| `release-manifest.json` | always |
| `latest.yml`, `latest-linux.yml` | always — fresh, or carried forward |
| `latest-mac.yml` | always carried forward, from the last release that built the shell for macOS |
| `Solo-<version>-setup.exe`, `Solo-<version>.AppImage` | only when the desktop changed |
| `solo-<extension>-<version>.zip` | only for extensions that changed |

The server image is not a release asset; it goes to GHCR as
`ghcr.io/hunterahlquist/solo` tagged `<version>`, `<major>.<minor>`, `latest`
and `sha-<sha>`.

## One prerelease at a time

A prerelease takes down the prereleases before it. Every `preview-v*` tag
publishes one, and left alone they pile up on the releases page with the stable
releases somewhere among them. So the last step of both release jobs is
[build/prune-prereleases.sh](../build/prune-prereleases.sh): once this tag's
release has been written, every published prerelease **tagged before it** is
deleted — of whatever preview line, since the rule is one prerelease, not one
per line.

- **Stable releases are never touched**, and a stable release removes nothing:
  the prerelease that was newest stays until the next one replaces it.
- **Tags and images stay.** Only the GitHub release and its assets go. The tag
  still checks out, and the image the preview pushed to GHCR is still there.
  The installers and extension packages that were on the release are gone, and
  come back only by building that tag again.
- **"Before" is by when the tag was made**, not when the release was published,
  so of two previews tagged minutes apart the later tag's is the one that
  survives, whichever workflow finished first. A preview still running when a
  later one is tagged can write its release again after it was removed; the
  next prerelease clears it away.
- **It never fails a release.** What it could not remove it reports as a
  warning on the run.
- **A server still on a replaced preview loses its update check.** A preview
  reads its own release's manifest ([updates.md](updates.md)), which is gone
  with the release: its Version & Updates page says no manifest was published,
  and it is offered no extension updates, until it is moved to the newer image.

## Failure modes worth knowing

- A changed server that fails to push to GHCR blocks its own release.
- A desktop build that fails still gets the previous feed carried forward, so
  installed apps keep resolving to the last good installers rather than seeing a
  404. The run itself reports the failure.
- A partially failed build matrix attaches no installers at all and carries the
  whole feed forward: a feed naming a platform whose installer is missing is
  worse than an unchanged one. Its hand-off artifacts are kept so a re-run can
  recover the installers that did build.
- A rebuilt extension whose package does not reach the release job fails the
  release ([build/expect-extension-packages.sh](../build/expect-extension-packages.sh)).
  Each extension is packed in a job of its own and collected by a name pattern,
  which is satisfied by fewer artifacts than there should be; without the
  check the manifest would carry the extension's previous entry forward and
  the release would look whole while offering the old version.
- **Nothing is published unless every step that produces it succeeded.** The
  steps from resolving the baseline through the release upload carry no `if:` at
  all, so GitHub's default gating applies and any failure among them stops the
  publish. That is deliberate and
  [linted](../build/test-release-gating.sh): three review rounds in a row found
  a release published after a producing step had failed, every time because a
  hand-written condition had to name every producing step before it and missed
  one — and `!cancelled()` made it worse by dropping the implicit success check,
  so a guard could `exit 1` while the upload ran anyway.
- **Exactly one failure is tolerated: building the updater feed.** It is
  `continue-on-error`, so the steps that keep the release usable still run — the
  previous feed is carried forward and the manifest is assembled to match it —
  and the *last* step in the job re-asserts the failure. The release stays
  consistent; the run still goes red.
- **The newest release always carries a channel file.** The carry-forward is
  keyed on whether a feed is actually present, not on whether the build job ran,
  so it covers the feed failing to generate as well as never being built. If
  there is nothing to carry forward and a desktop app that reads the feed has
  already shipped, the job refuses rather than publishing. Before the first
  desktop release there is nothing out there to break, so that case only warns.
- **Installers no feed describes are discarded rather than attached.** If the
  feed write failed, the installers it would have described are undescribed by
  the manifest too, and a release must not offer a build nothing vouches for.
- **An unreadable release is fatal, never guessed at.**
  [build/release-baseline.sh](../build/release-baseline.sh) establishes a
  release's absence from a 404 and nothing else, because both wrong guesses
  publish a broken release: treating *this* release's manifest as absent
  overwrites the other workflow's fresh entries with older ones, and treating
  the *previous* one as absent publishes a manifest describing only what this
  train rebuilt — silently dropping the desktop app and every unchanged
  extension from the file every updater reads. The publishing steps therefore
  also require `steps.baseline.outcome == 'success'`.

The invariant is inductive: it holds for every release because it held for the
one before. The first `v*` release is what establishes it, which is the other
reason that release builds everything.
