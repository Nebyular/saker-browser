using System.Runtime.InteropServices;
using System.Text;

namespace SakerBrowser;

// All calls/callbacks run on the owning WebKit UI thread. The native API has
// scalar C arguments only: no managed/native shared descriptor or object layout.
internal sealed class BrowserInputPickerNative
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void Requested(IntPtr page,ulong id,uint kind,IntPtr value,double minimum,double maximum,double step,double stepBase,uint argb,uint flags,IntPtr info);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void Closed(IntPtr page,ulong id,IntPtr info);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)]
    private delegate bool SetClient(IntPtr page,IntPtr info,IntPtr requested,IntPtr closed);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)]
    private delegate bool Finish(IntPtr page,ulong id,IntPtr value,uint argb,[MarshalAs(UnmanagedType.I1)]bool accepted);
    private readonly SetClient setClient;
    private readonly Finish finish;
    private BrowserInputPickerNative(IntPtr register,IntPtr complete)
    {setClient=Marshal.GetDelegateForFunctionPointer<SetClient>(register);finish=Marshal.GetDelegateForFunctionPointer<Finish>(complete);}
    internal static BrowserInputPickerNative? TryCreate(IntPtr module)=>
        module!=IntPtr.Zero && NativeLibrary.TryGetExport(module,"WKPageSetBrowserInputPickerClientV1",out var register)
        && NativeLibrary.TryGetExport(module,"WKPageCompleteBrowserInputPickerV1",out var complete) ? new(register,complete) : null;
    internal bool Attach(IntPtr page,Requested requested,Closed closed)=>setClient(page,IntPtr.Zero,Marshal.GetFunctionPointerForDelegate(requested),Marshal.GetFunctionPointerForDelegate(closed));
    internal void Detach(IntPtr page)=>setClient(page,IntPtr.Zero,IntPtr.Zero,IntPtr.Zero);
    internal bool Complete(IntPtr page,ulong id,string value,uint argb,bool accepted)
    {
        var text=WK.WKStringCreateWithUTF8CString(Encoding.UTF8.GetBytes(value+"\0"));
        try{return finish(page,id,text,argb,accepted);}finally{WK.WKRelease(text);}
    }
}

internal sealed class BrowserInputPickerRequest
{
    private readonly WebKitHost host;
    internal EngineTab Tab {get;}
    internal IntPtr Page {get;}
    internal long Generation {get;}
    internal ulong Id {get;}
    internal uint Kind {get;}
    internal string Value {get;}
    internal double Minimum {get;}
    internal double Maximum {get;}
    internal double Step {get;}
    internal double StepBase {get;}
    internal uint Argb {get;}
    internal uint Flags {get;}
    internal bool IsCompleted {get;private set;}
    internal event Action? Ended;
    internal bool IsCurrent=>!IsCompleted && !Tab.Closed && Tab.Page==Page && Tab.DocumentGeneration==Generation && !Tab.RendererTerminated;
    internal BrowserInputPickerRequest(WebKitHost host,EngineTab tab,ulong id,uint kind,string value,double minimum,double maximum,double step,double stepBase,uint argb,uint flags)
    {this.host=host;Tab=tab;Page=tab.Page;Generation=tab.DocumentGeneration;Id=id;Kind=kind;Value=value;Minimum=minimum;Maximum=maximum;Step=step;StepBase=stepBase;Argb=argb;Flags=flags;}
    internal void MarkEnded()
    {
        if(IsCompleted)return;IsCompleted=true;
        if(ReferenceEquals(Tab.InputPickerRequest,this))Tab.InputPickerRequest=null;
        Ended?.Invoke();
    }
    internal void Complete(bool accepted,string value="",uint argb=0)
    {
        if(IsCompleted)return;
        accepted &= IsCurrent;
        MarkEnded(); // one completion even when native callbacks re-enter
        host.CompleteBrowserInputPicker(this,accepted,value,argb);
    }
}

internal sealed partial class EngineTab
{
    internal BrowserInputPickerNative.Requested? InputPickerRequestedCallback;
    internal BrowserInputPickerNative.Closed? InputPickerClosedCallback;
    internal BrowserInputPickerRequest? InputPickerRequest;
}

internal sealed partial class WebKitHost
{
    private BrowserInputPickerNative? browserInputPickers;
    private bool browserInputPickerPreferencesEnabled;
    internal Action<BrowserInputPickerRequest>? BrowserInputPickerRequested;
    private void ConfigureBrowserInputPickerPreferences()
    {
        browserInputPickers=BrowserInputPickerNative.TryCreate(nativeModule);
        if(browserInputPickers==null){Log.Write("Native input chooser V1 unavailable; date/colour preferences remain disabled");return;}
    }
    private void EnableBrowserInputPickerPreferences()
    {
        if(browserInputPickerPreferencesEnabled)return;
        // Enable existing WebCore types only with a real chooser bridge. Other
        // temporal types retain their port defaults until they have real UI.
        foreach(var key in new[]{"InputTypeDateEnabled","InputTypeColorEnabled"}){
            var text=WK.WKStringCreateWithUTF8CString(Encoding.UTF8.GetBytes(key+"\0"));
            try{WK.WKPreferencesSetExperimentalFeatureForKey(preferences,true,text);}finally{WK.WKRelease(text);}
        }
        browserInputPickerPreferencesEnabled=true;
    }
    private void AttachBrowserInputPickers(EngineTab tab)
    {
        if(browserInputPickers==null)return;
        tab.InputPickerRequestedCallback=(page,id,kind,value,min,max,step,stepBase,argb,flags,info)=>{
            try{
                // Copy the native string while borrowed, before scheduling XAML.
                if(page!=tab.Page || tab.Closed)return;
                var request=new BrowserInputPickerRequest(this,tab,id,kind,WK.BorrowedString(value),min,max,step,stepBase,argb,flags);
                tab.InputPickerRequest?.MarkEnded();tab.InputPickerRequest=request;
                if(BrowserInputPickerRequested is {} requested)requested(request);else request.Complete(false);
            }catch(Exception error){Log.Write("Input chooser callback: "+error.GetType().Name);tab.InputPickerRequest?.Complete(false);}
        };
        tab.InputPickerClosedCallback=(page,id,info)=>{
            try{if(page==tab.Page && tab.InputPickerRequest is {} request && request.Id==id)request.MarkEnded();}
            catch(Exception error){Log.Write("Input chooser close: "+error.GetType().Name);}
        };
        if(!browserInputPickers.Attach(tab.Page,tab.InputPickerRequestedCallback,tab.InputPickerClosedCallback))throw new InvalidOperationException("The engine rejected its native input chooser client.");
        EnableBrowserInputPickerPreferences();
    }
    internal void CompleteBrowserInputPicker(BrowserInputPickerRequest request,bool accepted,string value,uint argb)
    {
        if(request.Tab.Page!=request.Page || request.Page==IntPtr.Zero)return;
        browserInputPickers?.Complete(request.Page,request.Id,value,argb,accepted);
    }
    private void CancelBrowserInputPickerRequests(EngineTab tab)=>tab.InputPickerRequest?.Complete(false);
    private void DetachBrowserInputPickers(EngineTab tab)
    {
        CancelBrowserInputPickerRequests(tab);
        if(tab.Page!=IntPtr.Zero)browserInputPickers?.Detach(tab.Page);
        tab.InputPickerRequestedCallback=null;tab.InputPickerClosedCallback=null;
    }
}
