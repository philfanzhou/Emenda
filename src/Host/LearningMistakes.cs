using Emenda.Database;
using Emenda.Database.Entities;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host;

internal static class LearningMistakes
{
    // Keep original records visible to their owner. Exclude unresolved audits
    // from automated consumers in the same SQL statement as the source read.
    internal static IQueryable<MistakeItemEntity> LearningItems(this MistakeDbContext db, string student)
    {
        var items = db.ActiveMistakes.AsNoTracking().Where(m => m.StudentId == student);
        if (!db.Database.IsRelational()) return items;
        var blocked = db.Database.SqlQuery<Guid>($"""
            SELECT source_id AS "Value" FROM review_task
            WHERE student_id={student} AND kind='mistake' AND payload->>'category'='mistakeAudit'
                AND state IN ('pending','processing','retrying','waiting_evidence')
            """);
        return items.Where(m => !blocked.Contains(m.Id));
    }
}
