using System.Text;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Network;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using PartyScout.Core;

namespace PartyScout;

internal sealed unsafe class PublicMemberLookup(IFramework framework, IGameInteropProvider interop, IPluginLog log) : IDisposable
{
    private Hook<CharaCard.Delegates.RequestCharaCardForContentId>? requestHook;
    private Hook<CharaCard.Delegates.RequestCharaCardForGameObject>? objectRequestHook;
    private Hook<CharaCard.Delegates.HandleCurrentCharaCardDataPacket>? replyHook;
    private readonly ScanRequest ownership = new();
    private DateTimeOffset nextRequest;
    private (ulong Id, string Name, ushort World)? identity;
    private bool acceptResult;
    private volatile bool disposed;

    internal bool Unavailable { get; private set; }
    internal int Requests { get; private set; }
    internal int Replies { get; private set; }
    internal int Resolved { get; private set; }
    internal bool Ready(DateTimeOffset now) => !Unavailable && !disposed && now >= nextRequest && ownership.CanSend(now);
    internal bool IsPending(ulong id) => id != 0 && id == ownership.Id && ownership.Pending(DateTimeOffset.UtcNow);

    internal bool Request(ulong id, DateTimeOffset now)
    {
        var card = CharaCard.Instance();
        if (id == 0 || card == null || !Ready(now)) return false;
        if (replyHook is null)
        {
            try
            {
                requestHook = interop.HookFromAddress<CharaCard.Delegates.RequestCharaCardForContentId>(
                    CharaCard.Addresses.RequestCharaCardForContentId.Value, OnRequest);
                objectRequestHook = interop.HookFromAddress<CharaCard.Delegates.RequestCharaCardForGameObject>(
                    CharaCard.Addresses.RequestCharaCardForGameObject.Value, OnObjectRequest);
                replyHook = interop.HookFromAddress<CharaCard.Delegates.HandleCurrentCharaCardDataPacket>(
                    CharaCard.Addresses.HandleCurrentCharaCardDataPacket.Value, OnReply);
                requestHook.Enable();
                objectRequestHook.Enable();
                replyHook.Enable();
            }
            catch
            {
                replyHook?.Dispose();
                objectRequestHook?.Dispose();
                requestHook?.Dispose();
                Unavailable = true;
                log.Warning("Party Scout's public member lookup is unavailable on this client.");
                return false;
            }
        }

        ownership.Begin(id, now);
        nextRequest = now.AddSeconds(30);
        acceptResult = true;
        requestHook!.OriginalDisposeSafe(card, id);
        Requests++;
        return true;
    }

    internal (ulong Id, string Name, ushort World)? Take()
    {
        var result = identity;
        identity = null;
        return result;
    }

    internal void Cancel()
    {
        acceptResult = false;
        identity = null;
    }

    internal bool SuppressError(DateTimeOffset now)
    {
        if (!ownership.OwnsError(now)) return false;
        Complete(now);
        return true;
    }

    private void OnRequest(CharaCard* card, ulong id)
    {
        if (!disposed && framework.IsInFrameworkUpdateThread)
            ownership.ObserveManualRequest(id, DateTimeOffset.UtcNow);
        requestHook!.OriginalDisposeSafe(card, id);
    }

    private void OnObjectRequest(CharaCard* card, GameObject* obj)
    {
        if (!disposed && framework.IsInFrameworkUpdateThread)
            ownership.ObserveManualRequest(obj != null && obj->ObjectKind == ObjectKind.Pc ? ((Character*)obj)->ContentId : 0, DateTimeOffset.UtcNow);
        objectRequestHook!.OriginalDisposeSafe(card, obj);
    }

    private void OnReply(CharaCard* card, CharaCardPacket* packet)
    {
        var original = replyHook!.OriginalDisposeSafe;
        // The content-ID reply uses state 1. The client also handles player replies in states 2 and 3.
        if (disposed || !framework.IsInFrameworkUpdateThread || packet == null || packet->SomeState is not (1 or 2 or 3))
        {
            original(card, packet);
            return;
        }
        var now = DateTimeOffset.UtcNow;
        var id = packet->ContentId;
        if (!ownership.Matches(id, now))
        {
            ownership.ObserveManualReply(id);
            original(card, packet);
            return;
        }
        if (ownership.ForwardMatchingReplyToManual(id))
        {
            original(card, packet);
            return;
        }

        Replies++;
        ref var profile = ref packet->CharaCardData.Data8;
        if (acceptResult && packet->WorldId != 0 && Inspection.IsPublicProfile(profile.Version, profile.Flags, profile.PrivacyFlags))
        {
            var name = Inspection.ProfileName(Encoding.UTF8.GetString(packet->Name));
            if (name.Length > 0)
            {
                identity = (id, name, packet->WorldId);
                Resolved++;
            }
        }

        Complete(now);
    }

    private void Complete(DateTimeOffset now)
    {
        if (ownership.Pending(now)) nextRequest = ownership.SentAt.AddSeconds(2);
        ownership.Finish();
    }

    public void Dispose()
    {
        disposed = true;
        replyHook?.Dispose();
        objectRequestHook?.Dispose();
        requestHook?.Dispose();
    }
}
