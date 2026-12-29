using Microsoft.EntityFrameworkCore;
using Solo.Extensibility;

namespace Solo.Extension.Fixture;

/// <summary>
/// A milestone named after a file's id is what "uses" that file, so a test can
/// attach and detach one through the endpoint the fixture already has. One
/// named <see cref="Broken"/> makes the answer fail instead.
/// </summary>
public sealed class FixtureFileReferences(FixtureDbContext db) : ISoloFileReferences
{
    public const string Broken = "broken-references";

    public async Task<IReadOnlySet<Guid>> InUseAsync(IReadOnlyCollection<Guid> fileIds, CancellationToken ct)
    {
        var names = fileIds.Select(id => id.ToString()).Append(Broken).ToList();
        var found = await db.Milestones.Where(m => names.Contains(m.Name)).Select(m => m.Name).ToListAsync(ct);
        return found.Contains(Broken)
            ? throw new InvalidOperationException("The fixture can't say what it uses.")
            : found.Select(Guid.Parse).ToHashSet();
    }
}
