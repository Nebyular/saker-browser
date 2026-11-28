using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace SakerBrowser.Extensions;

// Optional additive capability in an already admitted module. Native code joins
// the actual excluded creation, private handler, current parent and owner store;
// these copied strings never attest a Document or make a URL privileged.
internal sealed class ExtensionPrivateRootFrameNative
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Descriptor
    {
        internal uint Version;
        internal IntPtr ExtensionID,CreatorOwner;
        internal ulong CreatorGeneration,ConfigurationGeneration;
        internal IntPtr OwnerStore;
    }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return:MarshalAs(UnmanagedType.I1)]
    private delegate bool RootQuery(IntPtr page,ref Descriptor descriptor);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return:MarshalAs(UnmanagedType.I1)]
    private delegate bool ChildQuery(IntPtr page,IntPtr nativeObject,ref Descriptor descriptor);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr CreateString([In] byte[] value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void Release(IntPtr value);
    private static readonly UTF8Encoding UTF8=new(false,true);
    private readonly RootQuery current;
    private readonly ChildQuery action,response;
    private readonly CreateString createString;
    private readonly Release release;
    private static readonly string[] Exports=["WKPageCanHostPrivateRootExtensionFramesV1","WKPageCanNavigatePrivateRootInheritedFrameV1","WKPageCanAcceptPrivateRootInheritedResponseV1","WKStringCreateWithUTF8CString","WKRelease"];
    private ExtensionPrivateRootFrameNative(IntPtr module)
    {
        T Get<T>(string name)where T:Delegate=>Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(module,name));
        current=Get<RootQuery>(Exports[0]);action=Get<ChildQuery>(Exports[1]);response=Get<ChildQuery>(Exports[2]);createString=Get<CreateString>(Exports[3]);release=Get<Release>(Exports[4]);
    }
    internal static ExtensionPrivateRootFrameNative? TryCreate(IntPtr module)=>module!=IntPtr.Zero && RuntimeInformation.ProcessArchitecture==Architecture.X64
        && Marshal.SizeOf<Descriptor>()==48 && Marshal.OffsetOf<Descriptor>(nameof(Descriptor.ExtensionID)).ToInt32()==8
        && Marshal.OffsetOf<Descriptor>(nameof(Descriptor.CreatorOwner)).ToInt32()==16 && Marshal.OffsetOf<Descriptor>(nameof(Descriptor.CreatorGeneration)).ToInt32()==24
        && Marshal.OffsetOf<Descriptor>(nameof(Descriptor.ConfigurationGeneration)).ToInt32()==32 && Marshal.OffsetOf<Descriptor>(nameof(Descriptor.OwnerStore)).ToInt32()==40
        && Exports.All(name=>NativeLibrary.TryGetExport(module,name,out _))?new(module):null;
    private bool Query(IntPtr page,InstalledExtension owner,NativeCreationLease lease,IntPtr store,IntPtr nativeObject,ChildQuery? child)
    {
        static bool Generation(string text,out ulong value)=>ulong.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out value) && value!=0 && value.ToString(CultureInfo.InvariantCulture)==text;
        if(page==IntPtr.Zero || store==IntPtr.Zero || child!=null && nativeObject==IntPtr.Zero || owner.Id.Length!=32
            || owner.Id.Any(value=>value is not (>= 'a' and <= 'f') and not (>= '0' and <= '9'))
            || lease.Owner.Length is <1 or >256 || lease.Owner.Any(char.IsControl)
            || !Generation(lease.OwnerGeneration,out var creator) || !Generation(lease.ConfigurationGeneration,out var configuration))return false;
        IntPtr id=IntPtr.Zero,binding=IntPtr.Zero;
        try{
            id=createString(UTF8.GetBytes(owner.Id+'\0'));binding=createString(UTF8.GetBytes(lease.Owner+'\0'));
            if(id==IntPtr.Zero || binding==IntPtr.Zero)return false;
            var descriptor=new Descriptor{Version=1,ExtensionID=id,CreatorOwner=binding,CreatorGeneration=creator,ConfigurationGeneration=configuration,OwnerStore=store};
            return child==null?current(page,ref descriptor):child(page,nativeObject,ref descriptor);
        }finally{if(binding!=IntPtr.Zero)release(binding);if(id!=IntPtr.Zero)release(id);}
    }
    internal bool IsCurrent(IntPtr page,InstalledExtension owner,NativeCreationLease lease,IntPtr store)=>Query(page,owner,lease,store,IntPtr.Zero,null);
    internal bool AllowsInheritedAction(IntPtr page,IntPtr navigation,InstalledExtension owner,NativeCreationLease lease,IntPtr store)=>Query(page,owner,lease,store,navigation,action);
    internal bool AllowsInheritedResponse(IntPtr page,IntPtr navigation,InstalledExtension owner,NativeCreationLease lease,IntPtr store)=>Query(page,owner,lease,store,navigation,response);
}
