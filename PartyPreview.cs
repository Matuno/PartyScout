using PartyScout.Core;

namespace PartyScout;

// All observations and cached values are owned by the framework thread.
internal sealed class PartyPreview(Func<ushort, (string Name, string Region)> world)
{
    private readonly Dictionary<ulong, (string Name, ushort World)> names = [];
    private bool namesChanged;
    internal Dictionary<ulong, PartyDetail> Parties { get; } = [];
    internal int CachedNames => names.Count;
    internal int SummaryRosters { get; private set; }

    internal PreviewMember Resolve(PreviewMember member)
    {
        var name = member.Name;
        var home = member.WorldId;
        if ((name.Length == 0 || home == 0) && names.TryGetValue(member.Id, out var known))
        {
            if (name.Length == 0) name = known.Name;
            if (home == 0) home = known.World;
        }
        var info = home != 0 ? world(home) : ("", "");
        return member with { Name = name, WorldId = home, World = info.Item1, Region = info.Item2,
            State = name.Length > 0 && info.Item1.Length > 0 ? NameState.Resolved : NameState.Unavailable };
    }

    internal void Remember(ulong id, string name, ushort home)
    {
        if (id == 0 || name.Length == 0 || home == 0 ||
            names.TryGetValue(id, out var prior) && prior == (name, home)) return;
        if (names.Count >= 4096 && !names.ContainsKey(id)) names.Remove(names.Keys.First());
        names[id] = (name, home);
        namesChanged = true;
    }

    internal void ObserveListing(Listing listing, ulong openDetail = 0)
    {
        Remember(listing.Leader, listing.Host, listing.HomeWorld);
        var prior = Parties.GetValueOrDefault(listing.Id);
        if (listing.Id == openDetail || prior?.Recruitment?.Seen >= listing.Seen) return;
        if (Inspection.SingleMemberListing(listing) is { } detail)
        {
            if (Store(detail)) SummaryRosters++;
            return;
        }
        if (prior?.Recruitment is not { } previous) return;
        if (!Social.SameListing(listing, previous) || listing.Private != previous.Private || listing.Parties != previous.Parties ||
            listing.Total != previous.Total || listing.JobsPresent.Length < listing.Total)
        {
            Parties.Remove(listing.Id);
            return;
        }

        var sameSlots = listing.Filled == previous.Filled &&
            listing.JobsPresent.AsSpan(0, listing.Total).SequenceEqual(previous.JobsPresent.AsSpan(0, Math.Min(previous.JobsPresent.Length, previous.Total)));
        var members = sameSlots ? prior.Members : prior.Members.Where(member =>
            member.Slot < 0 ? member.Id == listing.Leader :
            member.Slot < listing.Total && member.Job != 0 && listing.JobsPresent[member.Slot] == member.Job).ToArray();
        // A summary can update the slots, but only a roster reply can renew its observation time.
        Parties[listing.Id] = prior with
        {
            Members = members, MembershipInferred = prior.MembershipInferred || !sameSlots,
            Duty = listing.IsDuty ? listing.Duty : 0, Description = listing.Description,
            Recruitment = listing with { Languages = previous.Languages },
        };
    }

    internal bool Store(PartyDetail detail)
    {
        if (Parties.TryGetValue(detail.Id, out var prior) && prior.Collected > detail.Collected) return false;
        if (prior is null && Parties.Count >= 1000) Parties.Remove(Parties.MinBy(entry => entry.Value.Collected).Key);
        foreach (var member in detail.Members) Remember(member.Id, member.Name, member.WorldId);
        Parties[detail.Id] = detail with { Members = detail.Members.Select(Resolve).ToArray() };
        return true;
    }

    internal void Tick(DateTimeOffset now, ulong openDetail)
    {
        foreach (var (id, detail) in Parties)
        {
            if (id != openDetail && (now - detail.Collected >= TimeSpan.FromMinutes(10) || detail.Recruitment?.Expires <= now))
            {
                Parties.Remove(id);
                continue;
            }
            if (!namesChanged) continue;
            for (var i = 0; i < detail.Members.Length; i++)
                if (!detail.Members[i].Resolved && names.ContainsKey(detail.Members[i].Id))
                    detail.Members[i] = Resolve(detail.Members[i]);
        }
        namesChanged = false;
    }

    internal void Clear()
    {
        Parties.Clear();
        names.Clear();
        namesChanged = false;
    }
}
