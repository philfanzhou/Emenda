namespace Emenda.Host.Services.ExamRecords;

/// <summary>
/// Service-only verified external links. Matching never reads a link and a link never identifies,
/// matches or merges a container; a catalog link is shared across activities without collapsing them.
/// </summary>
public static class ExamRecordExternalLinkPolicy
{
    public static ExamRecordExternalLinkDecision Evaluate(
        ExamRecordExternalLinkProposal proposal,
        IReadOnlyList<ExamRecordAuthorizedLinkTarget> authorizedTargets,
        string activityId)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        ArgumentNullException.ThrowIfNull(authorizedTargets);
        ArgumentNullException.ThrowIfNull(activityId);
        if (proposal.Actor is null || !proposal.Actor.IsService)
            return new ExamRecordExternalLinkDecision(false, null, ExamRecordRejectionCode.Unauthorized,
                "only the service authors verified external links");
        if (proposal.Inferred)
            return new ExamRecordExternalLinkDecision(false, null, ExamRecordRejectionCode.InferredLink,
                "a link is never inferred from identifier text, local references, printed numbers or wording");
        if (!string.Equals(proposal.Status, "verified", StringComparison.Ordinal))
            return new ExamRecordExternalLinkDecision(false, null, ExamRecordRejectionCode.NotVerifiedLink,
                "only an entry with status verified is an authoritative link");
        if (string.IsNullOrWhiteSpace(proposal.TargetId))
            return new ExamRecordExternalLinkDecision(false, null, ExamRecordRejectionCode.TargetNotFound,
                "a link requires an existing target identifier");
        var target = authorizedTargets.FirstOrDefault(candidate =>
            string.Equals(candidate.TargetId, proposal.TargetId, StringComparison.Ordinal) &&
            candidate.Kind == proposal.Kind);
        if (target is null)
            return new ExamRecordExternalLinkDecision(false, null, ExamRecordRejectionCode.TargetNotFound,
                "the link target does not exist in the authorized scope");
        if (!string.IsNullOrEmpty(target.TargetVersion) && !string.IsNullOrEmpty(proposal.TargetVersion) &&
            !string.Equals(target.TargetVersion, proposal.TargetVersion, StringComparison.Ordinal))
            return new ExamRecordExternalLinkDecision(false, null, ExamRecordRejectionCode.TargetNotFound,
                "the link target version does not match the authorized record");
        if (proposal.Kind == ExamRecordExternalLinkKind.Catalog)
        {
            if (target.ActivityId is not null && !string.Equals(target.ActivityId, activityId, StringComparison.Ordinal))
                return new ExamRecordExternalLinkDecision(false, null, ExamRecordRejectionCode.CrossScopeTarget,
                    "the catalog target belongs to another authorized scope");
        }
        else if (string.IsNullOrEmpty(target.ActivityId) ||
                 !string.Equals(target.ActivityId, activityId, StringComparison.Ordinal))
        {
            return new ExamRecordExternalLinkDecision(false, null, ExamRecordRejectionCode.CrossScopeTarget,
                "the link target belongs to another learner scope");
        }
        var evidence = proposal.Evidence?
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToList() ?? new List<string>();
        if (evidence.Count == 0)
            return new ExamRecordExternalLinkDecision(false, null, ExamRecordRejectionCode.InvalidEvidence,
                "a verified link cites the evidence that established it");
        var link = new ExamRecordExternalLink(
            ExamRecordWireNames.LinkKind(proposal.Kind),
            target.TargetId,
            target.TargetVersion ?? proposal.TargetVersion,
            evidence);
        return new ExamRecordExternalLinkDecision(true, link, null, null);
    }
}
