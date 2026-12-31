namespace Emenda.Domain.Models;

/// <summary>
/// Mistake process action types. Migrated from proto ProcessAction enum.
/// Values are stored as int in process_log.action column.
/// </summary>
public enum ProcessAction
{
    Unspecified = 0,
    Created = 1,
    Analyzed = 2,
    Withdrawn = 8,
    Reanalyzed = 7,
}
