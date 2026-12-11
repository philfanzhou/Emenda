using Emenda.Database;
using Emenda.Domain.Models;
using Emenda.Domain.Services;
using Emenda.Host.Services.Extraction;
using Emenda.Service.Intake;

namespace Emenda.Host;

public static partial class ExtractionEndpoints
{
    /// <summary>The lowest version a review request may expect.</summary>
    private const int MinExpectedVersion = 1;

    /// <summary>The longest reviewer identifier a review request may carry.</summary>
    private const int MaxReviewerLength = 36;

    /// <summary>The longest return reason a review request may carry.</summary>
    private const int MaxReturnReasonLength = 2000;

    private static async Task<IResult> ReviewAsync(HttpContext http, bool administrator,
        Guid id, Guid questionId, ExtractionService service, MistakeDbContext db,
        IMistakeDomainService mistakes, CancellationToken ct)
    {
        var access = Access(http, administrator);
        var request = await BodyAsync<ExtractionReviewRequest>(http, ct);
        var reviewer = access.Administrator ? access.Actor : request.ReviewerId;
        if (request.ExpectedVersion < MinExpectedVersion || request.ItemId == Guid.Empty ||
            request.ReviewStatus is not ((int)ReviewStatus.Confirmed or (int)ReviewStatus.Rejected) ||
            string.IsNullOrWhiteSpace(reviewer) || reviewer.Length > MaxReviewerLength || reviewer.Any(char.IsControl) ||
            request.ReturnReason?.Length > MaxReturnReasonLength ||
            request.ReviewStatus == (int)ReviewStatus.Rejected && string.IsNullOrWhiteSpace(request.ReturnReason))
            throw new ExtractionException("invalid_request");

        return Ok(await service.ReviewAsync(access, id, questionId, request, reviewer, db, mistakes, ct));
    }
}
