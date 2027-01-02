using Emenda.Database;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Services.Extraction;

internal sealed record PageReuse(Guid ImageId, Guid ArchiveId);
internal sealed record PageMatch(int Position, string Kind, int SourcePosition, Guid? ArchiveId, Guid? ImageId);
internal sealed class DuplicatePagesException(PageMatch[] matches) : Exception("Duplicate archive pages")
{
    internal PageMatch[] Matches { get; } = matches;
}

internal static class ArchivePageChecks
{
    private sealed record Use(Guid PageId, string Scope, Guid ArchiveId, short Position);

    internal static async Task<PageMatch[]> CheckAsync(MistakeDbContext db, string student, string owner,
        bool exam, string?[] hashes, CancellationToken ct)
    {
        if (hashes.Length < 1 || hashes.Length > (exam ? Rules.MaxWorksheetPages : Rules.MaxSources) ||
            hashes.Any(h => h != null && (h.Length != 64 || !h.All(char.IsAsciiHexDigitLower))))
            throw new ExtractionException("invalid_page_hashes");
        var ids = hashes.Select(h => h == null ? Guid.Empty : Payload.Identity($"worksheet:{student}:{h}")).ToArray();
        return await FindAsync(db, student, owner, exam, ids, [], ct, hashes);
    }

    // The save path already validated the receipts. Only the preflight needs the full stored digest.
    internal static FormattableString LookupSql(string student, Guid[] keys, string[] scopes, string[]? hashes = null) => $"""
        SELECT u.page_id AS "PageId", u.scope AS "Scope", u.archive_id AS "ArchiveId", u.position AS "Position"
        FROM unnest({keys}, {hashes ?? Array.Empty<string>()}) AS input(id,digest)
        CROSS JOIN LATERAL (
            SELECT page_id,scope,archive_id,position FROM archive_page_use
            WHERE student_id={student} AND page_id=input.id AND scope=ANY({scopes})
            LIMIT 2
        ) u
        WHERE input.digest IS NULL OR input.digest=(
            SELECT coalesce(upload_digest,sha256) FROM worksheet_page WHERE student_id={student} AND id=input.id
        )
        """;

    internal static async Task<PageMatch[]> FindAsync(MistakeDbContext db, string student, string owner,
        bool exam, Guid[] ids, PageReuse[] reuse, CancellationToken ct, string?[]? hashes = null)
    {
        string[] scopes = ["exam", "worksheet:" + owner];
        var target = scopes[exam ? 0 : 1];
        var indices = Enumerable.Range(0, ids.Length).Where(i => ids[i] != Guid.Empty).DistinctBy(i => ids[i]).ToArray();
        if (indices.Length == 0) return [];
        var keys = indices.Select(i => ids[i]).ToArray();
        var digests = hashes == null ? null : indices.Select(i => hashes[i]!).ToArray();
        var uses = await db.Database.SqlQuery<Use>(LookupSql(student, keys, scopes, digests))
            .ToDictionaryAsync(u => (u.PageId, u.Scope), ct);
        var matches = new List<PageMatch>();
        var seen = new Dictionary<Guid, int>();
        var confirmed = reuse.ToHashSet();
        for (var i = 0; i < ids.Length; i++)
        {
            var id = ids[i];
            if (id == Guid.Empty) continue;
            if (!seen.TryAdd(id, i + 1))
                matches.Add(new(i + 1, "draft", seen[id], null, null));
            else if (uses.TryGetValue((id, target), out var existing))
                matches.Add(new(i + 1, "existing", existing.Position, existing.ArchiveId, null));
            else if (uses.TryGetValue((id, scopes[exam ? 1 : 0]), out var other) &&
                     !confirmed.Remove(new(id, other.ArchiveId)))
                matches.Add(new(i + 1, "reuse", other.Position, other.ArchiveId, id));
        }
        if (matches.Count == 0 && confirmed.Count != 0) throw new ExtractionException("invalid_page_reuse");
        return matches.ToArray();
    }

    // Called only on a new archive, inside the transaction which owns its UUID and copy plan.
    internal static async Task<ExtractionService.WorksheetPage[]> ClaimAsync(MistakeDbContext db, string student, string owner, bool exam,
        Guid archive, Guid[] ids, PageReuse[]? reuse, bool observeOnly, CancellationToken ct)
    {
        if (reuse?.Length > ids.Length || reuse?.Any(r => r == null) == true)
            throw new ExtractionException("invalid_page_reuse");
        // Lock common page rows before checking either scope. A fresh READ COMMITTED statement sees the winner.
        var pages = await ExtractionService.ResolvePagesAsync(db, student, ids, ct, lockForSave: true);
        if (!observeOnly)
        {
            var matches = await FindAsync(db, student, owner, exam, ids, reuse ?? [], ct);
            // A valid stored receipt is sufficient across destinations. Explicit pairs
            // from older clients must still identify the actual source.
            if (reuse is not { Length: > 0 }) matches = matches.Where(m => m.Kind != "reuse").ToArray();
            if (matches.Length > 0) throw new DuplicatePagesException(matches);
        }
        var scope = exam ? "exam" : "worksheet:" + owner;
        var inserted = await db.Database.SqlQuery<Guid>($"""
            INSERT INTO archive_page_use(student_id,page_id,scope,archive_id,position)
            SELECT {student}, page, {scope}, {archive}, n::smallint
            FROM unnest({ids}) WITH ORDINALITY AS p(page,n)
            ON CONFLICT DO NOTHING RETURNING page_id AS "Value"
            """).ToListAsync(ct);
        if (!observeOnly && inserted.Count != ids.Length)
        {
            // Exclude our own tentative inserts when diagnosing a concurrent import.
            var won = inserted.ToHashSet();
            var conflicts = ids.Select(id => won.Contains(id) ? Guid.Empty : id).ToArray();
            throw new DuplicatePagesException(await FindAsync(db, student, owner, exam, conflicts, [], ct));
        }
        return pages;
    }
}
