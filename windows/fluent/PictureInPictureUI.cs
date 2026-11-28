using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;

namespace SakerBrowser;

public sealed partial class MainWindow
{
    private PictureInPictureWindow? pictureInPictureWindow;
    private EngineTab? pictureInPictureTab;
    private ulong pictureInPictureSession;
    private void AttachPictureInPictureUI()
    {
        if(host==null)return;
        host.PictureInPictureChanged=tab=>{if(!closing && SelectedTab==tab)RefreshPictureInPictureButton();};
        host.PictureInPictureFrame=(tab,session,pixels,time,duration,flags)=>{
            if(!closing && pictureInPictureTab==tab && pictureInPictureSession==session)pictureInPictureWindow?.Present(pixels,time,duration,flags);
        };
        host.PictureInPictureEnded=(tab,session)=>{if(pictureInPictureTab==tab && pictureInPictureSession==session)ClosePictureInPictureWindow();};
    }
    private void RefreshPictureInPictureButton()
    {
        bool available=!closing && SelectedTab is {} tab && host?.CanOpenPictureInPicture(tab)==true;
        PictureInPictureButton.Visibility=available?Visibility.Visible:Visibility.Collapsed;
        // Reserve text space only while the real native candidate is present.
        AddressBox.Padding=available?new Thickness(11,5,48,5):new Thickness(11,5,11,5);
    }
    private void PictureInPictureClicked(object sender,RoutedEventArgs args)
    {
        if(closing || windowCloseRequested || host==null || SelectedTab is not {} tab || !host.CanOpenPictureInPicture(tab))return;
        if(pictureInPictureTab==tab && pictureInPictureWindow is {Ended:false} existing){existing.Activate();return;}
        ClosePictureInPictureWindow();var session=host.OpenPictureInPicture(tab);
        if(session==0){StatusText.Text="This video is no longer available for picture-in-picture.";return;}
        pictureInPictureTab=tab;pictureInPictureSession=session;
        try{
            pictureInPictureWindow=new(WinRT.Interop.WindowNative.GetWindowHandle(this),
                ()=>{if(!closing && pictureInPictureTab==tab && pictureInPictureSession==session)host?.RequestPictureInPictureFrame(tab,session);},
                (command,value)=>{if(!closing && pictureInPictureTab==tab && pictureInPictureSession==session)host?.PictureInPictureCommand(tab,session,command,value);},
                ()=>ReturnFromPictureInPicture(tab),()=>PictureInPictureWindowClosed(tab,session));
            pictureInPictureWindow.Show();
        }catch(Exception error){ClosePictureInPictureWindow();Log.Write("Picture-in-picture window could not open: "+error.GetType().Name);StatusText.Text="The picture-in-picture window could not be opened.";}
    }
    private void ReturnFromPictureInPicture(EngineTab tab)
    {
        if(closing || tab.Closed || !items.TryGetValue(tab,out var item))return;
        BrowserTabs.SelectedItem=item;ApplyTabSelection(tab);
        if(AppWindow.Presenter is OverlappedPresenter {State:OverlappedPresenterState.Minimized} presenter)presenter.Restore();Activate();
    }
    private void PictureInPictureWindowClosed(EngineTab tab,ulong session)
    {
        if(pictureInPictureTab!=tab || pictureInPictureSession!=session)return;
        pictureInPictureWindow=null;pictureInPictureTab=null;pictureInPictureSession=0;host?.ClosePictureInPicture(tab);
    }
    private void ClosePictureInPictureWindow()
    {
        var window=pictureInPictureWindow;var tab=pictureInPictureTab;
        pictureInPictureWindow=null;pictureInPictureTab=null;pictureInPictureSession=0;
        window?.Close();if(tab!=null)host?.ClosePictureInPicture(tab);
    }
    private void DisposePictureInPictureUI()
    {
        ClosePictureInPictureWindow();if(host==null)return;host.PictureInPictureChanged=null;host.PictureInPictureFrame=null;host.PictureInPictureEnded=null;
    }
}
