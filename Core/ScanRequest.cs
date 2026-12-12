namespace PartyScout.Core;

// A reply can lack an identity. In that case an outstanding native request wins.
internal sealed class ScanRequest
{
    private (ulong Id, DateTimeOffset Until) manual;
    private bool manualMayOwnReply;
    internal ulong Id { get; private set; }
    internal DateTimeOffset SentAt { get; private set; }
    internal bool Pending(DateTimeOffset now) => Id != 0 && now < SentAt.AddSeconds(5);
    internal bool AwaitingReply(DateTimeOffset now) => Id != 0 && now < SentAt.AddSeconds(30);
    internal bool ManualRequestPending(DateTimeOffset now) => now < manual.Until;
    internal bool CanSend(DateTimeOffset now) => !AwaitingReply(now) && !ManualRequestPending(now);

    internal void Begin(ulong id, DateTimeOffset now)
    {
        Id = id;
        SentAt = now;
        manualMayOwnReply = false;
    }

    internal void ObserveManualRequest(ulong id, DateTimeOffset now)
    {
        manual = (now < manual.Until ? 0 : id, now.AddSeconds(30));
        if (AwaitingReply(now) && (id == 0 || id == Id)) manualMayOwnReply = true;
    }

    internal void ObserveManualReply(ulong id)
    {
        if (id != 0 && id == manual.Id) manual = default;
    }

    internal bool Matches(ulong id, DateTimeOffset now) => id == Id && AwaitingReply(now);
    internal bool ForwardMatchingReplyToManual(ulong id)
    {
        if (!manualMayOwnReply) return false;
        if (id == manual.Id)
        {
            // The first matching reply satisfies the manual request. The second is still ours.
            manual = default;
            manualMayOwnReply = false;
        }
        return true;
    }

    internal bool OwnsError(DateTimeOffset now) => AwaitingReply(now) && !ManualRequestPending(now) && !manualMayOwnReply;
    internal void Finish() => Id = 0;
}
