using System.Runtime.InteropServices;

namespace SakerBrowser;

internal static class PageToolsNative
{
    private const string Library="WebKit2.dll";
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void ProposedMenu(IntPtr page,IntPtr proposed,out IntPtr replacement,IntPtr hitTest,IntPtr userData,IntPtr clientInfo);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void MenuChosen(IntPtr page,IntPtr item,IntPtr clientInfo);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void MenuDismissed(IntPtr page,IntPtr clientInfo);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void SourceReturned(IntPtr source,IntPtr error,IntPtr context);
    [StructLayout(LayoutKind.Sequential)] internal struct ContextMenuClient
    {
        internal int Version;internal IntPtr ClientInfo;
        // Pinned V2: base16 + four callback slots =48 bytes x64. Slot0 is
        // obsolete V0; custom selection1, dismissal2, synchronous builder3.
        [MarshalAs(UnmanagedType.ByValArray,SizeConst=4)] internal IntPtr[] Callbacks;
    }
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern void WKPageSetPageContextMenuClient(IntPtr page,ref ContextMenuClient client);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern UIntPtr WKArrayGetSize(IntPtr array);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKArrayGetItemAtIndex(IntPtr array,UIntPtr index);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKArrayCreate([In] IntPtr[] values,UIntPtr count);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKContextMenuItemCreateAsAction(uint tag,IntPtr title,[MarshalAs(UnmanagedType.I1)] bool enabled);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKContextMenuItemCreateAsCheckableAction(uint tag,IntPtr title,[MarshalAs(UnmanagedType.I1)] bool enabled,[MarshalAs(UnmanagedType.I1)] bool @checked);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKContextMenuItemCreateAsSubmenu(IntPtr title,[MarshalAs(UnmanagedType.I1)] bool enabled,IntPtr items);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKContextMenuItemSeparatorItem();
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern uint WKContextMenuItemGetTag(IntPtr item);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKHitTestResultCopyAbsoluteLinkURL(IntPtr hitTest);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKHitTestResultCopyAbsoluteImageURL(IntPtr hitTest);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] internal static extern bool WKHitTestResultIsContentEditable(IntPtr hitTest);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern uint WKDictionaryGetTypeID();
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern UIntPtr WKDictionaryGetSize(IntPtr dictionary);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKDictionaryGetItemForKey(IntPtr dictionary,IntPtr key);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern uint WKFrameGetTypeID();
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKFrameGetPage(IntPtr frame);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKFrameCreateFrameHandle(IntPtr frame);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern ulong WKFrameHandleGetFrameID(IntPtr frameHandle);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKPageGetMainFrame(IntPtr page);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern void WKPageGetSourceForFrame(IntPtr page,IntPtr frame,IntPtr context,SourceReturned completion);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKPageGetInspector(IntPtr page);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern void WKInspectorShow(IntPtr inspector);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern void WKInspectorClose(IntPtr inspector);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern void WKViewWindowAncestryDidChange(IntPtr view);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] internal static extern bool WKInspectorIsVisible(IntPtr inspector);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern void WKPreferencesSetDeveloperExtrasEnabled(IntPtr preferences,[MarshalAs(UnmanagedType.I1)] bool enabled);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern void WKPageSetMuted(IntPtr page,uint flags);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] internal static extern bool WKPageIsPlayingAudio(IntPtr page);

    internal const uint MenuModeFlags=0x00000004|0x00000008|0x00000010;
    [StructLayout(LayoutKind.Sequential)] internal struct GuiThreadInfo
    {
        internal uint Size,Flags;
        internal IntPtr Active,Focus,Capture,MenuOwner,MoveSize,Caret;
        internal WK.Rect CaretRect;
    }
    [DllImport("kernel32.dll")] internal static extern uint GetCurrentThreadId();
    [DllImport("user32.dll",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)] internal static extern bool GetGUIThreadInfo(uint threadId,ref GuiThreadInfo info);
}
