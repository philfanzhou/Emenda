using Emenda.Database;
using Emenda.Domain.Services;
using Emenda.Host.Services.Extraction;
using Emenda.Service.Intake;

namespace Emenda.Host;

public static partial class ExtractionEndpoints
{
    private static async Task<IResult> ReviewAsync(HttpContext http, bool administrator,
        Guid id, Guid questionId, ExtractionService service, MistakeDbContext db,
        IMistakeDomainService mistakes, CancellationToken ct)
    {
        var access = Access(http, administrator);
        var request = await BodyAsync<ExtractionReviewRequest>(http, ct);
        var reviewer = access.Administrator ? access.Actor : request.ReviewerId;
        if (request.ExpectedVersion < 1 || request.ItemId == Guid.Empty || request.ReviewStatus is not (2 or 3) ||
            string.IsNullOrWhiteSpace(reviewer) || reviewer.Length > 36 || reviewer.Any(char.IsControl) ||
            request.ReturnReason?.Length > 2000 ||
            request.ReviewStatus == 3 && string.IsNullOrWhiteSpace(request.ReturnReason))
            throw new ExtractionException("invalid_request");

        return Ok(await service.ReviewAsync(access, id, questionId, request, reviewer, db, mistakes, ct));
    }
}
