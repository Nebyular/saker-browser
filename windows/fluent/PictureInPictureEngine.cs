using Microsoft.UI.Dispatching;
using System.Runtime.InteropServices;

namespace SakerBrowser;

internal sealed class PictureInPictureBinding
{
    internal ulong Candidate,Session;
    internal bool Active=true,ChangeQueued;
    internal PictureInPictureNative.Eligibility Eligibility=null!;
    internal PictureInPictureNative.Frame Frame=null!;
    internal PictureInPictureNative.Closed Closed=null!;
}
internal sealed partial class EngineTab {internal PictureInPictureBinding? PictureInPicture;}

internal sealed partial class WebKitHost
{
    private PictureInPictureNative? pictureInPictureNative;
    private bool pictureInPictureProbed;
    internal Action<EngineTab>? PictureInPictureChanged;
    // The consumer copies borrowed pixels synchronously, and never calls the
    // engine from this event. Session teardown/commands are deferred instead.
    internal Action<EngineTab,ulong,IntPtr,double,double,uint>? PictureInPictureFrame;
    internal Action<EngineTab,ulong>? PictureInPictureEnded;
    private void AttachPictureInPicture(EngineTab tab)
    {
        if(tab.IsExtensionHost)return;
        if(!pictureInPictureProbed){pictureInPictureProbed=true;pictureInPictureNative=PictureInPictureNative.TryCreate(nativeModule);}
        if(pictureInPictureNative==null)return;
        var dispatcher=DispatcherQueue.GetForCurrentThread()??throw new InvalidOperationException("Picture-in-picture requires the browser UI thread.");
        var binding=new PictureInPictureBinding();tab.PictureInPicture=binding;
        bool Current(IntPtr page)=>!disposed && !tab.Closed && binding.Active && tab.Page==page && ReferenceEquals(tab.PictureInPicture,binding);
        binding.Eligibility=(page,candidate,width,height,flags,_)=>{
            try{
                if(!Current(page))return;
                binding.Candidate=candidate!=0 && width is >0 and <=8192 && height is >0 and <=8192 && (flags&~15u)==0?candidate:0;
                if(binding.ChangeQueued)return;binding.ChangeQueued=true;
                if(!dispatcher.TryEnqueue(()=>{binding.ChangeQueued=false;if(Current(page))PictureInPictureChanged?.Invoke(tab);}))binding.ChangeQueued=false;
            }catch{Log.Write("Picture-in-picture eligibility callback failed.");}
        };
        binding.Frame=(page,session,pixels,bytes,time,duration,flags,_)=>{
            try{
                if(!Current(page) || session==0 || binding.Session!=session || (flags&~15u)!=0)return;
                if(pixels!=IntPtr.Zero && bytes.ToUInt64()!=PictureInPictureNative.Bytes || pixels==IntPtr.Zero && bytes.ToUInt64()!=0)return;
                // Native uses -1 for live/unknown duration. Preserve its video
                // frames while disabling the finite-duration seek control.
                if(!double.IsFinite(time) || time<0 || !double.IsFinite(duration) || duration<0 && duration!=-1)return;
                PictureInPictureFrame?.Invoke(tab,session,pixels,time,duration==-1?double.PositiveInfinity:duration,flags);
            }catch{Log.Write("Picture-in-picture frame presentation failed.");}
        };
        binding.Closed=(page,session,_)=>{
            try{dispatcher.TryEnqueue(()=>{if(Current(page) && session!=0 && binding.Session==session){binding.Session=0;PictureInPictureEnded?.Invoke(tab,session);PictureInPictureChanged?.Invoke(tab);}});}catch{Log.Write("Picture-in-picture close callback failed.");}
        };
        if(!pictureInPictureNative.Attach(tab.Page,binding.Eligibility,binding.Frame,binding.Closed)){binding.Active=false;tab.PictureInPicture=null;}
    }
    internal bool CanOpenPictureInPicture(EngineTab tab)=>!disposed && !tab.Closed && !tab.IsExtensionHost && !tab.RendererTerminated && tab.Error=="" && tab.PictureInPicture is {Active:true,Candidate:>0};
    internal ulong OpenPictureInPicture(EngineTab tab)
    {
        if(!CanOpenPictureInPicture(tab) || pictureInPictureNative==null)return 0;
        var binding=tab.PictureInPicture!;if(binding.Session!=0)return binding.Session;
        return binding.Session=pictureInPictureNative.Start(tab.Page,binding.Candidate);
    }
    internal bool HasPictureInPicture(EngineTab tab)=>tab.PictureInPicture is {Active:true,Session:>0};
    internal bool RequestPictureInPictureFrame(EngineTab tab,ulong session)=>!disposed && !tab.Closed && session!=0 && tab.PictureInPicture is {Active:true} binding && binding.Session==session && pictureInPictureNative?.Pull(tab.Page,session)==true;
    internal bool PictureInPictureCommand(EngineTab tab,ulong session,uint command,double value)
    {
        if(disposed || tab.Closed || session==0 || tab.PictureInPicture is not {Active:true} binding || binding.Session!=session || !double.IsFinite(value))return false;
        if(command is not (1 or 2 or 3 or 4) || command==3 && value<0 || command==4 && value is not (0 or 1))return false;
        return pictureInPictureNative?.Send(tab.Page,session,command,value)==true;
    }
    internal void ClosePictureInPicture(EngineTab tab)
    {
        if(tab.PictureInPicture is not {Active:true,Session:>0} binding)return;
        var session=binding.Session;binding.Session=0;
        if(tab.Page!=IntPtr.Zero)pictureInPictureNative?.End(tab.Page,session);
        PictureInPictureEnded?.Invoke(tab,session);PictureInPictureChanged?.Invoke(tab);
    }
    private void DetachPictureInPicture(EngineTab tab)
    {
        if(tab.PictureInPicture is not {} binding)return;
        ClosePictureInPicture(tab);binding.Active=false;
        // Unregistration synchronously retires native callbacks; only then may
        // the binding's delegate roots be dropped and the WKPage destroyed.
        if(tab.Page!=IntPtr.Zero)pictureInPictureNative?.Detach(tab.Page);
        tab.PictureInPicture=null;
    }
}
