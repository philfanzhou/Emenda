using System.Text.Json;
using Emenda.Domain.Models;
using Emenda.Service.Dtos;

namespace Emenda.Service;

public static partial class MistakeHttpEndpoints
{
    private const string TimestampFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

    private static string FormatCreatedAt(DateTimeOffset value) =>
        value == DateTimeOffset.MinValue ? string.Empty : value.UtcDateTime.ToString(TimestampFormat);

    public static MistakeItemDto ToDto(MistakeItemModel item, string displaySize, string route = "/api/mistakes")
    {
        var dto = new MistakeItemDto
        {
            Id = item.Id.ToString(),
            StudentId = item.StudentId ?? string.Empty,
            Subject = item.Subject,
            Grade = item.Grade,
            SourceUploadId = item.SourceUploadId ?? string.Empty,
            ReviewStatus = (ReviewStatus)item.ReviewStatus,
            ReviewerId = item.ReviewerId ?? string.Empty,
            ReviewedAt = item.ReviewedAt?.UtcDateTime.ToString(TimestampFormat) ?? string.Empty,
            RootCause = item.RootCause ?? string.Empty,
            QuestionId = item.QuestionId ?? string.Empty,
            CreatedAt = FormatCreatedAt(item.CreatedAt),
            UpdatedAt = item.UpdatedAt?.UtcDateTime.ToString(TimestampFormat) ?? string.Empty
        };

        foreach (var region in item.SourceRegions ?? new())
        {
            var regionDto = new SourceRegionDto
            {
                SourceImagePath = region.SourceImagePath ?? string.Empty
            };

            if (region.BoundingBox != null)
            {
                regionDto.BoundingBox = new BoundingBoxDto
                {
                    X1 = region.BoundingBox.X1,
                    Y1 = region.BoundingBox.Y1,
                    X2 = region.BoundingBox.X2,
                    Y2 = region.BoundingBox.Y2
                };
            }

            dto.SourceRegions.Add(regionDto);
        }

        dto.SourceKind = item.SourceKind;
        dto.Content = MapContent(item, dto.ReviewStatus, displaySize, route);
        return dto;
    }

    // Text exposure (unchanged since mistake-http-v6): an extraction mistake's text is shown only while it is
    // pending review or confirmed.
    // Images are always listed; their paths are already public through sourceRegions.
    private static MistakeContentDto MapContent(MistakeItemModel item, ReviewStatus status, string displaySize, string route)
    {
        var images = (item.SourceRegions ?? []).Select((region, index) =>
        {
            var original = $"{route}/{item.Id:D}/images/{index}";
            int[]? box = region.BoundingBox is { } b ? [b.X1, b.Y1, b.X2, b.Y2] : null;
            return new MistakeContentImageDto(region.SourceImagePath ?? string.Empty, "question", box, original, displaySize);
        }).ToArray();
        if (string.IsNullOrEmpty(item.Content)) return MistakeContentDto.Empty with { Images = images };
        using var document = JsonDocument.Parse(item.Content);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return MistakeContentDto.Empty with { Images = images };
        var showText = item.SourceKind != MistakeSourceKinds.Extraction
            || status is ReviewStatus.PendingReview or ReviewStatus.Confirmed;
        string? Text(string name) => showText && root.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        var points = showText && root.TryGetProperty("knowledgePoints", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Where(p => p.ValueKind == JsonValueKind.String).Select(p => p.GetString()!).ToArray()
            : [];
        return new MistakeContentDto(1, Text("statement"), Text("studentAnswer"), Text("referenceAnswer"),
            Text("explanation"), Text("evidence"), points, images);
    }

    private static ProcessLogDto ToDto(ProcessLogModel log)
    {
        return new ProcessLogDto
        {
            Id = log.Id.ToString(),
            MistakeItemId = log.MistakeItemId.ToString(),
            Action = (ProcessAction)log.Action,
            Details = log.Details ?? string.Empty,
            CreatedAt = FormatCreatedAt(log.CreatedAt),
            StudentId = log.StudentId ?? string.Empty
        };
    }
}
