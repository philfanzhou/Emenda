using Emenda.Service.Intake;
using System.ComponentModel;
using System.Text.Json;
using Emenda.Common.Oss;
using Emenda.Database;
using Emenda.Database.Entities;
using Emenda.Domain.Models;
using Emenda.Host.Security;
using Emenda.Host.Services.Extraction;
using Emenda.Host.Services.Images;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Learning;

internal sealed class MistakeQueries(MistakeDbContext db, IHttpContextAccessor accessor,
    IOssService oss, ManagedLegacyImageStore managed, ExtractionService extraction, ILoggerFactory logs)
{
    private LearningOperations.Learner Key => accessor.HttpContext?.Features.Get<LearningOperations.Learner>() ?? throw new InvalidDataException("Authorization required.");

    // The key supplies both dimensions. Tool arguments can only narrow the result.
    private IQueryable<MistakeItemEntity> AvailableItems()
    {
        var key = Key;
        db.CallerScope = key.Caller;
        return db.LearningItems(key.StudentId);
    }

    public async Task<object> Summary(CancellationToken ct)
    {
        var groups = await AvailableItems().GroupBy(m => new { m.Subject, m.Grade })
            .Select(g => new { g.Key.Subject, g.Key.Grade, count = g.Count() })
            .OrderBy(g => g.Subject).ThenBy(g => g.Grade).ToArrayAsync(ct);
        var result = new { total = groups.Sum(g => g.count), groups };
        return result;
    }

    public async Task<object> List(CancellationToken ct, int page = 1, int? subject = null, int? grade = null)
    {
        if (page is < 1 or > 10000) throw new InvalidDataException("页码应在 1 到 10000 之间。");
        const int size = 10;
        var query = AvailableItems();
        if (subject.HasValue) query = query.Where(m => m.Subject == subject.Value);
        if (grade.HasValue) query = query.Where(m => m.Grade == grade.Value);
        var rows = await query.OrderByDescending(m => m.CreatedAt).ThenBy(m => m.Id)
            .Skip((page - 1) * size).Take(size + 1)
            .Select(m => new { m.Id, m.Subject, m.Grade, m.CreatedAt, m.Content }).ToListAsync(ct);
        return new
        {
            items = rows.Take(size).Select(m => new { m.Id, m.Subject, m.Grade, m.CreatedAt, statement = Preview(m.Content) }),
            nextPage = rows.Count > size && page < 10000 ? page + 1 : (int?)null
        };
    }

    public async Task<object> Get(Guid id, CancellationToken ct)
    {
        var row = await AvailableItems().Where(m => m.Id == id)
            .Select(m => new { m.Id, m.Subject, m.Grade, m.CreatedAt, m.Content, m.SourceRegions }).SingleOrDefaultAsync(ct)
            ?? throw new InvalidDataException("未找到该错题。");
        using var json = JsonDocument.Parse(row.Content);
        return new
        {
            row.Id, row.Subject, row.Grade, row.CreatedAt,
            imageCount = row.SourceRegions.Count,
            statement = Text(json, "statement"),
            studentAnswer = Text(json, "studentAnswer"),
            referenceAnswer = Text(json, "referenceAnswer"),
            explanation = Text(json, "explanation")
        };
    }

    public async Task<LearningResponse> Image(Guid id, CancellationToken ct, int index = 0)
    {
        try
        {
            var picture = await MistakeImageReader.ReadAsync(id, index, ImageVariants.Full,
                db, oss, managed, extraction, logs, ct, AvailableItems());
            return new LearningResponse(null, await picture.ReadBytesAsync(ct), picture.ContentType);
        }
        catch (ExtractionException error)
        {
            throw new InvalidDataException(error.Status == 404 ? "未找到该题图。" : "题图暂时无法读取。");
        }
    }

    private static string? Preview(string content)
    {
        using var json = JsonDocument.Parse(content);
        var value = Text(json, "statement");
        if (value is not { Length: > 160 }) return value;
        var length = char.IsSurrogatePair(value, 159) ? 159 : 160;
        return value[..length] + "…";
    }

    private static string? Text(JsonDocument json, string field) =>
        json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty(field, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
