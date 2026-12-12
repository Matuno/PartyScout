namespace PartyScout.Core;

internal readonly record struct SlotChoice(ulong Playable, ulong Preferred)
{
    internal SlotFit Fit => Preferred != 0 ? SlotFit.Preferred : Playable != 0 ? SlotFit.Eligible : SlotFit.None;
}

internal sealed class ListingOpenings
{
    private static readonly ulong[] HealerTypes = [Jobs.Mask(6) | Jobs.Mask(24) | Jobs.Mask(33), Jobs.Mask(28) | Jobs.Mask(40)];
    private static readonly ulong[] DpsTypes = [RoleMask(Role.Melee), RoleMask(Role.Ranged), RoleMask(Role.Caster)];

    private readonly ulong[] native;
    private readonly bool compositionKnown;
    private readonly ulong present;
    private readonly int healers, dps;

    internal ListingOpenings(Listing listing)
    {
        native = listing.OpenJobMasks();
        if (!listing.IsDuty || listing.Parties != 1 || listing.Total != 8 || native.Length != listing.Total) return;

        var known = 0;
        foreach (var job in listing.JobsPresent.Take(listing.Total))
        {
            if (Jobs.RoleOf(job) is not { } role) continue;
            known++;
            present |= Jobs.Mask(job);
            if (role == Role.Healer) healers++;
            if (role is Role.Melee or Role.Ranged or Role.Caster) dps++;
        }
        compositionKnown = known == listing.Filled;
    }

    // Merge slot choices from one search. The return value contains only this search's playable jobs.
    internal ulong Add(SearchProfile profile, SlotChoice[] choices)
    {
        var playable = 0UL;
        foreach (var job in profile.Jobs)
        {
            var bit = Jobs.Mask(job);
            if (bit == 0) continue;
            var preferred = profile.PreferredJobs.Contains(job) ? bit : 0;
            for (var slot = 0; slot < native.Length; slot++)
            {
                if ((native[slot] & bit) == 0 || !FitsComposition(profile, (byte)job, bit, slot)) continue;
                playable |= bit;
                choices[slot] = new(choices[slot].Playable | bit, choices[slot].Preferred | preferred);
            }
        }
        return playable;
    }

    private bool FitsComposition(SearchProfile profile, byte job, ulong bit, int slot)
    {
        if (!compositionKnown) return true;
        return Jobs.RoleOf(job) switch
        {
            Role.Healer when profile.StrictHealerSlots => CanComplete(HealerTypes, healers, 2, bit, slot),
            Role.Melee or Role.Ranged or Role.Caster when profile.AssumeStrictPartyComposition => CanComplete(DpsTypes, dps, 4, bit, slot),
            _ => true,
        };
    }

    private bool CanComplete(ulong[] types, int filled, int capacity, ulong job, int slot)
    {
        var covered = present | job;
        var missing = 0;
        foreach (var type in types)
            if ((type & covered) == 0) missing++;
        return filled + 1 + missing <= capacity && CanPlaceMissing(types, covered, 1 << slot);
    }

    // Each missing role needs its own opening after the proposed job takes this slot.
    private bool CanPlaceMissing(ulong[] types, ulong covered, int usedSlots)
    {
        foreach (var type in types)
        {
            if ((covered & type) != 0) continue;
            for (var slot = 0; slot < native.Length; slot++)
            {
                var bit = 1 << slot;
                if ((usedSlots & bit) == 0 && (native[slot] & type) != 0 &&
                    CanPlaceMissing(types, covered | type, usedSlots | bit)) return true;
            }
            return false;
        }
        return true;
    }

    private static ulong RoleMask(Role role) =>
        Jobs.Rows.Where(job => Jobs.RoleOf(job) == role).Aggregate(0UL, (mask, job) => mask | Jobs.Mask(job));
}
