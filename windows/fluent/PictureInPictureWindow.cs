using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics;
using VirtualKey=Windows.System.VirtualKey;
using Windows.UI;
using Colors=Microsoft.UI.Colors;

namespace SakerBrowser;

// One floating presentation of the original element. No URL, second decoder,
// screenshot encoder or unbounded frame queue is used by this window.
internal sealed class PictureInPictureWindow : Window
{
    private readonly Action<uint,double> command;
    private readonly Action returnToTab;
    private readonly Action closed;
    private readonly Action pull;
    private readonly Image image=new(){Stretch=Stretch.Uniform};
    private readonly TextBlock loading=new(){Text="Opening video…",HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center,Foreground=new SolidColorBrush(Colors.White)};
    private readonly Button play=new(),mute=new();
    private readonly Slider seek=new(){Minimum=0,Maximum=1,IsEnabled=false,HorizontalAlignment=HorizontalAlignment.Stretch};
    private readonly TextBlock time=new(){Text="0:00",VerticalAlignment=VerticalAlignment.Center};
    private readonly DispatcherQueueTimer frameTimer;
    private readonly WriteableBitmap bitmap=new(PictureInPictureNative.Width,PictureInPictureNative.Height);
    private readonly byte[] pixels=new byte[PictureInPictureNative.Bytes];
    private readonly Stream pixelStream;
    private FrameworkElement? geometryContent;
    private XamlRoot? geometryRoot;
    private RectInt32 geometryWorkArea;
    private uint geometryDpi;
    private bool fittingGeometry;
    private bool ended,updating,paused=true,muted,seekDragging;
    internal bool Ended=>ended;
    internal PictureInPictureWindow(IntPtr sourceWindow,Action pull,Action<uint,double> command,Action returnToTab,Action closed)
    {
        this.pull=pull;this.command=command;this.returnToTab=returnToTab;this.closed=closed;
        pixelStream=bitmap.PixelBuffer.AsStream();
        frameTimer=DispatcherQueue.CreateTimer();frameTimer.Interval=TimeSpan.FromMilliseconds(34);frameTimer.Tick+=FrameTick;
        Closed+=(_,_)=>Release();
        try{
        Title="Picture-in-picture — Saker";SakerBrand.ConfigureWindowIcon(this);
        var root=new Grid {RowDefinitions={new(){Height=new GridLength(1,GridUnitType.Star)},new(){Height=GridLength.Auto}}};
        var video=new Grid {Background=new SolidColorBrush(Colors.Black)};video.Children.Add(image);video.Children.Add(loading);root.Children.Add(video);
        var controls=new Grid {Padding=new Thickness(10,6,10,8),ColumnSpacing=8,RowSpacing=4,Background=new SolidColorBrush(Color.FromArgb(255,32,32,32)),RequestedTheme=ElementTheme.Dark};
        controls.ColumnDefinitions.Add(new(){Width=GridLength.Auto});controls.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});controls.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        controls.RowDefinitions.Add(new(){Height=GridLength.Auto});controls.RowDefinitions.Add(new(){Height=GridLength.Auto});Grid.SetRow(controls,1);root.Children.Add(controls);
        var buttons=new StackPanel {Orientation=Orientation.Horizontal,Spacing=4};Grid.SetColumnSpan(buttons,2);controls.Children.Add(buttons);
        ConfigureButton(play,"Play",Symbol.Play);play.Click+=(_,_)=>Send(paused?1u:2u,0);buttons.Children.Add(play);
        ConfigureButton(mute,"Mute",Symbol.Volume);mute.Click+=(_,_)=>Send(4,muted?0:1);buttons.Children.Add(mute);
        var back=new Button {Content="Back to tab",Padding=new Thickness(10,6,10,6)};AutomationProperties.SetName(back,"Back to source tab");back.Click+=(_,_)=>{if(!ended){returnToTab();Close();}};buttons.Children.Add(back);
        var close=new Button {Content=new FontIcon {Glyph="\uE711",FontSize=14},Width=36,Height=36,Padding=new Thickness(0)};AutomationProperties.SetName(close,"Close picture-in-picture");ToolTipService.SetToolTip(close,"Close picture-in-picture");close.Click+=(_,_)=>Close();Grid.SetColumn(close,2);controls.Children.Add(close);
        Grid.SetRow(seek,1);Grid.SetColumnSpan(seek,2);controls.Children.Add(seek);Grid.SetRow(time,1);Grid.SetColumn(time,2);controls.Children.Add(time);AutomationProperties.SetName(seek,"Video position");
        // Slider handles pointer input internally, so observe handled events as
        // well. Commit once at the end of a drag rather than seeking per frame.
        seek.AddHandler(UIElement.PointerPressedEvent,new Microsoft.UI.Xaml.Input.PointerEventHandler((_,_)=>seekDragging=true),true);
        seek.AddHandler(UIElement.PointerReleasedEvent,new Microsoft.UI.Xaml.Input.PointerEventHandler((_,_)=>CommitSeek(false)),true);
        seek.AddHandler(UIElement.PointerCaptureLostEvent,new Microsoft.UI.Xaml.Input.PointerEventHandler((_,_)=>CommitSeek(false)),true);
        seek.KeyUp+=(_,args)=>{if(args.Key is VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down or VirtualKey.Home or VirtualKey.End or VirtualKey.PageUp or VirtualKey.PageDown)CommitSeek(true);};
        root.KeyDown+=(_,args)=>{if(args.Key==VirtualKey.Escape){Close();args.Handled=true;}};
        Content=root;image.Source=bitmap;
        // Keep the player a separate top-level window: a Win32-owned window is
        // hidden when its browser owner minimizes. MainWindow retains this
        // instance and closes it explicitly before tearing down its source tab.
        // Keep it keyboard-reachable while the browser is minimized, too.
        AppWindow.IsShownInSwitchers=true;
        if(AppWindow.Presenter is OverlappedPresenter presenter){presenter.IsAlwaysOnTop=true;presenter.IsMinimizable=false;presenter.IsMaximizable=false;presenter.IsResizable=true;}
        geometryContent=root;root.Loaded+=GeometryLoaded;AppWindow.Changed+=GeometryWindowChanged;
        ConfigureGeometry(true,sourceWindow);
        }catch{Release();base.Close();throw;}
    }
    private static void ConfigureButton(Button button,string name,Symbol symbol)
    {button.Width=36;button.Height=36;button.Padding=new Thickness(0);button.Content=new SymbolIcon(symbol);AutomationProperties.SetName(button,name);ToolTipService.SetToolTip(button,name);}
    internal void Show(){if(ended)return;Activate();frameTimer.Start();pull();}
    private void FrameTick(DispatcherQueueTimer sender,object args){if(!ended)pull();}
    private void Send(uint action,double value){if(!ended&&!updating)command(action,value);}
    private void CommitSeek(bool keyboard){bool wasDragging=seekDragging;seekDragging=false;if(!ended && !updating && seek.IsEnabled && (wasDragging || keyboard))Send(3,seek.Value);}
    private void GeometryLoaded(object sender,RoutedEventArgs args)
    {
        if(ended)return;
        if(geometryRoot!=geometryContent?.XamlRoot){if(geometryRoot!=null)geometryRoot.Changed-=GeometryRootChanged;geometryRoot=geometryContent?.XamlRoot;if(geometryRoot!=null)geometryRoot.Changed+=GeometryRootChanged;}
        RefreshGeometry();
    }
    private void GeometryRootChanged(XamlRoot sender,XamlRootChangedEventArgs args)=>RefreshGeometry();
    private void GeometryWindowChanged(AppWindow sender,AppWindowChangedEventArgs args)
    {if(args.DidPositionChange||args.DidSizeChange||args.DidPresenterChange)RefreshGeometry();}
    private void RefreshGeometry()
    {try{ConfigureGeometry(false);}catch(Exception error){Log.Write("Picture-in-picture geometry could not update: "+error.GetType().Name);}}
    private void ConfigureGeometry(bool initial,IntPtr sourceWindow=default)
    {
        if(ended||fittingGeometry||AppWindow.Presenter is not OverlappedPresenter presenter)return;
        fittingGeometry=true;
        try{
            var hwnd=WinRT.Interop.WindowNative.GetWindowHandle(this);var reference=initial&&sourceWindow!=IntPtr.Zero?sourceWindow:hwnd;
            var monitor=new MonitorGeometry {Size=(uint)Marshal.SizeOf<MonitorGeometry>()};
            if(!GetMonitorInfoW(MonitorFromWindow(reference,2),ref monitor))throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            var work=new RectInt32(monitor.Work.Left,monitor.Work.Top,monitor.Work.Right-monitor.Work.Left,monitor.Work.Bottom-monitor.Work.Top);
            // Move onto the intended monitor before sizing. All AppWindow and
            // MONITORINFO rectangles are physical pixels; rcWork is in virtual
            // screen coordinates, including negative monitor origins.
            if(initial)AppWindow.Move(new PointInt32(work.X,work.Y));
            uint dpi=GetDpiForWindow(reference);if(dpi==0)dpi=96;
            WK.Rect border=default;
            if(!AdjustWindowRectExForDpi(ref border,unchecked((uint)NativeWindow.GetWindowLongPtr(hwnd,-16).ToInt64()),false,unchecked((uint)NativeWindow.GetWindowLongPtr(hwnd,-20).ToInt64()),dpi))throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            var preferred=new RectInt32(AppWindow.Position.X,AppWindow.Position.Y,AppWindow.Size.Width,AppWindow.Size.Height);
            if(initial)preferred=NativeWindow.GetWindowRect(sourceWindow,out var owner)?new(owner.Left,owner.Top,owner.Right-owner.Left,owner.Bottom-owner.Top):work;
            var fit=FitGeometry(work,dpi,new SizeInt32(border.Right-border.Left,border.Bottom-border.Top),preferred,initial);
            if(presenter.PreferredMinimumWidth!=fit.Minimum.Width)presenter.PreferredMinimumWidth=fit.Minimum.Width;
            if(presenter.PreferredMinimumHeight!=fit.Minimum.Height)presenter.PreferredMinimumHeight=fit.Minimum.Height;
            bool monitorChanged=dpi!=geometryDpi||!work.Equals(geometryWorkArea);
            geometryDpi=dpi;geometryWorkArea=work;
            // Do not pull ordinary drag moves back inside the current monitor:
            // allow crossing its edge, then fit once the monitor/DPI changes.
            if(initial||monitorChanged||AppWindow.Size.Width!=fit.Bounds.Width||AppWindow.Size.Height!=fit.Bounds.Height)AppWindow.MoveAndResize(fit.Bounds);
        }finally{fittingGeometry=false;}
    }
    internal static (RectInt32 Bounds,SizeInt32 Minimum) FitGeometry(RectInt32 work,uint dpi,SizeInt32 frame,RectInt32 preferred,bool initial)
    {
        if(work.Width<=0||work.Height<=0)throw new ArgumentOutOfRangeException(nameof(work));
        int Pixels(int dip)=>(int)Math.Min(int.MaxValue,Math.Ceiling(dip*(dpi==0?96:dpi)/96d));
        int Outer(int dip,int border,int limit)=>(int)Math.Min(limit,(long)Pixels(dip)+Math.Max(0,border));
        var minimum=new SizeInt32(Outer(360,frame.Width,work.Width),Outer(240,frame.Height,work.Height));
        int width=initial?Outer(560,frame.Width,work.Width):Math.Clamp(preferred.Width,minimum.Width,work.Width);
        int height=initial?Outer(400,frame.Height,work.Height):Math.Clamp(preferred.Height,minimum.Height,work.Height);
        long x=initial?(long)preferred.X+preferred.Width-width-Pixels(20):preferred.X,y=initial?(long)preferred.Y+preferred.Height-height-Pixels(20):preferred.Y;
        return(new((int)Math.Clamp(x,work.X,(long)work.X+work.Width-width),(int)Math.Clamp(y,work.Y,(long)work.Y+work.Height-height),width,height),minimum);
    }
    [StructLayout(LayoutKind.Sequential)] private struct MonitorGeometry {internal uint Size;internal WK.Rect Bounds,Work;internal uint Flags;}
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd,uint flags);
    [DllImport("user32.dll",CharSet=CharSet.Unicode,SetLastError=true)] private static extern bool GetMonitorInfoW(IntPtr monitor,ref MonitorGeometry info);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll",SetLastError=true)] private static extern bool AdjustWindowRectExForDpi(ref WK.Rect rectangle,uint style,bool menu,uint extendedStyle,uint dpi);
    internal void Present(IntPtr source,double current,double duration,uint flags)
    {
        if(ended)return;
        // Native already copied its fixed shared surface into private memory.
        // Copy during the borrowed callback, using the same two owned buffers
        // throughout the session. The WinUI image receives opaque BGRA pixels.
        if(source!=IntPtr.Zero){Marshal.Copy(source,pixels,0,pixels.Length);pixelStream.Position=0;pixelStream.Write(pixels,0,pixels.Length);bitmap.Invalidate();loading.Visibility=Visibility.Collapsed;}
        updating=true;
        try{
            bool nowPaused=(flags&(PictureInPictureNative.Paused|PictureInPictureNative.Ended))!=0,nowMuted=(flags&PictureInPictureNative.Muted)!=0;
            if(paused!=nowPaused){paused=nowPaused;ConfigureButton(play,paused?"Play":"Pause",paused?Symbol.Play:Symbol.Pause);}
            frameTimer.Interval=TimeSpan.FromMilliseconds(paused?250:34);
            if(muted!=nowMuted){muted=nowMuted;ConfigureButton(mute,muted?"Unmute":"Mute",muted?Symbol.Mute:Symbol.Volume);}
            bool finite=double.IsFinite(duration)&&duration>0;seek.IsEnabled=finite&&(flags&PictureInPictureNative.Seekable)!=0;
            seek.Maximum=finite?duration:1;if(!seekDragging)seek.Value=Math.Clamp(current,0,seek.Maximum);
            time.Text=FormatTime(current)+(finite?" / "+FormatTime(duration):"");
        }finally{updating=false;}
    }
    private static string FormatTime(double value)
    {
        if(!double.IsFinite(value)||value<0)return "0:00";value=Math.Min(value,359999);
        var span=TimeSpan.FromSeconds(value);return span.TotalHours>=1?$"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}":$"{span.Minutes}:{span.Seconds:00}";
    }
    private void Release(){if(ended)return;ended=true;if(geometryContent!=null)geometryContent.Loaded-=GeometryLoaded;if(geometryRoot!=null)geometryRoot.Changed-=GeometryRootChanged;AppWindow.Changed-=GeometryWindowChanged;frameTimer.Stop();frameTimer.Tick-=FrameTick;pixelStream.Dispose();image.Source=null;closed();}
}
