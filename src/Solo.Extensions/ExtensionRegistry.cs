using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Solo.Data;
using Solo.Data.Entities;

namespace Solo.Extensions;

/// <summary>
/// Tracks extensions seen by this instance and purges their stored data.
/// </summary>
/// <remarks>
/// The registry survives package removal so its schema can still be identified
/// and purged.
/// </remarks>
public sealed class ExtensionRegistry(SoloDbContext db, ILogger<ExtensionRegistry> logger)
{
    /// <summary>
    /// Updates packages found at startup and marks missing packages as
    /// <see cref="ExtensionRegistrationState.Absent"/>.
    /// </summary>
    public async Task ReconcileAsync(ExtensionState state, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var rows = await db.ExtensionRegistrations.ToListAsync(ct);
        var rowsById = rows.ToDictionary(r => r.ExtensionId, StringComparer.OrdinalIgnoreCase);
        var present = new HashSet<string>(state.Packages.Select(p => p.Id), StringComparer.OrdinalIgnoreCase);

        foreach (var package in state.Packages)
        {
            if (!rowsById.TryGetValue(package.Id, out var row))
            {
                row = new ExtensionRegistration { ExtensionId = package.Id, InstalledAt = now };
                db.ExtensionRegistrations.Add(row);
                rowsById.Add(package.Id, row);
            }

            row.SchemaName = package.Manifest.Schema;
            row.DisplayName = package.Manifest.Name;

            if (state.IsDisabled(package.Id, out var reason))
            {
                row.State = ExtensionRegistrationState.Failed;
                row.FailureReason = reason;
            }
            else
            {
                // Recording a rejected version would let it pass the next startup's downgrade check.
                row.LastSeenVersion = package.Manifest.Version;
                row.LastLoadedAt = now;
                row.State = ExtensionRegistrationState.Loaded;
                row.FailureReason = null;
            }
        }

        // Missing packages may still have stored data.
        foreach (var row in rows.Where(r => !present.Contains(r.ExtensionId)))
        {
            row.State = ExtensionRegistrationState.Absent;
            row.FailureReason = null;
        }

        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Rejects a package older than the last version recorded for its database.
    /// </summary>
    /// <remarks>
    /// EF applies known migrations and ignores newer history rows. A downgrade
    /// could therefore run a stale model against a newer schema.
    /// </remarks>
    public async Task<string?> CheckDowngradeAsync(ExtensionPackage package, CancellationToken ct = default)
    {
        var seen = await db.ExtensionRegistrations
            .Where(r => r.ExtensionId == package.Id)
            .Select(r => r.LastSeenVersion)
            .FirstOrDefaultAsync(ct);
        if (seen is null)
        {
            return null;
        }

        var offered = package.Manifest.Version;
        return IsDowngrade(seen, offered)
            ? $"Package is version {offered} but this database was last migrated by {seen}. " +
              $"Install {seen} or newer, or purge the extension's data first."
            : null;
    }

    internal static bool IsDowngrade(string seen, string offered)
    {
        if (string.Equals(seen.Trim(), offered.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!TryParseComparable(seen, out var previous) || !TryParseComparable(offered, out var next))
        {
            // Fail closed when a migrated version is recorded and ordering cannot be established.
            return true;
        }

        return next.CompareTo(previous) < 0;
    }

    private sealed record ComparableVersion(int Major, int Minor, int Patch, int Revision, string? Prerelease)
        : IComparable<ComparableVersion>
    {
        public int CompareTo(ComparableVersion? other)
        {
            if (other is null) return 1;
            var cmp = Major.CompareTo(other.Major);
            if (cmp != 0) return cmp;
            cmp = Minor.CompareTo(other.Minor);
            if (cmp != 0) return cmp;
            cmp = Patch.CompareTo(other.Patch);
            if (cmp != 0) return cmp;
            cmp = Revision.CompareTo(other.Revision);
            if (cmp != 0) return cmp;

            if (Prerelease is null && other.Prerelease is null) return 0;
            if (Prerelease is null) return 1;
            if (other.Prerelease is null) return -1;
            return SemanticVersion.ComparePrerelease(Prerelease, other.Prerelease);
        }
    }

    private static bool TryParseComparable(string? text, out ComparableVersion version)
    {
        version = null!;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var span = text.Trim();
        if (span[0] is 'v' or 'V')
        {
            span = span[1..];
        }

        var plus = span.IndexOf('+');
        if (plus >= 0)
        {
            span = span[..plus];
        }

        string? prerelease = null;
        var dash = span.IndexOf('-');
        if (dash >= 0)
        {
            prerelease = span[(dash + 1)..];
            span = span[..dash];
            if (!SemanticVersion.IsPrereleaseText(prerelease))
            {
                return false;
            }
        }

        var parts = span.Split('.');
        if (parts.Length is < 1 or > 4)
        {
            return false;
        }

        var numbers = new int[4];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i]))
            {
                return false;
            }
        }

        version = new ComparableVersion(numbers[0], numbers[1], numbers[2], numbers[3], prerelease);
        return true;
    }

    public Task<List<ExtensionRegistration>> ListAsync(CancellationToken ct = default) =>
        db.ExtensionRegistrations.AsNoTracking().OrderBy(r => r.ExtensionId).ToListAsync(ct);

    /// <summary>
    /// Drops an extension's schema, clears its core fields, and deletes its registration.
    /// </summary>
    /// <remarks>
    /// <para>The jsonb bags live in core tables, so dropping only the extension
    /// schema would leave its field keys behind.</para>
    ///
    /// <para>Callers must first confirm the extension is not loaded. No process
    /// then holds its DbContext, so the schema can be dropped without locking.
    /// See <c>ExtensionsController</c>.</para>
    /// </remarks>
    public async Task PurgeAsync(ExtensionRegistration registration, CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(registration.SchemaName))
        {
            if (!ExtensionPackageLoader.IsValidId(registration.ExtensionId))
            {
                throw new InvalidOperationException(
                    $"Registered extension id '{registration.ExtensionId}' is invalid. Refusing to drop its schema.");
            }

            // Re-derive and compare the schema so a stored value cannot target
            // core or another extension.
            var schema = ExtensionPackageLoader.ExpectedSchema(registration.ExtensionId);
            if (schema.Length > ExtensionPackageLoader.MaxSchemaLength)
            {
                throw new InvalidOperationException(
                    $"Derived schema '{schema}' exceeds PostgreSQL's {ExtensionPackageLoader.MaxSchemaLength}-byte identifier limit. Refusing to drop it.");
            }
            if (!string.Equals(schema, registration.SchemaName, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Registered schema '{registration.SchemaName}' does not match the name derived from " +
                    $"extension id '{registration.ExtensionId}'. Refusing to drop it.");
            }

            logger.LogWarning("Dropping schema {Schema} for extension {Id}.", schema, registration.ExtensionId);

            // EF1002: schema names cannot be parameters. The loader restricts
            // the id to [a-z0-9-], and the derived name must match the stored one.
#pragma warning disable EF1002
            await db.Database.ExecuteSqlRawAsync($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE", ct);
#pragma warning restore EF1002
        }

        await StripFieldBagsAsync(registration.ExtensionId, ct);

        // Background grants live in core too. A reinstall must ask people again
        // rather than inherit permission given to a package that was removed.
        await db.ExtensionGrants.Where(g => g.ExtensionId == registration.ExtensionId).ExecuteDeleteAsync(ct);

        // Its files too: dropping the schema alone would leave them with nobody
        // to ask about them. The rows go here, and the sweep then finds the
        // files on disk with no row.
        await db.FileUploads.Where(f => f.ExtensionId == registration.ExtensionId).ExecuteDeleteAsync(ct);
        await db.StoredFiles.Where(f => f.ExtensionId == registration.ExtensionId).ExecuteDeleteAsync(ct);

        db.ExtensionRegistrations.Remove(
            await db.ExtensionRegistrations.FirstAsync(r => r.ExtensionId == registration.ExtensionId, ct));
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Removes one extension's key from the jsonb bags on tasks, epics and boards.</summary>
    /// <remarks>
    /// <c>jsonb - 'key'</c> ignores missing keys. This avoids an existence query
    /// and its hard-to-parameterize <c>?</c> operator.
    /// </remarks>
    private async Task StripFieldBagsAsync(string extensionId, CancellationToken ct)
    {
        // SQLite tests store these bags as text and cannot run jsonb operators.
        if (!db.Database.IsNpgsql())
        {
            return;
        }

        foreach (var table in ExtensionFieldStore.BagTables)
        {
            // EF1002: table names cannot be parameters. BagTables contains only
            // private literals; extensionId remains parameterized.
#pragma warning disable EF1002
            await db.Database.ExecuteSqlRawAsync(
                $"UPDATE \"{table}\" SET \"Extensions\" = \"Extensions\" - {{0}} WHERE \"Extensions\" IS NOT NULL",
                [extensionId],
                ct);
#pragma warning restore EF1002
        }
    }
}
