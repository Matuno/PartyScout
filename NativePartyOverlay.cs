using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using PartyScout.Core;

namespace PartyScout;

internal sealed partial class ScoutWindows
{
    private bool DrawNativeRoster()
    {
        var view = p.View;
        if (view.Detail is null || view.DetailSize.X <= 0 || view.DetailSize.Y <= 0 ||
            p.NativeParty is not { Recruitment: { } listing } detail || C.IsRecruiterHidden(listing.Leader, DateTimeOffset.UtcNow)) return false;

        var viewport = ImGui.GetMainViewport();
        var rows = Math.Clamp(Math.Max(listing.Filled, detail.Members.Length), 1, 8);
        var size = new Vector2(376, 104 + rows * 28) * Scale;
        var finder = view.Open ? view.FinderPosition + viewport.Pos : (Vector2?)null;
        if (!AnchorPlacement.TryPlace(view.DetailPosition + viewport.Pos, view.DetailSize, viewport.WorkPos, viewport.WorkSize,
            size, 8 * Scale, out var position, finder, view.FinderSize)) return false;

        ImGui.SetNextWindowPos(PixelAligned(position), ImGuiCond.Always);
        ImGui.SetNextWindowSize(size, ImGuiCond.Always);
        using var background = ImRaii.PushColor(ImGuiCol.WindowBg, Theme.Surface);
        if (ImGui.Begin("Party members###PartyScoutNativeParty", ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize |
            ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoNavFocus |
            ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
        {
            ImGui.SetWindowFontScale(FontWindowScale);
            var right = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X;
            SectionTitle("Party members");
            ImGui.SameLine(right - IconSide);
            RecruiterMenu(listing, button: true);

            var font = ImGui.GetFontSize();
            if (ImGui.BeginChild("MemberData", Vector2.Zero, false))
            {
                MatchParentFontSize(font);
                Roster(detail, membersOnly: true);
                DataNotice();
                if (p.ActionMessage is { } status) ImGui.TextWrapped(status);
                var job = p.ReviewedJoinJob(listing);
                var source = view.Party;
                if (job != 0 && job != view.CurrentJob && ScoutButton($"Equip {p.JobNames([job])}", small: true))
                    p.Post(() => p.PrepareJoin(listing, source, job, leave: false));
                else if (job != 0 && job == view.CurrentJob && source.InParty && source.Leader != 0 && !source.Alliance &&
                    ScoutButton("Leave current party", small: true))
                    p.Post(() => p.PrepareJoin(listing, source, job, leave: true));
            }
            ImGui.EndChild();
        }
        ImGui.End();
        return true;
    }
}
