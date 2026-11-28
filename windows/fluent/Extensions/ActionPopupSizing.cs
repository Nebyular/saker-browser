using System.ComponentModel;
using System.Runtime.InteropServices;

namespace SakerBrowser.Extensions;

internal readonly record struct PopupPixelSize(int Width,int Height);
internal readonly record struct PopupPixelRect(int X,int Y,int Width,int Height);

// Initial fallback and measured content share one bounded presentation policy.
// All rectangles here are physical screen pixels; only ClientSize accepts CSS
// dimensions. Native WebKit continues to own document layout and scrolling.
internal static class ActionPopupSizing
{
    internal const int ViewportCssWidth=320,ViewportCssHeight=600;
    internal const double MaximumCssWidth=800,MaximumCssHeight=600;

    internal static PopupPixelSize ContentClientSize(double width,double height,double scale)
    {
        ValidateScale(scale);
        if(!double.IsFinite(width) || !double.IsFinite(height) || width<=0 || height<=0)throw new ArgumentOutOfRangeException(nameof(width));
        return new(Physical(Math.Clamp(Math.Ceiling(width),25,MaximumCssWidth),scale),Physical(Math.Clamp(Math.Ceiling(height),25,MaximumCssHeight),scale));
    }

    internal static PopupPixelSize ClientSize(double headerCssHeight,double scale)
    {
        ValidateScale(scale);
        if(!double.IsFinite(headerCssHeight) || headerCssHeight<0 || headerCssHeight>4096)throw new ArgumentOutOfRangeException(nameof(headerCssHeight));
        return new(Physical(ViewportCssWidth,scale),Physical(ViewportCssHeight+headerCssHeight,scale));
    }

    internal static PopupPixelRect Place(PopupPixelRect area,PopupPixelRect? owner,PopupPixelSize actualOuter,double scale,PopupPixelRect? actionAnchor=null)
    {
        ValidateScale(scale);
        if(area.Width<=0 || area.Height<=0 || actualOuter.Width<=0 || actualOuter.Height<=0)throw new ArgumentOutOfRangeException(nameof(area));
        var width=Math.Min(area.Width,actualOuter.Width);var height=Math.Min(area.Height,actualOuter.Height);
        var right=(long)area.X+area.Width;var bottom=(long)area.Y+area.Height;
        var x=(long)area.X+(area.Width-width)/2;var y=(long)area.Y+(area.Height-height)/2;
        if(owner is {} anchor){x=(long)anchor.X+anchor.Width-width-Physical(20,scale);y=(long)anchor.Y+Physical(80,scale);}
        if(actionAnchor is {} button){
            // Toolbar bounds are already physical screen coordinates. Prefer
            // below the actual icon, flip above when it fits, then clamp only
            // when neither side has enough room on the owning work area.
            var gap=Physical(4,scale);
            x=(long)button.X+button.Width-width;
            var below=(long)button.Y+button.Height+gap;var above=(long)button.Y-height-gap;
            y=below+height<=bottom?below:above>=area.Y?above:below;
        }
        return new(checked((int)Math.Clamp(x,area.X,right-width)),checked((int)Math.Clamp(y,area.Y,bottom-height)),width,height);
    }

    // MONITORINFO.rcWork is in virtual-screen coordinates, including monitors
    // left/above the primary. No guessed title-bar height or primary-screen clamp.
    internal static PopupPixelRect WorkArea(IntPtr owner)
    {
        var monitor=MonitorFromWindow(owner,2);if(monitor==IntPtr.Zero)throw new InvalidOperationException("The owning display is unavailable.");
        var info=new MonitorInfo{Size=checked((uint)Marshal.SizeOf<MonitorInfo>())};
        if(!GetMonitorInfoW(monitor,ref info))throw new Win32Exception(Marshal.GetLastWin32Error());
        var result=new PopupPixelRect(info.Work.Left,info.Work.Top,checked(info.Work.Right-info.Work.Left),checked(info.Work.Bottom-info.Work.Top));
        if(result.Width<=0 || result.Height<=0)throw new InvalidOperationException("The owning display has no usable area.");return result;
    }

    private static int Physical(double css,double scale)=>checked((int)Math.Round(css*scale,MidpointRounding.AwayFromZero));
    private static void ValidateScale(double scale)
    {if(!double.IsFinite(scale) || scale<=0 || scale>16)throw new ArgumentOutOfRangeException(nameof(scale));}
    [StructLayout(LayoutKind.Sequential)] private struct NativeRect {public int Left,Top,Right,Bottom;}
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo {public uint Size;public NativeRect Monitor,Work;public uint Flags;}
    [DllImport("user32.dll",ExactSpelling=true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr MonitorFromWindow(IntPtr window,uint flags);
    [DllImport("user32.dll",ExactSpelling=true,SetLastError=true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(IntPtr monitor,ref MonitorInfo info);
}
