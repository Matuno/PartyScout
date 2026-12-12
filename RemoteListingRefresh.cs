using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Dalamud.Game.Gui.PartyFinder.Types;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Network;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Info;
using PartyScout.Core;

namespace PartyScout;

internal sealed unsafe class RemoteListingRefresh(IFramework framework, IGameInteropProvider interop, ISigScanner scanner,
    IPluginLog log, Action<Listing> acceptListing) : IDisposable
{
    private const string SendSignature =
        "48 89 5C 24 18 55 56 57 48 8D AC 24 40 F1 FF FF 48 81 EC C0 0F 00 00 48 8B 05 ?? ?? ?? ?? " +
        "48 33 C4 48 89 85 B0 0E 00 00 48 8B D9 0F BF F2 48 8B 0D";
    private const uint UnlabelledResult = 0x8000_0000;
    private static readonly ulong SupportedJobs = Enum.GetValues<JobFlags>().Aggregate(0UL, (mask, job) => mask | (ulong)job);

    // The stock queries copy these bytes into their request. The rest of the proxy can stay zeroed.
    [InlineArray(0x44)]
    private struct SearchCriteria
    {
        private byte value;
    }

    [StructLayout(LayoutKind.Explicit, Size = 0x1a58)]
    private struct SearchProxy
    {
        [FieldOffset(0x440)] internal SearchCriteria Criteria;
        [FieldOffset(0x48d)] internal byte Pending;
        [FieldOffset(0x1a50)] internal ushort NextQuery;
        [FieldOffset(0x1a52)] internal ushort LastQuery;
    }

    private readonly ListingRefreshRequests requests = new();
    private delegate* unmanaged<InfoProxyCrossRealm*, short, byte> send;
    private Hook<InfoProxyCrossRealm.Delegates.ReceiveListing>? receive;
    private SearchCriteria? lastPublicSearch;
    private bool unavailable;
    private volatile bool disposed;

    internal int Requests { get; private set; }
    internal int Completions { get; private set; }
    internal int ConsumedSegments { get; private set; }

    private void Enable()
    {
        if (receive is not null || unavailable) return;
        try
        {
            if (sizeof(SearchProxy) != sizeof(InfoProxyCrossRealm) || !scanner.TryScanText(SendSignature, out var address))
                throw new InvalidOperationException();
            send = (delegate* unmanaged<InfoProxyCrossRealm*, short, byte>)address;
            receive = interop.HookFromAddress<InfoProxyCrossRealm.Delegates.ReceiveListing>(
                InfoProxyCrossRealm.Addresses.ReceiveListing.Value, OnListing);
            receive.Enable();
        }
        catch
        {
            unavailable = true;
            receive?.Dispose();
            log.Warning("Party Scout could not enable independent listing refreshes on this client.");
        }
    }

    internal ListingRefreshPath Path()
    {
        Enable();
        if (unavailable || disposed) return ListingRefreshPath.Native;
        var agent = AgentLookingForGroup.Instance();
        var source = agent == null ? null : (SearchProxy*)agent->InfoProxyCrossRealm;
        if (source == null || source->Pending != 0) return ListingRefreshPath.Wait;
        if (agent->SearchAreaTab < 2 && (source->NextQuery != 0 || source->LastQuery != 0) && source->Criteria[0x1b] is 0 or 8)
            lastPublicSearch = source->Criteria;
        if (lastPublicSearch is null) return ListingRefreshPath.Native;
        return requests.CanSend ? ListingRefreshPath.Independent : ListingRefreshPath.Wait;
    }

    internal bool Request()
    {
        var agent = AgentLookingForGroup.Instance();
        var source = agent == null ? null : (SearchProxy*)agent->InfoProxyCrossRealm;
        if (source == null || source->Pending != 0 || lastPublicSearch is not { } criteria ||
            requests.Begin(source->NextQuery) is not { } id) return false;

        // The native sender mutates its proxy argument. Give it only the copied criteria and an owned query ID.
        var scratch = new SearchProxy { Criteria = criteria, NextQuery = id };
        if (send((InfoProxyCrossRealm*)&scratch, 0) == 0)
        {
            requests.Remove(id);
            return false;
        }
        Requests++;
        return true;
    }

    internal bool TakeCompleted() => requests.TakeCompleted();

    internal void Cancel(bool clearSearch = false)
    {
        requests.Cancel();
        if (clearSearch) lastPublicSearch = null;
    }

    private void OnListing(InfoProxyCrossRealm* proxy, ServerIpcSegment<CrossRealmListingSegmentPacket>* packet)
    {
        var original = receive!.OriginalDisposeSafe;
        if (disposed || !framework.IsInFrameworkUpdateThread || proxy == null || packet == null)
        {
            original(proxy, packet);
            return;
        }

        var source = (SearchProxy*)proxy;
        var id = *(uint*)&packet->Payload;
        if (id == UnlabelledResult && requests.HasOutstanding && source->Pending == 0)
            return;
        if (!requests.Owns(id))
        {
            original(proxy, packet);
            return;
        }
        if (source->Pending != 0 && id == source->LastQuery)
        {
            requests.Remove((ushort)id);
            original(proxy, packet);
            return;
        }

        ConsumedSegments++;
        var final = packet->Payload.SegmentIndex == 0;
        if (!requests.Observe((ushort)id, final)) return;
        if (final) Completions++;
        var now = DateTimeOffset.UtcNow;
        foreach (ref var row in packet->Payload.Entries)
        {
            if (row.ListingId == 0 || row.TotalSlots is < 1 or > 48 || row.SlotsFilled > row.TotalSlots ||
                (row.JoinConditionFlags & (1 << 1)) != 0) continue;
            try
            {
                var slots = row.SlotFlags.ToArray();
                for (var i = 0; i < slots.Length; i++) slots[i] &= SupportedJobs;
                acceptListing(new Listing(row.ListingId, row.ContentId, row.Duty, row.DutyType == (ushort)DutyType.Normal,
                    SeString.Parse(row.Description).TextValue, row.TotalSlots, row.SlotsFilled, row.JobsPresent.ToArray(),
                    slots, (row.JoinConditionFlags & (1 << 5)) != 0, false, row.NumberOfParties, row.AvgItemLv,
                    now, now.AddSeconds(row.TimeLeft))
                {
                    Host = SeString.Parse(row.Name).TextValue, HomeWorld = row.HomeWorldId, Objective = row.Objective,
                    Conditions = row.CompletionStatus, DutySettings = row.DutyFinderSettings, Loot = row.LootRule,
                    Beginners = row.BeginnersWelcome == 1,
                });
            }
            catch
            {
                log.Debug("Party Scout ignored an unreadable background listing.");
            }
        }
    }

    public void Dispose()
    {
        disposed = true;
        receive?.Dispose();
    }
}
