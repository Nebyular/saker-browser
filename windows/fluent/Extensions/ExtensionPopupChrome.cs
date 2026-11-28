using System.Runtime.InteropServices;

namespace SakerBrowser.Extensions;

internal enum ExtensionPopupPaintPhase { None,Initial,Controls }

// UI-thread presentation milestones, not provider state. An initial empty
// document can be presented before its same-sized controls arrive. Retain
// that real layout event for one later repaint, never a timer or idle loop.
internal sealed class ExtensionPopupPaintState
{
    private long generation=-1;
    private bool initialRequested,controlsSeen,controlsRequested,ended;

    internal void Observe(long documentGeneration,bool hasControls)
    {
        if(ended || documentGeneration<generation || documentGeneration<0)return;
        if(documentGeneration!=generation){generation=documentGeneration;initialRequested=false;controlsSeen=false;controlsRequested=false;}
        controlsSeen|=hasControls;
    }
    internal ExtensionPopupPaintPhase Request(long documentGeneration)
    {
        if(ended || documentGeneration<0 || documentGeneration!=generation)return ExtensionPopupPaintPhase.None;
        if(!initialRequested){initialRequested=true;controlsRequested=controlsSeen;return ExtensionPopupPaintPhase.Initial;}
        if(controlsSeen && !controlsRequested){controlsRequested=true;return ExtensionPopupPaintPhase.Controls;}
        return ExtensionPopupPaintPhase.None;
    }
    internal void End()=>ended=true;
}

// Action-popup presentation only. Do not apply this to the main browser,
// settings tabs or extension-created editor windows. The package continues to
// own its HTML/CSS borders; only redundant native non-client edges are removed.
internal static class ExtensionPopupChrome
{
    private const int WindowStyle=-16,ExtendedStyle=-20;
    private const long NativeFrame=0x00800000L|0x00400000L|0x00040000L;
    private const long NativeEdges=0x00000001L|0x00000100L|0x00000200L|0x00020000L;
    private const uint FrameChanged=0x0001|0x0002|0x0004|0x0010|0x0020;
    private const uint BorderColor=34,CornerPreference=33,DefaultBorderColor=0xFFFFFFFF,Round=2;

    internal static void ConfigurePanel(IntPtr panel,IntPtr container)
    {
        if(panel==IntPtr.Zero)throw new ArgumentException("A popup window is required.",nameof(panel));
        RemoveNativeEdges(panel);
        RemoveNativeEdges(container);
        // Let Windows 11 own the transient panel's border/corners. This is a
        // supported DWM opt-in for captionless frames, not a custom region or
        // shadow window; the WebKit content and its CSS keep their full bounds.
        // DWM may decline the hint (for example under remote/system policies).
        SetDwm(panel,BorderColor,DefaultBorderColor);
        SetDwm(panel,CornerPreference,Round);
    }

    internal static void ConfigureWebView(IntPtr view)=>RemoveNativeEdges(view);

    private static void RemoveNativeEdges(IntPtr window)
    {
        if(window==IntPtr.Zero)return;
        var style=NativeWindow.GetWindowLongPtr(window,WindowStyle).ToInt64();
        var extended=NativeWindow.GetWindowLongPtr(window,ExtendedStyle).ToInt64();
        var plain=style&~NativeFrame;var plainExtended=extended&~NativeEdges;
        if(style==plain && extended==plainExtended)return;
        if(style!=plain)NativeWindow.SetWindowLongPtr(window,WindowStyle,new IntPtr(plain));
        if(extended!=plainExtended)NativeWindow.SetWindowLongPtr(window,ExtendedStyle,new IntPtr(plainExtended));
        // Preserve ownership, child/clipping/layered styles, activation and
        // z-order. FRAMECHANGED recalculates only this window's non-client area.
        NativeWindow.SetWindowPos(window,IntPtr.Zero,0,0,0,0,FrameChanged);
    }

    private static void SetDwm(IntPtr window,uint attribute,uint value)
    {
        var result=DwmSetWindowAttribute(window,attribute,ref value,sizeof(uint));
        if(result<0)Log.Write("Popup frame attribute unavailable: "+attribute);
    }

    [DllImport("dwmapi.dll",ExactSpelling=true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int DwmSetWindowAttribute(IntPtr window,uint attribute,ref uint value,uint bytes);
}
