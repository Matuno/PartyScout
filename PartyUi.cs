using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Utility.Raii;
using DalamudUi;
using PartyScout.Core;

namespace PartyScout;

internal sealed partial class ScoutWindows
{
    private string customName = "";
    private bool materialContactsExpanded;
    private readonly AutocompleteState worldAutocomplete = new();
    private MaterialSelectOption[]? worldOptions;
    private int customWorld = -1;
    private readonly MenuState recruiterMenu = new();
    private uint recruiterMenuAnchor;
    private const float CompactSlotSize = 16;
    private const float SlotGap = 3;
    private static readonly Vector4[] RoleColors = [new(.28f, .48f, .92f, 1), new(.27f, .70f, .38f, 1), new(.85f, .29f, .32f, 1)];

    private void OverviewAll()
    {
        var matches = p.OverviewMatches;
        SectionTitle("Your matches");
        if (p.FilterError is { } error) ImGui.TextWrapped(error);
        if (matches.Length == 0) SecondaryText(EmptyMatchesMessage());
        ImGui.PushID("matches");
        foreach (var match in matches) ListingCard(match.Listing, match);
        ImGui.PopID();
        AllListingsDivider();
        if (p.BrowseAll)
        {
            var matched = matches.Select(m => m.Listing.Id).ToHashSet();
            var other = p.OverviewListings.Where(l => !matched.Contains(l.Id)).ToArray();
            if (other.Length == 0) ImGui.TextDisabled(OtherListingsStatus());
            ImGui.PushID("other");
            foreach (var listing in other) ListingCard(listing, null);
            ImGui.PopID();
        }
    }

    private string EmptyMatchesMessage() => !p.Active ? "Watching is paused." :
        p.MonitoringSuspended ? p.ScanStatus :
        !C.EnabledProfiles.Any(profile => profile.Jobs.Count > 0) ? "Enable a search with a duty and a playable job." :
        p.LastRefresh == default ? "Open Party Finder to receive listings." : "No parties match your searches yet.";

    private string OtherListingsStatus() => !p.Active ? "Start Watch to find other listings." :
        p.MonitoringSuspended ? p.ScanStatus :
        p.Scanning ? "Waiting for Party Finder listings…" : "No other observed listings for your enabled duties.";

    private void AllListingsDivider()
    {
        var label = p.BrowseAll ? "Hide other listings" : "Show all listings";
        var start = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        var buttonWidth = Math.Min(width, ImGui.CalcTextSize(label).X + 2 * WorkspaceTheme.Dark.ButtonPaddingMedium * Scale);
        var lineWidth = Math.Max(0, (width - buttonWidth - 8 * Scale) / 2);
        var y = start.Y + ImGui.GetFrameHeight() / 2;
        var draw = ImGui.GetWindowDrawList(); var color = ImGui.GetColorU32(Theme.Divider);
        draw.AddLine(new Vector2(start.X, y), new Vector2(start.X + lineWidth, y), color);
        draw.AddLine(new Vector2(start.X + width - lineWidth, y), new Vector2(start.X + width, y), color);
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + (width - buttonWidth) / 2);
        if (ScoutButton(label + "##allListings", new Vector2(buttonWidth, ImGui.GetFrameHeight()), small: true)) p.Post(() => p.SetBrowseAll(!p.BrowseAll));
        ScoutTooltip("browseHint", p.BrowseAll ? "Hide other listings" : "Include filtered listings for your enabled duties");
    }

    private bool CanInspect(Listing listing, DateTimeOffset now) =>
        p.Active && !p.MonitoringSuspended && !listing.Private && listing.Expires > now && !C.IsRecruiterHidden(listing.Leader, now);

    private (bool Yours, bool Better) MarkListing(Listing listing, Match? match, DateTimeOffset now)
    {
        var yours = p.View.Party.InParty && listing.Leader != 0 && listing.Leader == p.View.Party.Leader;
        var better = !yours && match is not null && listing.Fresh(now) && p.View.Party.InParty && match.Rank > p.CurrentScore;
        return (yours, better);
    }

    private void ListingSummary(Match match, string[] flags, int extraLines, float height)
    {
        var listing = match.Listing;
        var now = DateTimeOffset.UtcNow;
        var canInspect = CanInspect(listing, now);
        var (yours, better) = MarkListing(listing, match, now);
        var duty = p.DutyName(listing);
        var title = (yours ? "Your party · " : better ? "↑ " : "") + duty;
        var description = string.IsNullOrWhiteSpace(listing.Description) ? p.JobNames(match.PlayableJobs) : listing.Description;
        var width = Math.Max(1, ImGui.GetContentRegionAvail().X);
        var lineHeight = ImGui.GetTextLineHeight();
        var padding = 8 * Scale;
        if (ScoutRowButton($"##party{listing.Id}", new Vector2(width, height), !canInspect)) OpenNativeListing(listing);
        if (!ImGui.IsItemVisible()) return;
        VisibleListings.Add(listing.Id);
        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        var fill = $"{listing.Filled}/{listing.Total}";
        var fillWidth = ImGui.CalcTextSize(fill).X;
        var left = min.X + 12 * Scale;
        var right = max.X - 12 * Scale;
        var titlePos = PixelAligned(new Vector2(left, min.Y + (height - (2 + extraLines) * lineHeight) / 2));
        var flagRight = right - fillWidth - padding;
        var titleRight = extraLines > 0 ? right : flags.Length == 0 ? flagRight : flagRight - ImGui.CalcTextSize(flags[0]).X - padding;
        var descriptionPos = titlePos + new Vector2(0, (1 + extraLines) * lineHeight);
        var slots = CompactSlotLayout(listing.Total, (right - left) * .65f);
        var slotPos = PixelAligned(new Vector2(right - slots.Width, descriptionPos.Y + (lineHeight - CompactSlotSize * Scale) / 2));
        var drawing = ImGui.GetWindowDrawList();
        using (p.HeadingFont.Push())
            drawing.AddText(titlePos, ImGui.GetColorU32(yours ? Accent : better ? Theme.Success : Theme.Text), Fit(title, Math.Max(0, titleRight - left)));
        var flagY = titlePos.Y + (extraLines > 0 ? lineHeight : 0);
        for (var i = 0; i < flags.Length; i++)
        {
            var x = Math.Max(left, flagRight - ImGui.CalcTextSize(flags[i]).X);
            drawing.AddText(PixelAligned(new Vector2(x, flagY + i * lineHeight)), ImGui.GetColorU32(Muted), flags[i]);
        }
        drawing.AddText(PixelAligned(new Vector2(right - fillWidth, flagY)), ImGui.GetColorU32(Theme.Text), fill);
        var descriptionWidth = right - left - (slots.Count > 0 ? slots.Width + padding : 0);
        drawing.AddText(descriptionPos, ImGui.GetColorU32(Muted), Fit(description, Math.Max(0, descriptionWidth)));
        if (canInspect && ImGui.IsItemHovered()) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled) &&
            !ImGui.IsMouseHoveringRect(slotPos, slotPos + new Vector2(slots.Width, CompactSlotSize * Scale)))
        {
            var labels = string.Join(" · ", RecruitmentLabels.For(listing));
            ScoutTooltip("listingSummary" + listing.Id, labels.Length == 0 ? $"{title} · {fill}\n{description}" : $"{title} · {fill}\n{labels}\n{description}");
        }
        RecruiterMenu(listing);
        if (slots.Count > 0) DrawCompactSlotStrip(listing, match, slotPos, slots.Count);
    }

    private void ListingCard(Listing listing, Match? match)
    {
        var now = DateTimeOffset.UtcNow;
        var (yourParty, better) = MarkListing(listing, match, now);
        var canInspect = CanInspect(listing, now);
        ImGui.PushID(listing.Id.ToString());
        var title = p.DutyName(listing);
        if (yourParty) title = "Your party · " + title;
        else if (better) title = "↑ " + title;
        var stateId = ImGui.GetID("expanded");
        var expanded = ImGui.GetStateStorage().GetInt(stateId, match is not null ? 1 : 0) != 0;
        Action? inspect = canInspect ? () => OpenNativeListing(listing) : null;
        if (Material.Accordion("party", title, $"{listing.Filled}/{listing.Total}", ref expanded, () =>
        {
            var detail = p.Collected(listing.Id);
            var start = ImGui.GetCursorScreenPos();
            var bodyWidth = Math.Max(1, ImGui.GetContentRegionAvail().X - 16 * Scale);
            ImGui.BeginGroup();
            var description = listing.Description.Replace('\r', ' ');
            if (C.Emphasis == ListingEmphasis.Composition) SlotStrip(listing, detail, match);
            if (description.Length > 0) ImGui.TextWrapped(description);
            if (C.Emphasis == ListingEmphasis.Performance) SummaryLine(detail, listing.Filled);
            if (C.Emphasis != ListingEmphasis.Composition) SlotStrip(listing, detail, match);
            RecruitmentLine(listing with { Languages = detail?.Recruitment?.Languages ?? listing.Languages }, 16 * Scale);
            if (match is { ProfileNames.Length: > 0 } && start.X + bodyWidth - ImGui.GetItemRectMax().X > 106 * Scale)
            {
                ImGui.SameLine();
                OneLine(string.Join(" / ", match.ProfileNames), Muted, 16 * Scale);
                ScoutTooltip("profileNames", "Matched searches · " + string.Join(" / ", match.ProfileNames));
            }
            ImGui.EndGroup();
            var bottom = ImGui.GetItemRectMax().Y;
            if (yourParty || better)
                ImGui.GetWindowDrawList().AddRectFilled(new Vector2(start.X - 16 * Scale, start.Y), new Vector2(start.X - 13 * Scale, bottom),
                    ImGui.GetColorU32(yourParty ? Accent : Theme.Success), 2 * Scale);
            if (canInspect && ImGui.IsWindowHovered() &&
                ImGui.IsMouseHoveringRect(start, new Vector2(start.X + bodyWidth, bottom)))
            {
                ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
                if (ImGui.IsMouseClicked(ImGuiMouseButton.Left)) inspect!();
            }
        }, inspect, p.HeadingFont, true, (origin, width) =>
        {
            var slots = CompactSlotLayout(listing.Total, width);
            if (slots.Count > 0) DrawCompactSlotStrip(listing, match, PixelAligned(origin), slots.Count);
        }))
            ImGui.GetStateStorage().SetInt(stateId, expanded ? 1 : 0);
        if (ImGui.IsItemVisible()) VisibleListings.Add(listing.Id);
        RecruiterMenu(listing);
        ImGui.PopID();
    }

    private void YourParty()
    {
        if (p.CurrentParty is not { } detail)
        { SecondaryText(p.View.Party.InParty ? "Waiting for your party roster…" : "You’re playing solo."); return; }
        if (DutyPreviewPending)
        {
            if (dutyPartyPending) { dutyPartyPending = false; dutyPartyUntil = DateTimeOffset.UtcNow.AddSeconds(C.DutyPartySeconds); }
            var right = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X;
            ImGui.AlignTextToFramePadding(); OneLine($"Duty loaded · {SecondsLeft(dutyPartyUntil)}s", Gold, IconSide + 4 * Scale);
            ImGui.SameLine(right - IconSide);
            if (Icon(FontAwesomeIcon.Times, "closeDutyPreview", "Collapse party preview")) DismissDutyParty();
            ScoutDivider();
        }
        SectionTitle("Joined duty");
        ItemTitle(detail.Duty == 0 ? "Duty not captured" : p.DutyLabel(detail.Duty));
        if (detail.Description.Length > 0) ImGui.TextWrapped(detail.Description);
        if (detail.Recruitment is { } listing) RecruitmentLine(listing);
        ImGui.Spacing(); ScoutDivider(); ImGui.Spacing();
        SectionTitle($"Members · {detail.Members.Length}");
        SummaryLine(detail, detail.Members.Length);
        Roster(detail); DataNotice();
    }

    private string RecruiterLabel(string name, ushort world)
    {
        var host = string.IsNullOrWhiteSpace(name) ? "Recruiter" : name;
        var worldName = p.WorldChoices.FirstOrDefault(choice => choice.Id == world).Name;
        return string.IsNullOrEmpty(worldName) ? host : $"{host} @ {worldName}";
    }

    private void RecruiterMenu(Listing listing, bool button = false)
    {
        if (listing.Leader == 0) return;
        using var id = ImRaii.PushId($"recruiter{listing.Id}");
        var anchor = ImGui.GetID("recruiterOptions");
        var opening = button ? Icon(FontAwesomeIcon.EllipsisH, "recruiterMenu", "Recruiter options") :
            ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled) && ImGui.IsMouseClicked(ImGuiMouseButton.Right);
        if (opening)
        {
            recruiterMenuAnchor = anchor;
            recruiterMenu.Open();
        }
        if (recruiterMenuAnchor != anchor) return;
        var hidden = C.IsRecruiterHidden(listing.Leader, DateTimeOffset.UtcNow);
        var heading = new MaterialMenuItem(RecruiterLabel(listing.Host, listing.HomeWorld)) { Heading = true };
        var choice = Material.Menu("recruiterOptions", recruiterMenu, hidden
            ? [heading, new("Unhide recruiter")]
            : [heading, new("Hide listings for 24 hours"), new("Hide listings indefinitely")], width: 248);
        if (choice == 1 && hidden) p.Post(() => p.UnhideRecruiter(listing.Leader));
        else if (choice is 1 or 2) p.Post(() => p.HideRecruiter(listing, choice == 2));
        if (!recruiterMenu.IsOpen) recruiterMenuAnchor = 0;
    }

    private void HiddenRecruiterSettings()
    {
        var now = DateTimeOffset.UtcNow;
        var entries = C.HiddenRecruiters.Where(entry => entry.Value.ActiveAt(now)).OrderBy(entry => entry.Value.Name).ToArray();
        if (entries.Length == 0) { SecondaryText("No hidden recruiters."); return; }
        var width = ImGui.CalcTextSize("Unhide").X + 20 * Scale;
        var right = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X - 16 * Scale;
        foreach (var (recruiter, entry) in entries)
        {
            using var id = ImRaii.PushId(recruiter.ToString());
            ImGui.AlignTextToFramePadding();
            OneLine(RecruiterLabel(entry.Name, entry.World), Theme.Text, width + 20 * Scale);
            ImGui.SameLine(right - width);
            if (ScoutButton("Unhide", new Vector2(width, IconSide), small: true)) p.Post(() => p.UnhideRecruiter(recruiter));
            SecondaryText(entry.Until is { } until ? $"Hidden until {until.ToLocalTime():g}" : "Hidden indefinitely");
        }
    }

    private void SummaryLine(PartyDetail? detail, int occupied)
    {
        var data = detail?.Members.Select(m => p.DataFor(m, detail.Duty)).ToArray() ?? [];
        var clears = data.Count(RosterSummary.FullClear);
        var knownProgress = data.Count(d => d?.ProgressError is null && d?.Progress is { } progress && TomestoneData.HasData(progress) ||
            d?.ParseError is null && d?.Parses?.Any(p => !p.Failed && p.Kills.HasValue) == true);
        OneLine(knownProgress == 0 ? "Clear data unavailable" : $"CLR {clears}/{occupied} · {knownProgress} checked", Muted);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("CLR counts members with full-clear evidence; unknown data is not zero. Player averages are shown on each member.\nThese statistics never affect role-weight ranking.");
    }
    private void DataNotice(bool diagnostics = true)
    {
        if (!p.HasTomestone || !p.HasFFLogs)
        {
            if (ScoutButton("Connect player data", small: true)) ShowSettings((int)SettingsPage.PlayerData);
            if (ImGui.IsItemHovered()) ImGui.SetTooltip($"{(!p.HasTomestone ? "Tomestone key missing. " : "")}{(!p.HasFFLogs ? "FFLogs credentials missing." : "")}");
        }
        if (diagnostics && C.Debug) ImGui.TextWrapped(p.LookupStatus);
    }

    private void Roster(PartyDetail detail, bool membersOnly = false)
    {
        var listing = detail.Recruitment;
        var current = detail.Id == 0;
        var total = Inspection.RosterSlots(detail);
        var roster = Inspection.DisplayRoster(detail.Members, total);
        if (!ImGui.BeginTable("Roster", 4, ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.RowBg)) return;
        ImGui.TableSetupColumn("Job", ImGuiTableColumnFlags.WidthFixed, 26 * Scale);
        ImGui.TableSetupColumn("Player", ImGuiTableColumnFlags.WidthStretch, 1.3f);
        ImGui.TableSetupColumn("Parse avg.", ImGuiTableColumnFlags.WidthFixed, Math.Max(60 * Scale, ImGui.CalcTextSize("Parse avg.").X));
        ImGui.TableSetupColumn("Progress", ImGuiTableColumnFlags.WidthStretch, 1);
        ImGui.TableHeadersRow();
        for (var slot = 0; slot < roster.Length; slot++)
        {
            var unknownSlot = slot >= total;
            var member = roster[slot];
            var job = member?.Job ?? (!unknownSlot && !current && listing is not null ? listing.JobsPresent.ElementAtOrDefault(slot) : (byte)0);
            var mask = !unknownSlot && !current && listing is not null ? listing.Slots.ElementAtOrDefault(slot) : 0;
            var occupied = member is not null || job > 0;
            if (membersOnly && !occupied) continue;
            ImGui.PushID(slot); ImGui.TableNextRow(); ImGui.TableSetColumnIndex(0);
            var data = member is null ? null : p.DataFor(member, detail.Duty);
            Slot(job, mask, occupied, unknownSlot ? "Member's slot is unavailable" : occupied ? "Listed job: " + (job > 0 ? p.JobNames([job]) : "Unknown") : OpenJobs(mask));
            ImGui.TableSetColumnIndex(1);
            var relation = member is null ? SocialKind.None : p.Relation(member);
            var named = member is { Name.Length: > 0 };
            var label = member is null ? occupied ? "Identity pending" : "Open slot"
                : named ? member.Name : p.MemberNamePending(member.Id) ? "Resolving…" : "Name unavailable";
            OneLine((relation != SocialKind.None ? "* " : "") + label, relation != SocialKind.None ? Accent : occupied ? Theme.Text : Muted);
            if (ImGui.IsItemHovered())
            {
                var tooltip = member is { Resolved: true } ? $"{member.Name} @ {member.World}\n{(relation != SocialKind.None ? relation : "")}"
                    : named ? "Home world unavailable." : occupied ? "Party Finder supplies the member ID. A public profile or a known identity can supply the name and home world." : OpenJobs(mask);
                ImGui.SetTooltip(tooltip);
            }
            ImGui.TableSetColumnIndex(2);
            var average = RosterSummary.PlayerAverage(data);
            var value = data?.ParseError is null && data?.Parses is [{ Failed: false } part] ? part.Average : null;
            OneLine(occupied ? average : "—", value is { } number ? ParseColor(number) : Muted);
            if (occupied && ImGui.IsItemHovered())
            {
                var parts = data?.Parses ?? [];
                var explanation = string.Join("\n", parts.Select((part, phase) =>
                    $"{(parts.Length > 1 ? $"P{phase + 1} · " : "")}Mean: {part.Average?.ToString("0.0") ?? "—"} ({part.Samples} public percentiles)\nListed job best: {part.JobBest?.ToString("0.0") ?? "—"} · Any job best: {part.AnyBest?.ToString("0.0") ?? "—"} {part.BestJob}\nClears: {part.Kills?.ToString() ?? "unknown"} · {part.Status}\nLatest zone average: {part.LatestZoneAverage?.ToString("0.0") ?? "—"}"));
                ImGui.SetTooltip(average + "\n" + (data?.ParseError ?? (parts.Length == 0 ? p.HasFFLogs ? "Public parse data pending or unavailable." : "Configure FFLogs in Settings." : explanation)) + "\nZ indicates the latest public FFLogs zone average.");
            }
            ImGui.TableSetColumnIndex(3);
            OneLine(occupied ? RosterSummary.Progress(data) : "—", RosterSummary.FullClear(data) ? Theme.Success : Muted);
            if (occupied && ImGui.IsItemHovered()) ImGui.SetTooltip($"{RosterSummary.Progress(data)}\n{data?.Progress?.DisplayPercent}\nTomestone clears: {data?.Progress?.TotalClears?.ToString() ?? "unknown"} · {data?.Progress?.CompletionWeek}\n{data?.ProgressError ?? (data?.Progress is null ? "Public progression pending or unavailable." : $"Checked {data.ProgressAt:HH:mm} UTC")}\nFFLogs best pull uses up to 10 recent public reports.");
            ImGui.PopID();
        }
        ImGui.EndTable();
    }
    private string OpenJobs(ulong mask) => mask == 0 ? "Slot restrictions unavailable" : p.JobNames(Jobs.Rows.Where(j => (mask & Jobs.Mask(j)) != 0).Select(j => (uint)j));
    private static string Fit(string value, float width)
        => TextFit.Ellipsize(value.Replace('\n', ' ').Replace('\r', ' '), width, static text => ImGui.CalcTextSize(text).X);
    private void OneLine(string text, Vector4 color, float rightInset = 0)
    {
        var fitted = Fit(text, Math.Max(0, ImGui.GetContentRegionAvail().X - rightInset));
        ImGui.TextColored(color, fitted);
        if (fitted != text && ImGui.IsItemHovered()) ImGui.SetTooltip(text);
    }
    private (int Count, float Width) CompactSlotLayout(int total, float available)
    {
        var stride = (CompactSlotSize + SlotGap) * Scale;
        var gap = SlotGap * Scale;
        for (var count = Math.Min(8, total); count > 0; count--)
        {
            var width = count * stride - gap;
            if (count < total) width += gap + ImGui.CalcTextSize($"+{total - count}").X;
            if (width <= available) return (count, width);
        }
        return (0, 0);
    }

    private void DrawCompactSlotStrip(Listing listing, Match? match, Vector2 origin, int count)
    {
        using var id = ImRaii.PushId(listing.Id.ToString());
        SlotStrip(listing, p.Collected(listing.Id), match, CompactSlotSize, count, origin);
        if (count < listing.Total)
        {
            var pos = origin + new Vector2(count * (CompactSlotSize + SlotGap) * Scale, (CompactSlotSize * Scale - ImGui.GetTextLineHeight()) / 2);
            ImGui.GetWindowDrawList().AddText(PixelAligned(pos), ImGui.GetColorU32(Muted), $"+{listing.Total - count}");
        }
    }

    private void SlotStrip(Listing listing, PartyDetail? detail, Match? match, float slotSize = 22, int limit = 48, Vector2? origin = null)
    {
        var choices = match?.SlotChoices ?? [];
        if (match is null)
        {
            ListingOpenings? openings = null;
            foreach (var profile in C.EnabledProfiles.Where(profile => profile.Targets(listing)))
            {
                if (openings is null)
                {
                    openings = new(listing);
                    choices = new SlotChoice[listing.Total];
                }
                openings.Add(profile, choices);
            }
        }
        for (var i = 0; i < Math.Min(limit, listing.Total); i++)
        {
            if (origin is null && i % 8 != 0) ImGui.SameLine(0, SlotGap * Scale);
            var member = detail?.Members.FirstOrDefault(m => m.Slot == i);
            var job = member?.Job ?? (i < listing.JobsPresent.Length ? listing.JobsPresent[i] : (byte)0);
            var mask = i < listing.Slots.Length ? listing.Slots[i] : 0;
            var occupied = member is not null || job > 0;
            var choice = i < choices.Length ? choices[i] : default;
            var fit = occupied ? SlotFit.None : choice.Fit;
            var tooltip = member is { Resolved: true } ? member.Name + " · " + member.World :
                job > 0 ? p.JobNames([job]) : member is not null ? "Occupied · job unavailable" : "Open: " + OpenJobs(mask);
            if (fit != SlotFit.None)
            {
                tooltip += "\nEligible: " + p.JobNames(Jobs.InMask(choice.Playable));
                if (fit == SlotFit.Preferred) tooltip += "\nPreferred: " + p.JobNames(Jobs.InMask(choice.Preferred));
            }
            ImGui.PushID(i);
            Slot(job, mask, occupied, tooltip, fit, slotSize, origin + new Vector2(i * (slotSize + SlotGap) * Scale, 0));
            ImGui.PopID();
        }
    }
    private void Slot(byte job, ulong mask, bool occupied, string tooltip, SlotFit fit = SlotFit.None, float slotSize = 22, Vector2? position = null)
    {
        var size = slotSize * Scale;
        var pos = position ?? ImGui.GetCursorScreenPos();
        if (position is null) ImGui.Dummy(new Vector2(size));
        // The card already owns the space. Register the chip only for its tooltip.
        else if (!ImGuiP.ItemAdd(new ImRect(pos, pos + new Vector2(size)), 0)) return;
        var colors = occupied ? SlotRoles.Colors(Jobs.Mask(job)) : SlotRoles.Colors(mask);
        var draw = ImGui.GetWindowDrawList();
        if (colors.Length == 0) draw.AddRectFilled(pos, pos + new Vector2(size), ImGui.GetColorU32(new Vector4(.25f, .28f, .33f, 1)), 3 * Scale);
        else for (var stripe = 0; stripe < colors.Length; stripe++)
            draw.AddRectFilled(pos + new Vector2(size * stripe / colors.Length, 0), pos + new Vector2(size * (stripe + 1) / colors.Length, size), ImGui.GetColorU32(RoleColors[colors[stripe]]));
        if (occupied && job > 0 && p.Textures.GetFromGameIcon(new GameIconLookup((uint)(62100 + job))).GetWrapOrDefault() is { } texture)
            draw.AddImage(texture.Handle, pos + new Vector2(1 * Scale), pos + new Vector2(size - 1 * Scale));
        if (fit != SlotFit.None)
        {
            using var font = p.IconFont.Push();
            var glyph = (fit == SlotFit.Preferred ? FontAwesomeIcon.Star : FontAwesomeIcon.Check).ToIconString();
            var factor = .7f * slotSize / 22;
            var glyphSize = ImGui.CalcTextSize(glyph) * factor;
            var glyphPos = pos + (new Vector2(size) - glyphSize) / 2;
            glyphPos = PixelAligned(glyphPos);
            var fontSize = ImGui.GetFontSize() * factor;
            draw.AddText(ImGui.GetFont(), fontSize, glyphPos + new Vector2(1 * Scale), ImGui.GetColorU32(new Vector4(0, 0, 0, .8f)), glyph, 0);
            draw.AddText(ImGui.GetFont(), fontSize, glyphPos, ImGui.GetColorU32(Vector4.One), glyph, 0);
        }
        draw.AddRect(pos, pos + new Vector2(size), ImGui.GetColorU32(new Vector4(1, 1, 1, .22f)), 3 * Scale);
        ScoutTooltip("slotTooltip", tooltip);
    }
    private void RecruitmentLine(Listing listing, float rightInset = 0)
    {
        var remaining = listing.Expires - DateTimeOffset.UtcNow;
        Badge(FontAwesomeIcon.Clock, $"{Math.Max(0, (int)remaining.TotalMinutes):00}:{Math.Max(0, remaining.Seconds):00}", "Recruitment time remaining");
        ImGui.SameLine(); Badge(FontAwesomeIcon.Bullseye, (listing.Objective & 8) != 0 ? "Farm" : (listing.Objective & 4) != 0 ? "Prog" : (listing.Objective & 2) != 0 ? "Clear" : "Any", "Party objective");
        if (listing.ItemLevel > 0)
        { ImGui.SameLine(); Badge(FontAwesomeIcon.ShieldAlt, $"i{listing.ItemLevel}", "Minimum item level"); }
        var restrictions = new List<string>();
        if ((listing.Conditions & 2) != 0) restrictions.Add("CLR");
        if ((listing.Conditions & 4) != 0) restrictions.Add("UNC");
        if ((listing.Conditions & 8) != 0) restrictions.Add("WK");
        if ((listing.DutySettings & 1) != 0) restrictions.Add("UNSYNC");
        if ((listing.DutySettings & 2) != 0) restrictions.Add("MIN");
        if ((listing.DutySettings & 4) != 0) restrictions.Add("NE");
        if (listing.OnePerJob) restrictions.Add("1/J");
        if (listing.Private) restrictions.Add("PW");
        if (listing.Beginners) restrictions.Add("NEW");
        if (listing.Loot == 1) restrictions.Add("GREED");
        if (listing.Loot == 2) restrictions.Add("LM");
        if (listing.Languages > 0) restrictions.Add(string.Join("", new[] { (1, "J"), (2, "E"), (4, "D"), (8, "F") }.Where(l => (listing.Languages & l.Item1) != 0).Select(l => l.Item2)));
        if (restrictions.Count > 0)
        {
            ImGui.SameLine();
            OneLine(string.Join(" · ", restrictions), Muted, rightInset);
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("CLR: duty complete · UNC: incomplete · WK: weekly reward unclaimed\nUNSYNC: unrestricted · MIN: minimum item level · NE: no Echo\n1/J: one per job · PW: password · NEW: beginners welcome\nGREED: greed only · LM: lootmaster · J/E/D/F: languages");
        }
    }
    private void Symbol(FontAwesomeIcon icon, Vector4 color)
    {
        var start = ImGui.GetCursorScreenPos();
        var height = ImGui.GetTextLineHeight();
        var side = Math.Min(height, 14 * Scale);
        ImGui.Dummy(new Vector2(side, height));
        using var font = p.IconFont.Push();
        var glyph = icon.ToIconString();
        var natural = ImGui.CalcTextSize(glyph);
        var factor = side / Math.Max(1, Math.Max(natural.X, natural.Y));
        var pos = PixelAligned(start + (new Vector2(side, height) - natural * factor) / 2);
        ImGui.GetWindowDrawList().AddText(ImGui.GetFont(), ImGui.GetFontSize() * factor, pos, ImGui.GetColorU32(color), glyph, 0);
    }
    private void Badge(FontAwesomeIcon icon, string text, string tooltip)
    {
        Symbol(icon, Muted); ImGui.SameLine(0, 3 * Scale); ImGui.TextDisabled(text);
        ScoutTooltip("badgeTooltip" + icon, tooltip);
    }
    private Vector4 ParseColor(double value) => value switch
    {
        >= 99 => new(1, .72f, .75f, 1), >= 95 => new(1, .58f, .23f, 1), >= 75 => new(.77f, .52f, 1, 1),
        >= 50 => new(.40f, .67f, 1, 1), >= 25 => new(.43f, .83f, .50f, 1), _ => Muted,
    };

    private static string ContactName(SocialHit contact) => string.IsNullOrWhiteSpace(contact.Member.Name) ? "Unknown contact" : contact.Member.Name;

    private void ContactParties(IEnumerable<IGrouping<ulong, SocialHit>> parties, float rowHeight)
    {
        var now = DateTimeOffset.UtcNow;
        var lineHeight = ImGui.GetTextLineHeight();
        var width = Math.Max(1, ImGui.GetContentRegionAvail().X);
        foreach (var party in parties)
        {
            var listing = party.First().Listing;
            var canInspect = CanInspect(listing, now);
            if (ScoutRowButton($"##contactParty{listing.Id}", new Vector2(width, party.Count() * rowHeight), !canInspect)) OpenNativeListing(listing);
            if (!ImGui.IsItemVisible()) continue;

            var min = ImGui.GetItemRectMin();
            var right = ImGui.GetItemRectMax().X - 10 * Scale;
            var pos = min + new Vector2(10 * Scale, (rowHeight - lineHeight) / 2);
            var fill = $"{listing.Filled}/{listing.Total}";
            var fillLeft = right - ImGui.CalcTextSize(fill).X;
            var (yours, _) = MarkListing(listing, null, now);
            var duty = (yours ? "Your party · " : "") + p.DutyName(listing);
            var draw = ImGui.GetWindowDrawList();
            var muted = ImGui.GetColorU32(Muted);
            draw.AddText(PixelAligned(new(fillLeft, pos.Y)), muted, fill);
            var first = true;
            foreach (var hit in party)
            {
                var nameBudget = (first ? fillLeft - 8 * Scale : right) - pos.X;
                float nameWidth;
                using (p.HeadingFont.Push())
                {
                    var name = Fit(ContactName(hit), Math.Max(0, nameBudget));
                    draw.AddText(PixelAligned(pos), ImGui.GetColorU32(Theme.Text), name);
                    nameWidth = ImGui.CalcTextSize(name).X;
                }
                if (first && nameWidth < nameBudget)
                    draw.AddText(PixelAligned(pos + new Vector2(nameWidth, 0)), muted, Fit(" · " + duty, nameBudget - nameWidth));
                pos.Y += rowHeight;
                first = false;
            }

            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            {
                if (canInspect) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
                var people = string.Join("\n", party.Select(hit => hit.Member.World.Length == 0 ? ContactName(hit) : $"{ContactName(hit)} @ {hit.Member.World}"));
                ScoutTooltip($"contactParty{listing.Id}", $"{duty} · {fill}\n{people}");
            }
            RecruiterMenu(listing);
        }
    }

    private PreviewMember[] NearbyWithoutListing(SocialHit[] hits)
    {
        var listed = hits.Select(hit => hit.Member.Id).ToHashSet();
        return p.NearbyContacts.Where(member => !listed.Contains(member.Id)).ToArray();
    }

    private void NearbyContactRows(IEnumerable<PreviewMember> nearby)
    {
        foreach (var member in nearby) OneLine($"{member.Name} · In a party nearby", Muted);
    }

    private void ContactSources()
    {
        if (ScoutCheckbox("Friends", ref C.WatchFriends)) p.Post(p.Save);
        ImGui.SameLine(); if (ScoutCheckbox("FC", ref C.WatchFreeCompany)) p.Post(p.Save);
        ScoutTooltip("fcTooltip", "Find FC members using the public Lodestone roster, including while visiting another data center.");
        var contactsLabel = $"Custom contacts · {C.CustomFriends.Count}";
        Material.Accordion("customContacts", contactsLabel, ref materialContactsExpanded, CustomContactEditor, false, true);
        if (ScoutButton("Scan details", small: true)) OpenCompanionPage(CompanionView.ContactScan);
    }

    private void ContactScanDetails()
    {
        ImGui.TextWrapped(p.ScanStatus);
        ImGui.TextWrapped($"Rosters seen for {p.ScannedRosters} of {p.ScannedListings} received listings.");
        ImGui.TextWrapped(p.RemoteRostersUnavailable ? "Remote roster checks are unavailable on this client. Open a listing to see its members."
            : "Remote rosters are checked while FFXIV is in the background, using the current search.");
        ImGui.TextWrapped(p.SocialRosterStatus);
        using (ImRaii.Disabled(!p.ContactActive))
            if (ScoutButton("Refresh rosters", small: true, variant: MaterialButtonVariant.Outlined)) p.Post(p.RefreshSocialRosters);
    }

    private void CustomContactEditor()
    {
        var fieldWidth = ImGui.CalcItemWidth();
        ImGui.SetNextItemWidth(fieldWidth); ScoutTextField("##CustomName", "Character name", ref customName, 64);
        ImGui.SetNextItemWidth(fieldWidth);
        worldOptions ??= p.WorldChoices.Select(world => new MaterialSelectOption(world.Name)).ToArray();
        Material.Autocomplete("##CustomWorld", worldOptions, worldAutocomplete, ref customWorld, small: true, placeholder: "Home world");
        var homeWorld = customWorld >= 0 && customWorld < p.WorldChoices.Length && worldOptions[customWorld].Label == worldAutocomplete.Text
            ? p.WorldChoices[customWorld].Id : (ushort)0;
        using (ImRaii.Disabled(string.IsNullOrWhiteSpace(customName) || homeWorld == 0 || C.CustomFriends.Count >= 512))
            if (ScoutButton("Add contact", small: true, variant: MaterialButtonVariant.Outlined))
            {
                var name = customName.Trim();
                if (!C.CustomFriends.Any(w => w.World == homeWorld && w.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                { C.CustomFriends.Add(new WatchedPlayer { Name = name, World = homeWorld }); p.Post(p.Save); }
                customName = "";
            }
        foreach (var person in C.CustomFriends.ToArray())
        {
            ImGui.PushID(person.Name + ":" + person.World);
            if (Icon(FontAwesomeIcon.Trash, "removePerson", "Remove contact")) { C.CustomFriends.Remove(person); p.Post(p.Save); }
            ImGui.SameLine(); OneLine(person.Name + " @ " + p.WorldChoices.FirstOrDefault(w => w.Id == person.World).Name, Theme.Text);
            ImGui.PopID();
        }
    }
}
