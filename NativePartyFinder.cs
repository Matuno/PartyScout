using System.Numerics;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Info;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using FFXIVClientStructs.FFXIV.Component.GUI;
using PartyScout.Core;
using GameFramework = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework;

namespace PartyScout;

internal sealed record NativeDetailWindow(ulong ListingId, ushort AddonId);
internal sealed record NativeView(bool Open, Vector2 FinderPosition, Vector2 FinderSize, PartySnapshot Party, uint CurrentJob)
{
    internal NativeDetailWindow? Detail { get; init; }
    internal Vector2 DetailPosition { get; init; }
    internal Vector2 DetailSize { get; init; }
}
internal sealed record SocialRoster(SocialPerson[] People, bool FreeCompanyVerified, int FreeCompanyTotal, ulong FreeCompanyId);

// All methods run on IFramework; no native pointer survives a call.
internal sealed unsafe class NativePartyFinder(IGameGui gui, IPartyList party, IPlayerState player, IObjectTable objects)
{
    internal uint[] GearsetJobs()
    {
        var module = RaptureGearsetModule.Instance();
        if (module == null) return [];
        var jobs = new HashSet<uint>();
        for (var i = 0; i < 100; i++)
        {
            if (!module->IsValidGearset(i)) continue;
            var gearset = module->GetGearset(i);
            if (gearset != null) jobs.Add(gearset->ClassJob);
        }
        return jobs.ToArray();
    }
    internal bool EquipJob(uint job)
    {
        var module = RaptureGearsetModule.Instance();
        if (module == null) return false;
        for (var i = 0; i < 100; i++)
        {
            if (!module->IsValidGearset(i)) continue;
            var gearset = module->GetGearset(i);
            if (gearset != null && gearset->ClassJob == job)
                return module->EquipGearset(i) == 0;
        }
        return false;
    }

    private AtkUnitBase* Addon(string name) => (AtkUnitBase*)gui.GetAddonByName(name).Address;
    private bool Visible(string name) => IsVisible(Addon(name));
    private static bool IsVisible(AtkUnitBase* addon) => addon != null && addon->IsVisible;
    private static bool ReadyVisible(AtkUnitBase* addon) =>
        IsVisible(addon) && addon->IsReady && addon->RootNode != null && addon->RootNode->IsVisible();

    public NativeView Capture()
    {
        var addon = Addon("LookingForGroup");
        var open = ReadyVisible(addon);
        var position = open ? new Vector2(addon->X, addon->Y) : Vector2.Zero;
        var size = open ? new Vector2(addon->GetScaledWidth(true), addon->GetScaledHeight(true)) : Vector2.Zero;
        var detailAddon = Addon("LookingForGroupDetail");
        var detail = VisibleDetail(detailAddon);
        return new NativeView(open, position, size, CaptureParty(), player.ClassJob.RowId)
        {
            Detail = detail,
            DetailPosition = detail is null ? Vector2.Zero : new(detailAddon->X, detailAddon->Y),
            DetailSize = detail is null ? Vector2.Zero : new(detailAddon->GetScaledWidth(true), detailAddon->GetScaledHeight(true)),
        };
    }

    private static CrossRealmGroup* CrossGroup(InfoProxyCrossRealm* cross)
    {
        var groups = cross->CrossRealmGroups;
        if (cross->LocalPlayerGroupIndex >= groups.Length) return null;
        fixed (CrossRealmGroup* first = groups) return first + cross->LocalPlayerGroupIndex;
    }

    public PartySnapshot CaptureParty()
    {
        var cross = InfoProxyCrossRealm.Instance();
        if (cross != null && cross->IsInCrossRealmParty)
        {
            var group = CrossGroup(cross);
            if (group == null) return new(true, 0, [], 0, cross->IsInAllianceRaid || party.IsAlliance);
            var jobs = new byte[Math.Min(group->GroupMemberCount, group->GroupMembers.Length)];
            ulong leader = 0;
            for (var i = 0; i < jobs.Length; i++)
            {
                ref var member = ref group->GroupMembers[i];
                jobs[i] = member.ClassJobId;
                if (member.IsPartyLeader) leader = member.ContentId;
            }
            return new(true, leader, jobs, 0, cross->IsInAllianceRaid || party.IsAlliance);
        }

        var localJobs = new byte[Math.Clamp(party.Length, 0, 8)];
        for (var i = 0; i < localJobs.Length; i++) localJobs[i] = (byte)(party[i]?.ClassJob.RowId ?? 0);
        var leaderIndex = party.PartyLeaderIndex;
        var localLeader = leaderIndex >= 0 && leaderIndex < localJobs.Length ? party[(int)leaderIndex]?.ContentId ?? 0 : 0;
        return new(localJobs.Length > 0, localLeader, localJobs, party.PartyId, party.IsAlliance);
    }

    private NativeDetailWindow? VisibleDetail() => VisibleDetail(Addon("LookingForGroupDetail"));

    private static NativeDetailWindow? VisibleDetail(AtkUnitBase* addon)
    {
        var agent = AgentLookingForGroup.Instance();
        return ReadyVisible(addon) && agent != null && agent->LastViewedListing.ListingId != 0
            ? new(agent->LastViewedListing.ListingId, addon->Id) : null;
    }

    public bool DutyPrompt => Visible("ContentsFinderConfirm");
    internal static bool PullCountdownActive()
    {
        var countdown = AgentCountDownSettingDialog.Instance();
        return countdown != null && countdown->Active && float.IsFinite(countdown->TimeRemaining) && countdown->TimeRemaining > 0;
    }

    internal bool UiBusy(bool allowFinder = false, ulong allowDetail = 0)
    {
        if (DutyPrompt || Visible("ContextMenu") || Visible("ContextIconMenu") || Visible("LookingForGroupDetail") && VisibleDetail()?.ListingId != allowDetail)
            return true;
        for (var index = 1; index <= 64; index++)
        {
            var dialog = (AtkUnitBase*)gui.GetAddonByName("SelectYesno", index).Address;
            if (dialog == null) break;
            if (dialog->IsVisible) return true;
        }
        var stage = AtkStage.Instance();
        var focused = stage != null && stage->RaptureAtkUnitManager != null ? stage->RaptureAtkUnitManager->FocusedAddon : null;
        if (!IsVisible(focused)) return false;
        var name = focused->NameString;
        // Chat can retain focus after editing ends and the game moves to the background.
        if (name == "ChatLog" && WindowInactive && stage->AtkInputManager != null && !stage->AtkInputManager->IsTextInputActive)
            return false;
        return !(allowFinder && name == "LookingForGroup") &&
            !(allowDetail != 0 && name == "LookingForGroupDetail" && VisibleDetail()?.ListingId == allowDetail);
    }

    internal bool Open()
    {
        if (Visible("LookingForGroup")) return true;
        var agent = AgentLookingForGroup.Instance();
        if (agent == null || agent->IsAgentActive() || UiBusy()) return false;
        agent->Show();
        return true;
    }

    internal bool CanRefresh()
    {
        var agent = AgentLookingForGroup.Instance();
        return agent != null && agent->InfoProxyCrossRealm != null && agent->SearchAreaTab < 2 && FinderIdle(agent);
    }

    internal bool WindowInactive
    {
        get
        {
            var game = GameFramework.Instance();
            return game != null && game->WindowInactive;
        }
    }

    internal bool CanLookupMember()
    {
        var agent = AgentCharaCard.Instance();
        return agent != null && !agent->IsAgentActive() && !Visible("CharaCard") &&
            (agent->Data == null || agent->Data->ContentId != 0);
    }

    internal bool FinderIdle() => FinderIdle(AgentLookingForGroup.Instance());
    private bool FinderIdle(AgentLookingForGroup* agent) => agent != null && !agent->IsAgentActive() &&
        agent->JoinConfirmAddonId == 0 && !Visible("LookingForGroup") && !Visible("LookingForGroupDetail");

    internal bool Refresh()
    {
        var agent = AgentLookingForGroup.Instance();
        return agent != null && agent->RequestListingsUpdate();
    }

    internal bool OpenListing(ulong id, NativeDetailWindow? replace = null)
    {
        var detail = VisibleDetail();
        if (detail?.ListingId == id) return true;
        var allowDetail = detail == replace ? replace?.ListingId ?? 0 : 0;
        var agent = AgentLookingForGroup.Instance();
        return id != 0 && agent != null && agent->InfoProxyCrossRealm != null &&
            agent->JoinConfirmAddonId == 0 && !UiBusy(allowFinder: true, allowDetail: allowDetail) && agent->OpenListing(id);
    }

    internal PartyDetail? ReadDetail(NativeDetailWindow window, DateTimeOffset now)
    {
        if (VisibleDetail() != window) return null;
        var agent = AgentLookingForGroup.Instance();
        return agent == null ? null : CopyDetail(&agent->LastViewedListing, now);
    }

    internal static PartyDetail? CopyDetail(AgentLookingForGroup.Detailed* data, DateTimeOffset now)
    {
        if (data == null || data->ListingId == 0 || data->LeaderContentId == 0 || data->TotalSlots is < 1 or > 48 || data->SlotsFilled > data->TotalSlots) return null;
        var members = new List<PreviewMember>();
        var ids = new HashSet<ulong>();
        for (var i = 0; i < data->TotalSlots; i++)
            if (data->MemberContentIds[i] != 0 && ids.Add(data->MemberContentIds[i]))
                members.Add(new PreviewMember(data->MemberContentIds[i], data->Jobs[i],
                    data->MemberContentIds[i] == data->LeaderContentId ? data->LeaderString : "")
                    { Slot = i, WorldId = data->MemberContentIds[i] == data->LeaderContentId ? data->HomeWorld : (ushort)0 });
        if (!ids.Contains(data->LeaderContentId)) members.Insert(0, new PreviewMember(data->LeaderContentId, 0, data->LeaderString) { WorldId = data->HomeWorld });
        var listing = new Listing(data->ListingId, data->LeaderContentId, data->DutyId, true, data->CommentString,
            data->TotalSlots, data->SlotsFilled, data->Jobs.ToArray(), data->SlotFlags.ToArray(),
            (data->JoinConditionFlags & AgentLookingForGroup.JoinCondition.OnePlayerPerJob) != 0,
            (data->JoinConditionFlags & AgentLookingForGroup.JoinCondition.Private) != 0, data->NumberOfParties, data->AvgItemLv, now, now.AddSeconds(Math.Min(data->TimeLeft, 3600)))
            { Host = data->LeaderString, HomeWorld = data->HomeWorld, Objective = (byte)data->Objective, Conditions = (byte)data->CompletionStatus,
                DutySettings = (byte)data->DutyFinderSettingFlags, Loot = (byte)data->LootRule, Languages = (byte)data->LanguageFlags, Beginners = data->BeginnerFriendly != 0 };
        return new PartyDetail(data->ListingId, data->DutyId, data->CommentString, members.ToArray()) { Recruitment = listing, Collected = now };
    }

    internal PreviewMember[] CurrentMembers()
    {
        var cross = InfoProxyCrossRealm.Instance();
        if (cross != null && cross->IsInCrossRealmParty)
        {
            var group = CrossGroup(cross);
            if (group == null) return [];
            var result = new List<PreviewMember>();
            for (var i = 0; i < Math.Min(group->GroupMemberCount, group->GroupMembers.Length); i++)
            {
                ref var member = ref group->GroupMembers[i];
                if (member.ContentId == 0) continue;
                result.Add(new PreviewMember(member.ContentId, member.ClassJobId, member.NameString)
                    { WorldId = member.HomeWorld > 0 ? (ushort)member.HomeWorld : (ushort)0, Slot = i });
            }
            return result.ToArray();
        }

        return Inspection.SlottedMembers(Math.Clamp(party.Length, 0, 8), i =>
        {
            var member = party[i];
            return member is null ? null : new PreviewMember(member.ContentId, (byte)member.ClassJob.RowId, member.Name.TextValue)
                { WorldId = (ushort)member.World.RowId };
        });
    }

    internal IEnumerable<NearbyPlayer> ReadNearby(IReadOnlySet<ulong> unresolved, bool watchContacts)
    {
        var result = new List<NearbyPlayer>();
        foreach (var obj in objects.PlayerObjects)
        {
            if (obj is not IPlayerCharacter pc || pc.Address == 0) continue;
            var id = ((Character*)pc.Address)->ContentId;
            if (id == 0 || id == player.ContentId) continue;
            var inParty = watchContacts && Social.ShowsGroupMembership(pc.OnlineStatus.RowId);
            if (!inParty && !unresolved.Contains(id)) continue;
            var home = pc.HomeWorld.RowId;
            if (home is 0 or > ushort.MaxValue) continue;
            var name = pc.Name.TextValue;
            if (name.Length != 0) result.Add(new(id, name, (ushort)home, inParty));
        }
        return result;
    }

    internal SocialRoster ReadSocial()
    {
        var result = new List<SocialPerson>();
        void Read(InfoProxyCommonList* source, SocialKind kind, int limit)
        {
            if (source == null || source->CharData == null || source->EntryCount > limit) return;
            for (var i = 0; i < source->EntryCount; i++)
            {
                ref var m = ref source->CharData[i];
                if (m.ContentId != 0 && !m.WaitingForFriendListApproval) result.Add(new(m.ContentId, m.NameString, m.HomeWorld, kind));
            }
        }
        Read((InfoProxyCommonList*)InfoProxyFriendList.Instance(), SocialKind.Friend, 200);
        var fc = InfoProxyFreeCompanyMember.Instance();
        var start = result.Count;
        Read((InfoProxyCommonList*)fc, SocialKind.FreeCompany, 200);
        var company = InfoProxyFreeCompany.Instance();
        var verified = fc != null && company != null && fc->FreeCompanyId != 0 && company->Id == fc->FreeCompanyId &&
            result.Skip(start).Any(m => m.Id == player.ContentId);
        if (!verified) result.RemoveRange(start, result.Count - start);
        return new(result.ToArray(), verified, verified ? company->TotalMembers : 0, verified ? fc->FreeCompanyId : 0);
    }
    internal void RefreshSocial()
    {
        var friends = InfoProxyFriendList.Instance(); if (friends != null) friends->RequestData();
        var fc = InfoProxyFreeCompanyMember.Instance(); if (fc != null && fc->FreeCompanyId != 0) fc->RequestData();
    }

    public bool Leave()
    {
        var proxy = InfoProxyPartyMember.Instance();
        return proxy != null && proxy->LeaveParty();
    }

    public static void PlaySound(int id) => UIGlobals.PlayChatSoundEffect((uint)Math.Clamp(id, 1, 16));
}
