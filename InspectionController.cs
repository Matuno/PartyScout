using Dalamud.Game.ClientState.Conditions;
using PartyScout.Core;

namespace PartyScout;

public sealed partial class Plugin
{
    private readonly PartyPreview preview;
    private readonly PlayerLookups lookups = new();
    private readonly Dictionary<(ulong Id, string Name, string World, byte Job, uint Duty), MemberData> memberData = [];
    private readonly Dictionary<ulong, DateTimeOffset> nameAttempts = [];
    private Credentials credentials = new();
    private CancellationTokenSource? lookupCancellation;
    private Task? lookupTask;
    private int inspectionGeneration;
    private ulong selectedListing;
    private (Listing Listing, NativeDetailWindow? Source, DateTimeOffset Until)? queuedInspection;
    private Listing? nativeInspectionPending;
    private NativeDetailWindow? capturedDetail;
    private DateTimeOffset nativeInspectionUntil;
    private readonly CurrentPartyContext partyContext = new();
    private uint? loadedDuty;
    private Listing? lastNativeListing;
    private DateTimeOffset lastNativeSeen;
    private DateTimeOffset partyReadyAt, nextPartyRead, nextSocialRead, nextNearbyRead, nextCollection, progressRetry, parsesRetry;
    private readonly Dictionary<uint, string> englishDuties;
    private readonly Dictionary<ulong, SocialPerson> socialPeople = [];
    internal PartyDetail? CurrentParty { get; private set; }
    internal PartyDetail? NativeParty => View.Detail is { } window && capturedDetail == window
        ? preview.Parties.GetValueOrDefault(window.ListingId) : null;
    private PartyDetail? Inspected => Collected(selectedListing);
    internal bool LookupBusy => lookupTask is { IsCompleted: false };
    internal string LookupStatus { get; private set; } = "Collecting matched parties in the background.";
    internal string CredentialStatus { get; private set; } = "";
    private string nativeSocialStatus = "Social rosters have not been read.";
    internal string SocialRosterStatus => nativeSocialStatus + (Settings.WatchFreeCompany ? " · " + companyStatus : "");
    internal bool HasTomestone => credentials.HasTomestone;
    internal bool HasFFLogs => credentials.HasFFLogs;
    internal string CollectionDiagnostics => $"Collected parties: {preview.Parties.Count} · Data rows: {memberData.Count} · Nearby contacts in parties: {NearbyContacts.Length}\n{LookupStatus}\n{ScanStatus}";
    internal PartyDetail? Collected(ulong id)
    {
        var detail = preview.Parties.GetValueOrDefault(id);
        var latest = ObservedListing(id);
        return detail is not null && latest is not null && !Inspection.RosterMatches(latest, detail.Recruitment) ? null : detail;
    }
    internal MemberData? DataFor(PreviewMember member, uint duty) => memberData.GetValueOrDefault(Inspection.MemberKey(member, duty));
    internal SocialKind Relation(PreviewMember member) => Social.Match(member, socialPeople, Settings, companyRoster);

    internal void Inspect(Listing listing)
    {
        var now = DateTimeOffset.UtcNow;
        if (!Running || !CanUseNativeFinder() || windows.EditingSetup || ObservedListing(listing.Id) is not { } latest ||
            latest.Private || latest.Expires <= now || !Social.SameListing(listing, latest) || Settings.IsRecruiterHidden(latest.Leader, now))
        {
            ActionStatus("Select a current Party Finder listing to inspect.");
            return;
        }
        queuedInspection = null;
        if (View.Detail?.ListingId == listing.Id) return;
        if (nativeInspectionPending is not null)
        {
            ActionStatus("Party Finder is opening a listing.");
            return;
        }
        if (NativeRefreshPending)
        {
            if (native.UiBusy(allowFinder: true, allowDetail: View.Detail?.ListingId ?? 0))
                ActionStatus("Close the current game menu to open this listing.");
            else
            {
                queuedInspection = (latest, View.Detail, now.AddSeconds(8));
                ActionStatus("Waiting for the current Party Finder request…");
            }
            return;
        }
        if (!native.OpenListing(listing.Id, View.Detail))
        {
            ActionStatus("Party Finder is busy. Close the current game menu and try again.");
            return;
        }
        if (selectedListing != listing.Id) CancelLookups();
        selectedListing = listing.Id;
        nativeInspectionPending = latest;
        nativeInspectionUntil = now.AddSeconds(8);
        nextCollection = default;
        ActionStatus("Opening the selected listing in Party Finder…");
    }

    private void TickQueuedInspection(DateTimeOffset now)
    {
        if (queuedInspection is not { } waiting) return;
        if (waiting.Source != View.Detail || now >= waiting.Until)
        {
            queuedInspection = null;
            ActionStatus("Party Finder changed. Select the listing again.");
            return;
        }
        if (NativeRefreshPending) return;
        queuedInspection = null;
        Inspect(waiting.Listing);
    }

    private bool PartyReady => client.IsLoggedIn && player.IsLoaded &&
        !conditions.Any(ConditionFlag.BetweenAreas, ConditionFlag.BetweenAreas51, ConditionFlag.LoggingOut);

    private void ObserveCurrentParty(PartySnapshot previous, DateTimeOffset now, uint duty)
    {
        if (!client.IsLoggedIn)
        {
            if (CurrentParty is not null && !Running) CancelLookups(clearCache: true);
            partyContext.Clear(); lastNativeListing = null; CurrentParty = null;
            loadedDuty = 0; partyReadyAt = nextPartyRead = default; windows.DismissDutyParty();
            return;
        }
        if (!PartyReady) { partyReadyAt = now.AddSeconds(1); return; }
        var party = View.Party;
        var dutyChanged = loadedDuty != duty;
        if (now < partyReadyAt || now < nextPartyRead && !dutyChanged &&
            previous.InParty == party.InParty && previous.PartyId == party.PartyId && previous.Leader == party.Leader) return;
        nextPartyRead = now.AddSeconds(1);

        PreviewMember[] members = party.InParty ? native.CurrentMembers() : [];
        if (party.InParty && members.Length == 0) return;
        for (var i = 0; i < members.Length; i++)
        {
            var member = members[i];
            preview.Remember(member.Id, member.Name, member.WorldId);
            members[i] = preview.Resolve(member);
        }
        // Entering or leaving an instance can re-key the same group.
        var sameParty = dutyChanged && CurrentParty is { } cached && members.Any(member =>
            member.Id != 0 && member.Id != player.ContentId && cached.Members.Any(old => old.Id == member.Id));

        if (lastNativeListing is not null && now - lastNativeSeen > TimeSpan.FromMinutes(2)) lastNativeListing = null;
        var previousRecruiter = partyContext.Recruitment?.Leader;
        var leader = party.Leader;
        var candidate = leader == 0 ? null : lastNativeListing is { } manual && manual.Leader == leader ? manual :
            listings.Values.FirstOrDefault(l => l.Leader == leader && l.Fresh(now)) ??
            preview.Parties.Values.Select(p => p.Recruitment).FirstOrDefault(l => l is not null && l.Leader == leader && l.Fresh(now));
        if (partyContext.Observe(party.InParty, party.PartyId, leader, candidate, sameParty))
        {
            if (lastNativeListing?.Leader == previous.Leader || lastNativeListing?.Leader == previousRecruiter) lastNativeListing = null;
            CurrentParty = null; windows.DismissDutyParty();
        }
        if (party.InParty)
        {
            partyContext.RememberDuty(duty);
            if (CurrentParty is { } prior)
                for (var i = 0; i < members.Length; i++)
                {
                    var member = members[i];
                    if (member.Id != 0 && (!member.Resolved || member.Job == 0) && prior.Members.FirstOrDefault(old => old.Id == member.Id) is { } old)
                        members[i] = (member.Resolved ? member : old) with { Slot = member.Slot, Job = member.Job == 0 ? old.Job : member.Job };
                }
            var snapshot = partyContext.Recruitment;
            var recruitment = CurrentListing is { } listing && snapshot?.ListingId == listing.Id ? listing : null;
            CurrentParty = new PartyDetail(0, partyContext.Duty, snapshot?.Description ?? "", members)
                { Recruitment = recruitment, Collected = now };
        }
        if (dutyChanged)
        {
            var enteredDuty = loadedDuty.HasValue && duty != 0;
            loadedDuty = duty;
            windows.DismissDutyParty();
            if (enteredDuty && CurrentParty is not null) windows.ShowDutyParty();
        }
    }
    private void CaptureManualDetail(DateTimeOffset now)
    {
        var window = View.Detail;
        if (window != capturedDetail)
        {
            if (capturedDetail is { } previous)
            {
                if (LookupBusy) CancelLookups();
                if (listings.TryGetValue(previous.ListingId, out var summary)) preview.ObserveListing(summary);
            }
            capturedDetail = null;
            if (window is not null && !Settings.IsRecruiterHidden(listings.GetValueOrDefault(window.ListingId)?.Leader ?? 0, now) &&
                native.ReadDetail(window, now) is { Recruitment: { } recruitment } detail &&
                !Settings.IsRecruiterHidden(recruitment.Leader, now))
            {
                if (LookupBusy && selectedListing != window.ListingId) CancelLookups();
                detail = WithSummaryDuty(detail);
                preview.Store(detail);
                lastNativeListing = detail.Recruitment;
                lastNativeSeen = now;
                capturedDetail = window;
                selectedListing = window.ListingId;
                InvalidateSocialHits();
            }
        }

        if (nativeInspectionPending is not { } pending) return;
        if (NativeParty?.Recruitment is { } visible && Social.SameListing(pending, visible))
        {
            nativeInspectionPending = null;
            statusUntil = default;
        }
        else if (now >= nativeInspectionUntil || pending.Expires <= now)
        {
            nativeInspectionPending = null;
            ActionStatus("Party Finder did not open the selected listing.");
        }
    }

    private PartyDetail WithSummaryDuty(PartyDetail detail) => detail.Recruitment is { } recruitment &&
        listings.TryGetValue(detail.Id, out var summary) && Social.SameListing(summary, recruitment)
            ? detail with { Duty = summary.IsDuty ? summary.Duty : 0, Recruitment = recruitment with { IsDuty = summary.IsDuty } }
            : detail;

    private void CollectManualWhenIdle(DateTimeOffset now)
    {
        if (!PartyReady || now < nextCollection) return;
        nextCollection = now.AddSeconds(1);
        if (SafeToMonitor()) CaptureManualDetail(now);
        CollectMemberNames(now);
        if (NativeParty is { } detail)
        {
            CollectNearby(now);
            StartLookup(detail, now);
        }
        else if (windows.PartyOpen && CurrentParty is { } party) StartLookup(party, now);
        preview.Tick(now, capturedDetail?.ListingId ?? 0);
        PruneMemberData(now);
    }

    private void CancelLookups(bool clearCache = false, bool keepPartyData = false)
    {
        inspectionGeneration++;
        lookupCancellation?.Cancel(); lookupCancellation?.Dispose(); lookupCancellation = null;
        if (clearCache)
        {
            memberLookup.Cancel();
            nameAttempts.Clear();
            queuedInspection = null;
            nativeInspectionPending = null;
            if (keepPartyData && CurrentParty is { } party)
            {
                var partyKeys = party.Members.Select(member => Inspection.MemberKey(member, 0)).Select(key => (key.Id, key.Name, key.World)).ToHashSet();
                foreach (var key in memberData.Keys.Where(key => !partyKeys.Contains((key.Id, key.Name, key.World))).ToArray()) memberData.Remove(key);
            }
            else memberData.Clear();
            selectedListing = 0;
            socialPeople.Clear(); progressRetry = parsesRetry = default; nextSocialRead = nextNearbyRead = nextCollection = default;
            if (lookupTask is { IsCompleted: false } worker)
                lookupTask = worker.ContinueWith(_ => lookups.Clear(), CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            else lookups.Clear();
        }
        LookupStatus = "Waiting for available party data.";
    }
    private void CollectNearby(DateTimeOffset now)
    {
        if (now < nextNearbyRead) return;
        nextNearbyRead = now.AddSeconds(2);
        var unresolved = preview.Parties.Values.SelectMany(detail => detail.Members)
            .Where(member => !member.Resolved && member.Id != 0).Select(member => member.Id).ToHashSet();
        if (unresolved.Count == 0 && !ContactActive) return;
        var found = new List<PreviewMember>();
        foreach (var nearby in native.ReadNearby(unresolved, ContactActive))
        {
            if (unresolved.Contains(nearby.Id)) preview.Remember(nearby.Id, nearby.Name, nearby.World);
            if (!nearby.InParty) continue;
            var member = preview.Resolve(new PreviewMember(nearby.Id, 0, nearby.Name) { WorldId = nearby.World });
            if (Relation(member) != SocialKind.None) found.Add(member);
        }
        NearbyContacts = found.DistinctBy(member => member.Id).OrderBy(member => member.Name).ToArray();
    }

    private void Collect(DateTimeOffset now)
    {
        if (now < nextCollection) return;
        nextCollection = now.AddSeconds(1);
        if ((!ContactActive || !Settings.WatchFreeCompany) && CompanyBusy) CancelCompanyLookup();
        if (ContactActive && now >= nextSocialRead)
        {
            nextSocialRead = now.AddSeconds(10);
            var roster = native.ReadSocial(); socialPeople.Clear();
            foreach (var person in roster.People)
            {
                socialPeople[person.Id] = socialPeople.TryGetValue(person.Id, out var prior) ? person with { Kind = prior.Kind | person.Kind } : person;
                preview.Remember(person.Id, person.Name, person.World);
            }
            var fcCount = roster.People.Count(p => p.Kind == SocialKind.FreeCompany);
            nativeSocialStatus = $"Friends {roster.People.Count(p => p.Kind == SocialKind.Friend)} · " +
                (roster.FreeCompanyVerified ? $"FC native {fcCount}/{(roster.FreeCompanyTotal > 0 ? roster.FreeCompanyTotal.ToString() : "?")}" : "FC native unavailable");
            UpdateCompanyRoster(now, roster.FreeCompanyId);
            InvalidateSocialHits();
        }
        CaptureManualDetail(now);
        CollectNearby(now);
        CollectMemberNames(now);
        preview.Tick(now, capturedDetail?.ListingId ?? 0);
        if (!LookupBusy && (HasTomestone || HasFFLogs))
        {
            var manual = NativeParty;
            var listed = DisplayedListings().Where(listing => listing.Fresh(now) && listing.Id != manual?.Id)
                .Select(listing => Collected(listing.Id)).OfType<PartyDetail>();
            var inView = new[] { manual, windows.PartyOpen ? CurrentParty : null }.OfType<PartyDetail>()
                .Concat(listed.Where(detail => windows.VisibleListings.Contains(detail.Id)));
            var other = new[] { windows.PartyOpen ? null : CurrentParty }.OfType<PartyDetail>()
                .Concat(listed.Where(detail => !windows.VisibleListings.Contains(detail.Id)));
            foreach (var detail in Inspection.LookupBatches(inView).Concat(Inspection.LookupBatches(other)))
                if (StartLookup(detail, now)) break;
        }
        PruneMemberData(now);
    }

    private void PruneMemberData(DateTimeOffset now)
    {
        foreach (var key in memberData.Where(kv => now - (kv.Value.ProgressAt > kv.Value.ParsesAt ? kv.Value.ProgressAt : kv.Value.ParsesAt) > TimeSpan.FromMinutes(10)).Select(kv => kv.Key).ToArray()) memberData.Remove(key);
    }

    private void CollectMemberNames(DateTimeOffset now)
    {
        if (memberLookup.Take() is { } identity)
        {
            preview.Remember(identity.Id, identity.Name, identity.World);
            InvalidateSocialHits();
            if (Settings.Debug) log.Debug("Party Scout resolved a roster member. Cached names: {Count}.", preview.CachedNames);
        }
        if (!memberLookup.Ready(now) || !SafeToMonitor() || !native.CanLookupMember()) return;

        PartyDetail[] viewed = NativeParty is { } manual ? [manual] : [];
        var matched = Running ? DisplayedListings().Where(listing => listing.Fresh(now)).Select(listing => Collected(listing.Id)).OfType<PartyDetail>()
            .OrderByDescending(detail => windows.VisibleListings.Contains(detail.Id)) : Enumerable.Empty<PartyDetail>();
        var contacts = Running && ContactActive && (Settings.CustomFriends.Count > 0 || Settings.WatchFreeCompany && companyRoster.Count > 0)
            ? preview.Parties.Values.Where(detail => detail.Recruitment is { } listing && listing.Fresh(now)) : [];
        var member = viewed.Concat(matched).Concat(contacts).DistinctBy(detail => detail.Id)
            .Where(detail => detail.Recruitment is { Private: false, Parties: 1 } listing &&
                listing.Expires > now && !Settings.IsRecruiterHidden(listing.Leader, now))
            .SelectMany(detail => detail.Members)
            .FirstOrDefault(candidate => candidate.Id != 0 && candidate.Id != player.ContentId && !preview.Resolve(candidate).Resolved &&
                (!nameAttempts.TryGetValue(candidate.Id, out var tried) || now - tried >= TimeSpan.FromMinutes(5)));
        if (member is null || !scanErrors.Enable() || !memberLookup.Request(member.Id, now)) return;
        if (nameAttempts.Count >= 1000 && !nameAttempts.ContainsKey(member.Id))
            nameAttempts.Remove(nameAttempts.MinBy(entry => entry.Value).Key);
        nameAttempts[member.Id] = now;
    }
    private MemberData EnsureData(PreviewMember member, uint duty)
    {
        var key = Inspection.MemberKey(member, duty);
        if (!memberData.TryGetValue(key, out var data))
        {
            if (memberData.Count >= 4096) memberData.Remove(memberData.MinBy(kv => kv.Value.ProgressAt > kv.Value.ParsesAt ? kv.Value.ProgressAt : kv.Value.ParsesAt).Key);
            memberData[key] = data = new();
        }
        return data;
    }
    private bool StartLookup(PartyDetail detail, DateTimeOffset now)
    {
        if (LookupBusy || !HasTomestone && !HasFFLogs) return false;
        var duty = englishDuties.GetValueOrDefault(detail.Duty) ?? "";
        var members = detail.Members.Where(m => m.Resolved).ToArray();
        bool Due(DateTimeOffset at, string? error) => now - at >= TimeSpan.FromMinutes(error is null ? 5 : 1);
        var progressMembers = duty.Length > 0 && HasTomestone && now >= progressRetry ? members.Where(m =>
        {
            var data = EnsureData(m, detail.Duty);
            return Due(data.ProgressAt, data.ProgressError ?? (data.Progress?.LookupFailed == true ? "Incomplete" : null));
        }).Take(8).ToArray() : [];
        var parseMembers = HasFFLogs && now >= parsesRetry ? members.Where(m =>
        {
            if (m.Region.Length == 0) return false;
            var data = EnsureData(m, detail.Duty);
            return Due(data.ParsesAt, data.ParseError ?? (data.Parses?.Any(p => p.Failed || p.LatestZoneFailed) == true ? "Unavailable" : null));
        }).Take(8).ToArray() : [];
        if (progressMembers.Length == 0 && parseMembers.Length == 0) return false;
        var creds = credentials; var generation = inspectionGeneration;
        lookupCancellation?.Dispose(); lookupCancellation = new(); var ct = lookupCancellation.Token;
        LookupStatus = "Pre-collecting public duty statistics…";
        void Apply(PreviewMember member, Action<MemberData> update) => Post(() =>
        { if (generation == inspectionGeneration && !ct.IsCancellationRequested) update(EnsureData(member, detail.Duty)); });
        lookupTask = Task.Run(async () =>
        {
            try
            {
                var progressIncomplete = 0;
                async Task<bool> ProgressMember(PreviewMember member)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        var result = await lookups.Tomestone(member, duty, creds, ct).ConfigureAwait(false);
                        Apply(member, data => { data.Progress = result; data.ProgressError = null; data.ProgressAt = DateTimeOffset.UtcNow; });
                        if (result.LookupFailed)
                        {
                            if (Interlocked.Exchange(ref progressIncomplete, 1) == 0)
                                Post(() => { if (generation == inspectionGeneration) progressRetry = DateTimeOffset.UtcNow.AddMinutes(1); });
                        }
                        return false;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        Interlocked.Exchange(ref progressIncomplete, 1);
                        var message = LookupError(ex);
                        Apply(member, data => { data.ProgressError = message; data.ProgressAt = DateTimeOffset.UtcNow; });
                        if (ex is InvalidOperationException)
                        { Post(() => { if (generation == inspectionGeneration) progressRetry = DateTimeOffset.UtcNow.AddMinutes(1); }); return true; }
                        return false;
                    }
                }
                async Task Progress()
                {
                    foreach (var batch in progressMembers.Chunk(4))
                        if ((await Task.WhenAll(batch.Select(ProgressMember)).ConfigureAwait(false)).Any(stop => stop)) break;
                }
                async Task Parses()
                {
                    if (parseMembers.Length == 0) return;
                    try
                    {
                        var result = await lookups.FFLogs(parseMembers, duty, creds, ct).ConfigureAwait(false);
                        foreach (var member in parseMembers)
                            Apply(member, data =>
                            {
                                data.Parses = result.GetValueOrDefault(member);
                                data.ParseError = data.Parses?.All(p => p.Failed) == true ? "FFLogs lookup unavailable; retrying later." : null;
                                data.ParsesAt = DateTimeOffset.UtcNow;
                            });
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        var message = LookupError(ex);
                        foreach (var member in parseMembers) Apply(member, data => { data.ParseError = message; data.ParsesAt = DateTimeOffset.UtcNow; });
                        Post(() => { if (generation == inspectionGeneration) parsesRetry = DateTimeOffset.UtcNow.AddMinutes(1); });
                    }
                }
                await Task.WhenAll(Progress(), Parses()).ConfigureAwait(false);
                Post(() => { if (generation == inspectionGeneration) LookupStatus = progressIncomplete != 0 ? "Some public duty data is unavailable; retrying later." : "Public duty data cached · private or missing records stay unavailable."; });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch { Post(() => { if (generation == inspectionGeneration) LookupStatus = "Collection failed; it will retry later."; }); }
        });
        return true;
    }
    private static string LookupError(Exception ex) => ex is InvalidOperationException ? ex.Message
        : ex is OperationCanceledException ? "Provider timed out; retrying later." : "Provider unavailable; retrying later.";
    internal void SaveCredentials(Credentials entered)
    {
        try
        {
            var next = new Credentials(entered.Tomestone.Trim().Length > 0 ? entered.Tomestone.Trim() : credentials.Tomestone,
                entered.ClientId.Trim().Length > 0 ? entered.ClientId.Trim() : credentials.ClientId,
                entered.ClientSecret.Trim().Length > 0 ? entered.ClientSecret.Trim() : credentials.ClientSecret).Validated();
            Settings.TomestoneApiKey = next.Tomestone; Settings.FFLogsClientId = next.ClientId; Settings.FFLogsClientSecret = next.ClientSecret;
            credentials = next; CancelLookups(true); Save(); CredentialStatus = SaveError is null ? "Credentials saved." : "Credentials updated; retry saving settings.";
        }
        catch { CredentialStatus = "Invalid credential format. Existing credentials were kept."; }
    }
    internal void ImportCredentials()
    {
        try
        {
            var imported = Credentials.Import(Path.Combine(pi.ConfigFile.DirectoryName!, "PassportCheckerReborn.json"));
            if (!imported.HasTomestone && !imported.HasFFLogs) { CredentialStatus = "No configured credentials found in Passport Checker Reborn."; return; }
            SaveCredentials(imported);
        }
        catch { CredentialStatus = "Could not read Passport Checker Reborn's settings. Enter credentials below."; }
    }
    internal void ForgetCredentials()
    {
        credentials = new(); Settings.TomestoneApiKey = Settings.FFLogsClientId = Settings.FFLogsClientSecret = "";
        CancelLookups(true); Save(); CredentialStatus = "Saved credentials removed from Party Scout.";
    }
}
