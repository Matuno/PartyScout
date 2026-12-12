namespace PartyScout.Core;

internal enum ListingRefreshPath { Wait, Native, Independent }

internal sealed class ListingRefreshRequests
{
    private readonly HashSet<ushort> pending = [];
    private int offset;
    private ushort? collecting;
    private bool completed;

    internal bool CanSend => collecting is null && pending.Count < 32;
    internal bool HasOutstanding => pending.Count != 0;

    internal ushort? Begin(ushort nextNative)
    {
        if (!CanSend) return null;
        // Leave at least a quarter of the sequence space between pending Watch traffic and new native searches.
        for (var i = pending.Count; i >= 0; i--)
        {
            var id = unchecked((ushort)(nextNative + 0x4000 + (offset++ & 0x7fff)));
            if (!pending.Add(id)) continue;
            collecting = id;
            return id;
        }
        return null;
    }

    internal bool Owns(uint id) => id <= ushort.MaxValue && pending.Contains((ushort)id);

    internal bool Observe(ushort id, bool final)
    {
        var collect = id == collecting;
        if (final)
        {
            pending.Remove(id);
            if (collect)
            {
                collecting = null;
                completed = true;
            }
        }
        return collect;
    }

    internal void Cancel()
    {
        // Keep the IDs for any replies still on their way after timeouts or Stop.
        collecting = null;
        completed = false;
    }

    internal void Remove(ushort id)
    {
        pending.Remove(id);
        if (id == collecting) collecting = null;
    }

    internal bool TakeCompleted()
    {
        var value = completed;
        completed = false;
        return value;
    }
}
