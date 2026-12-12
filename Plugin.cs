using System.Collections.Concurrent;
using System.Numerics;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Command;
using Dalamud.Game.Gui.PartyFinder.Types;
using Dalamud.Game;
using Dalamud.Interface;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;
using PartyScout.Core;
using Action = System.Action;
using DutyCategory = PartyScout.Core.DutyCategory;
using Role = PartyScout.Core.Role;

namespace PartyScout;

public sealed partial class Plugin : IDalamudPlugin
{
    private readonly object sync = new();
    private readonly IDalamudPluginInterface pi;
    private readonly IFramework framework;
    private readonly IClientState client;
    private readonly IPlayerState player;
    private readonly ICondition conditions;
    private readonly IDutyState dutyState;
    private readonly IPartyFinderGui pf;
    private readonly ICommandManager commands;
    private readonly IPluginLog log;
    private readonly NativePartyFinder native;
    private readonly RemoteRosterCapture remoteRosters;
    private readonly RemoteListingRefresh remoteListings;
    private readonly PublicMemberLookup memberLookup;
    private readonly ScanErrors scanErrors;
    internal bool MemberNamePending(ulong id) => memberLookup.IsPending(id);
    internal ITextureProvider Textures { get; }
    internal (ushort Id, string Name)[] WorldChoices { get; }
    private readonly ScoutWindows windows;
    private readonly ConcurrentQueue<Action> actions = new();
    private readonly ConcurrentQueue<(Listing Listing, int Generation, bool FinalSegment)> incoming = new();
    private readonly Dictionary<ulong, Listing> listings = [];
    private readonly ICallGateProvider<string> listTests;
    private readonly ICallGateProvider<string, string> runTests;
    private readonly string assemblyHash;
    private readonly Dictionary<uint, int> dutySizes;
    private readonly Dictionary<uint, string> jobNames;
    private readonly Dictionary<uint, string> dutyNames;
    private ListingFilter filter;
    private DateTimeOffset nextEvaluation, statusUntil;
    private volatile bool active, contactActive, disposed;
    private int watchGeneration;

    internal Configuration Settings { get; }
    internal bool Active { get => active; private set => active = value; }
    internal bool ContactActive => contactActive;
    internal bool TimedOffers { get; private set; }
    internal AlertState Alert { get; } = new();
    internal MatchBanners Banners { get; } = new();
    internal Match[] Matches { get; private set; } = [];
    internal Match[] OverviewMatches { get; private set; } = [];
    internal Listing[] OverviewListings { get; private set; } = [];
    internal Listing? CurrentListing { get; private set; }
    private static readonly NativeView NoView = new(false, Vector2.Zero, Vector2.Zero, new(false, 0, [], 0, false), 0);
    internal NativeView View { get; private set; } = NoView;
    internal string Status { get; private set; } = "Open Party Scout to start watching.";
    internal string? SaveError { get; private set; }
    internal string? FilterError => filter.Error;
    internal string? FilterErrorFor(SearchProfile profile) => filter.ErrorFor(profile);
    internal DateTimeOffset LastRefresh { get; private set; }
    internal string? ActionMessage => monitoringSuspended || DateTimeOffset.UtcNow < statusUntil ? Status : null;
    internal bool NativeMenuInUse { get; private set; }
    internal bool UsesJobPreferences => filter.UsesJobPreferences;
    internal string ScoreUnit => UsesJobPreferences ? "fit" : "pts";
    internal double? CurrentScore => View.Party.InParty ? filter.CurrentRank(View.Party.Jobs, View.CurrentJob, partyContext.Duty) : -1;
    internal (uint Id, string Name, Role Role)[] JobChoices { get; }
    internal DutyChoice[] DutyChoices { get; }
    internal IGrouping<DutyCategory, DutyChoice>[] DutyGroups { get; }

    public Plugin(IDalamudPluginInterface pluginInterface, IFramework framework, IClientState clientState,
        ICondition condition, IPartyFinderGui partyFinder, ICommandManager commandManager, IPluginLog log,
        IGameGui gui, IPartyList party, IPlayerState player, IObjectTable objects, IDataManager data, ITextureProvider textures,
        IDutyState dutyState, ISigScanner scanner, IGameInteropProvider interop)
    {
        pi = pluginInterface; this.framework = framework; client = clientState; this.player = player; conditions = condition; pf = partyFinder;
        commands = commandManager; this.log = log;
        this.dutyState = dutyState;
        Textures = textures;
        Settings = pi.GetPluginConfig() as Configuration ?? new Configuration();
        var migrate = Settings.Version < Configuration.CurrentVersion || Settings.Profiles is not { Count: > 0 } || Settings.CurrentPartyDuty != 0 ||
            Settings.WindowMode == RibbonMode.Half || Settings.OpenBetterMatch is null;
        Settings.CurrentPartyDuty = 0;
        Settings.Normalize(Settings.Version); Settings.Version = Configuration.CurrentVersion;
        RefreshFonts();
        dutySizes = data.GetExcelSheet<ContentFinderCondition>().Where(d => d.RowId > 0 && d.ContentMemberType.IsValid)
            .ToDictionary(d => d.RowId, d => ListingFilter.DutyCapacity(d.ContentMemberType.Value.MembersPerParty, d.ContentMemberType.Value.PartyCount));
        filter = new ListingFilter(Settings, dutySizes);
        if (migrate) Save();
        assemblyHash = HashAssembly(pi.AssemblyLocation);
        native = new NativePartyFinder(gui, party, player, objects);
        remoteRosters = new RemoteRosterCapture(framework, interop, scanner, log);
        remoteListings = new RemoteListingRefresh(framework, interop, scanner, log, ReceiveBackgroundListing);
        memberLookup = new PublicMemberLookup(framework, interop, log);
        scanErrors = new ScanErrors(framework, data, interop, log, SuppressFinderError,
            now => native.CanLookupMember() && memberLookup.SuppressError(now));
        try { credentials = new Credentials(Settings.TomestoneApiKey, Settings.FFLogsClientId, Settings.FFLogsClientSecret).Validated(); }
        catch { CredentialStatus = "Saved API credentials have an invalid format. Re-enter them in Settings."; }
        var worlds = data.GetExcelSheet<World>().ToDictionary(w => (ushort)w.RowId,
            w => (w.Name.ToString(), w.DataCenter.Value.Region.RowId switch { 1 => "JP", 2 or 7 => "NA", 3 => "EU", 4 => "OC", _ => "" }));
        WorldChoices = worlds.Where(w => w.Key > 0 && w.Value.Item1.Length > 0 && w.Value.Item2.Length > 0)
            .Select(w => (w.Key, w.Value.Item1)).OrderBy(w => w.Item2).ToArray();
        windows = new ScoutWindows(this);
        preview = new PartyPreview(id => worlds.TryGetValue(id, out var world) ? world : ("", ""));
        englishDuties = data.GetExcelSheet<ContentFinderCondition>(ClientLanguage.English)
            .Where(d => d.RowId > 0 && d.Name.ToString().Length > 0).ToDictionary(d => d.RowId, d => d.Name.ToString());
        var classJobs = data.GetExcelSheet<ClassJob>();
        jobNames = classJobs.Select(j => (j.RowId, Name: j.Abbreviation.ToString()))
            .Where(j => !string.IsNullOrWhiteSpace(j.Name)).ToDictionary(j => j.RowId, j => j.Name);
        JobChoices = Jobs.Rows.Select(id => classJobs.GetRow(id))
            .Select(j => (j.RowId, j.Abbreviation.ToString(), Jobs.RoleOf((byte)j.RowId)!.Value)).ToArray();
        var dutyCategories = data.GetExcelSheet<ContentUICategory>(ClientLanguage.English).ToDictionary(d => d.RowId, d => d.Name.ToString());
        var expansions = data.GetExcelSheet<ExVersion>().ToDictionary(d => d.RowId, d => d.Name.ToString());
        DutyChoices = DutyPicker.Order(data.GetExcelSheet<ContentFinderCondition>().Where(d => d.RowId > 0 && d.Name.ToString().Length > 0)
            .Select(d =>
            {
                var expansion = DutyPicker.Expansion(d.ContentType.RowId, d.Content.RowId, d.RequiredExVersion.RowId);
                var name = expansions.GetValueOrDefault(expansion);
                return new DutyChoice(d.RowId, d.Name.ToString(), d.HighEndDuty,
                    DutyPicker.Category(d.ContentType.RowId, dutyCategories.GetValueOrDefault(d.ContentUICategory.RowId) ?? "", d.HighEndDuty),
                    string.IsNullOrWhiteSpace(name) ? uint.MaxValue : expansion, string.IsNullOrWhiteSpace(name) ? "Other" : name);
            })).ToArray();
        DutyGroups = DutyChoices.GroupBy(d => d.Category).ToArray();
        dutyNames = DutyChoices.ToDictionary(duty => duty.Id, duty => duty.Name);
        listTests = pi.GetIpcProvider<string>("DalamudWorkspace.ListTests.v1.PartyScout");
        runTests = pi.GetIpcProvider<string, string>("DalamudWorkspace.RunTests.v1.PartyScout");
        listTests.RegisterFunc(() => JsonSerializer.Serialize(new[] { new { name = "smoke", readOnly = true, description = "Checks monitor state, native adapter and loaded assembly." } }));
        runTests.RegisterFunc(Smoke);
        commands.AddHandler("/partyscout", new CommandInfo(Command) { HelpMessage = "Open Party Scout. Subcommands: party, people, stop, settings." });
        pi.UiBuilder.Draw += Draw; pi.UiBuilder.OpenMainUi += OpenMain; pi.UiBuilder.OpenConfigUi += OpenSettings;
        framework.Update += Update;
    }

    internal void Post(Action action) { if (!disposed) actions.Enqueue(action); }
    private void Command(string command, string args) => Post(() =>
    {
        if (args.Trim().Equals("stop", StringComparison.OrdinalIgnoreCase)) Stop("Stopped.");
        else if (args.Trim().Equals("party", StringComparison.OrdinalIgnoreCase)) windows.OpenParty();
        else if (args.Trim().Equals("people", StringComparison.OrdinalIgnoreCase)) windows.OpenContacts();
        else if (args.Trim().Equals("settings", StringComparison.OrdinalIgnoreCase)) windows.ShowSettings();
        else Open();
    });
    private void OpenMain() => Post(Open);
    private void OpenSettings() => Post(() => windows.ShowSettings());
    internal void Open()
    {
        windows.MainOpen = true;
        if (Active) return;
        if (!SafeToMonitor()) { ActionStatus("Available when logged in, outside duties and combat."); return; }
        Active = true; TimedOffers = false;
        territory = client.TerritoryType;
        StartEngine();
        if (Settings.WatchFriends || Settings.WatchFreeCompany || Settings.CustomFriends.Count > 0) StartScan();
    }
    internal void ToggleMonitoring() { if (Active) Stop("Monitoring paused."); else Open(); }
    internal void OpenNativeFinder()
    {
        if (!CanUseNativeFinder() || NativeRefreshPending || nativeInspectionPending is not null || !native.Open())
        {
            ActionStatus("Party Finder is busy. Close the current menu or wait for the refresh.");
            return;
        }
        var until = DateTimeOffset.UtcNow.AddSeconds(1);
        queuedInspection = null;
        if (nextListingRequest < until) nextListingRequest = until;
    }
    internal void ToggleTimedOffers()
    {
        TimedOffers = Running && !TimedOffers;
        if (TimedOffers) return;
        Alert.Clear();
    }
    internal void Changed()
    {
        var preferred = filter.UsesJobPreferences;
        Settings.Normalize(); filter = new ListingFilter(Settings, dutySizes);
        if (preferred != filter.UsesJobPreferences) Alert.Reset();
        Save(); RebuildMatches(DateTimeOffset.UtcNow, announce: false); Alert.SuppressExisting(Matches);
    }
    internal void AlertsChanged()
    {
        if (!Settings.Alerts || !Settings.Toast) Banners.Hide();
        if (!TimedOffers) Alert.Clear();
        Save();
    }
    internal void HideRecruiter(Listing listing, bool indefinitely)
    {
        var now = DateTimeOffset.UtcNow;
        if (!Settings.HideRecruiter(listing, now, indefinitely)) return;
        if (Alert.Target?.Listing.Leader == listing.Leader) Alert.Clear();
        if (nativeInspectionPending?.Leader == listing.Leader) nativeInspectionPending = null;
        HiddenRecruitersChanged(now);
    }
    internal void UnhideRecruiter(ulong recruiter)
    {
        if (Settings.HiddenRecruiters.Remove(recruiter)) HiddenRecruitersChanged(DateTimeOffset.UtcNow);
    }
    private void HiddenRecruitersChanged(DateTimeOffset now)
    {
        InvalidateSocialHits();
        RebuildMatches(now);
        Save();
    }
    internal void Save()
    {
        Settings.PruneHiddenRecruiters(DateTimeOffset.UtcNow);
        try { pi.SavePluginConfig(Settings); SaveError = null; }
        catch (Exception ex) { SaveError = "Could not save settings. Changes remain in this session; retry in Settings."; log.Error(ex, "Party Scout configuration save failed."); }
    }
    internal string DutyName(Listing listing) => listing.IsDuty ? dutyNames.GetValueOrDefault(listing.Duty) ?? $"Duty {listing.Duty}" : "Other recruitment";
    internal string DutyLabel(uint duty) => duty == 0 ? "Select duty" : dutyNames.GetValueOrDefault(duty) ?? $"Duty {duty}";
    internal string JobNames(IEnumerable<uint> jobs) => string.Join(" / ", jobs.Select(id => jobNames.GetValueOrDefault(id) ?? "Unknown job"));
    internal void DismissAlert()
    {
        if (Banners.Current is { Count: 1 } banner && Alert.Target?.Listing.Id == banner.Listing.Id) Banners.Dismiss();
        Alert.Dismiss();
    }

    private void Receive(IPartyFinderListing l, IPartyFinderListingEventArgs args)
    {
        var generation = Volatile.Read(ref watchGeneration);
        if (disposed || !Running || incoming.Count >= 1000 || l.Id == 0 || l.SlotsAvailable is < 1 or > 48 || l.SlotsFilled > l.SlotsAvailable) return;
        var now = DateTimeOffset.UtcNow;
        var slots = l.Slots.Select(s => s.Accepting.Aggregate(0UL, (mask, flag) => mask | (ulong)flag)).ToArray();
        var search = (uint)l.SearchArea;
        incoming.Enqueue((new Listing(l.Id, l.ContentId, l.RawDuty, l.DutyType == DutyType.Normal,
            l.Description.TextValue, l.SlotsAvailable, l.SlotsFilled, l.RawJobsPresent.ToArray(), slots,
            (search & (1 << 5)) != 0, (search & (1 << 1)) != 0, l.Parties, l.MinimumItemLevel,
            now, now.AddSeconds(l.SecondsRemaining))
            { Host = l.Name.TextValue, HomeWorld = (ushort)l.HomeWorld.RowId, Objective = (byte)l.Objective, Conditions = (byte)l.Conditions,
                DutySettings = (byte)l.DutyFinderSettings, Loot = (byte)l.LootRules, Beginners = l.BeginnersWelcome }, generation, args.BatchNumber == 0));
    }

    private void ReceiveBackgroundListing(Listing listing)
    {
        var generation = Volatile.Read(ref watchGeneration);
        if (!disposed && Running && incoming.Count < 1000)
            incoming.Enqueue((listing, generation, false));
    }

    private bool InDuty => dutyState.ContentFinderCondition.RowId != 0 || dutyState.IsDutyStarted ||
        conditions.Any(ConditionFlag.BoundByDuty, ConditionFlag.BoundByDuty56, ConditionFlag.BoundByDuty95);
    private bool SafeToMonitor() => client.IsLoggedIn && player.IsLoaded && !client.IsPvP && !InDuty && !conditions.Any(ConditionFlag.InCombat,
        ConditionFlag.BetweenAreas, ConditionFlag.BetweenAreas51, ConditionFlag.LoggingOut) && !native.DutyPrompt;
    private bool CanUseNativeFinder() => SafeToMonitor() && !conditions.Any(ConditionFlag.Occupied, ConditionFlag.OccupiedInCutSceneEvent,
        ConditionFlag.WatchingCutscene, ConditionFlag.WatchingCutscene78, ConditionFlag.Crafting, ConditionFlag.Gathering);
    private bool SafeToJoin() => Running && CanUseNativeFinder() &&
        !conditions.Any(ConditionFlag.InDutyQueue, ConditionFlag.WaitingForDuty, ConditionFlag.WaitingForDutyFinder) && !View.Party.Alliance;

    private void Update(IFramework _)
    {
        lock (sync)
        {
            if (disposed) return;
            try
            {
                var previousParty = View.Party;
                var previousDetail = View.Detail;
                View = PartyReady ? native.Capture() : NoView;
                if (View.Detail != previousDetail) nextCollection = default;
                NativeMenuInUse = Running && (!PartyReady || native.UiBusy(allowFinder: true));
                var now = DateTimeOffset.UtcNow;
                ObserveCurrentParty(previousParty, now, client.IsLoggedIn ? dutyState.ContentFinderCondition.RowId : 0);
                if (Active && !previousParty.SameGroup(View.Party))
                {
                    Alert.Reset(); TimedOffers = false; Banners.Hide();
                }
                if (Active)
                {
                    var loggedIn = client.IsLoggedIn && !conditions[ConditionFlag.LoggingOut];
                    UpdateMonitoring(client.TerritoryType, loggedIn, loggedIn && InDuty, loggedIn && SafeToMonitor());
                }
                if (PartyReady && windows.DutyPreviewPending) windows.UpdateDutyPreview(now, NativePartyFinder.PullCountdownActive());
                if (Running) RefreshGearsets(now);
                while (actions.TryDequeue(out var action)) action();
                if (monitoringSuspended && !InDuty) return;
                if (!Running) { CollectManualWhenIdle(now); return; }
                TickListings(now);
                TickQueuedInspection(now);
                if (now >= nextEvaluation) { RebuildMatches(now); nextEvaluation = now.AddSeconds(1); }
                RefreshListings(now);
                TickRemoteRosters(now);
                Collect(now);
                if (windows.EditingSetup) { Alert.SuppressExisting(Matches); Banners.Hide(); }
                else UpdateAlert(now);
            }
            catch (Exception ex)
            {
                Stop("Stopped after an error. See /xllog for Party Scout details."); ActionStatus(Status); log.Error(ex, "Party Scout monitor stopped.");
            }
        }
    }
    private void RebuildMatches(DateTimeOffset now, bool announce = true)
    {
        foreach (var id in listings.Where(kv => !Social.ListingRecent(kv.Value, now)).Select(kv => kv.Key).ToArray()) listings.Remove(id);
        CurrentListing = View.Party.InParty && View.Party.Leader != 0 ? listings.Values.FirstOrDefault(l => l.Fresh(now) && l.Leader == View.Party.Leader) : null;
        Match[] Ordered(IEnumerable<Match> matches) => matches
            .OrderByDescending(m => m.Rank).ThenByDescending(m => m.Score).ThenByDescending(m => m.Listing.Filled).ThenBy(m => m.Listing.Id).ToArray();
        OverviewMatches = Active ? Ordered(listings.Values
            .Select(listing => filter.Evaluate(listing, now, retainRecent: true)).OfType<Match>()) : [];
        Matches = OverviewMatches.Where(match => match.Listing.Fresh(now)).ToArray();
        var notify = announce && Active && !windows.EditingSetup && Settings.Alerts && Settings.Toast;
        Banners.Observe(notify ? Matches : OverviewMatches, View.Party.InParty ? View.Party.Leader : 0, now, notify);
        OverviewListings = BrowseAll ? listings.Values.Where(listing => listing.Recent(now) && !Settings.IsRecruiterHidden(listing.Leader, now) && filter.InEnabledDuties(listing))
            .Select(listing => (Listing: listing, Score: Jobs.Score(listing.JobsPresent.Take(listing.Total), Settings)))
            .OrderByDescending(entry => UsesJobPreferences ? entry.Listing.Filled : entry.Score)
            .ThenByDescending(entry => entry.Score).ThenByDescending(entry => entry.Listing.Filled)
            .ThenBy(entry => entry.Listing.Id).Select(entry => entry.Listing).ToArray() : [];
    }
    private void UpdateAlert(DateTimeOffset now)
    {
        var changed = Alert.Update(Matches.Where(m => m.Listing.Leader != View.Party.Leader), CurrentScore,
            Active && (Settings.Alerts || TimedOffers),
            TimedOffers && SafeToJoin(), Settings.JoinDelay, now, View.CurrentJob, gearsetJobs);
        if (changed && Settings.Alerts && Settings.Sound && !NativeMenuInUse) NativePartyFinder.PlaySound(Settings.SoundId);
    }
    private void ActionStatus(string message) { Status = message; statusUntil = DateTimeOffset.UtcNow.AddSeconds(12); }
    private void Draw() { lock (sync) { if (!disposed) windows.Draw(); } }

    public void Dispose()
    {
        lock (sync) { disposed = true; Active = TimedOffers = contactActive = false; while (actions.TryDequeue(out _)) { } }
        framework.Update -= Update; pf.ReceiveListing -= Receive;
        scanErrors.Dispose();
        remoteListings.Dispose();
        remoteRosters.Dispose();
        memberLookup.Dispose();
        pi.UiBuilder.Draw -= Draw; pi.UiBuilder.OpenMainUi -= OpenMain; pi.UiBuilder.OpenConfigUi -= OpenSettings;
        bodyFont?.Dispose(); headingFont?.Dispose(); iconFont?.Dispose();
        commands.RemoveHandler("/partyscout"); runTests.UnregisterFunc(); listTests.UnregisterFunc();
        lookupCancellation?.Cancel(); companyCancellation?.Cancel();
        lookupTask?.GetAwaiter().GetResult(); companyTask?.GetAwaiter().GetResult(); lookupCancellation?.Dispose(); companyCancellation?.Dispose(); lookups.Clear(); lookups.Dispose();
    }
    private string Smoke(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > 32768) return "{\"ok\":false,\"error\":\"invalid-request\"}";
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("name", out var n) || n.ValueKind != JsonValueKind.String || n.GetString() != "smoke")
                return "{\"ok\":false,\"error\":\"unknown-test\"}";
        }
        catch (JsonException) { return "{\"ok\":false,\"error\":\"invalid-request\"}"; }
        string Capture()
        {
            lock (sync)
            {
                return JsonSerializer.Serialize(new { ok = !disposed && (!ContactActive || Active) && (!TimedOffers || Running) && (!Scanning || Running) && (!InDuty || !Running),
                    test = "smoke", assemblySha256 = assemblyHash, uiLibrary = typeof(DalamudUi.Material).Assembly.GetName().Name,
                    fontsReady = FontsReady, fontsFailed = FontsFailed, frameworkThread = framework.IsInFrameworkUpdateThread,
                    active = Active, monitoringSuspended, timedOffers = TimedOffers, nativeOpen = View.Open,
                    inspectionPending = queuedInspection is not null || nativeInspectionPending is not null, matches = Matches.Length, displayedMatches = OverviewMatches.Length,
                    cachedListings = listings.Count, browseAll = BrowseAll, scopedListings = OverviewListings.Length,
                    profiles = Settings.Profiles.Count, enabledProfiles = Settings.EnabledProfiles.Count(), searchGroups = Settings.Groups.Count,
                    highEndDuties = DutyChoices.Count(d => d.HighEnd), editingSetup = windows.EditingSetup,
                    inDuty = InDuty, partyWindowOpen = windows.PartyOpen, partyInCompanion = windows.PartyInCompanion, companionPage = windows.CompanionPage,
                    dutyPreview = windows.DutyPreviewPending, currentPartyDutyKnown = CurrentParty is { Duty: > 0 },
                    currentPartyDescriptionCaptured = partyContext.Recruitment is { Description.Length: > 0 },
                    nativeDetailObserved = NativeParty is not null, nativeRosterOpen = windows.NativeRosterOpen, cachedMemberNames = preview.CachedNames,
                    ribbonMode = windows.Mode.ToString(), design = Settings.Design.ToString(), mainOpen = windows.MainOpen, workspaceOpen = windows.WorkspaceOpen, theme = Settings.Theme.ToString(), bannerMatches = Banners.Current?.Count ?? 0, matchesWindowOpen = windows.MatchesOpen, searchesWindowOpen = windows.SearchesOpen,
                    previewMembers = Inspected?.Members.Length ?? 0, resolvedMembers = Inspected?.Members.Count(m => m.Resolved) ?? 0, lookupBusy = LookupBusy,
                    collectedParties = preview.Parties.Count, currentMembers = CurrentParty?.Members.Length ?? 0,
                    summaryRosters = preview.SummaryRosters, listingRequests = ListingRequests, scanning = Scanning, scanStatus = ScanStatus,
                    contactWatch = ContactActive, nearbyContactsInParties = NearbyContacts.Length, companyMembers = companyRoster.Count, companyBusy = CompanyBusy, companyStatus,
                    remoteRosterRequests = RemoteRosterRequests, remoteRostersCollected = RemoteRostersCollected,
                    backgroundRosterRepliesConsumed = remoteRosters.BackgroundRepliesConsumed,
                    backgroundListingRequests = remoteListings.Requests, backgroundListingBatches = remoteListings.Completions,
                    backgroundListingSegments = remoteListings.ConsumedSegments,
                    suppressedListingErrors = scanErrors.SuppressedListingErrors, suppressedPlateErrors = scanErrors.SuppressedPlateErrors,
                    memberNameRequests = memberLookup.Requests, memberNameReplies = memberLookup.Replies, memberNamesResolved = memberLookup.Resolved,
                    tomestoneConfigured = HasTomestone, ffLogsConfigured = HasFFLogs,
                filterValid = filter.Error is null, lastRefreshUtc = LastRefresh, debug = Settings.Debug });
            }
        }
        return framework.IsInFrameworkUpdateThread ? Capture() : framework.Run(Capture).WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
    }
    private static string HashAssembly(FileInfo file)
    {
        using var stream = File.OpenRead(file.FullName);
        using (var pe = new PEReader(stream, PEStreamOptions.LeaveOpen))
        {
            var metadata = pe.GetMetadataReader();
            if (metadata.GetGuid(metadata.GetModuleDefinition().Mvid) != typeof(Plugin).Assembly.ManifestModule.ModuleVersionId)
                throw new InvalidOperationException("Loaded Party Scout differs from registered DLL.");
        }
        stream.Position = 0; return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
