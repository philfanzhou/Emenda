using Emenda.Database;
using Emenda.Host.Services.Extraction;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;

namespace Emenda.Service.Tests;

public sealed class ImageReferencePostgresTests
{
    [Fact]
    public async Task SharedAndOwnedReferencesRoundTripWithoutStorageKeysInTheBusinessDocument()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var job = Guid.NewGuid();
        var image = Guid.NewGuid();
        var local = $"mistakes/extractions/{job:N}/originals/{Guid.NewGuid():N}.jpg";
        var external = $"student-originals/{job:N}/student/supplements/{image:N}";
        var input = JsonSerializer.Serialize(new[] { new { path = local }, new { path = external }, new { path = local } });
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO extraction_job(id,caller,student_id,source_key,payload_hash,status,sources_json,created_at,updated_at)
            VALUES({job},'caller:test','student','originals','receipt','Staging',{input}::jsonb,now(),now())
            """);
        var persisted = await db.Database.SqlQuery<string>($"""
            SELECT sources_json::text AS "Value" FROM extraction_job WHERE id={job}
            """).SingleAsync();
        Assert.DoesNotContain("mistakes/", persisted);
        Assert.DoesNotContain("student-originals/", persisted);
        using var document = JsonDocument.Parse(persisted);
        var rows = document.RootElement;
        Assert.Equal("Emenda", rows[0].GetProperty("path").GetProperty("provider").GetString());
        Assert.Equal("Studia", rows[1].GetProperty("path").GetProperty("provider").GetString());
        Assert.Equal(image, rows[1].GetProperty("path").GetProperty("imageId").GetGuid());
        var owned = rows[0].GetProperty("path").GetProperty("imageId").GetGuid();
        Assert.Equal(owned, rows[2].GetProperty("path").GetProperty("imageId").GetGuid());
        var key = await db.Database.SqlQuery<string>($"""
            SELECT object_key AS "Value" FROM image_file WHERE image_id={owned}
            """).SingleAsync();
        Assert.Equal(local.Replace("mistakes/extractions/", "emenda/analysis-jobs/"), key);
        var projected = (await db.ExtractionJobs.SingleAsync()).SourcesJson;
        var receipt = new StudentOriginalReference("student", job, true, image).Receipt;
        Assert.Equal(image, StudentOriginalReference.From(receipt)!.Image);
        Assert.DoesNotContain("student-originals/", projected);
        var expected = JsonSerializer.Serialize(new[] { new { path = local }, new { path = receipt }, new { path = local } });
        Assert.True(JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>(expected),
            JsonSerializer.Deserialize<JsonElement>(projected)));
        Assert.False((await DatabaseInitializer.UpgradeToTargetAsync(db)).Upgraded);
    }
}
