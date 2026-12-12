using PartyScout.Core;

namespace PartyScout;

public sealed partial class Plugin
{
    private uint[] gearsetJobs = [];
    private DateTimeOffset nextGearsetRead, nextPartyAction;
    internal uint JoinJob(Match match) => match.SelectJob(View.CurrentJob, gearsetJobs);

    private void RefreshGearsets(DateTimeOffset now)
    {
        if (now < nextGearsetRead) return;
        gearsetJobs = native.GearsetJobs();
        nextGearsetRead = now.AddSeconds(2);
    }

    private Match? ReviewedMatch(Listing listing, DateTimeOffset now)
    {
        if (View.Detail is not { } window || NativeParty?.Recruitment is not { } observed ||
            !Social.SameListing(listing, observed) || !observed.Fresh(now) ||
            native.ReadDetail(window, observed.Seen)?.Recruitment is not { } detail ||
            !Social.SameListing(listing, detail) || detail.Parties != 1 || detail.Leader == View.Party.Leader) return null;
        if (listings.GetValueOrDefault(listing.Id) is { } summary && summary.Seen > observed.Seen &&
            (!Inspection.RosterMatches(summary, detail) || summary.Description != detail.Description || summary.Private != detail.Private ||
            summary.Objective != detail.Objective || summary.Conditions != detail.Conditions || summary.OnePerJob != detail.OnePerJob)) return null;
        return filter.Evaluate(detail with { IsDuty = listing.IsDuty, Expires = observed.Expires }, now);
    }

    internal uint ReviewedJoinJob(Listing listing)
    {
        if (!Running || NativeParty?.Recruitment is not { } observed || !Social.SameListing(listing, observed) ||
            observed.Parties != 1 || observed.Leader == View.Party.Leader) return 0;
        var now = DateTimeOffset.UtcNow;
        var match = Matches.FirstOrDefault(result => Social.SameListing(result.Listing, observed));
        return observed.Fresh(now) && match is not null ? JoinJob(match) : 0;
    }

    internal void PrepareJoin(Listing listing, PartySnapshot source, uint job, bool leave)
    {
        var now = DateTimeOffset.UtcNow;
        if (!SafeToJoin() || windows.EditingSetup || now < nextPartyAction || !source.SameGroup(View.Party) ||
            native.UiBusy(allowFinder: true, allowDetail: listing.Id) || ReviewedMatch(listing, now) is not { } checkedMatch ||
            !checkedMatch.PlayableJobs.Contains(job))
        {
            ActionStatus("Party or menu changed. Review the current listing before continuing.");
            return;
        }

        if (leave && (!View.Party.InParty || View.Party.Leader == 0 || View.CurrentJob != job))
        {
            ActionStatus("Check your current party and equip the selected job before leaving.");
            return;
        }
        if (!leave && View.CurrentJob == job) return;

        nextPartyAction = now.AddSeconds(3);
        if (leave) ActionStatus(native.Leave()
            ? "Leave requested. Join from the native listing once your party updates." : "The game declined to leave your party.");
        else ActionStatus(native.EquipJob(job)
            ? "Gear set requested. Check your job before joining." : "Could not equip the selected job’s gear set.");
    }
}
