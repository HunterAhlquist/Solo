---
title: Design Docs
lede: Keep Markdown notes, task links, images, sketches, and concept art together in a project.
---

Design Docs is an optional extension. An administrator must install `solo-design-docs` before its pages appear. See [Themes and extensions](../admin/packages.md#install-an-extension).

{% include shot.html width="1275" height="988" src="design-docs-notes.png" alt="A design doc for the fictional game Regulatory Capture Quest. The hierarchy contains design notes. The editor shows Markdown, task links, and stacked attachments." %}

## Open or create a design doc

A design doc is a vault of notes and folders. Each vault belongs to one project.
The project sidebar, project home, and Projects page list its design docs.

1. Select **New design doc** in the project sidebar.
2. Enter a name.
3. Optional: select **Import an Obsidian vault (.zip)…**. See [Import and export](design-docs-import-export.md).
4. Select **Create**.

An owner of the project or a super admin can create, rename, close, reopen, or delete a vault.
Content access still requires project membership.
Members with Read/write access and project owners can edit notes.
Members with Read only access can read notes and export the vault.

## Organize notes

Use **Note** or **Folder** above the hierarchy to create an item at the vault root.
The **⋯** menu beside an item contains its rename and delete actions.

- Select a folder arrow to expand or collapse that folder.
- Use the button beside **Vault root** to expand or collapse all folders.
- Drag an item title onto a folder to move the item there.
- Drag an item onto **Vault root** to move it to the root.
- On a touchscreen, hold the title briefly before dragging it.

Collapsing all folders keeps the path to the current note open.
Solo remembers expanded folders and the current note in this browser or desktop instance.

## Write a note

Select a note in the hierarchy. The editor saves changes automatically while connected.
Markdown formatting appears as you write. The cursor reveals the syntax that you edit.

| To | Do this |
|---|---|
| Create a heading | Type one to six `#` characters, then a space. |
| Create a bullet list | Type `- ` at the start of a line. |
| Create a numbered list | Type `1. ` at the start of a line. |
| Continue a list | Press **Return**. |
| Indent or outdent | Press **Tab** or **Shift+Tab**. |
| Format text | Select it, then use the formatting panel above the selection. |
| Change text size | Use **Editor font size** in the vault header. |
| Change text margins | Use **Editor margin width** in the vault header. |

Text size and margins persist in this browser or desktop instance.
They do not change the stored Markdown.

The insertion palette follows the current line beside the left text margin.
Move the pointer to show it. Typing hides it.
**Alt+Insert** moves keyboard focus to the palette.

### Format selected text

Select text to show the formatting panel. It floats above the selection, or below it when there isn't room.
On touch screens it prefers below, clear of the system's own selection menu.
Each button turns a style on for the selection, or off when the whole selection already has it.

| Button | Markdown | Shortcut |
|---|---|---|
| **Bold** | `**text**` | **Ctrl+B** or **⌘B** |
| **Italic** | `*text*` | **Ctrl+I** or **⌘I** |
| **Highlight** | `==text==` | |
| **Link** | `[text](url)` | |

**Link** asks for an address; on a link it removes the link and keeps the text.
`==highlight==` is extended Markdown: Obsidian renders it, but some other Markdown apps show the equals signs.

### Tick off tasks

A list item that starts with `[ ]` or `[x]` and a space is a task, and shows as a checkbox:

```markdown
- [ ] Block out the level
- [x] Pick a palette
1. [ ] Numbered steps work too
```

Click or tap the checkbox to tick or untick it. This changes the `x` in the stored Markdown and leaves the caret where it is.
Move the caret into the box to see `- [ ]` as text again and edit or remove it.
In a note you can only read, the checkboxes show but don't change.

## Link notes and tasks

Drag a note title from the hierarchy into the editor to insert a link at the drop position.
Obsidian links such as `[[Movement]]` and `[[Movement#Dash|Dash timing]]` also work within a vault.

Select **Link a task** in the insertion palette to search the project's tasks.
The task picker can include finished tasks and closed boards.
Select a task link to open the task drawer.

The core task and comment editors also have a **Link a doc** action.
It inserts a link to a note or one of its headings.
Note links remain valid after a rename or move.

## Add images and sketches

Select **Add image or art** in the palette, or paste or drop an image into the editor. Solo asks [what to add it as](#add-files-to-a-note) before it uploads anything.
Select **New sketch** to create a [sketch](design-docs-sketches.md).
Attachments remain rendered while you edit the surrounding text.
A progress circle shows in each preview until it loads.

Place attachments on the same line to form a stack.
Drag a rendered attachment to move its embed within the note.
The preview size follows the editor's font scale.

{% include shot.html width="1275" height="988" src="design-docs-viewer.png" alt="The attachment viewer shows an expanded concept image with navigation arrows, a counter, and attachment actions." %}

Select a preview to open the attachment viewer.
Use its arrows or the **Left** and **Right** arrow keys to change attachments on that line.
Select the background or **Close viewer** to close it.

The viewer can download images and export sketches as PNG.
Writers can also replace an image, edit a sketch, or remove an attachment.
If the attachment was created in a different note, select **Open “*note name*”** in the viewer to go to that note.
Use the viewer to remove an attachment. **Backspace** and **Delete** do not remove rendered attachments.

### Remove or delete an attachment

Select **Remove attachment** in the viewer, then choose one of these options:

- **Remove from note** removes the embed from this note only. The image or sketch stays stored in the vault, and other notes that embed it are not changed. To add it back, use [the attachments list](#find-every-attachment).
- **Delete permanently** deletes the image or sketch from the vault and removes the embed from this note. You must confirm the deletion. You cannot undo it.

After a permanent deletion, other notes that embed the attachment show it as unavailable.
A person who has the sketch open sees it change to read-only. They can export a PNG to keep a copy.
If they have strokes that were not saved, closing the sketch asks them to discard those strokes.
In a downloaded vault, the deletion is queued and synchronized like other offline changes.
The server refuses it if someone else changed the attachment first.

### Find every attachment

Select **Attachments** in the palette to list every image, sketch, and piece of concept art in the design doc.
**This note** lists attachments that were created in or are embedded in the open note. **Other notes** lists the rest, with the note that created each one.
**Not embedded** marks an attachment that no note embeds, for example after you remove it from its only note.
Type in the filter box to find an attachment by its name or its note's name.

Writers can do these actions from the list:

- **Insert** adds the attachment's embed at the cursor. You can insert an attachment from any note.
- **View** opens the attachment in the viewer.
- **Edit sketch** opens the sketch. **Replace image** uploads a new file in place of the image.
- **Rename** changes the title of concept art. Notes that show it do not change.
- **Delete permanently** deletes the attachment after you confirm. Its embeds in the open note are removed, and other notes show it as unavailable.

The list uses the last saved copy of the other notes, so an embed added a few seconds ago in another note can show as **Not embedded**.

## Keep concept art with a note

Concept art is a file from a drawing app, such as a PSD. Solo stores the original file and shows its picture in the note.
Use it for work that you draw in another app. For a diagram or a level layout, use a [sketch](design-docs-sketches.md).

A super admin must turn on [file storage](../admin/configuration.md#file-storage) first. Without it, you can add only images.

You can continue to write during the upload. Keep the note open until the upload is complete.

### Add files to a note

The same button adds images and concept art.

1. Drop files on the note, or select **Add image or art** and choose them. In the app for iPhone and iPad, select **From Files**. On other devices, you can also paste files.
2. For each file, make sure that **Add as** is correct: **Image**, **Concept art**, or a new version of concept art that has the same name. Solo suggests a new version only for concept art from this note. To replace concept art from a different note, select it in the list.
3. Select **Upload**. Dropped files appear below the line where you dropped them. Other files appear at the cursor.

In the app for iPhone and iPad, **From Photos** adds a photo as an image immediately.
If a file can only be concept art and the instance does not accept concept art, Solo tells you why.

### Which files work

You can keep a file from any app. This table shows what Solo does with each format.

| Format | Picture in the note |
|---|---|
| PNG, JPEG, WebP | The file itself |
| PSD | The full picture, if the app saved one in the file |
| Krita (`.kra`), OpenRaster (`.ora`) | The full picture |
| Procreate, Affinity (`.af`, `.afphoto`, `.afdesign`) | The small picture that the app keeps in the file |
| TIFF | The full picture, in the app for iPhone, iPad, and Mac |
| PSB | The full picture, in a browser and the desktop app |
| Clip Studio Paint (`.clip`) and others | None. Solo asks you for a PNG. |

Use PSD to move a drawing between apps, and for the sharpest picture. Procreate, Clip Studio Paint, Krita, and Affinity can all export it.
Use the app's own format when you need a feature that PSD does not keep.

If Solo can't read a picture, export a PNG from the drawing app and add it as the preview. You can also add the file without one.
The original does not change in either case.

### Replace concept art

1. Select the picture to open the viewer.
2. Select **Download original**, and open the file in your drawing app.
3. Save your work in the drawing app.
4. In the viewer, select **Replace concept art** and choose the new file.

Everyone who has the note open sees the new picture. The art keeps its title, also when the new file has a different name or format.
Downloads use the title as their file name. To change the title, use **Rename** in [the attachments list](#find-every-attachment).

Select **Version history** in the viewer to download an earlier version or make it current. Solo keeps the 10 versions before the current one.

If someone else replaced the art after you opened it, Solo keeps both files. The viewer then shows both pictures and asks which one to use.
The other file stays in the version history.

### Edit concept art in its app

The desktop app for Windows and Linux and the app for Mac can open concept art in your drawing app and upload each save. A web browser can't do this. There, use **Replace concept art**.

1. Select the picture to open the viewer.
2. Select **Edit in app**. On a Mac, select the app from the **Edit In** menu.
3. Work in the drawing app, and save as usual.

Each save becomes the current version, and the picture in the note changes. Saves less than 10 minutes apart count as one version.

- The first time, Solo asks which app opens that format, and remembers it. To choose again, select **Change app…** next to **Edit in app**, or another app in the Mac's menu.
- On a Mac, the menu lists each installed app that can open the file. The first time, you also choose a folder for the working copies.
- If your app saves a new file next to the original, such as an Affinity document next to a PSD, Solo asks if it is the new version.
- If you saved while Solo was closed, Solo asks to upload the change the next time it opens.
- Solo deletes a working copy 7 days after its last upload. A copy with changes that were not uploaded stays.

Solo opens only the file types of drawing apps this way. For any other type, use **Download original**.

### Send a drawing to Solo from an iPad or iPhone

The Solo app accepts drawings from the share sheet of other apps, so you do not have to save the file first.

1. In the drawing app, export the drawing and share it. In Procreate, select **Share**, then **PSD** or **Procreate**.
2. Select **Solo**.
3. Select the art to replace, and select **Replace**. To make new concept art instead, select **Add to a Note** and select the note.

Solo first selects the art with the same title as the file, or else the art that you downloaded last.
You can return to the drawing app immediately. The upload continues in the background.
Without a connection, a replacement stays on the device and uploads when Solo can reach the instance again.

On a Mac, right-click the file in the Finder and select **Open With**, then **Solo**.

## Work with other people

Profile pictures identify people who view or edit the same note or sketch.
Each person has a project color. The same color outlines their picture and cursor.
Changes appear without a page reload.

An editor without a local download becomes read-only while disconnected.
It synchronizes again when the connection returns.
Closing an editor waits for saving. If saving fails, the editor stays open.

## Work offline

Select **Keep this vault offline** in the vault header while connected.
Wait until the synchronization menu says **ready offline**.
The download includes every note, sketch, image, and the files needed to open the app.
Offline use requires a Solo client build with offline support.
The pictures of concept art are always included. If the vault has concept art, Solo shows the size of the original files and asks if you want them too.
The originals download after everything else, so you can start to work before they are complete. The synchronization menu shows how many are left.
In that menu you can also change your choice later.

You can add and replace concept art without a connection. The files stay on the device and upload when the connection returns.
**Version history** needs a connection, and so does an original that is not on the device.

Downloaded vaults support creating, reading, editing, moving, renaming, and deleting content without a connection.
Changes save on the device before the editor closes.
Queued document updates combine into larger packages when synchronization resumes.
The synchronization agent uploads them while the app is open, including while you view other pages.
Reopen the app after reconnecting to resume uploads.

The app-bar synchronization menu lists downloaded vaults and pending changes.
Use **Open downloaded vault** to return to a local vault.
**Saved on this device** means local storage completed. It does not mean the server received the change.

Concurrent text edits merge automatically.
Conflicting metadata changes remain queued for review.
Queued deletions stop if remote content changed.
Use **Review pending changes** to retry a change or discard a queued metadata action.
Export a recovery ZIP before discarding work you need.
The ZIP contains readable files and the original synchronization data.

Downloads belong to an account and instance.
Signing out keeps queued data for that account but stops its synchronization.
A new account cannot upload another account's queue.
A server permission change can prevent uploads. The local work remains available for recovery.

Safari can remove website storage under disk pressure.
On an iPad or iPhone, use the Solo app for vaults with large concept art. It keeps the files in its own storage, and transfers continue when you leave the app.
Solo requests persistent storage, but a download does not replace a backup.
See [WebKit's storage policy](https://webkit.org/blog/14403/updates-to-storage-policy/).
**Remove download** is available after pending changes finish synchronizing.
An open editor switches to online saving after its changes finish synchronizing.
Close the vault in other tabs before removing its download.

## Close a design doc

Select **Close** in the vault header's **Design doc actions** menu.
A closed vault remains readable and exportable. Its content cannot change.
The project's **Closed design docs** section has **Reopen** and **View** actions.
Delete is available only after someone closes the vault.
