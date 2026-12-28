namespace Emenda.Host.Services.Records;

/// <summary>Pure arithmetic over one finite target. Existing contributions are immutable and counted once.</summary>
internal static class ScoreAllocation
{
    internal sealed record Credit(string[] Members, decimal Earned, decimal? Maximum, bool Derived = false);

    // A null result means inconsistent evidence. An empty result leaves unsupported scores unknown.
    internal static List<Credit>? Allocate(string[] members, IReadOnlySet<string> checks, decimal? each,
        decimal? earned, decimal? maximum, IEnumerable<Credit> existing)
    {
        var remaining = new HashSet<string>(members, StringComparer.Ordinal);
        if (members.Length == 0 || members.Length != remaining.Count || !checks.IsSubsetOf(remaining) ||
            each <= 0 || earned < 0 || maximum < 0 || earned > maximum)
            return null;
        if (each is { } unit)
        {
            var capacity = members.Length * unit;
            if (maximum is { } top && top != capacity) return null;
            maximum = capacity;
            if (earned > maximum) return null;
        }

        var contributions = new List<Credit>();
        foreach (var credit in existing)
        {
            if (credit.Members.Length == 0 || credit.Members.Any(id => !remaining.Remove(id))) return null;
            var cap = each * credit.Members.Length;
            if (credit.Maximum.HasValue && cap.HasValue && credit.Maximum != cap) return null;
            var knownMaximum = credit.Maximum ?? cap;
            if (credit.Earned < 0 || credit.Earned > knownMaximum ||
                each * credit.Members.Count(checks.Contains) > credit.Earned ||
                credit.Members.All(checks.Contains) && credit.Earned < knownMaximum)
                return null;
            earned -= credit.Earned;
            if (maximum.HasValue && !knownMaximum.HasValue && earned.HasValue) return null;
            maximum -= knownMaximum;
        }
        if (earned < 0 || maximum < 0 || earned > maximum) return null;
        if (remaining.Count == 0)
            return earned > 0 || maximum > 0 ? null : contributions;

        if (each is { } points)
        {
            foreach (var id in members.Where(id => remaining.Contains(id) && checks.Contains(id)))
            {
                contributions.Add(new([id], points, points, true));
                remaining.Remove(id);
                earned -= points;
                maximum -= points;
            }
        }
        if (earned < 0 || earned > maximum) return null;
        if (remaining.Count == 0) return earned > 0 ? null : contributions;

        var rest = members.Where(remaining.Contains).ToArray();
        var derived = remaining.Count < members.Length;
        if (rest.All(checks.Contains) && maximum.HasValue)
        {
            if (earned.HasValue && earned != maximum) return null;
            derived |= !earned.HasValue;
            earned = maximum;
        }
        if (!earned.HasValue) return contributions;
        // Without an explicit unit, a maximum for several answers is never divided by their count.
        if (each.HasValue && rest.Length > 1 && (earned == 0 || earned == maximum))
        {
            foreach (var id in rest)
                contributions.Add(new([id], earned == 0 ? 0 : each.Value, each, true));
        }
        else contributions.Add(new(rest, earned.Value, maximum, derived));
        return contributions;
    }
}
