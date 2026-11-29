using System.Net;
using System.Net.Http.Json;
using Emenda.Common.Oss;
using Emenda.Database;
using Emenda.Database.Entities;
using Emenda.Domain.Models;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace Emenda.Service.Tests;

/// <summary>
/// Schema v31 retired conversation mistakes, but their evidence stays under mistakes/conversation/ until the operator
/// removes it, and it belongs to other callers. No route reads or signs it, whatever the spelling, and the refusal
/// happens before any storage call (the strict OSS mock has no setups).
/// </summary>
public sealed class RetiredConversationImageTests
{
    public static TheoryData<string> Spellings => new()
    {
        "mistakes/conversation/caller/student/0f8fad5b-d9cb-469f-a165-70867728950e/evidence.jpg",
        "mistakes/Conversation/a/b.jpg",
        "mistakes/./conversation/a/b.jpg",
        "mistakes/legacy/../conversation/a/b.jpg",
        "mistakes//conversation/a/b.jpg",
        "mistakes\\conversation\\a\\b.jpg",
        "mistakes/%63onversation/a/b.jpg",
        "mistakes%2Fconversation%2Fa%2Fb.jpg",
    };

    [Theory]
    [MemberData(nameof(Spellings))]
    public async Task PresignedUrlNeverSignsRetiredConversationEvidence(string path)
    {
        var oss = new Mock<IOssService>(MockBehavior.Strict);
        using var factory = new StandaloneWebApplicationFactory(null) { Oss = oss.Object };
        using var client = factory.Client();
        foreach (var size in new[] { "full", "thumbnail" })
        {
            using var response = await client.PostAsJsonAsync("/api/mistakes/presigned-url", new { objectPath = path, size });
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
        oss.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ALegacyRowCannotBePointedAtRetiredConversationEvidence()
    {
        var oss = new Mock<IOssService>(MockBehavior.Strict);
        using var factory = new StandaloneWebApplicationFactory(null) { Oss = oss.Object };
        var id = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MistakeDbContext>();
            db.MistakeItems.Add(new MistakeItemEntity
            {
                Id = id, StudentId = "s", Subject = 2, Grade = 4, SourceUploadId = "legacy-upload",
                ReviewStatus = (int)ReviewStatus.Confirmed, CreatedAt = DateTimeOffset.UtcNow,
                SourceRegions = [new() { SourceImagePath = "mistakes/conversation/other/student/c/evidence.jpg" }]
            });
            await db.SaveChangesAsync();
        }
        using var client = factory.Client();
        foreach (var size in new[] { "full", "small" })
        {
            using var response = await client.GetAsync($"/api/mistakes/{id}/images/0?size={size}");
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Contains("not_found", await response.Content.ReadAsStringAsync());
        }
        oss.VerifyNoOtherCalls();
    }
}
