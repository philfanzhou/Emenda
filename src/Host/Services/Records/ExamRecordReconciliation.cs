using System.Text.Json.Nodes;

namespace Emenda.Host.Services.Records;

/// <summary>Separate aggregate for one score basis; recorded, direct, reconstructed and estimated values are never merged.</summary>
public sealed record ExamRecordBasisTotal(
    string Basis,
    decimal Earned,
    decimal? Maximum,
    bool Complete,
    int Groups,
    bool IncludesDerivedResidual);

/// <summary>
/// Reconciliation of one score group. A shared mark is counted once; a derived residual reconciles a recorded
/// control total without corroborating it independently and never adds the control total a second time.
/// </summary>
public sealed record ExamRecordGroupReconciliation(
    string Id,
    string? StableId,
    string Basis,
    decimal? DeclaredEarned,
    decimal? DeclaredMaximum,
    decimal? ComputedEarned,
    decimal? ComputedMaximum,
    bool CountsTowardQuestionTotal,
    bool DerivedFromControlTotal,
    bool IndependentCorroboration,
    bool Complete,
    IReadOnlyList<string> Members,
    IReadOnlyList<string> ScoredPositions,
    string Pointer);

/// <summary>Question reconciliation with its separate score bases and official score.</summary>
public sealed record ExamRecordQuestionReconciliation(
    string Ref,
    string? StableId,
    string? Section,
    decimal? Earned,
    decimal? Maximum,
    string OfficialBasis,
    bool Complete,
    bool Unscored,
    bool HasScore,
    IReadOnlyList<ExamRecordGroupReconciliation> Groups,
    IReadOnlyList<ExamRecordBasisTotal> ByBasis);

/// <summary>Section subtotal computed separately from all other sections and from the overall total.</summary>
public sealed record ExamRecordSectionReconciliation(
    string? Section,
    decimal? Earned,
    decimal? Maximum,
    bool Complete,
    bool Unscored,
    int QuestionCount,
    int EvaluatedQuestionCount);

/// <summary>Overall total or section subtotal; Unscored is not zero and Complete is false for partial papers.</summary>
public sealed record ExamRecordScoreSummary(
    decimal? Earned,
    decimal? Maximum,
    bool Complete,
    bool Unscored,
    int QuestionCount,
    int EvaluatedQuestionCount);

/// <summary>Deterministic score reconciliation for a proposed snapshot.</summary>
public sealed record ExamRecordReconciliation(
    string ScoreStatus,
    IReadOnlyList<ExamRecordQuestionReconciliation> Questions,
    IReadOnlyList<ExamRecordSectionReconciliation> Sections,
    ExamRecordScoreSummary Overall);

internal static class ExamRecordScoreAnalyzer
{
    private const string BasisRecorded = "recorded";
    private const string BasisDirect = "direct";
    private const string BasisReconstructed = "reconstructed";
    private const string BasisEstimated = "estimated";
    private const string BasisUnknown = "unknown";

    private static readonly string[] BasisOrder = [BasisRecorded, BasisDirect, BasisReconstructed];

    internal static ExamRecordReconciliation Analyze(JsonObject document, List<ExamRecordRuleHit> hits, string prefix = "")
    {
        var scoreStatus = ExamRecordJson.FactString(document["source"]?["recordContext"]?["scoreStatus"]) ?? "unknown";
        var questions = new List<ExamRecordQuestionReconciliation>();
        if (ExamRecordJson.Arr(document["questions"]) is { } array)
        {
            for (var index = 0; index < array.Count; index++)
            {
                if (ExamRecordJson.Obj(array[index]) is not { } question)
                    continue;
                questions.Add(AnalyzeQuestion(
                    question,
                    ExamRecordJson.Pointer(prefix, "questions", index),
                    scoreStatus,
                    hits));
            }
        }

        var sections = new List<ExamRecordSectionReconciliation>();
        foreach (var group in questions.GroupBy(question => question.Section, StringComparer.Ordinal))
        {
            var summary = Summarize(group.ToList(), scoreStatus);
            sections.Add(new ExamRecordSectionReconciliation(
                group.Key,
                summary.Earned,
                summary.Maximum,
                summary.Complete,
                summary.Unscored,
                summary.QuestionCount,
                summary.EvaluatedQuestionCount));
        }
        sections.Sort((left, right) => string.CompareOrdinal(left.Section ?? "\uFFFF", right.Section ?? "\uFFFF"));
        var overall = Summarize(questions, scoreStatus);
        return new ExamRecordReconciliation(scoreStatus, questions, sections, overall);
    }

    private static ExamRecordScoreSummary Summarize(IReadOnlyList<ExamRecordQuestionReconciliation> questions, string scoreStatus)
    {
        var unscoredPaper = scoreStatus == "unscored";
        var evaluated = questions.Where(question => question.Earned.HasValue && question.Maximum.HasValue && !question.Unscored).ToList();
        if (unscoredPaper || evaluated.Count == 0)
            return new ExamRecordScoreSummary(null, null, false, unscoredPaper && evaluated.Count == 0, questions.Count, evaluated.Count);
        var earned = evaluated.Sum(question => question.Earned!.Value);
        var maximum = evaluated.Sum(question => question.Maximum!.Value);
        var complete = questions.Count > 0 && questions.All(question => !question.Unscored && question.Complete && question.Earned.HasValue && question.Maximum.HasValue);
        return new ExamRecordScoreSummary(earned, maximum, complete, false, questions.Count, evaluated.Count);
    }

    private sealed class Position
    {
        internal required string Ref { get; init; }
        internal string? StableId { get; init; }
        internal required JsonObject Node { get; init; }
        internal required string Pointer { get; init; }
        internal required IReadOnlyList<MarkValue> Marks { get; init; }
    }

    private sealed record MarkValue(
        decimal? Value,
        decimal? Maximum,
        string? Basis,
        string Status,
        string Pointer);

    private sealed class SharedMark
    {
        internal required string Id { get; init; }
        internal string? StableId { get; init; }
        internal required JsonObject Node { get; init; }
        internal required string Pointer { get; init; }
        internal decimal? Value { get; init; }
        internal decimal? Maximum { get; init; }
        internal string? Basis { get; init; }
        internal string Status { get; init; } = "unverified";
        internal required IReadOnlyList<string> AppliesTo { get; init; }
    }

    private sealed class GroupState
    {
        internal required string Id { get; init; }
        internal string? StableId { get; init; }
        internal required JsonObject Node { get; init; }
        internal required string Pointer { get; init; }
        internal required IReadOnlyList<string> Members { get; init; }
        internal string? Basis { get; init; }
        internal decimal? DeclaredEarned { get; init; }
        internal decimal? DeclaredMaximum { get; init; }
        internal decimal? ComputedEarned { get; init; }
        internal decimal? ComputedMaximum { get; init; }
        internal required IReadOnlyList<string> MemberPositions { get; init; }
        internal IReadOnlyList<string>? BasisPositions { get; init; }
        internal bool UnresolvedMixedDeclaration { get; init; }
        internal bool CountsTowardQuestionTotal { get; set; } = true;
        internal bool DerivedFromControlTotal { get; init; }
        internal bool IndependentCorroboration { get; init; } = true;
        internal bool IsSynthetic { get; init; }

        internal decimal? ChosenEarned => DeclaredEarned ?? ComputedEarned;
        internal decimal? ChosenMaximum => DeclaredMaximum ?? ComputedMaximum;
        internal bool Complete => !UnresolvedMixedDeclaration && (IsSynthetic
            ? ChosenEarned.HasValue && ChosenMaximum.HasValue
            : DeclaredEarned.HasValue && DeclaredMaximum.HasValue && ChosenEarned.HasValue && ChosenMaximum.HasValue);
        internal string EffectiveBasis => NormalizeBasis(Basis);
    }

    private static string NormalizeBasis(string? basis) =>
        basis is BasisRecorded or BasisDirect or BasisReconstructed or BasisEstimated ? basis : BasisUnknown;

    private sealed class ImplicitBasisGroup
    {
        internal string Basis { get; init; } = BasisUnknown;
        internal List<string> Members { get; } = new();
        internal List<string> MemberPositions { get; } = new();
        internal decimal Earned { get; set; }
        internal decimal Maximum { get; set; }
        internal bool AnyValue { get; set; }
        internal bool MaxComplete { get; set; } = true;
        internal bool UnresolvedMixedDeclaration { get; set; }
    }

    private static ExamRecordQuestionReconciliation AnalyzeQuestion(
        JsonObject question,
        string questionPointer,
        string scoreStatus,
        List<ExamRecordRuleHit> hits)
    {
        var unscored = scoreStatus == "unscored";
        var positions = ReadPositions(question, questionPointer);
        var positionByRef = new Dictionary<string, Position>(StringComparer.Ordinal);
        foreach (var position in positions)
            positionByRef.TryAdd(position.Ref, position);
        var sharedMarks = ReadSharedMarks(question, questionPointer);
        var sharedById = new Dictionary<string, SharedMark>(StringComparer.Ordinal);
        foreach (var mark in sharedMarks)
            sharedById.TryAdd(mark.Id, mark);

        var explicitGroups = ReadGroups(question, questionPointer, positionByRef, sharedById);
        var groupStates = new List<GroupState>(explicitGroups);
        var byBasisEntries = new List<(string Basis, decimal Earned, decimal? Maximum, bool Complete)>();

        // Control totals reconcile their directly scored members and derive one residual group.
        var controlGroups = explicitGroups.Where(group => group.Basis == BasisRecorded).ToList();
        foreach (var group in controlGroups)
        {
            var controlPositions = new HashSet<string>(group.MemberPositions, StringComparer.Ordinal);
            if (group.DeclaredEarned is null || group.DeclaredMaximum is null)
                continue; // score_incomplete already reported
            if (controlPositions.Count == 0)
            {
                if (!SameValue(group.DeclaredEarned, group.ComputedEarned) || !SameValue(group.DeclaredMaximum, group.ComputedMaximum))
                    hits.Add(MismatchHit(group, "recorded_control_member_sum"));
                continue;
            }

            var directEarned = 0m;
            var directMaximum = 0m;
            var directKnown = false;
            var directMaxComplete = true;
            var directlyScored = new HashSet<string>(StringComparer.Ordinal);
            foreach (var positionRef in controlPositions)
            {
                if (!positionByRef.TryGetValue(positionRef, out var position))
                    continue;
                var directMarks = position.Marks.Where(mark => mark.Basis == BasisDirect).ToList();
                if (directMarks.Count == 0)
                    continue;
                directKnown = true;
                directlyScored.Add(positionRef);
                foreach (var mark in directMarks)
                {
                    if (mark.Value is { } value)
                        directEarned += value;
                    if (mark.Maximum is { } maximum)
                        directMaximum += maximum;
                    else if (mark.Value.HasValue)
                        directMaxComplete = false;
                }
            }
            foreach (var shared in sharedMarks.Where(mark => mark.Basis == BasisDirect && mark.AppliesTo.Count > 0
                         && mark.AppliesTo.All(controlPositions.Contains)))
            {
                directKnown = true;
                foreach (var positionRef in shared.AppliesTo)
                    directlyScored.Add(positionRef);
                if (shared.Value is { } value)
                    directEarned += value;
                if (shared.Maximum is { } maximum)
                    directMaximum += maximum;
                else if (shared.Value.HasValue)
                    directMaxComplete = false;
            }

            if (directKnown)
            {
                var residualPositions = controlPositions.Where(positionRef => !directlyScored.Contains(positionRef))
                    .OrderBy(positionRef => positionRef, StringComparer.Ordinal).ToList();
                if (residualPositions.Count > 0 && directMaxComplete)
                {
                    var residualEarned = group.DeclaredEarned.Value - directEarned;
                    var residualMaximum = group.DeclaredMaximum.Value - directMaximum;
                    if (residualEarned >= 0 && residualMaximum >= 0)
                    {
                        byBasisEntries.Add((BasisDirect, directEarned, directMaximum, true));
                        var residualMembers = residualPositions.Select(positionRef => positionByRef[positionRef]).ToList();
                        groupStates.Add(new GroupState
                        {
                            Id = group.Id + ".residual",
                            StableId = null,
                            Node = group.Node,
                            Pointer = group.Pointer + "/residual",
                            Members = residualPositions,
                            Basis = BasisReconstructed,
                            DeclaredEarned = residualEarned,
                            DeclaredMaximum = residualMaximum,
                            ComputedEarned = residualEarned,
                            ComputedMaximum = residualMaximum,
                            MemberPositions = residualPositions,
                            CountsTowardQuestionTotal = false,
                            DerivedFromControlTotal = true,
                            IndependentCorroboration = false,
                            IsSynthetic = true,
                        });
                        byBasisEntries.Add((BasisReconstructed, residualEarned, residualMaximum, true));
                        continue;
                    }
                }
                var directMatches = directMaxComplete && directEarned == group.DeclaredEarned.Value && directMaximum == group.DeclaredMaximum.Value;
                if (!directMatches)
                    hits.Add(MismatchHit(group, residualPositions.Count == 0 ? "recorded_control_direct_sum" : "recorded_control_residual_negative"));
                else if (residualPositions.Count > 0)
                    byBasisEntries.Add((BasisDirect, directEarned, directMaximum, true));
                else
                {
                    var directMembers = directlyScored.OrderBy(positionRef => positionRef, StringComparer.Ordinal).ToList();
                    groupStates.Add(new GroupState
                    {
                        Id = group.Id + ".direct",
                        StableId = null,
                        Node = group.Node,
                        Pointer = group.Pointer + "/direct",
                        Members = directMembers,
                        Basis = BasisDirect,
                        ComputedEarned = directEarned,
                        ComputedMaximum = directMaximum,
                        MemberPositions = directMembers,
                        CountsTowardQuestionTotal = false,
                        IsSynthetic = true,
                    });
                }
                continue;
            }

            if (!SameValue(group.DeclaredEarned, group.ComputedEarned) || !SameValue(group.DeclaredMaximum, group.ComputedMaximum))
                hits.Add(MismatchHit(group, "recorded_control_member_sum"));
        }

        // A recorded control total must not be reused as the value and membership of another group.
        foreach (var candidate in explicitGroups.Where(group => group.Basis != BasisRecorded))
        {
            if (candidate.DeclaredEarned is null || candidate.DeclaredMaximum is null)
                continue;
            foreach (var control in controlGroups)
            {
                if (control.DeclaredEarned is null || control.DeclaredMaximum is null)
                    continue;
                if (candidate.DeclaredEarned == control.DeclaredEarned && candidate.DeclaredMaximum == control.DeclaredMaximum
                    && candidate.MemberPositions.Count > 0
                    && candidate.MemberPositions.ToHashSet(StringComparer.Ordinal).SetEquals(control.MemberPositions))
                {
                    hits.Add(new ExamRecordRuleHit(
                        ExamRecordRuleCodes.ControlScoreReuse,
                        candidate.Pointer,
                        Location(candidate.StableId ?? candidate.Id, "basis"),
                        new Dictionary<string, object?>
                        {
                            ["groupId"] = candidate.Id,
                            ["controlGroupId"] = control.Id,
                            ["earned"] = control.DeclaredEarned,
                            ["maximum"] = control.DeclaredMaximum,
                        }));
                }
            }
        }

        // An explicit score group that omits a declared value falls back only to member marks of its own
        // basis. Marks of another basis inside such a group stay in their own basis bucket and are never
        // absorbed or relabelled.
        if (explicitGroups.Count > 0 && !unscored)
        {
            var consumedMarks = new HashSet<string>(StringComparer.Ordinal);
            var basisBuckets = new Dictionary<string, ImplicitBasisGroup>(StringComparer.Ordinal);
            ImplicitBasisGroup Bucket(string? declaredBasis)
            {
                var basis = NormalizeBasis(declaredBasis);
                if (!basisBuckets.TryGetValue(basis, out var bucket))
                {
                    bucket = new ImplicitBasisGroup { Basis = basis };
                    basisBuckets[basis] = bucket;
                }
                return bucket;
            }
            void AddBucketValue(ImplicitBasisGroup bucket, string member, IEnumerable<string> memberPositions, decimal? value, decimal? maximum, bool unresolvedMixedDeclaration)
            {
                if (unresolvedMixedDeclaration)
                    bucket.UnresolvedMixedDeclaration = true;
                if (!bucket.Members.Contains(member))
                    bucket.Members.Add(member);
                foreach (var positionRef in memberPositions)
                {
                    if (!bucket.MemberPositions.Contains(positionRef))
                        bucket.MemberPositions.Add(positionRef);
                }
                if (value is { } earned)
                {
                    bucket.Earned += earned;
                    bucket.AnyValue = true;
                }
                if (maximum is { } top)
                    bucket.Maximum += top;
                else if (value.HasValue)
                    bucket.MaxComplete = false;
            }
            static bool FullyDeclared(GroupState group) =>
                group.DeclaredEarned.HasValue && group.DeclaredMaximum.HasValue;
            foreach (var group in explicitGroups.Where(FullyDeclared))
            {
                foreach (var member in group.Members)
                {
                    if (positionByRef.TryGetValue(member, out var position))
                    {
                        foreach (var mark in position.Marks)
                            consumedMarks.Add(mark.Pointer);
                    }
                    else if (sharedById.TryGetValue(member, out var shared))
                    {
                        consumedMarks.Add(shared.Pointer);
                    }
                }
            }
            var missingDeclarationGroups = explicitGroups.Where(group => !FullyDeclared(group)).ToList();
            foreach (var group in missingDeclarationGroups)
            {
                foreach (var member in group.Members)
                {
                    if (positionByRef.TryGetValue(member, out var position))
                    {
                        foreach (var mark in position.Marks.Where(mark => NormalizeBasis(mark.Basis) == group.EffectiveBasis))
                            consumedMarks.Add(mark.Pointer);
                    }
                    else if (sharedById.TryGetValue(member, out var shared)
                             && NormalizeBasis(shared.Basis) == group.EffectiveBasis)
                    {
                        consumedMarks.Add(shared.Pointer);
                    }
                }
            }
            foreach (var group in missingDeclarationGroups)
            {
                foreach (var member in group.Members)
                {
                    if (positionByRef.TryGetValue(member, out var position))
                    {
                        foreach (var mark in position.Marks)
                        {
                            if (NormalizeBasis(mark.Basis) == group.EffectiveBasis || !consumedMarks.Add(mark.Pointer))
                                continue;
                            AddBucketValue(Bucket(mark.Basis), member, [member], mark.Value, mark.Maximum, group.UnresolvedMixedDeclaration);
                        }
                    }
                    else if (sharedById.TryGetValue(member, out var shared))
                    {
                        if (NormalizeBasis(shared.Basis) == group.EffectiveBasis || !consumedMarks.Add(shared.Pointer))
                            continue;
                        AddBucketValue(Bucket(shared.Basis), member, shared.AppliesTo, shared.Value, shared.Maximum, group.UnresolvedMixedDeclaration);
                    }
                }
            }
            var syntheticBuckets = basisBuckets.Values
                .Where(bucket => bucket.Members.Count > 0 && bucket.AnyValue)
                .OrderBy(bucket => BasisRank(bucket.Basis))
                .ThenBy(bucket => bucket.Basis, StringComparer.Ordinal)
                .ToList();
            foreach (var bucket in syntheticBuckets)
            {
                groupStates.Add(new GroupState
                {
                    Id = "(marks:" + bucket.Basis + ")",
                    Node = question,
                    Pointer = questionPointer,
                    Members = bucket.Members,
                    Basis = bucket.Basis,
                    ComputedEarned = bucket.Earned,
                    ComputedMaximum = bucket.MaxComplete ? bucket.Maximum : null,
                    MemberPositions = bucket.MemberPositions,
                    IsSynthetic = true,
                    UnresolvedMixedDeclaration = bucket.UnresolvedMixedDeclaration,
                });
            }
        }

        if (explicitGroups.Count == 0 && !unscored)
        {
            // Without explicit score groups, marks and shared marks are grouped by their declared basis so
            // recorded, direct, reconstructed, estimated and unknown values stay separate and are never relabelled.
            var implicitBuckets = new Dictionary<string, ImplicitBasisGroup>(StringComparer.Ordinal);
            ImplicitBasisGroup Bucket(string? declaredBasis)
            {
                var basis = NormalizeBasis(declaredBasis);
                if (!implicitBuckets.TryGetValue(basis, out var bucket))
                {
                    bucket = new ImplicitBasisGroup { Basis = basis };
                    implicitBuckets[basis] = bucket;
                }
                return bucket;
            }
            foreach (var position in positions)
            {
                if (position.Marks.Count == 0)
                    continue;
                foreach (var mark in position.Marks)
                {
                    var bucket = Bucket(mark.Basis);
                    if (!bucket.Members.Contains(position.Ref))
                        bucket.Members.Add(position.Ref);
                    if (!bucket.MemberPositions.Contains(position.Ref))
                        bucket.MemberPositions.Add(position.Ref);
                    if (mark.Value is { } value)
                    {
                        bucket.Earned += value;
                        bucket.AnyValue = true;
                    }
                    if (mark.Maximum is { } top)
                        bucket.Maximum += top;
                    else if (mark.Value.HasValue)
                        bucket.MaxComplete = false;
                }
            }
            foreach (var shared in sharedMarks)
            {
                var bucket = Bucket(shared.Basis);
                bucket.Members.Add(shared.Id);
                foreach (var positionRef in shared.AppliesTo)
                {
                    if (!bucket.MemberPositions.Contains(positionRef))
                        bucket.MemberPositions.Add(positionRef);
                }
                if (shared.Value is { } value)
                {
                    bucket.Earned += value;
                    bucket.AnyValue = true;
                }
                if (shared.Maximum is { } top)
                    bucket.Maximum += top;
                else if (shared.Value.HasValue)
                    bucket.MaxComplete = false;
            }
            var activeBuckets = implicitBuckets.Values
                .Where(bucket => bucket.Members.Count > 0 && bucket.AnyValue)
                .OrderBy(bucket => BasisRank(bucket.Basis))
                .ThenBy(bucket => bucket.Basis, StringComparer.Ordinal)
                .ToList();
            foreach (var bucket in activeBuckets)
            {
                groupStates.Add(new GroupState
                {
                    Id = activeBuckets.Count == 1 ? "(marks)" : "(marks:" + bucket.Basis + ")",
                    Node = question,
                    Pointer = questionPointer,
                    Members = bucket.Members,
                    Basis = bucket.Basis,
                    ComputedEarned = bucket.Earned,
                    ComputedMaximum = bucket.MaxComplete ? bucket.Maximum : null,
                    MemberPositions = bucket.MemberPositions,
                    IsSynthetic = true,
                });
            }
        }

        // Official question total: recorded, direct and reconstructed groups (explicit or implicit) count once
        // by disjoint membership; estimated and unknown bases never become the official score, and derived
        // residuals are informational.
        var counted = new List<GroupState>();
        var coveredPositions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var basis in BasisOrder)
        {
            foreach (var group in groupStates.Where(group => !group.DerivedFromControlTotal && group.EffectiveBasis == basis
                         && group.CountsTowardQuestionTotal && (group.ChosenEarned.HasValue || group.ChosenMaximum.HasValue)))
            {
                var countedPositions = group.BasisPositions ?? group.MemberPositions;
                if (countedPositions.Count > 0 && countedPositions.Any(coveredPositions.Contains))
                {
                    group.CountsTowardQuestionTotal = false;
                    continue;
                }
                counted.Add(group);
                foreach (var positionRef in countedPositions)
                    coveredPositions.Add(positionRef);
            }
        }
        // Any group not reached by the basis pass (estimated/unknown, residual or overlapping) never counts.
        foreach (var group in groupStates.Where(group => !counted.Contains(group)))
            group.CountsTowardQuestionTotal = false;

        foreach (var group in explicitGroups)
        {
            if (group.EffectiveBasis == BasisRecorded)
                continue;
            if (group.EffectiveBasis == BasisUnknown)
                continue;
            if (group.EffectiveBasis == BasisEstimated)
                continue;
            var declaredMismatch =
                (group.DeclaredEarned.HasValue && group.ComputedEarned.HasValue && group.DeclaredEarned.Value != group.ComputedEarned.Value)
                || (group.DeclaredMaximum.HasValue && group.ComputedMaximum.HasValue && group.DeclaredMaximum.Value != group.ComputedMaximum.Value);
            if (!MismatchReported(hits, group.Pointer) && declaredMismatch)
                hits.Add(MismatchHit(group, "member_sum"));
        }

        // By-basis totals keep every basis separate.
        foreach (var group in groupStates.Where(group => !group.DerivedFromControlTotal))
        {
            if (group.ChosenEarned is { } earned && group.ChosenMaximum is { } maximum)
                byBasisEntries.Add((group.EffectiveBasis, earned, maximum, group.Complete));
            else if (group.ChosenEarned is { } earnedOnly)
                byBasisEntries.Add((group.EffectiveBasis, earnedOnly, null, false));
        }
        var byBasis = byBasisEntries
            .GroupBy(entry => entry.Basis, StringComparer.Ordinal)
            .OrderBy(group => BasisRank(group.Key))
            .Select(group => new ExamRecordBasisTotal(
                group.Key,
                group.Sum(entry => entry.Earned),
                group.All(entry => entry.Maximum.HasValue) ? group.Sum(entry => entry.Maximum!.Value) : null,
                group.All(entry => entry.Complete),
                group.Count(),
                group.Any(entry => entry.Basis == BasisReconstructed && entry.Complete) && groupStates.Any(state => state.DerivedFromControlTotal && state.EffectiveBasis == group.Key)))
            .ToList();

        decimal? officialEarned = null;
        decimal? officialMaximum = null;
        var officialBasis = "none";
        var complete = false;
        var hasScore = false;
        if (!unscored && counted.Count > 0)
        {
            var groupsWithValues = counted.Where(group => group.ChosenEarned.HasValue).ToList();
            if (groupsWithValues.Count > 0)
            {
                var allEarned = groupsWithValues.All(group => group.ChosenEarned.HasValue);
                var allMaximum = counted.All(group => group.ChosenMaximum.HasValue);
                if (allEarned)
                    officialEarned = groupsWithValues.Sum(group => group.ChosenEarned!.Value);
                if (allMaximum)
                    officialMaximum = counted.Sum(group => group.ChosenMaximum!.Value);
                hasScore = officialEarned.HasValue;
                complete = officialEarned.HasValue && officialMaximum.HasValue && counted.All(group => group.Complete);
                officialBasis = counted.Select(group => group.EffectiveBasis).Distinct(StringComparer.Ordinal).Count() == 1
                    ? counted[0].EffectiveBasis
                    : "mixed";
            }
        }
        else if (unscored)
        {
            officialBasis = "unscored";
        }

        var groups = groupStates.Select(group => new ExamRecordGroupReconciliation(
            group.Id,
            group.StableId,
            group.EffectiveBasis,
            group.DeclaredEarned,
            group.DeclaredMaximum,
            group.ComputedEarned,
            group.ComputedMaximum,
            group.CountsTowardQuestionTotal,
            group.DerivedFromControlTotal,
            group.DerivedFromControlTotal ? false : group.IndependentCorroboration,
            group.Complete,
            group.Members,
            group.MemberPositions,
            group.Pointer)).ToList();

        var section = ExamRecordJson.FactString(question["paperSection"]);
        return new ExamRecordQuestionReconciliation(
            ExamRecordJson.Str(question["ref"]) ?? "",
            ExamRecordJson.Str(question["stableId"]),
            section,
            officialEarned,
            officialMaximum,
            officialBasis,
            complete,
            unscored,
            hasScore,
            groups,
            byBasis);
    }

    private static int BasisRank(string basis) => basis switch
    {
        BasisRecorded => 0,
        BasisDirect => 1,
        BasisReconstructed => 2,
        BasisEstimated => 3,
        BasisUnknown => 4,
        _ => 5,
    };

    private static bool MismatchReported(List<ExamRecordRuleHit> hits, string pointer) =>
        hits.Any(hit => hit.Code == ExamRecordRuleCodes.ScoreMismatch && hit.Pointer == pointer);

    private static ExamRecordRuleHit MismatchHit(GroupState group, string reason) =>
        new(
            ExamRecordRuleCodes.ScoreMismatch,
            group.Pointer,
            Location(group.StableId ?? group.Id, "earned"),
            new Dictionary<string, object?>
            {
                ["groupId"] = group.Id,
                ["reason"] = reason,
                ["declaredEarned"] = group.DeclaredEarned,
                ["declaredMaximum"] = group.DeclaredMaximum,
                ["computedEarned"] = group.ComputedEarned,
                ["computedMaximum"] = group.ComputedMaximum,
            });

    private static bool SameValue(decimal? left, decimal? right) => left.HasValue && right.HasValue && left.Value == right.Value;

    private static ExamRecordFindingLocation Location(string? container, string? field) => new(Container: container, Field: field);

    private static List<Position> ReadPositions(JsonObject question, string questionPointer)
    {
        var positions = new List<Position>();
        AddPositions(question["responsePositions"], ExamRecordJson.Pointer(questionPointer, "responsePositions"), positions);
        if (ExamRecordJson.Arr(question["subparts"]) is { } subparts)
        {
            for (var index = 0; index < subparts.Count; index++)
            {
                if (ExamRecordJson.Obj(subparts[index]) is not { } subpart)
                    continue;
                AddPositions(
                    subpart["responsePositions"],
                    ExamRecordJson.Pointer(questionPointer, "subparts", index, "responsePositions"),
                    positions);
            }
        }
        return positions;
    }

    private static void AddPositions(JsonNode? node, string pointer, List<Position> positions)
    {
        if (ExamRecordJson.Arr(node) is not { } array)
            return;
        for (var index = 0; index < array.Count; index++)
        {
            if (ExamRecordJson.Obj(array[index]) is not { } position)
                continue;
            var positionPointer = ExamRecordJson.Pointer(pointer, index);
            positions.Add(new Position
            {
                Ref = ExamRecordJson.Str(position["ref"]) ?? "",
                StableId = ExamRecordJson.Str(position["stableId"]),
                Node = position,
                Pointer = positionPointer,
                Marks = ReadMarks(position, positionPointer, "originalMarking"),
            });
        }
    }

    private static List<MarkValue> ReadMarks(JsonObject container, string containerPointer, string field)
    {
        var marks = new List<MarkValue>();
        if (ExamRecordJson.Arr(container[field]) is not { } array)
            return marks;
        for (var index = 0; index < array.Count; index++)
        {
            if (ExamRecordJson.Obj(array[index]) is not { } mark)
                continue;
            var pointer = ExamRecordJson.Pointer(containerPointer, field, index);
            marks.Add(new MarkValue(
                ExamRecordJson.FactNumber(mark["value"]),
                ExamRecordJson.FactNumber(mark["maximum"]),
                ExamRecordJson.FactBasis(mark["basis"]),
                ExamRecordJson.FactStatus(mark["value"]) ?? "unverified",
                pointer));
        }
        return marks;
    }

    private static List<SharedMark> ReadSharedMarks(JsonObject question, string questionPointer)
    {
        var marks = new List<SharedMark>();
        if (ExamRecordJson.Arr(question["sharedMarks"]) is not { } array)
            return marks;
        for (var index = 0; index < array.Count; index++)
        {
            if (ExamRecordJson.Obj(array[index]) is not { } mark)
                continue;
            var applies = ExamRecordJson.Arr(mark["appliesTo"])?.Select(item => ExamRecordJson.Str(item) ?? "").Where(item => item.Length > 0).ToList()
                ?? new List<string>();
            marks.Add(new SharedMark
            {
                Id = ExamRecordJson.Str(mark["id"]) ?? "",
                StableId = ExamRecordJson.Str(mark["stableId"]),
                Node = mark,
                Pointer = ExamRecordJson.Pointer(questionPointer, "sharedMarks", index),
                Value = ExamRecordJson.FactNumber(mark["value"]),
                Maximum = ExamRecordJson.FactNumber(mark["maximum"]),
                Basis = ExamRecordJson.FactBasis(mark["basis"]),
                Status = ExamRecordJson.FactStatus(mark["value"]) ?? "unverified",
                AppliesTo = applies,
            });
        }
        return marks;
    }

    private static List<GroupState> ReadGroups(
        JsonObject question,
        string questionPointer,
        IReadOnlyDictionary<string, Position> positions,
        IReadOnlyDictionary<string, SharedMark> sharedMarks)
    {
        var groups = new List<GroupState>();
        if (ExamRecordJson.Arr(question["scoreGroups"]) is not { } array)
            return groups;
        for (var index = 0; index < array.Count; index++)
        {
            if (ExamRecordJson.Obj(array[index]) is not { } group)
                continue;
            var pointer = ExamRecordJson.Pointer(questionPointer, "scoreGroups", index);
            var members = ExamRecordJson.Arr(group["members"])?.Select(item => ExamRecordJson.Str(item) ?? "").Where(item => item.Length > 0).ToList()
                ?? new List<string>();
            var basis = ExamRecordJson.FactBasis(group["basis"]);
            var declaredEarned = ExamRecordJson.FactNumber(group["earned"]);
            var declaredMaximum = ExamRecordJson.FactNumber(group["maximum"]);
            var effectiveBasis = NormalizeBasis(basis);
            var memberPositions = new List<string>();
            var allBases = new HashSet<string>(StringComparer.Ordinal);
            var matchingPositions = new List<string>();
            var allEarned = 0m;
            var allMaximum = 0m;
            var matchingEarned = 0m;
            var matchingMaximum = 0m;
            var allAnyKnown = false;
            var allMaxComplete = true;
            var matchingAnyKnown = false;
            var matchingMaxComplete = true;
            void AddMark(string? markBasis, decimal? value, decimal? maximum)
            {
                var normalizedBasis = NormalizeBasis(markBasis);
                allBases.Add(normalizedBasis);
                var matches = normalizedBasis == effectiveBasis;
                if (value is { } earnedValue)
                {
                    allEarned += earnedValue;
                    allAnyKnown = true;
                    if (matches)
                    {
                        matchingEarned += earnedValue;
                        matchingAnyKnown = true;
                    }
                }
                if (maximum is { } maximumValue)
                {
                    allMaximum += maximumValue;
                    if (matches)
                        matchingMaximum += maximumValue;
                }
                else if (value.HasValue)
                {
                    allMaxComplete = false;
                    if (matches)
                        matchingMaxComplete = false;
                }
            }
            foreach (var member in members)
            {
                if (positions.TryGetValue(member, out var position))
                {
                    memberPositions.Add(member);
                    foreach (var mark in position.Marks)
                    {
                        AddMark(mark.Basis, mark.Value, mark.Maximum);
                        if (NormalizeBasis(mark.Basis) == effectiveBasis && (mark.Value.HasValue || mark.Maximum.HasValue))
                            matchingPositions.Add(member);
                    }
                }
                else if (sharedMarks.TryGetValue(member, out var shared))
                {
                    foreach (var positionRef in shared.AppliesTo)
                        memberPositions.Add(positionRef);
                    AddMark(shared.Basis, shared.Value, shared.Maximum);
                    if (NormalizeBasis(shared.Basis) == effectiveBasis && (shared.Value.HasValue || shared.Maximum.HasValue))
                        matchingPositions.AddRange(shared.AppliesTo);
                }
            }
            // A fully declared group compares its declared value with the whole member sum. A group that omits a
            // declared value falls back only to member marks of its own basis so another basis is never absorbed.
            var fullyDeclared = declaredEarned.HasValue && declaredMaximum.HasValue;
            var mixedBasis = allBases.Count > 1;
            var unresolvedMixedDeclaration = !fullyDeclared && mixedBasis;
            decimal? computedEarned = fullyDeclared
                ? (allAnyKnown ? allEarned : null)
                : (matchingAnyKnown ? matchingEarned : null);
            decimal? computedMaximum = fullyDeclared
                ? (allAnyKnown && allMaxComplete ? allMaximum : null)
                : (matchingAnyKnown && matchingMaxComplete ? matchingMaximum : null);
            groups.Add(new GroupState
            {
                Id = ExamRecordJson.Str(group["id"]) ?? "",
                StableId = ExamRecordJson.Str(group["stableId"]),
                Node = group,
                Pointer = pointer,
                Members = members,
                Basis = basis,
                DeclaredEarned = declaredEarned,
                DeclaredMaximum = declaredMaximum,
                ComputedEarned = computedEarned,
                ComputedMaximum = computedMaximum,
                MemberPositions = memberPositions.Distinct(StringComparer.Ordinal).ToList(),
                BasisPositions = unresolvedMixedDeclaration
                    ? matchingPositions.Distinct(StringComparer.Ordinal).ToList()
                    : null,
                UnresolvedMixedDeclaration = unresolvedMixedDeclaration,
            });
        }
        return groups;
    }
}
