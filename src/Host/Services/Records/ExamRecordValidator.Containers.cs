using System.Text.Json.Nodes;

namespace Emenda.Host.Services.Records;

public static partial class ExamRecordValidator
{
    private sealed class Container
    {
        internal required string Kind { get; init; }
        internal required JsonObject Node { get; init; }
        internal required string Pointer { get; init; }
        internal string? StableId { get; init; }
        internal string? LocalId { get; init; }
        internal Container? Parent { get; init; }
        internal List<Container> Children { get; } = new();

        internal string? LocalIdMember => Node.ContainsKey("ref") ? "ref" : Node.ContainsKey("id") ? "id" : null;

        internal string? ScopeRef => StableId ?? LocalId;
    }

    private sealed class QuestionScope
    {
        internal required Container Question { get; init; }
        internal List<Container> Subparts { get; } = new();
        internal List<Container> Positions { get; } = new();
        internal List<Container> SharedMarks { get; } = new();
        internal List<Container> ScoreGroups { get; } = new();

        internal IEnumerable<Container> AllContainers()
        {
            yield return Question;
            foreach (var subpart in Subparts)
                yield return subpart;
            foreach (var position in Positions)
                yield return position;
            foreach (var shared in SharedMarks)
                yield return shared;
            foreach (var group in ScoreGroups)
                yield return group;
        }
    }

    /// <summary>
    /// Validates a scoped proposed change (delta) against an authorized baseline. Only the scoped delta members
    /// are accepted; full-document replacement is rejected outright.
    /// </summary>
    public static ExamRecordChangeResult ValidateChange(JsonObject? baseline, JsonObject change, ExamRecordValidationContext? context = null)
    {
        ArgumentNullException.ThrowIfNull(change);
        context ??= ExamRecordValidationContext.Empty;
        var hits = new List<ExamRecordRuleHit>();
        var offending = change.Select(property => property.Key)
            .Where(key => !DeltaMembers.Contains(key))
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToList();
        if (offending.Count > 0)
        {
            hits.Add(new ExamRecordRuleHit(
                ExamRecordRuleCodes.WholeDocumentReplacement,
                "/delta",
                Details: Details(("members", string.Join(",", offending)))));
            return BuildChangeResult(change, hits);
        }

        Walk(change, "/delta", "delta", hits);
        var baselineInfo = BuildBaselineInfo(baseline);
        var deltaEvidence = ValidateEvidence(change["evidence"], "/delta/evidence", baselineInfo.Pages, context, hits);
        var availableEvidenceIds = new HashSet<string>(baselineInfo.EvidenceIds, StringComparer.Ordinal);
        foreach (var id in deltaEvidence.Ids)
            availableEvidenceIds.Add(id);

        foreach (var (factPointer, fact) in AllFacts(change, "/delta"))
            InspectFact(fact, factPointer, availableEvidenceIds, baselineInfo, context, hits);

        if (context.ExpiredReferences is { Count: > 0 } expired)
        {
            foreach (var (stringPointer, value) in ExamRecordJson.Strings(change, "/delta"))
            {
                if (expired.Contains(value))
                    hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.ExpiredReference, stringPointer, Details: Details(("reference", value))));
            }
        }

        var containers = new List<Container>();
        var scopes = CollectQuestions(change, "/delta", containers);
        foreach (var container in containers)
        {
            if (container.StableId is not { } stableId)
                continue;
            var stablePointer = container.Pointer + "/stableId";
            if (baselineInfo.ByStableId.TryGetValue(stableId, out var existing) && existing.Kind == container.Kind)
                continue;
            if (baselineInfo.StableIds.Contains(stableId))
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.UnknownStableId, stablePointer, Details: Details(("stableId", stableId), ("reason", "container_kind_mismatch"))));
            else if (baselineInfo.RetiredStableIds.Contains(stableId))
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.RetiredStableId, stablePointer, Details: Details(("stableId", stableId))));
            else
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.UnknownStableId, stablePointer, Details: Details(("stableId", stableId))));
        }

        foreach (var scope in scopes)
            ValidateQuestionDelta(scope, baselineInfo, availableEvidenceIds, hits);

        foreach (var container in containers)
        {
            if (ExamRecordJson.Obj(container.Node["lineage"]) is not null)
                ValidateLineage(container, availableEvidenceIds, baselineInfo.EvidenceIds, deltaEvidence.ById, baselineInfo.StableIds, proposedStableIds: null, hits);
        }

        ValidateDeltaAlignmentBlocking(scopes, baselineInfo, hits);
        return BuildChangeResult(change, hits);
    }

    private static ExamRecordChangeResult BuildChangeResult(JsonNode change, List<ExamRecordRuleHit> hits)
    {
        var findings = ToFindings(hits, change, "/delta");
        var outcome = OutcomeOf(findings);
        return new ExamRecordChangeResult(
            ExamRecordRuleCatalogue.Version,
            ExamRecordRuleCatalogue.Digest,
            outcome != ExamRecordOutcome.Rejected,
            outcome,
            findings);
    }

    private static Container NewContainer(string kind, JsonObject node, string pointer, Container? parent)
    {
        var localId = kind switch
        {
            "sharedMark" or "scoreGroup" => ExamRecordJson.Str(node["id"]),
            _ => ExamRecordJson.Str(node["ref"]),
        };
        var container = new Container
        {
            Kind = kind,
            Node = node,
            Pointer = pointer,
            StableId = ExamRecordJson.Str(node["stableId"]),
            LocalId = localId,
            Parent = parent,
        };
        parent?.Children.Add(container);
        return container;
    }

    private static List<QuestionScope> CollectQuestions(JsonObject document, string prefix, List<Container> allContainers)
    {
        var scopes = new List<QuestionScope>();
        if (ExamRecordJson.Arr(document["questions"]) is not { } questions)
            return scopes;
        for (var index = 0; index < questions.Count; index++)
        {
            if (ExamRecordJson.Obj(questions[index]) is not { } questionNode)
                continue;
            var questionPointer = ExamRecordJson.Pointer(prefix, "questions", index);
            var question = NewContainer("question", questionNode, questionPointer, null);
            allContainers.Add(question);
            var scope = new QuestionScope { Question = question };
            AddResponsePositions(questionNode, questionPointer, question, scope, allContainers);
            if (ExamRecordJson.Arr(questionNode["subparts"]) is { } subparts)
            {
                for (var subIndex = 0; subIndex < subparts.Count; subIndex++)
                {
                    if (ExamRecordJson.Obj(subparts[subIndex]) is not { } subpartNode)
                        continue;
                    var subpartPointer = ExamRecordJson.Pointer(questionPointer, "subparts", subIndex);
                    var subpart = NewContainer("subpart", subpartNode, subpartPointer, question);
                    allContainers.Add(subpart);
                    scope.Subparts.Add(subpart);
                    AddResponsePositions(subpartNode, subpartPointer, subpart, scope, allContainers);
                }
            }
            if (ExamRecordJson.Arr(questionNode["sharedMarks"]) is { } sharedMarks)
            {
                for (var sharedIndex = 0; sharedIndex < sharedMarks.Count; sharedIndex++)
                {
                    if (ExamRecordJson.Obj(sharedMarks[sharedIndex]) is not { } sharedNode)
                        continue;
                    var shared = NewContainer("sharedMark", sharedNode, ExamRecordJson.Pointer(questionPointer, "sharedMarks", sharedIndex), question);
                    allContainers.Add(shared);
                    scope.SharedMarks.Add(shared);
                }
            }
            if (ExamRecordJson.Arr(questionNode["scoreGroups"]) is { } scoreGroups)
            {
                for (var groupIndex = 0; groupIndex < scoreGroups.Count; groupIndex++)
                {
                    if (ExamRecordJson.Obj(scoreGroups[groupIndex]) is not { } groupNode)
                        continue;
                    var group = NewContainer("scoreGroup", groupNode, ExamRecordJson.Pointer(questionPointer, "scoreGroups", groupIndex), question);
                    allContainers.Add(group);
                    scope.ScoreGroups.Add(group);
                }
            }
            scopes.Add(scope);
        }
        return scopes;
    }

    private static void AddResponsePositions(JsonObject owner, string ownerPointer, Container parent, QuestionScope scope, List<Container> allContainers)
    {
        if (ExamRecordJson.Arr(owner["responsePositions"]) is not { } positions)
            return;
        for (var index = 0; index < positions.Count; index++)
        {
            if (ExamRecordJson.Obj(positions[index]) is not { } positionNode)
                continue;
            var position = NewContainer("responsePosition", positionNode, ExamRecordJson.Pointer(ownerPointer, "responsePositions", index), parent);
            allContainers.Add(position);
            scope.Positions.Add(position);
        }
    }

    private static IEnumerable<(JsonObject Mark, string Pointer)> Marks(JsonObject owner, string ownerPointer)
    {
        foreach (var field in new[] { "originalMarking", "reviewMarking" })
        {
            if (ExamRecordJson.Arr(owner[field]) is not { } array)
                continue;
            for (var index = 0; index < array.Count; index++)
            {
                if (ExamRecordJson.Obj(array[index]) is { } mark)
                    yield return (mark, ExamRecordJson.Pointer(ownerPointer, field, index));
            }
        }
    }

    private static IEnumerable<(JsonObject Observation, string Pointer)> Observations(JsonObject owner, string ownerPointer)
    {
        if (ExamRecordJson.Arr(owner["observations"]) is not { } array)
            yield break;
        for (var index = 0; index < array.Count; index++)
        {
            if (ExamRecordJson.Obj(array[index]) is { } observation)
                yield return (observation, ExamRecordJson.Pointer(ownerPointer, "observations", index));
        }
    }

    private static void ValidateSnapshotContainers(
        BaselineInfo baseline,
        JsonObject proposed,
        List<QuestionScope> scopes,
        List<Container> containers,
        EvidenceInfo evidence,
        ExamRecordValidationContext context,
        List<ExamRecordRuleHit> hits)
    {
        var stableSeen = new Dictionary<string, string>(StringComparer.Ordinal);
        var proposedStableIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var container in containers)
        {
            if (container.StableId is not { } stableId)
                continue;
            proposedStableIds.Add(stableId);
            if (!stableSeen.TryAdd(stableId, container.Pointer))
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.DuplicateStableId, container.Pointer + "/stableId", Details: Details(("stableId", stableId), ("firstPointer", stableSeen[stableId]))));
            // A baseline stable identifier is never reissued for a container of another kind. In a snapshot that
            // is the retired_stable_id scope (reissued for another container); on a change the same attempt is
            // unknown_stable_id under the change.stableId scope.
            if (baseline.ByStableId.TryGetValue(stableId, out var existing) && existing.Kind != container.Kind)
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.RetiredStableId, container.Pointer + "/stableId", Details: Details(("stableId", stableId), ("reason", "container_kind_mismatch"))));
        }
        var retired = new HashSet<string>(baseline.RetiredStableIds, StringComparer.Ordinal);
        foreach (var container in containers)
        {
            foreach (var predecessor in PredecessorStableIds(container.Node))
                retired.Add(predecessor);
        }
        foreach (var stableId in baseline.StableIds)
        {
            if (!proposedStableIds.Contains(stableId))
                retired.Add(stableId);
        }
        foreach (var container in containers)
        {
            if (container.StableId is { } stableId && retired.Contains(stableId))
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.RetiredStableId, container.Pointer + "/stableId", Details: Details(("stableId", stableId))));
        }

        var candidateRefs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var container in containers)
        {
            if (container.LocalId is { } localId)
                candidateRefs.Add(localId);
            if (container.StableId is { } stableId)
                candidateRefs.Add(stableId);
        }

        foreach (var scope in scopes)
            ValidateQuestionFull(scope, evidence, candidateRefs, hits);

        foreach (var container in containers)
        {
            if (ExamRecordJson.Obj(container.Node["lineage"]) is not null &&
                !(container.StableId is { } id && baseline.ByStableId.TryGetValue(id, out var prior) &&
                  JsonNode.DeepEquals(prior.Node["lineage"], container.Node["lineage"])))
                ValidateLineage(container, evidence.Ids, baseline.EvidenceIds, evidence.ById, baseline.StableIds, proposedStableIds, hits);
        }

        ValidateSnapshotAlignmentChanges(baseline, proposed, scopes, evidence, hits);
    }

    private static void ValidateQuestionFull(
        QuestionScope scope,
        EvidenceInfo evidence,
        IReadOnlySet<string> candidateRefs,
        List<ExamRecordRuleHit> hits)
    {
        var localSeen = new Dictionary<string, string>(StringComparer.Ordinal);
        void RegisterLocal(string? id, string pointer)
        {
            if (string.IsNullOrEmpty(id))
                return;
            if (!localSeen.TryAdd(id, pointer))
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.DuplicateLocalId, pointer, Details: Details(("id", id), ("firstPointer", localSeen[id]))));
        }

        foreach (var container in scope.AllContainers())
        {
            if (container.LocalId is { } localId && container.LocalIdMember is { } member)
                RegisterLocal(localId, container.Pointer + "/" + member);
        }
        var owners = new List<Container> { scope.Question };
        owners.AddRange(scope.Subparts);
        owners.AddRange(scope.Positions);
        foreach (var owner in owners)
        {
            foreach (var (mark, markPointer) in Marks(owner.Node, owner.Pointer))
                RegisterLocal(ExamRecordJson.Str(mark["id"]), markPointer + "/id");
            foreach (var (observation, observationPointer) in Observations(owner.Node, owner.Pointer))
                RegisterLocal(ExamRecordJson.Str(observation["id"]), observationPointer + "/id");
        }

        foreach (var position in scope.Positions)
        {
            var (state, uncertainty) = ValidateResponse(position, evidence, hits);
            foreach (var (mark, markPointer) in Marks(position.Node, position.Pointer))
                ValidateMark(mark, markPointer, state, uncertainty, hits);
        }
        foreach (var owner in new[] { scope.Question }.Concat(scope.Subparts))
        {
            foreach (var (mark, markPointer) in Marks(owner.Node, owner.Pointer))
                ValidateMark(mark, markPointer, null, null, hits);
        }

        var positionRefs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var position in scope.Positions)
        {
            if (position.LocalId is { } positionId)
                positionRefs.Add(positionId);
        }
        var sharedApplies = ValidateSharedMarks(scope, positionRefs, hits);
        ValidateScoreGroups(scope, positionRefs, sharedApplies, hits);

        foreach (var container in scope.AllContainers())
        {
            if (ExamRecordJson.Obj(container.Node["unresolvedAlignment"]) is not null)
                ValidateAlignment(container, candidateRefs, evidence.Ids, emitPending: true, hits);
        }
    }

    private static (string? State, string? Uncertainty) ValidateResponse(Container position, EvidenceInfo evidence, List<ExamRecordRuleHit> hits)
    {
        var responsePointer = position.Pointer + "/response";
        var response = ExamRecordJson.Obj(position.Node["response"]);
        if (response is null || response.Count == 0)
        {
            hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.AgentInspectionRequired, responsePointer, Details: Details(("container", position.ScopeRef))));
            return (null, null);
        }
        var state = ExamRecordJson.FactString(response["state"]);
        var uncertainty = ExamRecordJson.FactString(response["uncertainty"]);
        var missingValues = new List<string>();
        if (ExamRecordJson.Arr(response["missingEvidence"]) is { } missingArray)
        {
            foreach (var item in missingArray)
            {
                if (ExamRecordJson.FactString(item) is { } value)
                    missingValues.Add(value);
            }
        }

        if (state is "blank_answer_line" or "missing_answer_region" or "unreadable")
        {
            foreach (var member in new[] { "verbatimText", "normalizedText", "finalAnswer", "process" })
            {
                if (response.ContainsKey(member) && response[member] is not null)
                    hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.ResponseStateConflict, responsePointer + "/" + member, Details: Details(("state", state), ("member", member))));
            }
        }
        if (state == "no_final_answer" && response.ContainsKey("finalAnswer") && response["finalAnswer"] is not null)
            hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.ResponseStateConflict, responsePointer + "/finalAnswer", Details: Details(("state", state), ("member", "finalAnswer"))));

        if (state == "missing_answer_region" && !missingValues.Any(value => value is "missing_region" or "missing_page"))
            hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.MissingRegionWithoutMissingEvidence, responsePointer + "/missingEvidence", Details: Details(("state", state))));

        if (missingValues.Count > 0)
            hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.MissingEvidence, responsePointer + "/missingEvidence", Details: Details(("kinds", string.Join(",", missingValues)))));
        else if (state is "missing_answer_region" or "unreadable")
            hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.MissingEvidence, responsePointer + "/state", Details: Details(("state", state))));

        if (state == "no_final_answer" && response.ContainsKey("process") && response["process"] is not null)
            hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.WorkWithoutFinalAnswer, responsePointer + "/state"));
        if (state == "answer_outside_box")
            hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.AnswerOutsideBox, responsePointer + "/state"));
        if (state == "pending")
            hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.PendingReview, responsePointer + "/state", Details: Details(("status", "pending"))));
        if (uncertainty == "competing_readings")
            hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.PendingReview, responsePointer + "/uncertainty", Details: Details(("uncertainty", uncertainty))));
        if (state == "answered" && (!response.ContainsKey("finalAnswer") || response["finalAnswer"] is null))
            hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.UnknownAnswer, responsePointer + "/finalAnswer"));

        var ambiguousReading = uncertainty is "illegible" or "ambiguous" or "competing_readings" or "incomplete";
        var nonFinalState = state is "pending" or "unreadable" or "missing_answer_region";
        if (ambiguousReading || nonFinalState)
        {
            foreach (var member in new[] { "verbatimText", "normalizedText", "process", "finalAnswer", "marginNote", "uncertaintyNote" })
            {
                if (ExamRecordJson.Obj(response[member]) is { } fact && ExamRecordJson.FactStatus(fact) == "verified")
                    hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.FalseCertainty, responsePointer + "/" + member, Details: Details(("reason", "verified_while_uncertain"), ("state", state), ("uncertainty", uncertainty))));
            }
        }

        ValidateImages(response, responsePointer, evidence, hits);
        return (state, uncertainty);
    }

    private static void ValidateImages(JsonObject response, string responsePointer, EvidenceInfo evidence, List<ExamRecordRuleHit> hits)
    {
        if (ExamRecordJson.Arr(response["images"]) is not { } images)
            return;
        for (var index = 0; index < images.Count; index++)
        {
            if (ExamRecordJson.Obj(images[index]) is not { } image)
                continue;
            var pointer = responsePointer + "/images/" + index;
            var reference = ExamRecordJson.Str(image["ref"]);
            if (reference is null || !ImageRefPattern.IsMatch(reference) || IsInlineOrRemote(reference))
            {
                var reason = reference is null ? "missing_reference" : IsInlineOrRemote(reference) ? "inline_or_remote_reference" : "malformed_reference";
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.InvalidImageReference, pointer + "/ref", Details: Details(("reason", reason))));
            }
            var digest = ExamRecordJson.Str(image["digest"]);
            if (digest is null || !Sha256Pattern.IsMatch(digest))
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.InvalidImageReference, pointer + "/digest", Details: Details(("reason", "invalid_image_digest"))));
            var mediaType = ExamRecordJson.Str(image["mediaType"]);
            if (mediaType is not ("image/jpeg" or "image/png"))
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.InvalidImageReference, pointer + "/mediaType", Details: Details(("reason", "invalid_media_type"))));
            if (ExamRecordJson.Arr(image["evidence"]) is { } imageEvidence)
            {
                for (var evidenceIndex = 0; evidenceIndex < imageEvidence.Count; evidenceIndex++)
                {
                    if (ExamRecordJson.Str(imageEvidence[evidenceIndex]) is { } evidenceId && !evidence.Ids.Contains(evidenceId))
                        hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.DanglingEvidenceReference, pointer + "/evidence/" + evidenceIndex, Details: Details(("evidenceId", evidenceId))));
                }
            }
        }
    }

    private static bool IsInlineOrRemote(string reference) =>
        reference.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
        || reference.Contains("://", StringComparison.Ordinal)
        || reference.Contains("base64", StringComparison.OrdinalIgnoreCase)
        || reference.Contains('/')
        || reference.Contains('\\');

    private static void CheckScoreRange(
        JsonObject? earnedFact,
        JsonObject? maximumFact,
        string pointer,
        string earnedMember,
        List<ExamRecordRuleHit> hits)
    {
        var value = earnedFact is null ? (decimal?)null : ExamRecordJson.FactNumber(earnedFact);
        var maximum = maximumFact is null ? (decimal?)null : ExamRecordJson.FactNumber(maximumFact);
        if (maximum is < 0)
            hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.InvalidRange, pointer + "/maximum", Details: Details(("reason", "negative_maximum"), ("value", maximum))));
        if (value is { } earned)
        {
            if (earned < 0)
            {
                // Zero and negative deductions are recorded values: a negative value is valid when its
                // maximum is zero or absent, and invalid only against a positive maximum.
                if (maximum is { } deductionTop && deductionTop > 0)
                    hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.InvalidRange, pointer + "/" + earnedMember, Details: Details(("reason", "negative_score_with_positive_maximum"), ("value", earned), ("maximum", deductionTop))));
            }
            else if (maximum is { } top && earned > top)
            {
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.InvalidRange, pointer + "/" + earnedMember, Details: Details(("reason", "score_exceeds_maximum"), ("value", earned), ("maximum", top))));
            }
        }
    }

    private static void ValidateMark(JsonObject mark, string pointer, string? responseState, string? responseUncertainty, List<ExamRecordRuleHit> hits)
    {
        var valueFact = ExamRecordJson.Obj(mark["value"]);
        var maximumFact = ExamRecordJson.Obj(mark["maximum"]);
        CheckScoreRange(valueFact, maximumFact, pointer, "value", hits);
        var uncertainReading = responseUncertainty == "competing_readings" || responseState == "pending";
        if (valueFact is not null)
        {
            var status = ExamRecordJson.FactStatus(valueFact);
            if (status != "verified")
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.UncertainMark, pointer + "/value", Details: Details(("reason", "unverified_mark_fact"), ("status", status))));
            else if (uncertainReading)
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.UncertainMark, pointer + "/value", Details: Details(("reason", "uncertain_response_reading"))));
        }
        if (maximumFact is not null && ExamRecordJson.FactStatus(maximumFact) != "verified")
            hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.UncertainMark, pointer + "/maximum", Details: Details(("reason", "unverified_mark_fact"), ("status", ExamRecordJson.FactStatus(maximumFact)))));
        if (ExamRecordJson.Obj(mark["basis"]) is { } basisFact)
        {
            if (ExamRecordJson.FactString(basisFact) == "estimated")
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.EstimatedScore, pointer + "/basis", Details: Details(("reason", "estimated_basis"))));
            if (ExamRecordJson.FactStatus(basisFact) != "verified")
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.UncertainMark, pointer + "/basis", Details: Details(("reason", "unverified_basis_fact"), ("status", ExamRecordJson.FactStatus(basisFact)))));
        }
    }

    private static void ValidateMarkDelta(JsonObject mark, string pointer, List<ExamRecordRuleHit> hits)
    {
        var valueFact = ExamRecordJson.Obj(mark["value"]);
        var maximumFact = ExamRecordJson.Obj(mark["maximum"]);
        CheckScoreRange(valueFact, maximumFact, pointer, "value", hits);
        if (valueFact is not null && valueFact.ContainsKey("status"))
        {
            var status = ExamRecordJson.FactStatus(valueFact);
            if (status != "verified")
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.UncertainMark, pointer + "/value", Details: Details(("reason", "unverified_mark_fact"), ("status", status))));
        }
        if (maximumFact is not null && maximumFact.ContainsKey("status"))
        {
            var status = ExamRecordJson.FactStatus(maximumFact);
            if (status != "verified")
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.UncertainMark, pointer + "/maximum", Details: Details(("reason", "unverified_mark_fact"), ("status", status))));
        }
        if (ExamRecordJson.Obj(mark["basis"]) is { } basisFact && ExamRecordJson.FactString(basisFact) == "estimated")
            hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.EstimatedScore, pointer + "/basis", Details: Details(("reason", "estimated_basis"))));
    }

    private static Dictionary<string, List<string>> ValidateSharedMarks(
        QuestionScope scope,
        HashSet<string> positionRefs,
        List<ExamRecordRuleHit> hits)
    {
        var appliesById = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var shared in scope.SharedMarks)
        {
            var node = shared.Node;
            var pointer = shared.Pointer;
            var valueFact = ExamRecordJson.Obj(node["value"]);
            var maximumFact = ExamRecordJson.Obj(node["maximum"]);
            CheckScoreRange(valueFact, maximumFact, pointer, "value", hits);
            if (valueFact is not null && ExamRecordJson.FactStatus(valueFact) != "verified")
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.UncertainMark, pointer + "/value", Details: Details(("reason", "unverified_mark_fact"))));
            if (maximumFact is not null && ExamRecordJson.FactStatus(maximumFact) != "verified")
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.UncertainMark, pointer + "/maximum", Details: Details(("reason", "unverified_mark_fact"))));
            if (ExamRecordJson.Obj(node["basis"]) is { } basisFact)
            {
                if (ExamRecordJson.FactString(basisFact) == "estimated")
                    hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.EstimatedScore, pointer + "/basis", Details: Details(("reason", "estimated_basis"))));
                if (ExamRecordJson.FactStatus(basisFact) != "verified")
                    hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.UncertainMark, pointer + "/basis", Details: Details(("reason", "unverified_basis_fact"))));
            }
            var applies = new List<string>();
            var distinct = new HashSet<string>(StringComparer.Ordinal);
            if (ExamRecordJson.Arr(node["appliesTo"]) is { } appliesTo)
            {
                for (var index = 0; index < appliesTo.Count; index++)
                {
                    var memberPointer = pointer + "/appliesTo/" + index;
                    var member = ExamRecordJson.Str(appliesTo[index]) ?? "";
                    if (member.Length == 0 || !positionRefs.Contains(member))
                    {
                        hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.DanglingGroupMember, memberPointer, Details: Details(("member", member), ("owner", "sharedMark"), ("container", shared.ScopeRef))));
                        continue;
                    }
                    if (!distinct.Add(member))
                    {
                        hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.DuplicateMember, memberPointer, Details: Details(("member", member), ("owner", "sharedMark"))));
                        continue;
                    }
                    applies.Add(member);
                }
            }
            if (shared.LocalId is { } sharedId)
                appliesById[sharedId] = applies;
            if (distinct.Count == 1)
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.SharedMarkCardinality, pointer, Details: Details(("member", distinct.First()), ("container", shared.ScopeRef))));
        }
        return appliesById;
    }

    private static void ValidateScoreGroups(
        QuestionScope scope,
        HashSet<string> positionRefs,
        Dictionary<string, List<string>> sharedApplies,
        List<ExamRecordRuleHit> hits)
    {
        var sharedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var shared in scope.SharedMarks)
        {
            if (shared.LocalId is { } sharedId)
                sharedIds.Add(sharedId);
        }
        var scoredByBasis = new Dictionary<(string Basis, string Position), string>();
        foreach (var group in scope.ScoreGroups)
        {
            var node = group.Node;
            var pointer = group.Pointer;
            var groupKey = group.ScopeRef ?? pointer;
            var memberRefs = new List<string>();
            var distinct = new HashSet<string>(StringComparer.Ordinal);
            if (ExamRecordJson.Arr(node["members"]) is { } members)
            {
                for (var index = 0; index < members.Count; index++)
                {
                    var memberPointer = pointer + "/members/" + index;
                    var member = ExamRecordJson.Str(members[index]) ?? "";
                    if (member.Length == 0 || (!positionRefs.Contains(member) && !sharedIds.Contains(member)))
                    {
                        hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.DanglingGroupMember, memberPointer, Details: Details(("member", member), ("owner", "scoreGroup"), ("container", group.ScopeRef))));
                        continue;
                    }
                    if (!distinct.Add(member))
                    {
                        hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.DuplicateMember, memberPointer, Details: Details(("member", member), ("owner", "scoreGroup"))));
                        continue;
                    }
                    memberRefs.Add(member);
                }
            }
            var basisFact = ExamRecordJson.Obj(node["basis"]);
            var basisValue = ExamRecordJson.FactString(basisFact);
            var earnedFact = ExamRecordJson.Obj(node["earned"]);
            var maximumFact = ExamRecordJson.Obj(node["maximum"]);
            var hasBasis = basisValue is "recorded" or "direct" or "reconstructed" or "estimated";
            if ((earnedFact is not null || maximumFact is not null) && !hasBasis)
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.ScoreBasisMissing, pointer + "/basis", Details: Details(("groupId", group.LocalId))));
            if (earnedFact is null || maximumFact is null)
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.ScoreIncomplete, pointer + (earnedFact is null ? "/earned" : "/maximum"), Details: Details(("groupId", group.LocalId))));
            CheckScoreRange(earnedFact, maximumFact, pointer, "earned", hits);
            if (earnedFact is not null && ExamRecordJson.FactStatus(earnedFact) != "verified")
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.UncertainMark, pointer + "/earned", Details: Details(("reason", "unverified_score_fact"))));
            if (maximumFact is not null && ExamRecordJson.FactStatus(maximumFact) != "verified")
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.UncertainMark, pointer + "/maximum", Details: Details(("reason", "unverified_score_fact"))));
            if (basisFact is not null && ExamRecordJson.FactStatus(basisFact) != "verified")
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.UncertainMark, pointer + "/basis", Details: Details(("reason", "unverified_basis_fact"))));
            if (basisValue == "estimated")
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.EstimatedScore, pointer + "/basis", Details: Details(("reason", "estimated_basis"), ("groupId", group.LocalId))));

            var basisKey = string.IsNullOrEmpty(basisValue) ? "unknown" : basisValue;
            var scoredPositions = new List<string>();
            var seenPositions = new HashSet<string>(StringComparer.Ordinal);
            foreach (var member in memberRefs)
            {
                IEnumerable<string> expanded;
                if (positionRefs.Contains(member))
                    expanded = [member];
                else if (sharedApplies.TryGetValue(member, out var applied))
                    expanded = applied;
                else
                    expanded = [];
                foreach (var scoredPosition in expanded)
                {
                    if (seenPositions.Add(scoredPosition))
                        scoredPositions.Add(scoredPosition);
                }
            }
            foreach (var scoredPosition in scoredPositions)
            {
                if (scoredByBasis.TryGetValue((basisKey, scoredPosition), out var firstGroup))
                {
                    if (firstGroup != groupKey)
                        hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.DuplicateGroup, pointer, Details: Details(("position", scoredPosition), ("basis", basisKey), ("firstGroup", firstGroup), ("groupId", group.LocalId))));
                }
                else
                {
                    scoredByBasis[(basisKey, scoredPosition)] = groupKey;
                }
            }
        }
    }

    private static void ValidateAlignment(
        Container container,
        IReadOnlySet<string> candidateRefs,
        IReadOnlySet<string> evidenceIds,
        bool emitPending,
        List<ExamRecordRuleHit> hits)
    {
        var alignment = ExamRecordJson.Obj(container.Node["unresolvedAlignment"]);
        if (alignment is null)
            return;
        var pointer = container.Pointer + "/unresolvedAlignment";
        if (emitPending)
            hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.PendingReview, pointer, Details: Details(("reason", "unresolved_alignment"), ("container", container.ScopeRef))));
        var reason = ExamRecordJson.Str(alignment["reason"]);
        if (reason is not ("repeated_number" or "continuation" or "distant_answer_card" or "competing_boundaries" or "missing_source" or "other"))
            hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.InvalidAlignment, pointer + "/reason", Details: Details(("reason", "missing_or_invalid_reason"))));
        var sources = StringArray(alignment["sources"]);
        if (sources.Count == 0)
        {
            hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.InvalidAlignment, pointer + "/sources", Details: Details(("reason", "missing_sources"))));
        }
        else if (ExamRecordJson.Arr(alignment["sources"]) is { } sourceArray)
        {
            for (var index = 0; index < sourceArray.Count; index++)
            {
                if (ExamRecordJson.Str(sourceArray[index]) is { } sourceId && !evidenceIds.Contains(sourceId))
                    hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.DanglingEvidenceReference, pointer + "/sources/" + index, Details: Details(("evidenceId", sourceId))));
            }
        }
        if (ExamRecordJson.Arr(alignment["candidates"]) is { } candidates)
        {
            for (var index = 0; index < candidates.Count; index++)
            {
                var candidate = ExamRecordJson.Str(candidates[index]) ?? "";
                if (candidate.Length == 0 || !candidateRefs.Contains(candidate))
                    hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.InvalidAlignment, pointer + "/candidates/" + index, Details: Details(("candidate", candidate))));
            }
            if (candidates.Count == 1)
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.InvalidAlignment, pointer + "/candidates", Details: Details(("reason", "insufficient_candidates"))));
        }
    }

    private static void ValidateLineage(
        Container container,
        IReadOnlySet<string> availableEvidenceIds,
        IReadOnlySet<string> baselineEvidenceIds,
        IReadOnlyDictionary<string, EvidenceRecord> freshEvidence,
        IReadOnlySet<string> baselineStableIds,
        IReadOnlySet<string>? proposedStableIds,
        List<ExamRecordRuleHit> hits)
    {
        if (ExamRecordJson.Obj(container.Node["lineage"]) is not { } lineage)
            return;
        var lineagePointer = container.Pointer + "/lineage";
        if (container.StableId is { } existingId && baselineStableIds.Contains(existingId))
            hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.StaleLineage, lineagePointer, Details: Details(("reason", "lineage_on_existing_container"), ("stableId", existingId))));
        if (ExamRecordJson.Arr(lineage["predecessors"]) is not { } predecessors || predecessors.Count == 0)
        {
            hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.StaleLineage, lineagePointer, Details: Details(("reason", "missing_predecessors"))));
            return;
        }
        var kinds = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < predecessors.Count; index++)
        {
            if (ExamRecordJson.Obj(predecessors[index]) is not { } link)
            {
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.StaleLineage, lineagePointer + "/predecessors/" + index, Details: Details(("reason", "invalid_predecessor"))));
                continue;
            }
            var linkPointer = lineagePointer + "/predecessors/" + index;
            var kind = ExamRecordJson.Str(link["kind"]);
            if (kind is "split" or "merge")
                kinds.Add(kind);
            else
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.StaleLineage, linkPointer + "/kind", Details: Details(("reason", "invalid_predecessor_kind"), ("kind", kind))));
            var predecessorStableId = ExamRecordJson.Str(link["stableId"]);
            if (string.IsNullOrEmpty(predecessorStableId))
            {
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.StaleLineage, linkPointer + "/stableId", Details: Details(("reason", "missing_base_predecessor"))));
            }
            else if (container.StableId is { } ownId && ownId == predecessorStableId)
            {
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.StaleLineage, linkPointer + "/stableId", Details: Details(("reason", "self_predecessor"), ("stableId", predecessorStableId))));
            }
            else
            {
                if (!baselineStableIds.Contains(predecessorStableId))
                    hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.StaleLineage, linkPointer + "/stableId", Details: Details(("reason", "missing_base_predecessor"), ("stableId", predecessorStableId))));
                if (proposedStableIds is not null && proposedStableIds.Contains(predecessorStableId))
                    hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.StaleLineage, linkPointer + "/stableId", Details: Details(("reason", "predecessor_still_current"), ("stableId", predecessorStableId))));
            }
            if (ExamRecordJson.Arr(link["evidence"]) is not { } linkEvidence || linkEvidence.Count == 0)
            {
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.StaleLineage, linkPointer + "/evidence", Details: Details(("reason", "missing_evidence"))));
            }
            else
            {
                for (var evidenceIndex = 0; evidenceIndex < linkEvidence.Count; evidenceIndex++)
                {
                    var evidenceId = ExamRecordJson.Str(linkEvidence[evidenceIndex]);
                    if (evidenceId is null)
                        continue;
                    var evidencePointer = linkPointer + "/evidence/" + evidenceIndex;
                    if (!availableEvidenceIds.Contains(evidenceId))
                    {
                        hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.DanglingEvidenceReference, evidencePointer, Details: Details(("evidenceId", evidenceId))));
                        continue;
                    }
                    if (baselineEvidenceIds.Contains(evidenceId))
                    {
                        hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.StaleLineage, evidencePointer, Details: Details(("reason", "reused_evidence"), ("evidenceId", evidenceId))));
                        continue;
                    }
                    if (!freshEvidence.TryGetValue(evidenceId, out var record))
                        continue;
                    if (record.LocatorKind != "verified_crop")
                        hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.StaleLineage, evidencePointer, Details: Details(("reason", "not_verified_crop"), ("evidenceId", evidenceId), ("locatorKind", record.LocatorKind))));
                }
            }
        }
        if (kinds.Count > 1)
        {
            hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.StaleLineage, lineagePointer, Details: Details(("reason", "mixed_lineage_kinds"))));
        }
        else if (kinds.Count == 1)
        {
            var lineageKind = kinds.First();
            if (lineageKind == "split" && predecessors.Count != 1)
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.StaleLineage, lineagePointer, Details: Details(("reason", "invalid_split_predecessor_count"), ("count", predecessors.Count))));
            if (lineageKind == "merge" && predecessors.Count < 2)
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.StaleLineage, lineagePointer, Details: Details(("reason", "invalid_merge_predecessor_count"), ("count", predecessors.Count))));
        }

        foreach (var (mark, markPointer) in Marks(container.Node, container.Pointer))
        {
            if (ExamRecordJson.Obj(mark["value"]) is not { } markValue)
                continue;
            var markEvidence = StringArray(markValue["evidence"]);
            if (markEvidence.Count > 0 && markEvidence.All(baselineEvidenceIds.Contains))
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.StaleLineage, markPointer, Details: Details(("reason", "inherited_mark_without_fresh_evidence"))));
        }
        foreach (var (factPointer, fact) in AllFacts(container.Node, container.Pointer))
        {
            if (ExamRecordJson.FactStatus(fact) != "verified")
                continue;
            if (factPointer.Contains("/originalMarking/", StringComparison.Ordinal) || factPointer.Contains("/reviewMarking/", StringComparison.Ordinal))
                continue;
            var factEvidence = StringArray(fact["evidence"]);
            if (factEvidence.Count > 0 && factEvidence.All(baselineEvidenceIds.Contains))
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.StaleLineage, factPointer, Details: Details(("reason", "inherited_judgment_without_fresh_evidence"))));
        }
    }

    private static Container? FindBaselineContainer(BaselineInfo baseline, Container proposedContainer, Container? baselineQuestion)
    {
        if (proposedContainer.StableId is { } stableId && baseline.ByStableId.TryGetValue(stableId, out var byStable))
            return byStable;
        if (proposedContainer.Kind == "question")
            return baseline.Scopes.Select(scope => scope.Question).FirstOrDefault(question => question.LocalId is not null && question.LocalId == proposedContainer.LocalId);
        if (baselineQuestion is null)
            return null;
        IEnumerable<Container> candidates = proposedContainer.Kind switch
        {
            "subpart" => baselineQuestion.Children.Where(child => child.Kind == "subpart"),
            "responsePosition" => baselineQuestion.Children.Where(child => child.Kind == "responsePosition")
                .Concat(baselineQuestion.Children.Where(child => child.Kind == "subpart").SelectMany(child => child.Children).Where(child => child.Kind == "responsePosition")),
            "sharedMark" => baselineQuestion.Children.Where(child => child.Kind == "sharedMark"),
            "scoreGroup" => baselineQuestion.Children.Where(child => child.Kind == "scoreGroup"),
            _ => [],
        };
        return candidates.FirstOrDefault(candidate => candidate.LocalId is not null && candidate.LocalId == proposedContainer.LocalId);
    }

    private static Container? MatchBaselineQuestion(BaselineInfo baseline, Container question)
    {
        if (question.StableId is { } stableId && baseline.ByStableId.TryGetValue(stableId, out var byStable) && byStable.Kind == "question")
            return byStable;
        return baseline.Scopes.Select(scope => scope.Question).FirstOrDefault(candidate => candidate.LocalId is not null && candidate.LocalId == question.LocalId);
    }

    private static bool HasUnresolvedAlignmentScope(Container container)
    {
        for (var current = container; current is not null; current = current.Parent)
        {
            if (ExamRecordJson.Obj(current.Node["unresolvedAlignment"]) is not null)
                return true;
        }
        return false;
    }

    private static void ValidateSnapshotAlignmentChanges(
        BaselineInfo baseline,
        JsonObject proposed,
        List<QuestionScope> scopes,
        EvidenceInfo evidence,
        List<ExamRecordRuleHit> hits)
    {
        if (baseline.Document is null)
            return;
        var freshCropAvailable = evidence.ById.Values.Any(record =>
            !baseline.EvidenceIds.Contains(record.Id) && record.LocatorKind == "verified_crop");
        var authorizedCorrections = new List<string>();
        foreach (var (_, fact) in AllFacts(proposed, ""))
        {
            if (ExamRecordJson.FactOrigin(fact) != "correction")
                continue;
            if (ExamRecordJson.Obj(fact["supersedes"]) is not { } supersedes)
                continue;
            var path = ExamRecordJson.Str(supersedes["path"]);
            var role = ExamRecordJson.FactRole(fact);
            if (path is null || role is not ("teacher" or "service") || StringArray(supersedes["evidence"]).Count == 0)
                continue;
            authorizedCorrections.Add(path);
        }

        foreach (var scope in scopes)
        {
            var baselineQuestion = MatchBaselineQuestion(baseline, scope.Question);
            foreach (var container in scope.AllContainers())
            {
                var matched = FindBaselineContainer(baseline, container, baselineQuestion);
                if (matched is null || !HasUnresolvedAlignmentScope(matched))
                    continue;
                var location = new ExamRecordFindingLocation(Container: matched.StableId ?? container.StableId ?? container.LocalId);
                var directAlignment = ExamRecordJson.Obj(matched.Node["unresolvedAlignment"]) is not null;
                var proposedAlignment = ExamRecordJson.Obj(container.Node["unresolvedAlignment"]) is not null;
                if (directAlignment && !proposedAlignment)
                {
                    var resolvedByCorrection = authorizedCorrections.Any(path =>
                        path == matched.Pointer || path.StartsWith(matched.Pointer + "/", StringComparison.Ordinal));
                    if (!freshCropAvailable && !resolvedByCorrection)
                    {
                        hits.Add(new ExamRecordRuleHit(
                            ExamRecordRuleCodes.UnresolvedAlignmentBlocksScope,
                            container.Pointer + "/unresolvedAlignment",
                            location,
                            Details: Details(("reason", "resolution_without_new_evidence"), ("container", container.ScopeRef))));
                    }
                }
                var fieldBlocked = false;
                foreach (var field in TrackedAlignmentFields)
                {
                    var inProposed = container.Node.ContainsKey(field);
                    var inBaseline = matched.Node.ContainsKey(field);
                    if (!inProposed && !inBaseline)
                        continue;
                    var proposedValue = container.Node[field];
                    var baselineValue = matched.Node[field];
                    if (JsonNode.DeepEquals(proposedValue, baselineValue))
                        continue;
                    fieldBlocked = true;
                    hits.Add(new ExamRecordRuleHit(
                        ExamRecordRuleCodes.UnresolvedAlignmentBlocksScope,
                        container.Pointer + "/" + field,
                        location,
                        Details: Details(("reason", "unresolved_alignment_scope"), ("container", container.ScopeRef))));
                }
                if (!fieldBlocked)
                {
                    foreach (var (factPointer, fact) in AllFacts(container.Node, container.Pointer))
                    {
                        if (ExamRecordJson.FactStatus(fact) != "verified")
                            continue;
                        var relative = factPointer[container.Pointer.Length..];
                        var baselineNode = relative.Length == 0
                            ? (matched.Node.ContainsKey("origin") ? matched.Node : null)
                            : ExamRecordJson.ResolvePointer(matched.Node, relative);
                        var baseStatus = baselineNode is JsonObject baseFact ? ExamRecordJson.FactStatus(baseFact) : null;
                        if (baseStatus != "verified")
                        {
                            hits.Add(new ExamRecordRuleHit(
                                ExamRecordRuleCodes.UnresolvedAlignmentBlocksScope,
                                factPointer,
                                location,
                                Details: Details(("reason", "verified_promotion_on_unresolved_scope"), ("container", container.ScopeRef))));
                        }
                    }
                }
            }
        }
    }

    private static void ValidateDeltaAlignmentBlocking(List<QuestionScope> scopes, BaselineInfo baseline, List<ExamRecordRuleHit> hits)
    {
        if (baseline.Document is null)
            return;
        foreach (var scope in scopes)
        {
            var baselineQuestion = MatchBaselineQuestion(baseline, scope.Question);
            foreach (var container in scope.AllContainers())
            {
                var matched = FindBaselineContainer(baseline, container, baselineQuestion);
                if (matched is null || !HasUnresolvedAlignmentScope(matched))
                    continue;
                var location = new ExamRecordFindingLocation(Container: matched.StableId ?? container.StableId ?? container.LocalId);
                var blockedFields = new List<string>();
                void CheckArray(string field)
                {
                    if (ExamRecordJson.Arr(container.Node[field]) is { Count: > 0 })
                        blockedFields.Add(field);
                }
                void CheckMember(string field)
                {
                    if (container.Node.ContainsKey(field) && container.Node[field] is not null)
                        blockedFields.Add(field);
                }
                if (container.Kind is "question" or "subpart" or "responsePosition")
                {
                    CheckArray("originalMarking");
                    CheckArray("reviewMarking");
                }
                if (container.Kind is "question" or "subpart")
                    CheckMember("maximumScore");
                if (container.Kind == "question")
                {
                    CheckArray("sharedMarks");
                    CheckArray("scoreGroups");
                }
                if (container.Kind == "sharedMark")
                {
                    CheckMember("value");
                    CheckMember("maximum");
                    CheckMember("basis");
                    CheckArray("appliesTo");
                }
                if (container.Kind == "scoreGroup")
                {
                    CheckMember("earned");
                    CheckMember("maximum");
                    CheckMember("basis");
                    CheckArray("members");
                }
                if (container.Node.ContainsKey("lineage") && container.Node["lineage"] is not null)
                    blockedFields.Add("lineage");
                foreach (var field in blockedFields)
                {
                    hits.Add(new ExamRecordRuleHit(
                        ExamRecordRuleCodes.UnresolvedAlignmentBlocksScope,
                        container.Pointer + "/" + field,
                        location,
                        Details: Details(("reason", "unresolved_alignment_scope"), ("container", container.ScopeRef))));
                }
                if (blockedFields.Count > 0)
                    continue;
                foreach (var (factPointer, fact) in AllFacts(container.Node, container.Pointer))
                {
                    if (fact.ContainsKey("status") && ExamRecordJson.FactStatus(fact) == "verified")
                    {
                        hits.Add(new ExamRecordRuleHit(
                            ExamRecordRuleCodes.UnresolvedAlignmentBlocksScope,
                            factPointer,
                            location,
                            Details: Details(("reason", "verified_promotion_on_unresolved_scope"), ("container", container.ScopeRef))));
                    }
                }
            }
        }
    }

    private static void ValidateQuestionDelta(
        QuestionScope scope,
        BaselineInfo baseline,
        IReadOnlySet<string> availableEvidenceIds,
        List<ExamRecordRuleHit> hits)
    {
        var baselineQuestion = MatchBaselineQuestion(baseline, scope.Question);
        var baselineScope = baselineQuestion is null
            ? null
            : baseline.Scopes.FirstOrDefault(candidate => ReferenceEquals(candidate.Question, baselineQuestion));

        var localSeen = new Dictionary<string, string>(StringComparer.Ordinal);
        void RegisterLocal(string? id, string pointer)
        {
            if (string.IsNullOrEmpty(id))
                return;
            if (!localSeen.TryAdd(id, pointer))
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.DuplicateLocalId, pointer, Details: Details(("id", id), ("firstPointer", localSeen[id]))));
        }

        var deltaContainers = scope.AllContainers().ToList();
        foreach (var container in deltaContainers)
        {
            if (container.LocalId is { } localId && container.LocalIdMember is { } member)
                RegisterLocal(localId, container.Pointer + "/" + member);
        }

        var knownPositions = new HashSet<string>(StringComparer.Ordinal);
        var combinedApplies = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var baselineGroups = new List<(string GroupKey, string? Basis, List<string> Members)>();
        if (baselineScope is not null)
        {
            foreach (var position in baselineScope.Positions)
            {
                if (position.LocalId is { } positionId)
                    knownPositions.Add(positionId);
            }
            foreach (var shared in baselineScope.SharedMarks)
            {
                if (shared.LocalId is not { } sharedId)
                    continue;
                var applies = StringArray(shared.Node["appliesTo"]);
                combinedApplies[sharedId] = applies;
            }
            foreach (var group in baselineScope.ScoreGroups)
            {
                baselineGroups.Add((
                    group.ScopeRef ?? group.Pointer,
                    ExamRecordJson.FactString(group.Node["basis"]),
                    StringArray(group.Node["members"])));
            }
        }
        foreach (var position in scope.Positions)
        {
            if (position.LocalId is { } positionId)
                knownPositions.Add(positionId);
        }
        var sharedIds = new HashSet<string>(combinedApplies.Keys, StringComparer.Ordinal);
        foreach (var shared in scope.SharedMarks)
        {
            if (shared.LocalId is { } sharedId)
                sharedIds.Add(sharedId);
        }

        var owners = new List<Container> { scope.Question };
        owners.AddRange(scope.Subparts);
        owners.AddRange(scope.Positions);
        foreach (var owner in owners)
        {
            foreach (var (mark, markPointer) in Marks(owner.Node, owner.Pointer))
                ValidateMarkDelta(mark, markPointer, hits);
            foreach (var (observation, observationPointer) in Observations(owner.Node, owner.Pointer))
                RegisterLocal(ExamRecordJson.Str(observation["id"]), observationPointer + "/id");
        }

        foreach (var shared in scope.SharedMarks)
        {
            var node = shared.Node;
            var pointer = shared.Pointer;
            ValidateMarkDelta(node, pointer, hits);
            var distinct = new HashSet<string>(StringComparer.Ordinal);
            var applies = new List<string>();
            if (ExamRecordJson.Arr(node["appliesTo"]) is { } appliesTo)
            {
                for (var index = 0; index < appliesTo.Count; index++)
                {
                    var memberPointer = pointer + "/appliesTo/" + index;
                    var member = ExamRecordJson.Str(appliesTo[index]) ?? "";
                    if (member.Length == 0 || !knownPositions.Contains(member))
                    {
                        hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.DanglingGroupMember, memberPointer, Details: Details(("member", member), ("owner", "sharedMark"), ("container", shared.ScopeRef))));
                        continue;
                    }
                    if (!distinct.Add(member))
                    {
                        hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.DuplicateMember, memberPointer, Details: Details(("member", member), ("owner", "sharedMark"))));
                        continue;
                    }
                    applies.Add(member);
                }
            }
            if (shared.LocalId is { } sharedId)
                combinedApplies[sharedId] = applies;
            if (distinct.Count == 1)
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.SharedMarkCardinality, pointer, Details: Details(("member", distinct.First()), ("container", shared.ScopeRef))));
        }

        var scoredByBasis = new Dictionary<(string Basis, string Position), string>();
        foreach (var (groupKey, basis, members) in baselineGroups)
        {
            var baselineBasisKey = string.IsNullOrEmpty(basis) ? "unknown" : basis;
            foreach (var member in members)
            {
                IEnumerable<string> expanded;
                if (combinedApplies.TryGetValue(member, out var applied) && !knownPositions.Contains(member))
                    expanded = applied;
                else if (knownPositions.Contains(member))
                    expanded = [member];
                else
                    expanded = [];
                foreach (var position in expanded)
                    scoredByBasis.TryAdd((baselineBasisKey, position), groupKey);
            }
        }
        foreach (var group in scope.ScoreGroups)
        {
            var node = group.Node;
            var pointer = group.Pointer;
            // Replays may use the read-base local ID without spelling out its stable ID.
            var priorId = group.LocalId is null ? null :
                baselineScope?.ScoreGroups.FirstOrDefault(g => g.LocalId == group.LocalId)?.StableId;
            var groupKey = group.StableId ?? priorId ?? group.LocalId ?? pointer;
            var memberRefs = new List<string>();
            var distinct = new HashSet<string>(StringComparer.Ordinal);
            if (ExamRecordJson.Arr(node["members"]) is { } members)
            {
                for (var index = 0; index < members.Count; index++)
                {
                    var memberPointer = pointer + "/members/" + index;
                    var member = ExamRecordJson.Str(members[index]) ?? "";
                    if (member.Length == 0 || (!knownPositions.Contains(member) && !sharedIds.Contains(member)))
                    {
                        hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.DanglingGroupMember, memberPointer, Details: Details(("member", member), ("owner", "scoreGroup"), ("container", group.ScopeRef))));
                        continue;
                    }
                    if (!distinct.Add(member))
                    {
                        hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.DuplicateMember, memberPointer, Details: Details(("member", member), ("owner", "scoreGroup"))));
                        continue;
                    }
                    memberRefs.Add(member);
                }
            }
            var basisFact = ExamRecordJson.Obj(node["basis"]);
            var basisValue = ExamRecordJson.FactString(basisFact);
            var earnedFact = ExamRecordJson.Obj(node["earned"]);
            var maximumFact = ExamRecordJson.Obj(node["maximum"]);
            var hasBasis = basisValue is "recorded" or "direct" or "reconstructed" or "estimated";
            if ((earnedFact is not null || maximumFact is not null) && !hasBasis)
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.ScoreBasisMissing, pointer + "/basis", Details: Details(("groupId", group.LocalId))));
            if (earnedFact is null || maximumFact is null)
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.ScoreIncomplete, pointer + (earnedFact is null ? "/earned" : "/maximum"), Details: Details(("groupId", group.LocalId))));
            CheckScoreRange(earnedFact, maximumFact, pointer, "earned", hits);
            if (earnedFact is not null && earnedFact.ContainsKey("status") && ExamRecordJson.FactStatus(earnedFact) != "verified")
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.UncertainMark, pointer + "/earned", Details: Details(("reason", "unverified_score_fact"))));
            if (maximumFact is not null && maximumFact.ContainsKey("status") && ExamRecordJson.FactStatus(maximumFact) != "verified")
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.UncertainMark, pointer + "/maximum", Details: Details(("reason", "unverified_score_fact"))));
            if (basisValue == "estimated")
                hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.EstimatedScore, pointer + "/basis", Details: Details(("reason", "estimated_basis"), ("groupId", group.LocalId))));

            var basisKey = string.IsNullOrEmpty(basisValue) ? "unknown" : basisValue;
            var scoredPositions = new List<string>();
            var seenPositions = new HashSet<string>(StringComparer.Ordinal);
            foreach (var member in memberRefs)
            {
                IEnumerable<string> expanded;
                if (knownPositions.Contains(member))
                    expanded = [member];
                else if (combinedApplies.TryGetValue(member, out var applied))
                    expanded = applied;
                else
                    expanded = [];
                foreach (var scoredPosition in expanded)
                {
                    if (seenPositions.Add(scoredPosition))
                        scoredPositions.Add(scoredPosition);
                }
            }
            foreach (var scoredPosition in scoredPositions)
            {
                if (scoredByBasis.TryGetValue((basisKey, scoredPosition), out var firstGroup))
                {
                    if (firstGroup != groupKey)
                        hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.DuplicateGroup, pointer, Details: Details(("position", scoredPosition), ("basis", basisKey), ("firstGroup", firstGroup), ("groupId", group.LocalId))));
                }
                else
                {
                    scoredByBasis[(basisKey, scoredPosition)] = groupKey;
                }
            }
        }

        var candidateRefs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var container in baseline.Containers)
        {
            if (container.LocalId is { } localId)
                candidateRefs.Add(localId);
            if (container.StableId is { } stableId)
                candidateRefs.Add(stableId);
        }
        foreach (var container in deltaContainers)
        {
            if (container.LocalId is { } localId)
                candidateRefs.Add(localId);
            if (container.StableId is { } stableId)
                candidateRefs.Add(stableId);
        }
        foreach (var container in deltaContainers)
        {
            if (ExamRecordJson.Obj(container.Node["unresolvedAlignment"]) is not { } alignment)
                continue;
            var pointer = container.Pointer + "/unresolvedAlignment";
            if (ExamRecordJson.Arr(alignment["sources"]) is { } sources)
            {
                for (var index = 0; index < sources.Count; index++)
                {
                    if (ExamRecordJson.Str(sources[index]) is { } sourceId && !availableEvidenceIds.Contains(sourceId))
                        hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.DanglingEvidenceReference, pointer + "/sources/" + index, Details: Details(("evidenceId", sourceId))));
                }
            }
            if (ExamRecordJson.Arr(alignment["candidates"]) is { } candidates)
            {
                for (var index = 0; index < candidates.Count; index++)
                {
                    var candidate = ExamRecordJson.Str(candidates[index]) ?? "";
                    if (candidate.Length == 0 || !candidateRefs.Contains(candidate))
                        hits.Add(new ExamRecordRuleHit(ExamRecordRuleCodes.InvalidAlignment, pointer + "/candidates/" + index, Details: Details(("candidate", candidate))));
                }
            }
        }
    }
}
