using PartyScout.Core;

namespace PartyScout;

public sealed partial class Plugin
{
    private const int RostersPerBatch = 2;
    private DateTimeOffset nextSocialHits, nextListingRequest, listingRequestUntil;
    private DateTimeOffset nextRemoteRoster, nextRosterBatch;
    private int remainingRosterRequests;
    private bool independentListingRefresh;
    private readonly Dictionary<ulong, DateTimeOffset> rosterAttempts = [];
    private SocialHit[] cachedSocialHits = [];
    internal PreviewMember[] NearbyContacts { get; private set; } = [];
    internal bool Scanning => listingRequestUntil != default;
    private bool NativeRefreshPending => Scanning && !independentListingRefresh;
    internal bool BrowseAll { get; private set; }
    internal string ScanStatus { get; private set; } = "Start Watch to read Party Finder listings.";
    internal int ListingRequests { get; private set; }
    internal int RemoteRosterRequests { get; private set; }
    internal int RemoteRostersCollected { get; private set; }
    internal bool RemoteRostersUnavailable => remoteRosters.Unavailable;
    internal int ScannedListings => listings.Count;
    internal int ScannedRosters => listings.Keys.Count(preview.Parties.ContainsKey);
    private void InvalidateSocialHits() => nextSocialHits = default;

    private IEnumerable<Listing> DisplayedListings() => OverviewMatches.Select(match => match.Listing)
        .Concat(OverviewListings).DistinctBy(listing => listing.Id);

    private void RefreshListings(DateTimeOffset now)
    {
        if (Scanning || remoteRosters.Pending(now) || nativeInspectionPending is not null || now < nextListingRequest) return;
        if (!SafeToMonitor()) return;
        var path = remoteListings.Path();
        if (path == ListingRefreshPath.Wait || path == ListingRefreshPath.Native && !native.CanRefresh())
        {
            nextListingRequest = now.AddSeconds(1);
            return;
        }
        if (!scanErrors.Enable())
        {
            nextListingRequest = DateTimeOffset.MaxValue;
            ScanStatus = "Background refresh unavailable. Open Party Finder to receive listings.";
            return;
        }
        nextListingRequest = now.AddSeconds(3);
        listingRequestUntil = now.AddSeconds(5);
        independentListingRefresh = path == ListingRefreshPath.Independent;
        ScanStatus = "Waiting for Party Finder listings…";
        ListingRequests++;
        if (!(independentListingRefresh ? remoteListings.Request() : native.Refresh()))
        {
            listingRequestUntil = default;
            nextListingRequest = now.AddSeconds(30);
            ScanStatus = "Refresh unavailable. Open Party Finder to browse listings.";
        }
    }

    private bool SuppressFinderError(DateTimeOffset now)
    {
        if (nativeInspectionPending is not null || !native.FinderIdle() || remoteRosters.ManualRequestPending(now)) return false;
        if (now >= listingRequestUntil) return remoteRosters.SuppressError(now);
        if (!remoteRosters.AwaitingReply(now))
        {
            remoteListings.Cancel();
            listingRequestUntil = default;
            ScanStatus = "Party Finder listings couldn’t be refreshed.";
        }
        return true;
    }

    private void TickListings(DateTimeOffset now)
    {
        var changed = false;
        var finalSegment = false;
        while (incoming.TryDequeue(out var message))
        {
            if (message.Generation != watchGeneration || !message.Listing.Fresh(now)) continue;
            finalSegment |= message.FinalSegment;
            changed |= RememberListing(message.Listing);
        }
        var finished = remoteListings.TakeCompleted();
        if (finalSegment || finished)
            nextEvaluation = now;
        if (finished || finalSegment && NativeRefreshPending)
        {
            listingRequestUntil = default;
            if (finished) LastRefresh = now;
            ScanStatus = "Watching listings received by the game.";
        }
        if (changed)
        {
            LastRefresh = now;
            if (!Scanning) ScanStatus = "Watching listings received by the game.";
            InvalidateSocialHits();
            if (Settings.Debug) log.Debug("Party Scout observed listings. Cached listings: {Count}.", listings.Count);
        }
        if (Scanning && now >= listingRequestUntil)
        {
            remoteListings.Cancel();
            listingRequestUntil = default;
            nextListingRequest = now.AddSeconds(25);
            ScanStatus = "Refresh did not finish. Open Party Finder to browse available pages.";
        }
    }

    private void TickRemoteRosters(DateTimeOffset now)
    {
        var (response, timely) = remoteRosters.Take();
        if (timely) nextRemoteRoster = default;
        if (response is { Recruitment: { } recruitment } &&
            response.Id != View.Detail?.ListingId && response.Id != nativeInspectionPending?.Id &&
            listings.TryGetValue(response.Id, out var summary) && Social.SameListing(summary, recruitment) &&
            !summary.Private && summary.Parties == 1 && recruitment.Fresh(now) && !Settings.IsRecruiterHidden(recruitment.Leader, now))
        {
            if (preview.Store(WithSummaryDuty(response)))
            {
                preview.ObserveListing(summary, capturedDetail?.ListingId ?? 0);
                RemoteRostersCollected++;
                InvalidateSocialHits();
                if (HasTomestone || HasFFLogs) nextCollection = default;
                if (Settings.Debug) log.Debug("Party Scout collected a remote roster. Rosters collected: {Count}.", RemoteRostersCollected);
            }
        }

        if (now < nextRemoteRoster || Scanning || !remoteRosters.Ready(now) || nativeInspectionPending is not null || !SafeToMonitor() ||
            remainingRosterRequests == 0 && now < nextRosterBatch) return;

        bool Eligible(Listing listing)
        {
            if (!listing.Fresh(now) || listing.Private || listing.Parties != 1 || listing.Leader == View.Party.Leader ||
                listing.Id == View.Detail?.ListingId || listing.Id == capturedDetail?.ListingId ||
                listing.Filled <= 1 || Settings.IsRecruiterHidden(listing.Leader, now)) return false;
            var detail = preview.Parties.GetValueOrDefault(listing.Id);
            if (detail is not null && now - detail.Collected < TimeSpan.FromMinutes(2) &&
                Inspection.RosterMatches(listing, detail.Recruitment) &&
                (detail.HasAllMembers || !detail.MembershipInferred))
                return false;
            var tried = rosterAttempts.GetValueOrDefault(listing.Id);
            return now - tried >= TimeSpan.FromMinutes(2) || detail?.Collected > tried;
        }
        var target = DisplayedListings().Where(Eligible).MinBy(listing => (
            !windows.VisibleListings.Contains(listing.Id),
            preview.Parties.GetValueOrDefault(listing.Id)?.HasAllMembers == true,
            rosterAttempts.GetValueOrDefault(listing.Id)));
        if (target is null && ContactActive)
            target = listings.Values.Where(Eligible).MinBy(listing => rosterAttempts.GetValueOrDefault(listing.Id));
        if (target is null || !scanErrors.Enable()) return;
        if (now >= nextRosterBatch)
        {
            nextRosterBatch = now.AddSeconds(3);
            remainingRosterRequests = RostersPerBatch;
        }

        if (rosterAttempts.Count >= 1000 && !rosterAttempts.ContainsKey(target.Id))
            rosterAttempts.Remove(rosterAttempts.MinBy(entry => entry.Value).Key);
        rosterAttempts[target.Id] = now;
        remainingRosterRequests--;
        nextRemoteRoster = now.AddSeconds(30);
        if (remoteRosters.Request(target, now)) RemoteRosterRequests++;
    }

    private bool RememberListing(Listing listing)
    {
        var existing = listings.GetValueOrDefault(listing.Id);
        if (existing is not null && existing.Seen >= listing.Seen) return false;
        if (existing is null && listings.Count >= 1000) listings.Remove(listings.MinBy(entry => entry.Value.Seen).Key);
        listings[listing.Id] = listing;
        var prior = preview.Parties.GetValueOrDefault(listing.Id);
        preview.ObserveListing(listing, capturedDetail?.ListingId ?? 0);
        if (prior is not null && !preview.Parties.ContainsKey(listing.Id) && prior.Collected > rosterAttempts.GetValueOrDefault(listing.Id))
            rosterAttempts.Remove(listing.Id);
        return true;
    }

    private Listing? ObservedListing(ulong id)
    {
        var summary = listings.GetValueOrDefault(id);
        var detail = preview.Parties.GetValueOrDefault(id)?.Recruitment;
        return summary is null || (detail is not null && detail.Seen > summary.Seen && Social.SameListing(summary, detail))
            ? detail : summary;
    }

    internal SocialHit[] SocialHits => ReadSocialHits(DateTimeOffset.UtcNow);

    private SocialHit[] ReadSocialHits(DateTimeOffset now)
    {
        if (!ContactActive || !Running) return [];
        if (now < nextSocialHits) return cachedSocialHits;
        nextSocialHits = now.AddSeconds(1);
        var hits = new Dictionary<(ulong Id, string? Name, ushort World), SocialHit>();
        bool Visible(Listing listing) => Social.ListingRecent(listing, now) && !Settings.IsRecruiterHidden(listing.Leader, now);
        PartyDetail? Roster(Listing listing) =>
            preview.Parties.TryGetValue(listing.Id, out var detail) && detail.Recruitment is { } recruitment &&
            Social.SameListing(listing, recruitment) && Social.MemberRecent(detail.Collected, now) ? detail : null;

        void Observe(Listing listing, PreviewMember member, DateTimeOffset seen)
        {
            if (!Social.MemberRecent(seen, now)) return;
            if (!member.Resolved && socialPeople.TryGetValue(member.Id, out var known) && known.Name.Length > 0)
            {
                member = preview.Resolve(member with { Name = known.Name, WorldId = known.World });
            }
            var kind = Relation(member);
            if (kind == SocialKind.None) return;
            var key = (member.Id, member.Id == 0 ? member.Name.ToUpperInvariant() : null, member.Id == 0 ? member.WorldId : (ushort)0);
            if (hits.TryGetValue(key, out var prior) && (prior.Seen > seen || prior.Seen == seen && prior.Listing.Seen >= listing.Seen)) return;
            hits[key] = new(listing, member, kind, seen);
        }

        // A newer summary can change jobs or fill without proving which member left.
        foreach (var hit in cachedSocialHits)
        {
            var listing = ObservedListing(hit.Listing.Id) ?? hit.Listing;
            if (Social.SameListing(listing, hit.Listing) && Visible(listing) && !Social.ConfirmsDeparture(hit, Roster(listing)))
                Observe(listing, hit.Member, hit.Member.Id == listing.Leader ? listing.Seen : hit.Seen);
        }

        void ObserveRoster(Listing listing)
        {
            if (!Visible(listing)) return;
            var detail = Roster(listing);
            if (detail is not null)
                foreach (var member in detail.Members)
                    Observe(listing, member, member.Id == listing.Leader ? listing.Seen : detail.Collected);
            if (detail is null || !detail.Members.Any(member => member.Id == listing.Leader))
            {
                Observe(listing, preview.Resolve(new PreviewMember(listing.Leader, 0, listing.Host) { WorldId = listing.HomeWorld }), listing.Seen);
            }
        }

        foreach (var id in listings.Keys)
            if (ObservedListing(id) is { } listing) ObserveRoster(listing);
        foreach (var (id, detail) in preview.Parties)
            if (!listings.ContainsKey(id) && detail.Recruitment is { } listing) ObserveRoster(listing);
        return cachedSocialHits = hits.Values.OrderBy(hit => hit.Member.Name).ThenBy(hit => hit.Listing.Id).ToArray();
    }

    internal void StartScan()
    {
        if (!Running) { ScanStatus = "Start Watch to scan contacts."; return; }
        contactActive = true;
        nextSocialRead = nextNearbyRead = default;
        InvalidateSocialHits();
    }

    internal void SetBrowseAll(bool enabled)
    {
        BrowseAll = enabled;
        nextEvaluation = default;
    }

    internal void StopScan()
    {
        contactActive = false;
        NearbyContacts = [];
        cachedSocialHits = [];
        InvalidateSocialHits();
        CancelCompanyLookup();
    }

    internal void RefreshSocialRosters()
    {
        if (!ContactActive || !Running || !CanUseNativeFinder() || native.UiBusy()) return;
        native.RefreshSocial();
        nextSocialRead = default;
        RefreshCompanyRoster();
    }
}
