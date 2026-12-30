using Solo.DesignDocs.Contracts;

namespace Solo.DesignDocs.Client;

public sealed record AttachmentItem(
    Guid Id,
    bool Sketch,
    string Path,
    string Name,
    Guid? OwnerId,
    string? OwnerName,
    IReadOnlyList<Guid> EmbeddedIn,
    IReadOnlyList<string> Targets,
    string? Detail,
    ArtDto? Art = null)
{
    public string Kind
    {
        get
        {
            if (Art is not null) return "concept art";
            return Sketch ? "sketch" : "image";
        }
    }

    public AttachmentItem Showing(ArtDto art) => this with
    {
        Name = art.Title,
        Art = art,
        Detail = $"{ArtNames.Extension(art.Current.Name).TrimStart('.').ToUpperInvariant()} {AttachmentCatalog.FileSize(art.Current.Size)}".Trim(),
    };

    public bool InThisNote(Guid note) => OwnerId == note || EmbeddedIn.Contains(note);
}

public static class AttachmentCatalog
{
    public static bool MatchesSketch(SketchDto sketch, string name, Guid note) =>
        sketch.Path == name + ".sketch" ||
        (sketch.NoteId == note && (sketch.Name == name || Pending(name, sketch.Id, note)));

    public static bool Pending(string path, Guid id, Guid note) =>
        path.StartsWith(AttachmentPaths.ForNote(note, id + "/"), StringComparison.Ordinal) ||
        path.StartsWith($"offline/{id}/", StringComparison.Ordinal);

    public static string FileSize(long bytes)
    {
        if (bytes < 1_000_000) return $"{Math.Max(1, (bytes + 500) / 1000)} KB";
        if (bytes < 10_000_000) return $"{bytes / 1e6:0.0} MB";
        if (bytes < 1_000_000_000) return $"{bytes / 1e6:0} MB";
        return $"{bytes / 1e9:0.0} GB";
    }

    public static List<AttachmentItem> Build(
        AttachmentListDto list,
        TreeDto tree,
        Guid current,
        IReadOnlyList<string>? live)
    {
        var folders = tree.Folders.ToDictionary(f => f.Id);

        string FolderPath(Guid? id)
        {
            var parts = new List<string>();
            var cursor = id;
            while (cursor is { } folderId && folders.TryGetValue(folderId, out var folder))
            {
                parts.Insert(0, folder.Name);
                cursor = folder.ParentId;
            }

            return parts.Count == 0 ? "" : string.Join('/', parts) + "/";
        }

        var notes = tree.Notes.ToDictionary(n => n.Id);
        var embeds = new Dictionary<Guid, string[]>(list.Embeds);
        if (live is not null)
        {
            embeds[current] = [.. live];
        }

        var paths = list.Images.Select(i => i.Path).ToArray();
        var embeddedIn = new Dictionary<Guid, HashSet<Guid>>();
        var targets = new Dictionary<Guid, List<string>>();

        foreach (var (noteId, raws) in embeds)
        {
            var notePath = notes.TryGetValue(noteId, out var note) ? FolderPath(note.FolderId) + note.Name + ".md" : "";
            foreach (var raw in raws)
            {
                var target = AttachmentPaths.Target(raw);
                Guid? hit = null;
                if (target.EndsWith(".sketch", StringComparison.OrdinalIgnoreCase))
                {
                    var name = target[..^7];
                    hit = list.Sketches.FirstOrDefault(s => s.Path == target)?.Id
                        ?? list.Sketches.FirstOrDefault(s => MatchesSketch(s, name, noteId))?.Id;
                }
                else if (target.EndsWith(".art", StringComparison.OrdinalIgnoreCase))
                {
                    hit = list.Art.FirstOrDefault(a => a.Path == target)?.Id;
                }
                else
                {
                    var image = list.Images.FirstOrDefault(i => i.Path == target)
                        ?? list.Images.FirstOrDefault(i => Pending(target, i.Id, noteId));
                    if (image is null && VaultPaths.ResolveImage(paths, target, notePath) is { } resolved)
                    {
                        image = list.Images.First(i => i.Path == resolved);
                    }

                    hit = image?.Id;
                }

                if (hit is not { } id)
                {
                    continue;
                }

                if (!embeddedIn.TryGetValue(id, out var set))
                {
                    set = [];
                    embeddedIn[id] = set;
                }

                set.Add(noteId);

                if (noteId == current)
                {
                    if (!targets.TryGetValue(id, out var mine))
                    {
                        mine = [];
                        targets[id] = mine;
                    }

                    mine.Add(raw);
                }
            }
        }

        AttachmentItem Item(Guid id, bool sketch, string path, Guid? owner, string? detail) => new(
            id,
            sketch,
            path,
            AttachmentPaths.FileName(path),
            owner,
            owner is { } ownerId && notes.TryGetValue(ownerId, out var ownerNote) ? ownerNote.Name : null,
            embeddedIn.TryGetValue(id, out var where) ? [.. where] : [],
            targets.TryGetValue(id, out var raws) ? raws.Distinct().ToList() : [],
            detail);

        return list.Images
            .Select(i => Item(
                i.Id,
                false,
                i.Path,
                AttachmentPaths.Owner(i.Path) is { } owner && notes.ContainsKey(owner) ? owner : null,
                i.Width > 0 ? $"{i.Width} × {i.Height}" : null))
            .Concat(list.Sketches.Select(s => Item(s.Id, true, s.Path, s.NoteId, null)))
            .Concat(list.Art.Select(a => Item(a.Id, false, a.Path, a.NoteId, null).Showing(a)))
            .OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }
}
