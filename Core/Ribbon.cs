namespace PartyScout.Core;

// Half is retained for reading settings written by the three-view interface.
public enum RibbonMode { Collapsed, Half, Open }
public enum ColourScheme { Grey, Teal, Adaptive }
public enum ListingEmphasis { Composition, Performance, Description }
public enum InterfaceDesign { Ribbon, Navigator, Ledger, Focus, Dashboard, Compare, SearchDesk, Spotlight, Board, Compass, Material }

internal static class CompanionLayout
{
    internal const float ContactsShare = .3f;

    internal static int FitRows(int count, float available, float header, float row, float gap) =>
        Math.Clamp((int)MathF.Floor((available - header) / (row + gap)), 0, count);

    internal static float ContactBodyHeight(int people, int parties, float available, float header, float row, float gap)
    {
        if (people == 0) return 0;
        var height = Math.Min(people * row + (parties - 1) * gap, available * ContactsShare - header - gap);
        return height >= row ? height : 0;
    }
}

internal static class RecruitmentLabels
{
    internal static IEnumerable<string> For(Listing listing)
    {
        var objective = (PartyObjectives)listing.Objective;
        if ((objective & PartyObjectives.Completion) != 0) yield return "Duty Completion";
        if ((objective & PartyObjectives.Practice) != 0) yield return "Practice";
        if ((objective & PartyObjectives.Loot) != 0) yield return "Loot";
        if ((listing.Conditions & 2) != 0) yield return "Duty Complete";
        if ((listing.Conditions & 4) != 0) yield return "Duty Incomplete";
        if ((listing.Conditions & 8) != 0) yield return "Weekly Reward Unclaimed";
        if ((listing.DutySettings & 1) != 0) yield return "Unsynced";
        if ((listing.DutySettings & 2) != 0) yield return "Minimum IL";
        if ((listing.DutySettings & 4) != 0) yield return "No Echo";
        if (listing.OnePerJob) yield return "One per job";
        if (listing.Private) yield return "Password";
        if (listing.Beginners) yield return "Beginners welcome";
        if (listing.Loot == 1) yield return "Greed Only";
        if (listing.Loot == 2) yield return "Lootmaster";
        if (listing.ItemLevel > 0) yield return $"i{listing.ItemLevel}";
    }

    internal static string[] Wrap(IEnumerable<string> labels, float width, Func<string, float> measure)
    {
        var lines = new List<string>();
        var line = "";
        foreach (var label in labels)
        {
            var next = line.Length == 0 ? label : line + " · " + label;
            if (measure(next) <= width) line = next;
            else
            {
                if (line.Length > 0) lines.Add(line);
                line = TextFit.Ellipsize(label, width, measure);
            }
        }
        if (line.Length > 0) lines.Add(line);
        return lines.ToArray();
    }
}

internal static class RosterSummary
{
    internal static string PlayerAverage(MemberData? data)
    {
        if (data?.ParseError is not null || data?.Parses is not { Length: > 0 } parts) return "—";
        return string.Join(" / ", parts.Select((part, i) =>
        {
            var zoneOnly = parts.Length == 1 && part.Average is null && part.LatestZoneAverage.HasValue;
            var value = part.Failed ? null : zoneOnly ? part.LatestZoneAverage : part.Average;
            return (parts.Length > 1 ? $"P{i + 1} " : zoneOnly ? "Z " : "") + (value?.ToString("0.0") ?? "—");
        }));
    }
    internal static bool FullClear(MemberData? data) =>
        data?.ProgressError is null && data?.Progress is { } progress && progress.Phase != "P1" && (progress.Cleared || progress.TotalClears > 0) ||
        data?.ParseError is null && data?.Parses is { Length: > 0 } parses && parses.All(p => !p.Failed && p.Kills > 0);
    internal static string Progress(MemberData? data)
    {
        var progress = data?.ProgressError is null ? data?.Progress : null;
        if (FullClear(data) && !(progress is { Phase: not "P1" } && (progress.Cleared || progress.TotalClears > 0)))
            return "FFLogs clear";
        if (progress is not null && TomestoneData.HasData(progress))
        {
            var phase = progress.Phase is { } p ? p + " · " : "";
            return phase + (progress.Cleared || progress.TotalClears > 0 ? "Cleared" :
                !string.IsNullOrWhiteSpace(progress.ProgPoint) ? progress.ProgPoint : $"{progress.BestPercent:0.##}%");
        }
        if (data?.ParseError is null && data?.Parses is { Length: > 0 } parts)
        {
            for (var i = parts.Length - 1; i >= 0; i--)
                if (!parts[i].Failed && parts[i].LowestWipe is { } wipe)
                    return $"FFLogs {(parts.Length > 1 ? $"P{i + 1} " : "")}{wipe:0.0}% left";
        }
        if (data?.ProgressError is not null) return "Unavailable";
        return data?.Progress is { } missing ? missing.ActivityHidden ? "Private" : missing.LookupFailed ? "Unavailable" : missing.NotFound ? "Not found" : "No public prog" : "—";
    }
}
