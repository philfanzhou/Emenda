using Emenda.Database;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Services.Extraction;

public sealed partial class ExtractionService
{
    public async Task<ExtractionProposalAdoptionView> AdoptProposalAsync(ExtractionAccess access, Guid id, Guid proposalId,
        ExtractionProposalAdoptionRequest request, CancellationToken ct = default)
    {
        if (request is null || request.RequestKey == Guid.Empty || request.ExpectedVersion < 1 || proposalId == Guid.Empty)
            throw new ExtractionException("invalid_request");
        // Existing adoption receipts include this null field in their hash.
        var hash = Payload.HashJson(new { proposalId, request = new { request.RequestKey, request.ExpectedVersion, questions = (object?)null } });
        var accepted = await ReviseCoreAsync(access, id,
            new(request.RequestKey, request.ExpectedVersion, "adopt_proposal", [], hash, "proposal"), null, ct, proposalId);
        await CollectJobAsync(id, ct);
        return new(proposalId, id, request.RequestKey, accepted.Version, accepted.Superseded);
    }

    /// <summary>The worksheet after adoption, and the proposed questions it explicitly redraws (none for whole regrouping).</summary>
    private static async Task<(List<ExtractionQuestionDraft> Drafts, HashSet<Guid> Corrected)> ProposalRevisionAsync(MistakeDbContext db, Guid jobId,
        int version, ExtractionSnapshot prior, Guid proposalId, CancellationToken ct)
    {
        var proposal = await db.ExtractionProposals.AsNoTracking().SingleOrDefaultAsync(p => p.Id == proposalId && p.JobId == jobId, ct)
            ?? throw new ExtractionException("not_found", 404);
        if (proposal.Status != "Pending" || proposal.ExpectedVersion != version)
            throw new ExtractionException("proposal_not_pending", 409);
        var request = Payload.Read<ExtractionProposalRequest>(proposal.RequestJson!);
        var proposed = Payload.Read<List<ExtractionQuestionDraft>>(proposal.ResultJson!);
        var selected = prior.Questions.Where(q => request.QuestionIds.Contains(q.Question.Id)).ToList();
        if (request.Scope == "questions" && proposed.Any(q => !selected.Any(p => p.Question.Subject == q.Subject)))
            throw new ExtractionException("proposal_scope_conflict", 409);
        if (request.Scope == "all") return (proposed, []);
        var merged = new List<ExtractionQuestionDraft>();
        var inserted = false;
        foreach (var current in prior.Questions)
        {
            if (!request.QuestionIds.Contains(current.Question.Id)) { merged.Add(current.Question); continue; }
            if (!inserted) { merged.AddRange(proposed); inserted = true; }
        }
        if (!inserted) merged.AddRange(proposed);
        return (merged, proposed.Select(q => q.Id).ToHashSet());
    }
}
