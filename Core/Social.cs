namespace PartyScout.Core;

public sealed class WatchedPlayer
{
    public string Name = "";
    public ushort World;
}
[Flags]
internal enum SocialKind { None = 0, Friend = 1, FreeCompany = 2, Custom = 4 }
internal sealed record SocialPerson(ulong Id, string Name, ushort World, SocialKind Kind);
internal sealed record SocialHit(Listing Listing, PreviewMember Member, SocialKind Kind, DateTimeOffset Seen);
internal sealed record NearbyPlayer(ulong Id, string Name, ushort World, bool InParty);

internal static class Social
{
    // The OnlineStatus sheet lists alliance, local-party and cross-world party roles in these rows.
    internal static bool ShowsGroupMembership(uint status) => status is >= 33 and <= 39;

    internal static bool ListingRecent(Listing listing, DateTimeOffset now) =>
        listing.Expires > now && now - listing.Seen < TimeSpan.FromMinutes(5);

    internal static bool MemberRecent(DateTimeOffset seen, DateTimeOffset now) => now - seen < TimeSpan.FromMinutes(10);

    internal static bool SameListing(Listing a, Listing b) => a.Id == b.Id && a.Leader == b.Leader && a.Duty == b.Duty;

    internal static bool ConfirmsDeparture(SocialHit hit, PartyDetail? detail) =>
        detail is { HasAllMembers: true, MembershipInferred: false } && hit.Member.Id != hit.Listing.Leader &&
        detail.Collected > hit.Seen &&
        !detail.Members.Any(member => member.Id == hit.Member.Id);

    internal static SocialKind Match(PreviewMember member, IReadOnlyDictionary<ulong, SocialPerson> known, Settings settings,
        IReadOnlySet<(string Name, ushort World)>? company = null)
    {
        var kind = known.TryGetValue(member.Id, out var person) ? person.Kind : SocialKind.None;
        if (!settings.WatchFriends) kind &= ~SocialKind.Friend;
        if (!settings.WatchFreeCompany) kind &= ~SocialKind.FreeCompany;
        else if (member.Name.Length > 0 && member.WorldId > 0 && company?.Contains((member.Name.Trim().ToUpperInvariant(), member.WorldId)) == true)
            kind |= SocialKind.FreeCompany;
        if (member.Resolved && settings.CustomFriends.Any(p => p.World == member.WorldId && p.Name.Trim().Equals(member.Name, StringComparison.OrdinalIgnoreCase))) kind |= SocialKind.Custom;
        return kind;
    }
}

internal enum SlotFit { None, Eligible, Preferred }

internal static class SlotRoles
{
    // PF uses one DPS colour for all three DPS roles.
    internal static int[] Colors(ulong mask) => Jobs.Rows.Where(j => (mask & Jobs.Mask(j)) != 0)
        .Select(j => Jobs.RoleOf(j) switch { Role.Tank => 0, Role.Healer => 1, Role.Melee or Role.Ranged or Role.Caster => 2, _ => -1 })
        .Where(r => r >= 0).Distinct().Order().ToArray();
}
