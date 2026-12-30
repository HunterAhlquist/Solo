using Solo.DesignDocs.Contracts;

namespace Solo.DesignDocs.Client;

// Keep rules aligned with NoteFiles.swift in the native Apple client.
public enum NoteFileKind { Image, Art, Replace }

public readonly record struct NoteFileUse(NoteFileKind Kind, Guid? ArtId = null)
{
    public static readonly NoteFileUse Image = new(NoteFileKind.Image);
    public static readonly NoteFileUse Art = new(NoteFileKind.Art);

    public static NoteFileUse Replace(Guid art) => new(NoteFileKind.Replace, art);
}

public sealed record NoteFileToAdd(int Key, string Name, long Size, bool Image, bool Folder = false);
public sealed record NoteFileChoice(int Key, string Use, ReplacedArt? Replacing = null);
public sealed record ReplacedArt(Guid Id, ReplacedVersion Current);
public sealed record ReplacedVersion(Guid Id, Guid? PreviewFileId);
public sealed record ArtStep(Guid From, ArtVersionDto To);

public static class NoteFileUses
{
    private static readonly HashSet<string> ArtOnly = [".psd", ".psb", ".kra", ".ora", ".procreate", ".clip", ".af", ".afphoto", ".afdesign", ".xcf"];
    private static readonly HashSet<string> Layered = [.. ArtOnly, ".tif", ".tiff"];

    public static bool Fits(string title, string name) =>
        string.Equals(title, ArtNames.Title(name), StringComparison.CurrentCultureIgnoreCase);

    public static IReadOnlyList<NoteFileUse> Offered(NoteFileToAdd file, bool pictured, ArtListDto? list, Guid here)
    {
        if (file.Folder || file.Size <= 0)
        {
            return [];
        }

        var type = ArtNames.Extension(file.Name);
        var picture = pictured && file.Image && !ArtOnly.Contains(type);
        if (list is not { Available: true } || (list.MaxFileBytes > 0 && file.Size > list.MaxFileBytes))
        {
            return picture ? [NoteFileUse.Image] : [];
        }

        var named = list.Art.Where(a => Fits(a.Title, file.Name)).ToList();
        var own = named.Where(a => a.NoteId == here).ToList();
        var same = own.Where(a => ArtNames.Extension(a.Current.Name) == type).ToList();
        // A plain picture sharing art's title is only a replacement when the art itself is stored as a picture.
        var fitting = same.Count > 0 ? same : (picture ? [] : own);
        var likely = fitting.Count == 1 ? fitting : [];

        var defaults = new List<NoteFileUse>();
        if (picture && Layered.Contains(type))
        {
            defaults.Add(NoteFileUse.Art);
            defaults.Add(NoteFileUse.Image);
        }
        else if (picture)
        {
            defaults.Add(NoteFileUse.Image);
            defaults.Add(NoteFileUse.Art);
        }
        else
        {
            defaults.Add(NoteFileUse.Art);
        }

        return [
            .. likely.Select(a => NoteFileUse.Replace(a.Id)),
            .. defaults,
            .. named.Except(likely).Select(a => NoteFileUse.Replace(a.Id)),
        ];
    }

    public static IReadOnlyList<NoteFileUse?> Settled(
        IReadOnlyList<(IReadOnlyList<NoteFileUse> Offered, NoteFileUse? Chosen)> files)
    {
        var wanted = files.Select(f => f.Chosen ?? f.Offered.FirstOrDefault()).ToList();
        return files.Select((file, index) =>
        {
            if (file.Chosen is { } chosen)
            {
                return file.Offered.Contains(chosen) ? chosen : (NoteFileUse?)null;
            }

            var use = wanted[index];
            if (use is not { Kind: NoteFileKind.Replace } || wanted.Count(w => w == use) < 2)
            {
                return use;
            }

            return FirstOrNull(file.Offered.Where(o => o.Kind != NoteFileKind.Replace));
        }).ToList();
    }

    private static NoteFileUse? FirstOrNull(IEnumerable<NoteFileUse> uses)
    {
        foreach (var use in uses)
        {
            return use;
        }

        return null;
    }

    public static string Label(ArtDto art, IReadOnlyList<ArtDto> all, Guid here, Func<Guid, string?> note)
    {
        var twins = all
            .Where(a => a.Id != art.Id && string.Equals(a.Title, art.Title, StringComparison.CurrentCultureIgnoreCase))
            .ToList();
        string In(ArtDto a) => note(a.NoteId) is { } name ? $" in {name}" : "";
        if (twins.Count == 0)
        {
            return $"“{art.Title}”" + (art.NoteId == here ? "" : In(art));
        }

        string Known(ArtDto a) => $"“{a.FileName}”" + In(a);
        var label = Known(art);
        return twins.Any(a => Known(a) == label)
            ? $"{label}, changed {art.Current.CreatedAt.ToLocalTime():G}"
            : label;
    }

    public static string Refusal(NoteFileToAdd file, ArtListDto? list)
    {
        if (file.Folder) return "A folder can’t be added.";
        if (file.Size <= 0) return "This file is empty.";
        if (list is null) return "This file can only be added as concept art, and Solo hasn’t said yet whether it takes any.";
        if (!list.Available) return "This file can only be added as concept art, which needs file storage. A super admin can turn it on.";
        return $"This file is larger than the {AttachmentCatalog.FileSize(list.MaxFileBytes)} this instance takes.";
    }
}

public sealed class SeenArt
{
    private readonly Dictionary<Guid, (ArtVersionDto Version, int Steps)> _seen = [];

    public void See(IEnumerable<ArtDto> art, IReadOnlyList<ArtStep> steps)
    {
        foreach (var one in art)
        {
            _seen.TryAdd(one.Id, (one.Current, steps.Count));
        }
    }

    public ArtVersionDto Version(ArtDto art, IReadOnlyList<ArtStep> steps) =>
        _seen.TryGetValue(art.Id, out var seen)
            ? steps.Skip(seen.Steps).Aggregate(seen.Version, (now, step) => step.From == now.Id ? step.To : now)
            : art.Current;
}
