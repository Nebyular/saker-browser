using System.ComponentModel;
using System.Runtime.InteropServices;
namespace SakerBrowser;
internal static class NativeWindow
{
    internal const uint Child=0x40000000,ClipChildren=0x02000000,ClipSiblings=0x04000000;
    [DllImport("user32.dll",CharSet=CharSet.Unicode,SetLastError=true)] internal static extern IntPtr CreateWindowExW(uint ex,string cls,string title,uint style,int x,int y,int w,int h,IntPtr parent,IntPtr menu,IntPtr instance,IntPtr param);
    [DllImport("user32.dll",SetLastError=true)] internal static extern bool SetWindowPos(IntPtr hwnd,IntPtr after,int x,int y,int w,int h,uint flags);
    [DllImport("user32.dll")] internal static extern short GetKeyState(int key);
    [DllImport("user32.dll")] internal static extern IntPtr GetFocus();
    [DllImport("user32.dll")] internal static extern bool GetClientRect(IntPtr hwnd,out WK.Rect rect);
    [DllImport("user32.dll")] internal static extern bool GetWindowRect(IntPtr hwnd,out WK.Rect rect);
    [DllImport("user32.dll")] internal static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] internal static extern IntPtr GetCapture();
    [DllImport("user32.dll")] internal static extern IntPtr SetCapture(IntPtr hwnd);
    [DllImport("user32.dll")] internal static extern bool ReleaseCapture();
    [DllImport("user32.dll")] internal static extern IntPtr GetParent(IntPtr hwnd);
    [DllImport("user32.dll")] internal static extern IntPtr GetWindow(IntPtr hwnd,uint command);
    [DllImport("user32.dll",EntryPoint="GetWindowLongPtrW")] internal static extern IntPtr GetWindowLongPtr(IntPtr hwnd,int index);
    [DllImport("user32.dll",EntryPoint="SetWindowLongPtrW",SetLastError=true)] internal static extern IntPtr SetWindowLongPtr(IntPtr hwnd,int index,IntPtr value);
    [DllImport("user32.dll",SetLastError=true)] internal static extern bool SetLayeredWindowAttributes(IntPtr hwnd,uint color,byte alpha,uint flags);
    [DllImport("user32.dll")] internal static extern bool RedrawWindow(IntPtr hwnd,IntPtr rect,IntPtr region,uint flags);
    [DllImport("user32.dll")] internal static extern IntPtr SendMessageW(IntPtr hwnd,uint message,IntPtr wParam,IntPtr lParam);
    [DllImport("user32.dll",ExactSpelling=true,SetLastError=true)] internal static extern bool PostMessageW(IntPtr hwnd,uint message,IntPtr wParam,IntPtr lParam);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] internal static extern int GetClassNameW(IntPtr hwnd,System.Text.StringBuilder text,int count);
    [DllImport("ole32.dll")] internal static extern int OleInitialize(IntPtr reserved);
    [DllImport("ole32.dll")] internal static extern void OleUninitialize();
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] internal static extern IntPtr LoadLibraryExW(string path,IntPtr file,uint flags);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] internal delegate IntPtr SubclassProc(IntPtr hwnd,uint message,IntPtr wParam,IntPtr lParam,UIntPtr id,IntPtr data);
    [DllImport("comctl32.dll",SetLastError=true)] internal static extern bool SetWindowSubclass(IntPtr hwnd,SubclassProc callback,UIntPtr id,IntPtr data);
    [DllImport("comctl32.dll")] internal static extern bool RemoveWindowSubclass(IntPtr hwnd,SubclassProc callback,UIntPtr id);
    [DllImport("comctl32.dll")] internal static extern IntPtr DefSubclassProc(IntPtr hwnd,uint message,IntPtr wParam,IntPtr lParam);
    internal static IntPtr CreateContainer(IntPtr parent)
    {
        var result=CreateWindowExW(0,"STATIC","WebKit content",Child|ClipChildren|ClipSiblings,0,0,1,1,parent,IntPtr.Zero,IntPtr.Zero,IntPtr.Zero);
        if(result==IntPtr.Zero)throw new Win32Exception(Marshal.GetLastWin32Error());return result;
    }
    internal static string Describe(IntPtr hwnd)
    {
        var name=new System.Text.StringBuilder(256);GetClassNameW(hwnd,name,name.Capacity);
        GetClientRect(hwnd,out var c);GetWindowRect(hwnd,out var r);
        return $"hwnd=0x{hwnd.ToInt64():X} class={name} parent=0x{GetParent(hwnd).ToInt64():X} visible={IsWindowVisible(hwnd)} style=0x{GetWindowLongPtr(hwnd,-16).ToInt64():X} exstyle=0x{GetWindowLongPtr(hwnd,-20).ToInt64():X} client={c.Left},{c.Top},{c.Right},{c.Bottom} screen={r.Left},{r.Top},{r.Right},{r.Bottom} previousSibling=0x{GetWindow(hwnd,3).ToInt64():X}";
    }
}
