# File storage and concept art: build plan

> **Status:** Parts A to E are built (2026-12-28, branch `file-storage`), in one pull request, and their sections describe what was built. Part F is planned only if someone asks. "Not tested" at the end lists what still needs a real app or device.
>
> §1 records what Hunter decided in the design discussion. §2 lists what this plan decided on its own, so it can be overruled before the build. Where the plan says *verify*, it is a claim nobody has checked against the running code or a real app yet.

Artists need to keep concept art in Solo beside the notes it belongs to. Sketches cover level design and flow charts; focused drawing happens in a real art app, so Solo stores that app's files and makes the round trip short.

That needs somewhere to put large files. Core gets a general **file storage** seam (Part A), and Design Docs builds **concept art** on it (Part B). Parts C to E shorten the round trip: offline, desktop, iPad.

Three clients draw a note, and each needs its own work:

| Client | Runs on | Code |
|---|---|---|
| Web | Any browser | `extensions/DesignDocs/Solo.DesignDocs.Client` |
| Electron shell | Windows, Linux | Shows the web client; `src/Solo.Desktop` adds what a browser can't do |
| Native app | iPhone, iPad, Mac | `src/Solo.iOS`, which draws Design Docs itself |

Releases no longer build the Electron shell for the Mac. Anything built only there or only in the web client doesn't reach an artist using the Mac app.

The rule from `CLAUDE.md` applies: Part A is the only place core changes for storage, and nothing in it mentions Design Docs or art.

---

## 1. Settled decisions

| Area | Decision |
|---|---|
| What goes where | Content people edit together (notes, sketches) stays in Postgres. Content people replace as a whole (concept art) goes in file storage. No `.md` files on disk, no Obsidian sync. |
| Note images | Stay in Postgres for now. They can move later (Part F). |
| Storage | A folder on the server first. S3-compatible storage and Google Drive only if someone asks. |
| Formats | Several popular formats from both tablet and desktop apps, not one app's. |
| Ownership | Concept art belongs to one note, like a sketch, and shows a preview in the text. |
| Updating | A **Replace** button, the same one images have. It updates the file and refreshes the preview. |
| Conflicts | If two people replace the same art, neither file is lost. |
| Offline | A downloaded vault includes the original art files, not only previews. |
| ZIP export | Previews by default, originals as an option. |
| Tablet | Manual replace works everywhere. The native app appears in the share sheet, which is the best Procreate allows: its gallery is private to the app. |
| Desktop | **Edit in app** opens the file in the artist's app and uploads each save. |

## 2. Decisions made here

Hunter confirmed the first three below on 2026-12-28: ID names on disk, 10 previous versions and the 500 MB limit. The rest can still be overruled before the part that builds them.

| Decision | Why |
|---|---|
| Files on disk are named by ID, not by title | Renames never touch the disk, and the same layout works on S3. The cost: the folder isn't browsable by name on the NAS. People only ever see the title (B2). |
| A stored file never changes. Replacing art stores a **new** file and points the art at it | A failed upload can't damage the current art, cached copies never go stale, and core needs no versioning of its own. |
| Replace keeps the previous versions, 10 per artwork | Replacing an image overwrites it, but a flattened or wrong export over a layered original would lose work. History sits behind the viewer's menu; the button behaves the same. |
| Maximum file size 500 MB, configurable | Large layered PSDs fit. |
| Uploads go in 8 MB pieces, in any order | Cloudflare refuses request bodies over 100 MB on its Free and Pro plans ([error 413](https://developers.cloudflare.com/support/troubleshooting/http-status-codes/4xx-client-error/error-413)), and `deploy/docker-compose.yml` offers a Cloudflare tunnel. It also makes uploads resumable. Any order matters on an iPhone or iPad: iOS [delays an app more each time it wakes it](https://developer.apple.com/forums/thread/14854) to start another background transfer, so the app has to hand over every piece at once. |
| No encryption inside Solo | Use dataset encryption on the host. Solo would keep the key beside the data anyway. |
| Off until configured | Without a mounted volume the files would live in the container and vanish on the next update. |

---

## Part A: core file storage (contract 1.18), built

1.17 is on `main` already, with the kit, and preview servers run it. A package that needs file storage has to be refused by those, so this takes the next number.

### A1. Storage on disk

`Files__Directory` names the folder; unset means file storage is off. Compose gets a `solo-files:/data/files` volume and the setting. The `Dockerfile` creates `/data/files` owned by `$APP_UID`, beside themes and extensions and for the same reason.

```
/data/files/
  .solo-files          marker holding an instance id
  uploads/<uploadId>/  the pieces of a partial upload, one file each
  objects/ab/<fileId>  finished files, never modified
  trash/<fileId>       files no row points at, kept 30 days
```

- **The marker guards against a missing mount.** Solo writes it, and stores the same id in the database, when storage is first set up. If the folder later has no marker, or a different one, storage refuses writes and the sweep (A5) does not run. Otherwise an unmounted volume looks like an empty one.
- First-time setup refuses a folder that already has files in `uploads`, `objects` or `trash`, and the sweep only ever deletes what is named as Solo names files.
- Startup checks that the folder is writable and has the right marker. A problem shows in Admin settings and the startup log, and the rest of Solo keeps running, as with themes.
- Refuse new uploads when free space would fall below 2 GB (`Files__MinimumFreeGB`).
- All disk access is in one internal class, `Solo.Api/Files/FileStore.cs`, so S3 can be added without touching the contract. It becomes an interface when there is a second implementation.
- The marker's id is `InstanceSettings.FileStorageId`.

### A2. Tables

| Table | Columns |
|---|---|
| `StoredFiles` | `Id`, `ProjectId` (FK, cascade), `ExtensionId`, `Name`, `ContentType`, `Size`, `Sha256`, `UploadedBy`, `UploadedAt`, `UnreferencedSince?` |
| `FileUploads` | `Id`, `ProjectId` (FK, cascade), `ExtensionId`, `Name`, `Size`, `UserId`, `CreatedAt` |

Which pieces have arrived is not in the database: a piece is written under a temporary name and renamed when whole, so the folder is the record, and pieces arriving at once don't contend for a row. Each piece ends in its own SHA-256, so a client resuming can tell that its file is still the one it started with, even at the same size. An upload's id becomes its file's id.

Both implement `INotAudited`: the art's own history already says who replaced what.

### A3. Endpoints

| Endpoint | Access | Notes |
|---|---|---|
| `POST /api/files/uploads` | Project write | Name, size, project id, extension id. Refuses files over the limit, and an extension that hasn't registered its references. Returns the upload id and piece size. |
| `PUT /api/files/uploads/{id}/pieces/{n}` | The uploader | Writes piece `n` as a file of its own, so pieces can arrive in any order or at once. Sending one twice is harmless. The length must be exactly right. Answers with the piece's SHA-256. |
| `GET /api/files/uploads/{id}` | The uploader | Which pieces are missing, and the hash of each that arrived. A client compares those with its file before it resumes. |
| `POST /api/files/uploads/{id}/complete` | The uploader | Takes the hash of every piece, and refuses while one is missing or when the bytes being joined aren't those: two devices can carry on one upload with different versions of a file, and must not finish it as a mixture. One completion at a time for each upload, by a row lock. Joins the pieces, hashes, flushes, moves into `objects/`, then inserts the row. Repeating it with the same hashes returns the same file. |
| `DELETE /api/files/uploads/{id}` | The uploader | Drops an upload that won't be finished. |
| `GET /api/files/{id}` | Project read | Streams, with range requests. |
| `POST /api/files/{id}/ticket` | Project read | A single-use address valid for 60 seconds. Takes an optional file name for the download; the default is the uploaded name. |
| `GET /api/files/download/{ticket}` | The ticket | Same response as an attachment, so the browser writes it straight to disk. |
| `GET /api/files/storage` | Super admin | Folder, problem, file count, sizes, free space, for Admin settings. |

- The project id is in the body or on the row, not in the route, so the project policies can't resolve it by themselves. Check access explicitly in the controller, on **every** piece, and answer 404 to non-members.
- Tickets exist because a plain link can't sign in: the session cookie counts only beside `X-Solo-Client` (`src/Solo.Api/Auth/SessionCookie.cs`). Copy the shape of `HubTickets`.
- Serve every file with `SecurityHeaders.IsolationPolicy` and `nosniff`. Only sniffed PNG, JPEG and WebP get an image content type; everything else is `application/octet-stream`.
- Moving the file before inserting the row means a crash between them leaves an extra file, which the sweep collects, never a row with no file.

### A4. Contract

Server, in `Solo.Extensibility`, injected with `[FromKeyedServices("your-id")]` like `IExtensionFieldStore`:

```csharp
public interface ISoloFiles
{
    /// False when the instance has no working file storage.
    bool IsAvailable { get; }

    long MaxFileBytes { get; }

    /// Null unless this extension owns the file, it is in this project, and the caller can read the project.
    Task<SoloFile?> GetAsync(Guid projectId, Guid fileId, CancellationToken ct = default);

    Task<Stream?> OpenReadAsync(Guid projectId, Guid fileId, CancellationToken ct = default);
}

public sealed record SoloFile(Guid Id, Guid ProjectId, string Name, string ContentType,
    long Size, string Sha256, Guid UploadedBy, DateTimeOffset UploadedAt);

/// Registered with services.AddFileReferences<T>(). Core asks before deleting anything,
/// and refuses uploads for an extension that has none.
public interface ISoloFileReferences
{
    Task<IReadOnlySet<Guid>> InUseAsync(IReadOnlyCollection<Guid> fileIds, CancellationToken ct);
}
```

There is deliberately no `DeleteAsync`. An extension's rows and core's files can't share a transaction, and rows also disappear through database cascades the extension never sees. An extension stops referring to a file, and the sweep does the rest.

Browser: transfers must not pass through .NET. `ISoloClientApi.SendBytesAsync` takes a `byte[]`, which holds the whole file in WebAssembly memory. Add `window.solo.files` to core's client, next to `window.solo.offline`, which Design Docs' bundle already calls:

```js
solo.files.upload(blob, { projectId, extensionId, name, onProgress, onStarted, signal, resume })  // -> SoloFileDto
solo.files.cancel(uploadId)
solo.files.open(fileId, { signal, offset })                                            // -> Response, for streaming
solo.files.save(fileId, { name })                                                      // ticket, then a browser download
```

The native app calls the same endpoints itself. It sends its session token as a header, so it needs no ticket, and uploads from and downloads to files on disk. `APIClient.upload` and `bytes` take the whole body as `Data`, so they are no use here.

`solo.files` uses the cookie on the web and the bearer token on desktop, as `solo.session.revoke` does. Pieces are `blob.slice(...)`, so memory stays flat. Retry on 429 with its `Retry-After`: pieces count against the per-user API rate limit.

### A5. Cleanup

A daily sweep, beside `AuditRetentionService`:

1. Ask each loaded extension which of its files are in use. Set or clear `UnreferencedSince`. Delete rows unreferenced for 7 days. `GetAsync` clears it too, so a file being attached right now is safe.
2. Move files with no row into `trash/`. Delete trash after 30 days.
3. Delete uploads idle for 7 days.

- **If an extension is not loaded, is disabled, or throws, skip its files.** An uninstalled package keeps its data today, and that has to include files.
- `ExtensionRegistry.PurgeAsync` also deletes the extension's `StoredFiles` rows. Dropping the schema alone would leave the files forever.
- Reading a file that is only in `trash/` moves it back. That makes a database restored from up to 30 days ago work with today's files.

### A6. Backup documentation

`site/admin/configuration.md` says the database backup holds everything. Change it: back up the **database first, then the files folder**. Files never change and deletions wait 30 days, so a later copy of the folder always covers an earlier database.

**Done when** integration tests cover: interrupted and resumed uploads; a repeated `complete`; pieces out of order, at once and twice; a missing or wrong-sized piece; a non-member, a reader and a member removed mid-upload; a used and an expired ticket; range requests; project deletion; extension purge; a missing marker; and a sweep with the owning extension absent. A 400 MB upload through the running container leaves its memory flat. The contract, templates and package references are bumped together as `CLAUDE.md` describes.

---

## Part B: concept art in Design Docs (1.7.0), built

### B0. Prototype

Hunter supplied files from Procreate, from Affinity, and a PSD exported by Procreate. Nobody here has Photoshop, Clip Studio Paint or Krita, so their files, a PSD over 200 MB and the round trips below are **not tested**. Two findings changed the table: `.procreate` and `.af` files carry a picture of their own, so neither has to ask for a PNG. It is smaller than the canvas, which is why the guide recommends PSD.

Still to do when someone has the apps:

- Read previews from real files saved by Photoshop, Procreate, Clip Studio Paint, Krita and Affinity, including one PSD over 200 MB, in Safari on an iPad.
- Round-trip a layered PSD through each app and note what is lost.
- In each desktop app, open a PSD and press Save. Record whether it writes the same file, writes a new file beside it, or asks. Part D handles the first two; an app that asks may need a line in the guide.

### B1. Formats

| Format | Preview |
|---|---|
| PNG, JPEG, WebP | The file itself, scaled |
| PSD, and PSB in the web client | The flattened image inside it, with [ag-psd](https://github.com/Agamnentzar/ag-psd) (MIT). *Verify* memory use on an iPad. |
| `.kra`, `.ora` | `mergedimage.png` inside the archive: [Krita](https://docs.krita.org/general_concepts/file_formats/file_kra.html), [OpenRaster](https://www.openraster.org/baseline/file-layout-spec.html) |
| `.procreate` | `QuickLook/Thumbnail.png` inside the archive |
| `.af`, `.afphoto`, `.afdesign` | The largest PNG inside the file |
| TIFF | The file itself in the native app; in the web client the artist adds a PNG |
| `.clip`, anything else | The artist adds a PNG |

- In the native app, the system's own image decoder reads PSD and TIFF, and ZIPFoundation, already a dependency, reads `.kra` and `.ora`. It needs no new library. A PSD says in its own header whether its flattened image is real (resource 1057); both clients check, since a decoder draws a blank one without complaint.
- In the web client, previews are made in a worker loaded only when needed, then reduced to 2,560 pixels like `prepareImage` does. The server still never decodes an image.
- A PSD can be saved without a usable flattened image. Whenever a preview can't be made, **ask for a PNG instead of refusing the file**, and offer to keep the previous preview when replacing.
- Read `mergedimage.png` by slicing the file rather than loading the whole archive.
- ag-psd parses files other people made. Pin a current release that is at least a few weeks old, and give up after a time limit.
- The guide recommends PSD for moving between apps, and native files when an artist needs that app's own features.

### B2. Data

| Table | Columns |
|---|---|
| `ConceptArt` | `Id`, `NoteId`, `VaultId`, `Title`, `Path`, `CurrentVersionId`, `CreatedBy`, `CreatedAt`, `Version` (xmin). Unique `(VaultId, Path)`, as for `DocImage`; the note FK cascades, as for `Sketch`. |
| `ConceptArtVersions` | `Id`, `ArtId` (cascade), `FileId`, `PreviewFileId?`, `Name`, `Size`, `Width?`, `Height?`, `IsConflict`, `CreatedBy`, `CreatedAt`. Width and height are the preview's. The version it started from is compared when it arrives and not kept. |

- The embed is `![[attachments/<note>/<name>.art]]`, from `AttachmentPaths.ForNote`. `Path` is set once, when the art is added, and never changes: not on Replace, not when a PSD becomes a `.kra`, not on rename. Embeds never break.
- **The title names the file everywhere people see it.** Downloads, **Edit in app** and exports use the title plus the current version's extension: `Boss sketch.psd`. Replacing it with `boss_FINAL_v3.psd` keeps the title, and the file is still `Boss sketch.psd`. Replacing it with a `.kra` makes it `Boss sketch.kra`. The uploaded name is kept on `StoredFiles` and shown in version history.
- A new artwork takes its title from the first file's name. Renaming changes `Title` alone, never a file or an embed. The viewer, previews and attachments dialog therefore show `Title`, not a name read from the path as they do for images. (Sketches are no model here: their embed is built from the name, and renaming one through the API leaves its embeds behind.)
- Register `ISoloFileReferences` over both file columns.
- Attaching checks each file id through `ISoloFiles.GetAsync` and requires the caller to be its uploader.
- Access follows sketches: project read to view and download, project write to change, and nothing changes in a closed vault.
- Keep the newest 10 versions. Never drop the current one or an unresolved conflict.

### B3. Interface

- One **Add image or art** button in the note palette, on every client. Dropped and pasted files take the same way. A dialog says what each file will be added as, and lets the person change it; nothing is sent before that. The rules are the same in the web client (`NoteFileUses.cs`) and the native app (`NoteFiles.swift`): art of the same title is offered as a new version, but only suggested when it is the note's own, and never guessed at between two. A replacement is sent as made from the version the dialog first showed, so whatever someone else does meanwhile is kept beside it. Where a device can't tell what became of its last upload, the next one names no version at all, and is kept beside the current one too. **Edit in app** notes each upload before it is sent, and asks about one whose answer never came by sending it again before the next save: the instance knows a file it has.
- The existing viewer opens it with **Download original**, **Replace** and **Remove**. Replace reuses the image button's icon and position; its label is "Replace concept art".
- **Replace** picks any supported file, uploads it, makes the preview, then switches the current version in one request. Until that request succeeds, everyone keeps seeing the old art. On success, a live message on the vault topic refreshes the preview wherever it is open.
- **Version history** in the viewer's menu lists who, when and size. Any version can be downloaded or made current.
- The attachments dialog lists concept art with images and sketches.
- When storage is off, hide the button. Show a super admin why, with a link to the setting.

### B4. Conflicts

Replace sends the version it started from. If that is no longer current, the server stores the new one with `IsConflict` and leaves the current art alone. The viewer then says who replaced it meanwhile and offers **Use mine** or **Keep theirs**. The other version stays in history either way.

### B5. Export and import

ZIP export (web client only, as today) writes the preview under the art's title, with the type the preview really is (`Boss.webp`), and rewrites the embed, as it does for sketches. **Include original art files** adds the originals beside it. Export stops at 512 MB today, so show the total first and point to single downloads when it won't fit.

### B6. The native app

This ships with the web half, not after it. The app draws a row of embeds only when it can resolve all of them, so a version without concept art shows the raw `![[…]]` text, and one artwork beside two images turns the whole row into text.

- `NoteEmbed` gains a third case beside image and sketch, which brings prints, stacks and the full-screen viewer with it. Resolve `.art` in `NoteMediaContext.resolve`.
- The viewer's bar has the same actions as the web's: **Download original**, **Replace**, **Remove** and **Version history**. The attachments list and the insert menu gain concept art too.
- Choose files with the system's file picker (`fileImporter`), not the photo library.
- On an instance without file storage, or with an older Design Docs package, say why a file can't be concept art. The app and the server update separately.

**Done when** a member can add a PSD, see it in the note, replace it from another browser and watch the preview change without reloading; two simultaneous replacements keep both files; a reader can view and download but not replace; all of that works between a browser, an iPad and the Mac app; and deleting the note removes the files after the sweep.

---

## Part C: originals offline, built

The web client and the native app each have their own offline code. Both follow these rules:

- **A separate transfer queue.** Notes and sketches keep syncing while art transfers. Transfers resume in both directions.
- Notes, sketches and previews download first, and the vault opens as soon as they are there. The menu says how many originals are left.
- Only the current version downloads. Before the download, Solo shows the total size and offers previews only, for that device. It warns when the device is short of space.
- Replacing offline stores the file on the device and queues it. If someone else replaced the art meanwhile, it arrives as a B4 conflict. Creating and replacing are idempotent by the stored file's id, so a repeat makes no second version.
- An art file that hasn't uploaded is never discarded silently, and the recovery ZIP includes it.
- Version history and an original that isn't on the device need the instance.

**Web client** (`js/offline/art.js`). Files are kept in IndexedDB as 8 MB pieces, in a database of their own. The plan had been the browser's private file system; pieces need no `createWritable`, which older Safari versions lack, and a cut-off download goes on from its last piece. No file is ever whole in memory. The guide recommends the native app on an iPad, since Safari can clear website storage.

**Native app** (`OfflineArt.swift`, `ArtCourier.swift`, `OfflineErrands.swift`). A background `URLSession` with files on disk carries on while the app is suspended or closed by the system. When the last piece of an upload has arrived, the system starts the app in the background to complete it.

## Part D: Edit in app on desktop, built

Two builds of the same behaviour, because the Mac and Windows apps are different programs.

- The working copy is named after the artwork's title and sits in a folder of its own.
- **The app decides which file types may open**, from a fixed list of art formats. Opening a file runs whatever the system associates with it, and these names come from other people.
- The folder is watched, not the file. Once the size settles, hashes are compared.
- If the art app saves a new supported file beside the original, Solo offers to use it.
- The app for each format is remembered, and can be changed in the same place.
- Saves by one person within 10 minutes go on as the same version.
- A change made while Solo was closed is offered at the next launch, never sent unasked. Working copies are removed 7 days after their last upload; one with unsent changes is kept.

**Mac, in the native app** (`ArtEditing.swift`). The first use asks for a folder for working copies and keeps a security-scoped bookmark to it. If the bookmark stops working, it asks again. The menu lists every installed app that opens the type, with Apple's own last, and **Other App…**.

**Windows and Linux, in the Electron shell** (`src/Solo.Desktop/main/edit-files.js`). A general bridge that knows nothing about art. The first use asks for the default app or one chosen in a file dialog: Electron can't list which apps open a type. No credential reaches the main process.

## Part E: Solo in the iPad share sheet, built

`ArtInbox.swift` in the native app.

- **The formats are declared as document types**, so there is no share extension. iPadOS lists Solo for PSD, `.procreate`, `.af` and `.clip` shared from Files, and hands over a copy through `onOpenURL`.
- A short sheet asks which artwork to replace, or which note to add it to. It preselects the artwork with the file's name, or else the one this person last downloaded, and shows the preview before anything is sent.
- The app remembers which version each download was. A file that comes back is treated as made from that one, so someone else's newer version becomes a conflict and isn't written over. The person's own replacements since then don't count as someone else's.
- Confirming queues the upload in Part C's background session. Offline, it waits, also when the design doc isn't downloaded.
- On a Mac the same declaration adds Solo to **Open With**, always as an alternative and never the default.
- Clip Studio Paint's type identifier comes from one other app's declaration, not from Clip Studio itself.

## Not tested

- Photoshop, Krita and Clip Studio Paint: nobody here has them. Not their files, not how they save, not how they behave with **Edit in app**.
- Procreate's own **Share** button on a real iPad. The simulator has no Procreate; sharing the same files from Files works there. If Procreate doesn't list Solo, the fallback is a share extension.
- Safari on an iPad with a large vault, and any vault near 2 GB.
- **Edit in app** on Windows and Linux. The Electron shell was run on a Mac.

---

## Part F: later, if asked for

- **Linked folders:** Solo watches a folder the artist picks, on desktop first and then iPad, starting with Clip Studio Paint. Procreate is out unless it starts saving artwork to Files.
- **Move note images** into file storage.
- **S3-compatible storage**, then Google Drive as a linked source.
- **Photopea** in a new tab, for editing in a browser. Embedding it would mean loosening the content security policy.
- Automatic previews for `.clip`, for TIFF in the web client, and for PSB in the native app.

## Order

A, B, C, D and E are one pull request and one release: Hunter asked for the whole feature together.
