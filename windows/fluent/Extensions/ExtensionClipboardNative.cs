using Microsoft.UI.Dispatching;
using Windows.ApplicationModel.DataTransfer;

namespace SakerBrowser.Extensions;

internal static class ExtensionClipboardNative
{
    internal static bool Supported=>OperatingSystem.IsWindowsVersionAtLeast(10,0,17763);
    internal static bool WriteText(string text)
    {
        if(!Supported || DispatcherQueue.GetForCurrentThread()==null)throw new InvalidOperationException("Clipboard writes require the Windows UI dispatcher.");
        var package=new DataPackage{RequestedOperation=DataPackageOperation.Copy};
        package.SetText(text);
        // These are per-copy options, not changes to Windows settings. No read,
        // Flush, history inspection, timer or automatic later Clear is used.
        return Clipboard.SetContentWithOptions(package,new ClipboardContentOptions{IsAllowedInHistory=false,IsRoamable=false});
    }
}
