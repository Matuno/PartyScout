using PartyScout.Core;

namespace PartyScout;

public sealed partial class Plugin
{
    private uint territory;
    private volatile bool monitoringSuspended;
    internal bool MonitoringSuspended => monitoringSuspended;
    private bool Running => Active && !monitoringSuspended;

    private void StartEngine()
    {
        Interlocked.Increment(ref watchGeneration);
        listings.Clear(); Matches = []; OverviewMatches = []; OverviewListings = [];
        while (incoming.TryDequeue(out _)) { }
        nextEvaluation = LastRefresh = default;
        Status = ScanStatus = "Open Party Finder to receive listings.";
        pf.ReceiveListing += Receive;
    }

    private void UpdateMonitoring(uint currentTerritory, bool loggedIn, bool inDuty, bool available)
    {
        if (!loggedIn)
        {
            Stop("Stopped on logout.");
            return;
        }

        var changedTerritory = territory != currentTerritory;
        territory = currentTerritory;
        if (inDuty || !available || (changedTerritory && !monitoringSuspended))
        {
            if (monitoringSuspended) return;
            monitoringSuspended = true;
            Alert.Clear(); Banners.Hide();
            StopWatchWork(inDuty ? "Watch will resume after the duty." : "Watch will resume when Party Finder is available.");
            return;
        }
        if (!monitoringSuspended) return;
        monitoringSuspended = false;
        StartEngine();
    }

    internal void Stop(string reason)
    {
        Active = contactActive = BrowseAll = monitoringSuspended = false;
        Alert.Reset(); Banners.Reset();
        ClearCompanyRoster();
        StopWatchWork(reason);
    }

    private void StopWatchWork(string reason)
    {
        TimedOffers = false;
        if (CompanyBusy) CancelCompanyLookup();
        Matches = []; OverviewMatches = []; OverviewListings = []; CurrentListing = null;
        CancelLookups(clearCache: true, keepPartyData: true);
        pf.ReceiveListing -= Receive;
        Interlocked.Increment(ref watchGeneration);
        preview.Clear();
        remoteListings.Cancel(clearSearch: true);
        remoteRosters.Cancel();
        remainingRosterRequests = 0;
        rosterAttempts.Clear();
        capturedDetail = null;
        NearbyContacts = [];
        cachedSocialHits = [];
        InvalidateSocialHits();
        if (nextListingRequest < listingRequestUntil) nextListingRequest = listingRequestUntil;
        listingRequestUntil = default;
        statusUntil = default;
        Status = ScanStatus = reason;
        listings.Clear();
        while (incoming.TryDequeue(out _)) { }
    }
}
