using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace SakerBrowser;

internal sealed class BrowserWindowPixels(byte[] pixels,int width,int height):IDisposable
{
    internal byte[] Pixels {get;}=pixels;
    internal int Width {get;}=width;
    internal int Height {get;}=height;
    public void Dispose()=>Array.Clear(Pixels);
}

// Copy only the validated on-screen rectangle of this foreground, unobscured
// window. A window DC contains the legacy STATIC/GDI surface, not its WinUI/GPU
// composition; the display DC supplies those visible pixels. No full desktop
// image is allocated/read. Reject foreign overlap/movement before and after.
internal static class BrowserVisibleWindowCapture
{
    internal static BrowserWindowPixels Capture(IntPtr window)
    {
        var bounds=Validate(window);DwmFlush();bounds=Validate(window);
        int width=bounds.Right-bounds.Left,height=bounds.Bottom-bounds.Top;
        if(width<=0||height<=0||width>8192||height>8192||(long)width*height>32_000_000)throw new InvalidOperationException("Resize the browser before capturing it.");
        if(!NativeWindow.GetWindowRect(window,out var outer))throw new Win32Exception();
        IntPtr source=IntPtr.Zero,dc=IntPtr.Zero,bitmap=IntPtr.Zero,previous=IntPtr.Zero;byte[]? pixels=null;
        try{
            source=GetDC(IntPtr.Zero);if(source==IntPtr.Zero)throw new Win32Exception();
            dc=CreateCompatibleDC(source);if(dc==IntPtr.Zero)throw new Win32Exception();
            var info=new BitmapInfo{Size=40,Width=width,Height=-height,Planes=1,BitCount=32};
            bitmap=CreateDIBSection(dc,ref info,0,out var address,IntPtr.Zero,0);if(bitmap==IntPtr.Zero||address==IntPtr.Zero)throw new Win32Exception();
            previous=SelectObject(dc,bitmap);if(previous==IntPtr.Zero||previous==new IntPtr(-1))throw new Win32Exception();
            pixels=new byte[checked(width*height*4)];Marshal.Copy(pixels,0,address,pixels.Length);
            if(!BitBlt(dc,0,0,width,height,source,bounds.Left,bounds.Top,0x00CC0020|0x40000000)||!GdiFlush())throw new Win32Exception();
            if(!Same(bounds,Validate(window))||!NativeWindow.GetWindowRect(window,out var afterOuter)||!Same(outer,afterOuter))throw new InvalidOperationException("Don't move or cover Saker while the picture is taken.");
            Marshal.Copy(address,pixels,0,pixels.Length);for(int i=3;i<pixels.Length;i+=4)pixels[i]=255;
            var result=new BrowserWindowPixels(pixels,width,height);pixels=null;return result;
        }finally{
            if(pixels!=null)Array.Clear(pixels);
            if(previous!=IntPtr.Zero&&previous!=new IntPtr(-1)&&dc!=IntPtr.Zero)SelectObject(dc,previous);
            if(bitmap!=IntPtr.Zero)DeleteObject(bitmap);if(dc!=IntPtr.Zero)DeleteDC(dc);if(source!=IntPtr.Zero)ReleaseDC(IntPtr.Zero,source);
        }
    }
    private static WK.Rect Validate(IntPtr window)
    {
        var foreground=GetForegroundWindow();
        // WinUI can retain an owned popup-site HWND while its in-tree dialog
        // closes. Foreground belongs to the same browser owner, not necessarily
        // the exact main HWND. External-process dialogs still fail this check.
        bool foregroundOwned=foreground==window||GetAncestor(foreground,3)==window&&GetWindowThreadProcessId(foreground,out uint foregroundProcess)!=0&&foregroundProcess==Environment.ProcessId;
        if(!foregroundOwned||!NativeWindow.IsWindowVisible(window)||IsIconic(window)||GetAncestor(window,2)!=window||GetWindowThreadProcessId(window,out uint process)==0||process!=Environment.ProcessId||DwmGetWindowAttribute(window,9,out WK.Rect bounds,16)!=0){
            Log.Write("Saker capture precondition unavailable: foregroundOwned="+foregroundOwned);
            throw new InvalidOperationException("Keep this Saker window in front while capturing.");
        }
        // A maximized HWND can retain invisible resize margins beyond the
        // monitor work area. Those margins are not browser pixels and must not
        // be mistaken for overlap with the taskbar.
        if(IsZoomed(window)){
            var monitor=new MonitorInfo{Size=40};
            if(GetMonitorInfoW(MonitorFromWindow(window,2),ref monitor)){
                bounds.Left=Math.Max(bounds.Left,monitor.Work.Left);bounds.Top=Math.Max(bounds.Top,monitor.Work.Top);
                bounds.Right=Math.Min(bounds.Right,monitor.Work.Right);bounds.Bottom=Math.Min(bounds.Bottom,monitor.Work.Bottom);
            }
        }
        int virtualLeft=GetSystemMetrics(76),virtualTop=GetSystemMetrics(77),virtualWidth=GetSystemMetrics(78),virtualHeight=GetSystemMetrics(79);
        if(bounds.Left<virtualLeft||bounds.Top<virtualTop||bounds.Right>virtualLeft+virtualWidth||bounds.Bottom>virtualTop+virtualHeight)
            throw new InvalidOperationException("Keep Saker fully on screen before capturing.");
        var seen=new HashSet<IntPtr>();var above=NativeWindow.GetWindow(window,3);
        while(above!=IntPtr.Zero){
            if(!seen.Add(above)||seen.Count>4096)throw new InvalidOperationException("The window was covered or hidden while the picture was taken.");
            if(NativeWindow.IsWindowVisible(above)&&!IsIconic(above)&&NativeWindow.GetWindowRect(above,out var rectangle)&&Intersects(bounds,rectangle)){
                bool ownSite=GetWindowThreadProcessId(above,out uint ownerProcess)!=0&&ownerProcess==Environment.ProcessId&&GetAncestor(above,3)==window;
                uint cloaked=0;_=DwmGetWindowAttribute(above,14,out cloaked,4);
                bool transparent=GetLayeredWindowAttributes(above,out _,out byte alpha,out uint layerFlags)&&(layerFlags&2)!=0&&alpha==0;
                if(!ownSite&&!transparent&&cloaked==0){
                    var nativeClass=new StringBuilder(128);_=NativeWindow.GetClassNameW(above,nativeClass,nativeClass.Capacity);
                    string kind=new(nativeClass.ToString().Take(64).Select(c=>char.IsAsciiLetterOrDigit(c)||c is '.' or '_' or '-'?c:'_').ToArray());
                    // Native class/style/geometry only: never another window's
                    // title, text, image, URL or report payload.
                    Log.Write("Saker capture precondition unavailable: externalOccluder=true class="+kind+" style="+NativeWindow.GetWindowLongPtr(above,-20).ToInt64().ToString("x")+" bounds="+rectangle.Left+","+rectangle.Top+","+rectangle.Right+","+rectangle.Bottom+" alpha="+(GetLayeredWindowAttributes(above,out _,out byte diagnosticAlpha,out _)?diagnosticAlpha:-1));
                    throw new InvalidOperationException("Move other windows away from Saker before capturing.");
                }
            }
            above=NativeWindow.GetWindow(above,3);
        }
        return bounds;
    }
    private static bool Intersects(WK.Rect a,WK.Rect b)=>a.Left<b.Right&&b.Left<a.Right&&a.Top<b.Bottom&&b.Top<a.Bottom;
    private static bool Same(WK.Rect a,WK.Rect b)=>a.Left==b.Left&&a.Top==b.Top&&a.Right==b.Right&&a.Bottom==b.Bottom;
    [StructLayout(LayoutKind.Sequential)] private struct BitmapInfo {internal uint Size;internal int Width,Height;internal ushort Planes,BitCount;internal uint Compression,SizeImage;internal int XPelsPerMeter,YPelsPerMeter;internal uint ClrUsed,ClrImportant,Color;}
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo {internal uint Size;internal WK.Rect Monitor,Work;internal uint Flags;}
    [DllImport("user32.dll",SetLastError=true)] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd,IntPtr dc);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd,uint flags);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern bool GetMonitorInfoW(IntPtr monitor,ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern bool GetLayeredWindowAttributes(IntPtr hwnd,out uint key,out byte alpha,out uint flags);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd,uint flags);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd,out uint process);
    [DllImport("dwmapi.dll")] private static extern int DwmFlush();
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd,uint attribute,out WK.Rect value,uint bytes);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd,uint attribute,out uint value,uint bytes);
    [DllImport("gdi32.dll",SetLastError=true)] private static extern IntPtr CreateCompatibleDC(IntPtr source);
    [DllImport("gdi32.dll",SetLastError=true)] private static extern IntPtr CreateDIBSection(IntPtr dc,ref BitmapInfo info,uint usage,out IntPtr bits,IntPtr section,uint offset);
    [DllImport("gdi32.dll",SetLastError=true)] private static extern IntPtr SelectObject(IntPtr dc,IntPtr value);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr value);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll",SetLastError=true)] private static extern bool BitBlt(IntPtr target,int x,int y,int width,int height,IntPtr source,int sourceX,int sourceY,uint operation);
    [DllImport("gdi32.dll",SetLastError=true)] private static extern bool GdiFlush();
}
