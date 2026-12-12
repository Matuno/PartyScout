using Dalamud.Game;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using Lumina.Excel.Sheets;

namespace PartyScout;

internal sealed unsafe class ScanErrors(IFramework framework, IDataManager data, IGameInteropProvider interop, IPluginLog log,
    Func<DateTimeOffset, bool> listingError, Func<DateTimeOffset, bool> plateError) : IDisposable
{
    private const uint ListingFailed = 974;
    private const string PlateMissing = "Unable to display adventurer plate, as it has not yet been created.";
    private const string PlatePrivate = "Unable to display adventurer plate due to privacy restrictions.";
    private Hook<RaptureLogModule.Delegates.ShowLogMessage>? hook;
    private bool unavailable;
    private volatile bool disposed;

    internal int SuppressedListingErrors { get; private set; }
    internal int SuppressedPlateErrors { get; private set; }

    internal bool Enable()
    {
        if (unavailable || disposed) return false;
        if (hook is not null) return true;
        try
        {
            var rows = data.GetExcelSheet<LogMessage>(ClientLanguage.English);
            if (rows.GetRow(ListingFailed).Text.ToString() != "Could not retrieve party recruitment information." ||
                rows.GetRow(5856).Text.ToString() != PlateMissing || rows.GetRow(5857).Text.ToString() != PlateMissing ||
                rows.GetRow(5858).Text.ToString() != PlatePrivate || rows.GetRow(5859).Text.ToString() != PlatePrivate)
                throw new InvalidOperationException();
            hook = interop.HookFromAddress<RaptureLogModule.Delegates.ShowLogMessage>(
                RaptureLogModule.Addresses.ShowLogMessage.Value, OnLogMessage);
            hook.Enable();
            return true;
        }
        catch
        {
            unavailable = true;
            hook?.Dispose();
            log.Warning("Party Scout paused background requests because the game error filter could not be verified.");
            return false;
        }
    }

    private void OnLogMessage(RaptureLogModule* module, uint id)
    {
        if (!disposed && framework.IsInFrameworkUpdateThread)
        {
            if (id == ListingFailed && listingError(DateTimeOffset.UtcNow))
            {
                SuppressedListingErrors++;
                return;
            }
            if (id is >= 5856 and <= 5859 && plateError(DateTimeOffset.UtcNow))
            {
                SuppressedPlateErrors++;
                return;
            }
        }
        hook!.OriginalDisposeSafe(module, id);
    }

    public void Dispose()
    {
        disposed = true;
        hook?.Dispose();
    }
}
