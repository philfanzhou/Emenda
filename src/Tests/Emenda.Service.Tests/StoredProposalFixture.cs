using Emenda.Host.Services.Extraction;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Service.Tests;

internal sealed record StoredCandidate<T>(Guid RequestKey, int ExpectedVersion, string Instruction, T Result);

internal static class StoredProposalFixture
{
    // Seed the model output so publication tests can choose exact crops and judgments.
    // The service still loads and publishes the candidate through its normal adoption flow.
    internal static async Task<ExtractionJobView> AdoptWorksheetAsync(this PostgresTestDatabase database,
        ExtractionService service, ExtractionAccess access, Guid jobId, StoredCandidate<List<ExtractionQuestionDraft>> candidate)
    {
        await AdoptAsync(database, service, access, jobId, candidate, [], default);
        return await service.GetAsync(access, jobId);
    }

    internal static async Task<ExtractionQuestionRevisionView> AdoptQuestionAsync(this PostgresTestDatabase database,
        ExtractionService service, ExtractionAccess access, Guid jobId, Guid questionId,
        StoredCandidate<ExtractionQuestionDraft> candidate, CancellationToken ct = default)
    {
        await AdoptAsync(database, service, access, jobId,
            new(candidate.RequestKey, candidate.ExpectedVersion, candidate.Instruction, [candidate.Result]), [questionId], ct);
        var job = await service.GetAsync(access, jobId, ct);
        return new(job.Id, job.StudentId, job.Version, job.Questions.Single(q => q.Question.Id == questionId));
    }

    private static async Task AdoptAsync(PostgresTestDatabase database, ExtractionService service, ExtractionAccess access,
        Guid jobId, StoredCandidate<List<ExtractionQuestionDraft>> candidate, List<Guid> targets, CancellationToken ct)
    {
        var proposalId = candidate.RequestKey;
        await using var db = database.CreateContext();
        if (!await db.ExtractionProposals.AnyAsync(p => p.Id == proposalId, ct))
        {
            var request = new ExtractionProposalRequest(Guid.NewGuid(), candidate.ExpectedVersion, candidate.Instruction,
                targets.Count == 0 ? "all" : "questions", targets, [], []);
            db.ExtractionProposals.Add(new()
            {
                Id = proposalId, JobId = jobId, ExpectedVersion = request.ExpectedVersion,
                RequestKey = request.RequestKey, PayloadHash = Payload.HashJson(request), Status = "Pending",
                RequestJson = Payload.Serialize(request), ResultJson = Payload.Serialize(candidate.Result),
                CreatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync(ct);
        }
        await service.AdoptProposalAsync(access, jobId, proposalId, new(candidate.RequestKey, candidate.ExpectedVersion), ct);
    }
}
