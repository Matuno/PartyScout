using System.Runtime.InteropServices;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Info;
using PartyScout.Core;

namespace PartyScout;

internal sealed unsafe class RemoteRosterCapture(IFramework framework, IGameInteropProvider interop, ISigScanner scanner, IPluginLog log) : IDisposable
{
    // SigScanner follows the call in OpenListing, before the wrapper sets the shared pending-open flag.
    private const string RequestSignature = "E8 ?? ?? ?? ?? 84 C0 75 0B 48 8B 5C 24 30 48 83 C4 20 5F C3 C6 83 D0 36 00 00 01";

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    [return: MarshalAs(UnmanagedType.I1)]
    private delegate bool RequestListing(InfoProxyCrossRealm* proxy, ulong id, uint byContentId);

    private readonly ScanRequest ownership = new();
    private Hook<RequestListing>? requestHook;
    private Hook<AgentLookingForGroup.Delegates.PopulateListingData>? detailHook;
    private Listing? requestedListing;
    private (PartyDetail? Detail, bool Timely) response;
    private bool collectReply;
    private volatile bool disposed;

    internal bool Unavailable { get; private set; }
    internal int BackgroundRepliesConsumed { get; private set; }
    internal bool Pending(DateTimeOffset now) => ownership.Pending(now);
    internal bool AwaitingReply(DateTimeOffset now) => ownership.AwaitingReply(now);
    internal bool ManualRequestPending(DateTimeOffset now) => ownership.ManualRequestPending(now);
    internal bool Ready(DateTimeOffset now) => !Unavailable && !disposed && ownership.CanSend(now);

    internal bool Request(Listing listing, DateTimeOffset now)
    {
        var agent = AgentLookingForGroup.Instance();
        if (!Ready(now) || listing is not { Id: > 0, Private: false, Parties: 1 } || agent == null || agent->InfoProxyCrossRealm == null)
            return false;
        if (requestHook is null)
        {
            try
            {
                if (!scanner.TryScanText(RequestSignature, out var address)) throw new InvalidOperationException();
                requestHook = interop.HookFromAddress<RequestListing>(address, OnNativeRequest);
                detailHook = interop.HookFromAddress<AgentLookingForGroup.Delegates.PopulateListingData>(
                    AgentLookingForGroup.Addresses.PopulateListingData.Value, OnDetail);
                detailHook.Enable();
                requestHook.Enable();
            }
            catch
            {
                Unavailable = true;
                requestHook?.Dispose();
                detailHook?.Dispose();
                log.Warning("Party Scout's background roster request is unavailable on this client.");
                return false;
            }
        }

        ownership.Begin(listing.Id, now);
        requestedListing = listing;
        collectReply = true;
        if (requestHook.OriginalDisposeSafe(agent->InfoProxyCrossRealm, listing.Id, 0)) return true;
        ownership.Finish();
        requestedListing = null;
        return false;
    }

    internal (PartyDetail? Detail, bool Timely) Take()
    {
        var result = response;
        response = default;
        return result;
    }

    internal void Cancel()
    {
        // The response can still arrive after Watch stops.
        collectReply = false;
        response = default;
    }

    internal bool SuppressError(DateTimeOffset now)
    {
        if (!ownership.OwnsError(now)) return false;
        Complete(null, now);
        return true;
    }

    private bool OnNativeRequest(InfoProxyCrossRealm* proxy, ulong id, uint byContentId)
    {
        var sent = requestHook!.OriginalDisposeSafe(proxy, id, byContentId);
        if (sent && !disposed && framework.IsInFrameworkUpdateThread)
            ownership.ObserveManualRequest(byContentId == 0 ? id : 0, DateTimeOffset.UtcNow);
        return sent;
    }

    private void OnDetail(AgentLookingForGroup* agent, AgentLookingForGroup.Detailed* data)
    {
        var original = detailHook!.OriginalDisposeSafe;
        var now = DateTimeOffset.UtcNow;
        if (disposed || !framework.IsInFrameworkUpdateThread || data == null)
        {
            original(agent, data);
            return;
        }
        var id = data->ListingId;
        if (!ownership.Matches(id, now))
        {
            ownership.ObserveManualReply(id);
            original(agent, data);
            return;
        }
        if (ownership.ForwardMatchingReplyToManual(id))
        {
            original(agent, data);
            return;
        }

        PartyDetail? detail = null;
        if (collectReply && requestedListing is { } target && data->LeaderContentId == target.Leader && data->DutyId == target.Duty)
        {
            try
            {
                if (NativePartyFinder.CopyDetail(data, now) is { Recruitment: { Private: false, Parties: 1 } } copy)
                    detail = copy;
            }
            catch { }
        }
        Complete(detail, now);
        BackgroundRepliesConsumed++;
    }

    private void Complete(PartyDetail? detail, DateTimeOffset now)
    {
        response = (detail, ownership.Pending(now));
        ownership.Finish();
        requestedListing = null;
    }

    public void Dispose()
    {
        disposed = true;
        requestHook?.Dispose();
        detailHook?.Dispose();
    }
}
