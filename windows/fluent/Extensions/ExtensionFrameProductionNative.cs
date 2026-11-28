using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace SakerBrowser.Extensions;

// Native mechanism only. The registry owns the current InstalledExtension,
// creator lease, page/store, policy deadline and once-only decision. No copied
// URL/frame metadata establishes a current Document or a pending listener.
internal interface IExtensionFrameProductionNative
{
    IntPtr CreateOwner(IntPtr context,InstalledExtension package,NativeCreationLease creation,ulong generation,IntPtr store);
    void InvalidateOwner(IntPtr owner);
    void ReleaseOwner(IntPtr owner);
    IntPtr RetainObject(IntPtr value);
    void ReleaseObject(IntPtr value);
    bool TryTarget(IntPtr page,IntPtr action,out ulong frame,out bool main);
    bool RegisterEntry(IntPtr page,IntPtr owner,IntPtr action,string path);
    void ClearEntries(IntPtr page);
    void Use(IntPtr listener);
    void Ignore(IntPtr listener);
}

// Binds only a caller-admitted, already loaded WebKit module. This type never
// calls LoadLibrary/NativeLibrary.Load and does not own that module. All methods
// belong to the native UI thread. Keep the module loaded until every owner and
// retained normal WK object has been released and all policy work is drained.
internal sealed class ExtensionFrameProductionNative : IExtensionFrameProductionNative,IExtensionFramePartitionDiagnosticsNative
{
    // WKPageExtensionFramePartitionV1.h at the reviewed x64 capture: uint32
    // version + native padding, two borrowed WKStringRefs, three uint64 values
    // and the real owner WebsiteDataStore. Native CreateOwner copies/retains the
    // values it needs; the temporary WKStrings are released after that call.
    [StructLayout(LayoutKind.Sequential)]
    private struct OwnerDescriptor
    {
        internal uint Version;
        internal IntPtr ExtensionID,CreatorOwner;
        internal ulong CreatorOwnerGeneration,ConfigurationGeneration,PackageGeneration;
        internal IntPtr OwnerDataStore;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr Create(IntPtr context,ref OwnerDescriptor descriptor);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr ObjectReference(IntPtr value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr ObjectPairReference(IntPtr first,IntPtr second);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ObjectAction(IntPtr value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return:MarshalAs(UnmanagedType.I1)]
    private delegate bool MainFrame(IntPtr info);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate ulong FrameIdentifier(IntPtr handle);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return:MarshalAs(UnmanagedType.I1)]
    private delegate bool Entry(IntPtr page,IntPtr owner,IntPtr action,IntPtr path);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr CreateString([In] byte[] utf8CString);

    private static readonly UTF8Encoding Utf8=new(false,true);
    private static readonly string[] Exports=[
        "WKContextCreateExtensionFrameOwnerV1",
        "WKExtensionFrameOwnerInvalidateV1",
        "WKExtensionFrameOwnerReleaseV1",
        "WKRetain","WKRelease",
        "WKNavigationActionCopyTargetFrameInfo","WKFrameInfoGetPage",
        "WKFrameInfoGetIsMainFrame","WKFrameInfoCreateFrameHandleRef",
        "WKFrameHandleGetFrameID",
        "WKPageRegisterExtensionFrameEntryForNavigationV1",
        "WKFramePolicyListenerUse","WKFramePolicyListenerIgnore",
        "WKStringCreateWithUTF8CString","WKPageClearExtensionFrameEntriesV1"
    ];
    private readonly Create create;
    private readonly ObjectAction invalidateOwner,releaseOwner,releaseObject,use,ignore,clearEntries;
    private readonly ObjectReference retainObject,targetInfo,infoPage,frameHandle;
    private readonly MainFrame isMain;
    private readonly FrameIdentifier frameIdentifier;
    private readonly Entry registerEntry;
    private readonly CreateString createString;
    // Optional observations in the already admitted module. Their absence does
    // not change capability admission or a navigation/resource decision.
    private readonly ObjectPairReference? diagnosticFrame,diagnosticState;
    private readonly ObjectReference? diagnosticFramePage;
    private readonly MainFrame? diagnosticFrameIsMain;

    private static bool HasLayout()=>RuntimeInformation.ProcessArchitecture==Architecture.X64
        && IntPtr.Size==8 && Marshal.SizeOf<OwnerDescriptor>()==56
        && Marshal.OffsetOf<OwnerDescriptor>(nameof(OwnerDescriptor.ExtensionID)).ToInt32()==8
        && Marshal.OffsetOf<OwnerDescriptor>(nameof(OwnerDescriptor.CreatorOwner)).ToInt32()==16
        && Marshal.OffsetOf<OwnerDescriptor>(nameof(OwnerDescriptor.CreatorOwnerGeneration)).ToInt32()==24
        && Marshal.OffsetOf<OwnerDescriptor>(nameof(OwnerDescriptor.ConfigurationGeneration)).ToInt32()==32
        && Marshal.OffsetOf<OwnerDescriptor>(nameof(OwnerDescriptor.PackageGeneration)).ToInt32()==40
        && Marshal.OffsetOf<OwnerDescriptor>(nameof(OwnerDescriptor.OwnerDataStore)).ToInt32()==48;

    private ExtensionFrameProductionNative(IntPtr module)
    {
        T Get<T>(string name)where T:Delegate=>Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(module,name));
        create=Get<Create>(Exports[0]);invalidateOwner=Get<ObjectAction>(Exports[1]);releaseOwner=Get<ObjectAction>(Exports[2]);
        retainObject=Get<ObjectReference>(Exports[3]);releaseObject=Get<ObjectAction>(Exports[4]);
        targetInfo=Get<ObjectReference>(Exports[5]);infoPage=Get<ObjectReference>(Exports[6]);
        isMain=Get<MainFrame>(Exports[7]);frameHandle=Get<ObjectReference>(Exports[8]);frameIdentifier=Get<FrameIdentifier>(Exports[9]);
        registerEntry=Get<Entry>(Exports[10]);use=Get<ObjectAction>(Exports[11]);ignore=Get<ObjectAction>(Exports[12]);
        createString=Get<CreateString>(Exports[13]);
        clearEntries=Get<ObjectAction>(Exports[14]);
        if(NativeLibrary.TryGetExport(module,"WKPageLookUpFrameFromHandle",out var lookup)
            && NativeLibrary.TryGetExport(module,"WKPageCopyExtensionFramePartitionStateV1",out var state)
            && NativeLibrary.TryGetExport(module,"WKFrameGetPage",out var framePage)
            && NativeLibrary.TryGetExport(module,"WKFrameIsMainFrame",out var frameMain)){
            diagnosticFrame=Marshal.GetDelegateForFunctionPointer<ObjectPairReference>(lookup);
            diagnosticState=Marshal.GetDelegateForFunctionPointer<ObjectPairReference>(state);
            diagnosticFramePage=Marshal.GetDelegateForFunctionPointer<ObjectReference>(framePage);
            diagnosticFrameIsMain=Marshal.GetDelegateForFunctionPointer<MainFrame>(frameMain);
        }
    }
    internal static ExtensionFrameProductionNative? TryCreate(IntPtr admittedModule)=>admittedModule!=IntPtr.Zero && HasLayout()
        && Exports.All(name=>NativeLibrary.TryGetExport(admittedModule,name,out _))?new(admittedModule):null;

    private static ulong Generation(string value,string parameter)
    {
        if(!ulong.TryParse(value,NumberStyles.None,CultureInfo.InvariantCulture,out var number) || number==0
            || number.ToString(CultureInfo.InvariantCulture)!=value)
            throw new ArgumentException("The actual native creation generation must be canonical nonzero uint64.",parameter);
        return number;
    }
    private IntPtr Text(string value)
    {
        // All callers already apply the relevant finite field bound. Reject
        // invalid Unicode rather than replacing bytes in an identity or path.
        var data=Utf8.GetBytes(value+'\0');
        var result=createString(data);
        return result!=IntPtr.Zero?result:throw new OutOfMemoryException("Native WKString allocation failed.");
    }
    public IntPtr CreateOwner(IntPtr context,InstalledExtension package,NativeCreationLease creation,ulong generation,IntPtr store)
    {
        ArgumentNullException.ThrowIfNull(package);ArgumentNullException.ThrowIfNull(creation);
        if(context==IntPtr.Zero || store==IntPtr.Zero || generation==0)
            throw new ArgumentException("An actual context, owner data store and nonzero package incarnation are required.");
        if(package.Id.Length!=32 || package.Id.Any(value=>value is not (>= 'a' and <= 'f') and not (>= '0' and <= '9')))
            throw new ArgumentException("The actual internal package ID must be canonical32hex.",nameof(package));
        if(creation.Owner.Length is <1 or >256 || creation.Owner.Any(char.IsControl))
            throw new ArgumentException("The actual native creator owner is missing or invalid.",nameof(creation));
        var creatorGeneration=Generation(creation.OwnerGeneration,nameof(creation.OwnerGeneration));
        var configurationGeneration=Generation(creation.ConfigurationGeneration,nameof(creation.ConfigurationGeneration));
        IntPtr id=IntPtr.Zero,creator=IntPtr.Zero;
        try{
            id=Text(package.Id);creator=Text(creation.Owner);
            var descriptor=new OwnerDescriptor{Version=1,ExtensionID=id,CreatorOwner=creator,
                CreatorOwnerGeneration=creatorGeneration,ConfigurationGeneration=configurationGeneration,
                PackageGeneration=generation,OwnerDataStore=store};
            // A null result is a real native refusal (including duplicate owner
            // or native quota). Never substitute an owner or generation.
            return create(context,ref descriptor);
        }finally{if(creator!=IntPtr.Zero)releaseObject(creator);if(id!=IntPtr.Zero)releaseObject(id);}
    }
    public void InvalidateOwner(IntPtr owner){if(owner!=IntPtr.Zero)invalidateOwner(owner);}
    public void ReleaseOwner(IntPtr owner){if(owner!=IntPtr.Zero)releaseOwner(owner);}

    // Only ordinary WK API objects (action/listener/page/store/FrameInfo/handle/
    // string). Custom WKExtensionFrameOwnerRef is NOT a WKTypeRef and must use
    // the dedicated methods above; its lifetime remains the registry's concern.
    public IntPtr RetainObject(IntPtr value)
    {
        if(value==IntPtr.Zero)throw new ArgumentException("A real WK object is required.",nameof(value));
        var retained=retainObject(value);
        if(retained!=value)throw new InvalidOperationException("Native WK object retain failed.");
        return retained;
    }
    public void ReleaseObject(IntPtr value){if(value!=IntPtr.Zero)releaseObject(value);}

    public bool TryTarget(IntPtr page,IntPtr action,out ulong frame,out bool main)
    {
        frame=0;main=false;
        if(page==IntPtr.Zero || action==IntPtr.Zero)return false;
        var info=targetInfo(action);if(info==IntPtr.Zero)return false;
        IntPtr handle=IntPtr.Zero;
        try{
            // GetPage is borrowed and can be null after native page retirement.
            // The copied FrameInfo is a snapshot, not proof of a current Doc.
            if(infoPage(info)!=page)return false;
            var actualMain=isMain(info);handle=frameHandle(info);
            if(handle==IntPtr.Zero)return false;
            var actualFrame=frameIdentifier(handle);if(actualFrame==0)return false;
            frame=actualFrame;main=actualMain;return true;
        }finally{if(handle!=IntPtr.Zero)releaseObject(handle);releaseObject(info);}
    }
    public bool RegisterEntry(IntPtr page,IntPtr owner,IntPtr action,string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if(page==IntPtr.Zero || owner==IntPtr.Zero || action==IntPtr.Zero || path.Length is <1 or >2048 || path.Any(char.IsControl))return false;
        var text=Text(path);
        try{
            // The existing native helper resolves the real current destination
            // and parent, and rechecks owner/request/path and HTTP(S) origin.
            // It does not prove that a separately retained listener is pending;
            // the registry must repeat its latest-policy/deadline/lease checks.
            return registerEntry(page,owner,action,text);
        }finally{releaseObject(text);}
    }
    public void Use(IntPtr listener){if(listener!=IntPtr.Zero)use(listener);}
    public void Ignore(IntPtr listener){if(listener!=IntPtr.Zero)ignore(listener);}
    public IntPtr CopyDiagnosticFrameHandle(IntPtr page,IntPtr action,ulong expectedFrame)
    {
        if(diagnosticFrame==null || page==IntPtr.Zero || action==IntPtr.Zero || expectedFrame==0)return IntPtr.Zero;
        var info=targetInfo(action);if(info==IntPtr.Zero)return IntPtr.Zero;
        IntPtr handle=IntPtr.Zero;
        try{
            if(infoPage(info)!=page || isMain(info))return IntPtr.Zero;
            handle=frameHandle(info);
            if(handle==IntPtr.Zero || frameIdentifier(handle)!=expectedFrame)return IntPtr.Zero;
            var result=handle;handle=IntPtr.Zero;return result;
        }finally{if(handle!=IntPtr.Zero)releaseObject(handle);releaseObject(info);}
    }
    public bool TryReadPartitionDiagnostic(IntPtr page,IntPtr handle,ulong expectedFrame,out ExtensionFramePartitionDiagnosticState state)
    {
        state=null!;
        try{
            if(diagnosticFrame==null || diagnosticState==null || diagnosticFramePage==null || diagnosticFrameIsMain==null
                || page==IntPtr.Zero || handle==IntPtr.Zero || expectedFrame==0 || frameIdentifier(handle)!=expectedFrame)return false;
            // LookUp returns a borrowed current WKFrame, not a FrameInfo or
            // focused frame. No frame/page is retained beyond this call.
            var frame=diagnosticFrame(page,handle);
            if(frame==IntPtr.Zero || diagnosticFramePage(frame)!=page || diagnosticFrameIsMain(frame))return false;
            var value=diagnosticState(page,frame);if(value==IntPtr.Zero)return false;
            try{
                var capacity=WK.WKStringGetMaximumUTF8CStringSize(value).ToUInt64();
                if(capacity<1 || capacity>16*1024+1)return false;
                var bytes=new byte[(int)capacity];var count=WK.WKStringGetUTF8CString(value,bytes,(UIntPtr)capacity).ToUInt64();
                if(count<1 || count>capacity || bytes[(int)count-1]!=0)return false;
                // Raw native state stays in this local decode scope. Only the
                // fixed-field projection can leave this method.
                return ExtensionFrameFlowDiagnostics.TryParsePartitionState(Utf8.GetString(bytes,0,(int)count-1),out state);
            }finally{releaseObject(value);}
        }catch{return false;}
    }
    // This retires all entry/frame state for a page. Call only during controlled
    // page detach/close/crash/shutdown, AFTER C/E runtime and B resource clients
    // have detached. It is not per-subframe or per-registration cleanup; native
    // owner invalidation handles an individual owner replacement/revocation.
    public void ClearEntries(IntPtr page){if(page!=IntPtr.Zero)clearEntries(page);}
}
