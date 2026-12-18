using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Emenda.Database;

public static class ArchivePageBackfill
{
    private sealed record Cursor(string Student, string Caller, Guid Id);
    private sealed record Archive(string Student, string Caller, Guid Id, Guid[] Pages);

    // Each batch commits the projection together with its keyset cursor. A completed kind has no cursor.
    public static async Task RunAsync(MistakeDbContext db, ILogger log, CancellationToken ct)
    {
        if (!await db.Database.SqlQueryRaw<int>("SELECT 1 AS \"Value\" FROM archive_page_cursor").AnyAsync(ct)) return;
        foreach (var kind in new[] { "worksheet", "exam" })
        {
            long total = 0, overlaps = 0;
            while (true)
            {
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                var cursor = (await db.Database.SqlQuery<Cursor>($"""
                    SELECT student_id AS "Student", caller AS "Caller", id AS "Id"
                    FROM archive_page_cursor WHERE kind={kind} FOR UPDATE
                    """).ToListAsync(ct)).SingleOrDefault();
                if (cursor == null) break;
                var batch = await (kind == "worksheet"
                    ? db.Database.SqlQuery<Archive>($"""
                        SELECT student_id AS "Student", caller AS "Caller", id AS "Id", pages AS "Pages"
                        FROM student_worksheet WHERE (student_id,caller,id) > ({cursor.Student},{cursor.Caller},{cursor.Id})
                        ORDER BY student_id,caller,id LIMIT 200
                        """)
                    : db.Database.SqlQuery<Archive>($"""
                        SELECT student_id AS "Student", '' AS "Caller", id AS "Id", pages AS "Pages"
                        FROM student_exam WHERE (student_id,id) > ({cursor.Student},{cursor.Id})
                        ORDER BY student_id,id LIMIT 200
                        """)).ToListAsync(ct);
                if (batch.Count == 0)
                {
                    await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM archive_page_cursor WHERE kind={kind}", ct);
                    await tx.CommitAsync(ct);
                    break;
                }
                var rows = batch.SelectMany(a => a.Pages.Select((page, i) =>
                    new { a.Student, Page = page, Scope = kind == "exam" ? kind : "worksheet:" + a.Caller,
                        a.Id, Position = (short)(i + 1) })).ToArray();
                var added = await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO archive_page_use(student_id,page_id,scope,archive_id,position)
                    SELECT * FROM unnest({rows.Select(r => r.Student).ToArray()}, {rows.Select(r => r.Page).ToArray()},
                        {rows.Select(r => r.Scope).ToArray()}, {rows.Select(r => r.Id).ToArray()}, {rows.Select(r => r.Position).ToArray()})
                    ON CONFLICT DO NOTHING
                    """, ct);
                var last = batch[^1];
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE archive_page_cursor SET student_id={last.Student}, caller={last.Caller}, id={last.Id}
                    WHERE kind={kind}
                    """, ct);
                await tx.CommitAsync(ct);
                total += rows.Length;
                overlaps += rows.Length - added;
            }
            if (total > 0) log.LogInformation("Indexed {Kind} pages. Checked {Total}, overlapping {Overlaps}.", kind, total, overlaps);
        }
    }
}
