using System.Runtime.InteropServices;
using System.Text;

namespace SakerBrowser.Extensions;

// The interface separates the exact native handle contract from narrow authored
// lifecycle checks. Production binds only the parent's admitted WebKit module.
internal interface IExtensionFrameRuntimeNative
{
    void RetainOwner(IntPtr owner); void ReleaseOwner(IntPtr owner);
    bool Configure(IntPtr owner,ulong revision);
    bool Attach(IntPtr page,ExtensionFrameRuntimeNative.Admit admit,ExtensionFrameRuntimeNative.Message message,ExtensionFrameRuntimeNative.Retired retired);
    bool Detach(IntPtr page);
    void RetainDocument(IntPtr document); void ReleaseDocument(IntPtr document);
    bool IsCurrent(IntPtr document); string CopyState(IntPtr document);
    string BorrowedJSON(IntPtr json);
    bool CompleteAdmission(IntPtr document,bool accepted);
    bool CompleteMessage(IntPtr document,ulong request,ExtensionFrameMessageReply reply);
    bool Invalidate(IntPtr document);
}
internal interface IExtensionFrameRuntimeMetadataNative
{
    bool SupportsMetadata {get;}
    bool ConfigureMetadata(IntPtr owner,ulong revision,ExtensionFrameRuntimeMetadata metadata);
}

internal sealed class ExtensionFrameRuntimeNative : IExtensionFrameRuntimeNative,IExtensionFrameRuntimeMetadataNative
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void Admit(IntPtr page,IntPtr document,IntPtr owner,IntPtr info);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void Message(IntPtr document,ulong request,IntPtr json,IntPtr info);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void Retired(IntPtr document,uint reason,IntPtr info);
    [StructLayout(LayoutKind.Sequential)] private struct Client {internal uint Version;internal IntPtr Info,Admit,Message,Retired;}
    [StructLayout(LayoutKind.Sequential)] private struct MetadataDescriptor {internal uint Version,Size;internal IntPtr SourceId,ManifestJSON;}
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr Retain(IntPtr value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void Release(IntPtr value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] private delegate bool ConfigureOwner(IntPtr owner,ulong revision);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] private delegate bool ConfigureMetadataOwner(IntPtr owner,ulong revision,ref MetadataDescriptor descriptor);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] private delegate bool SetClient(IntPtr page,IntPtr client);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] private delegate bool Check(IntPtr value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr Copy(IntPtr value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] private delegate bool Admission(IntPtr document,[MarshalAs(UnmanagedType.I1)] bool accepted);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] private delegate bool Reply(IntPtr document,ulong request,IntPtr json,[MarshalAs(UnmanagedType.I1)] bool undefined,IntPtr error);
    private readonly Retain retainOwner,retainDocument;
    private readonly Release releaseOwner,releaseDocument;
    private readonly ConfigureOwner configure;private readonly SetClient client;
    private readonly ConfigureMetadataOwner? configureMetadata;
    private readonly Check current,invalidate;private readonly Copy state;
    private readonly Admission admission;private readonly Reply reply;
    private static readonly UTF8Encoding UTF8=new(false,true);
    internal static readonly string[] Exports=["WKExtensionFrameOwnerRetainV1","WKExtensionFrameOwnerReleaseV1","WKExtensionFrameOwnerSetRuntimeMessagePolicyV1","WKPageSetExtensionFrameRuntimeClientV1","WKExtensionFrameDocumentRetainV1","WKExtensionFrameDocumentReleaseV1","WKExtensionFrameDocumentIsCurrentV1","WKExtensionFrameDocumentCopyStateV1","WKExtensionFrameDocumentCompleteAdmissionV1","WKExtensionFrameDocumentCompleteMessageV1","WKExtensionFrameDocumentInvalidateV1"];
    private ExtensionFrameRuntimeNative(IntPtr module)
    {
        if(IntPtr.Size!=8 || Marshal.SizeOf<Client>()!=40 || Marshal.OffsetOf<Client>(nameof(Client.Info)).ToInt32()!=8 || Marshal.OffsetOf<Client>(nameof(Client.Admit)).ToInt32()!=16 || Marshal.OffsetOf<Client>(nameof(Client.Message)).ToInt32()!=24 || Marshal.OffsetOf<Client>(nameof(Client.Retired)).ToInt32()!=32)throw new PlatformNotSupportedException("Private document runtime requires the exact x64 ABI.");
        T Get<T>(string name)where T:Delegate=>Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(module,name));
        retainOwner=Get<Retain>(Exports[0]);releaseOwner=Get<Release>(Exports[1]);configure=Get<ConfigureOwner>(Exports[2]);client=Get<SetClient>(Exports[3]);retainDocument=Get<Retain>(Exports[4]);releaseDocument=Get<Release>(Exports[5]);current=Get<Check>(Exports[6]);state=Get<Copy>(Exports[7]);admission=Get<Admission>(Exports[8]);reply=Get<Reply>(Exports[9]);invalidate=Get<Check>(Exports[10]);
        if(Marshal.SizeOf<MetadataDescriptor>()!=24 || Marshal.OffsetOf<MetadataDescriptor>(nameof(MetadataDescriptor.SourceId)).ToInt32()!=8 || Marshal.OffsetOf<MetadataDescriptor>(nameof(MetadataDescriptor.ManifestJSON)).ToInt32()!=16)throw new PlatformNotSupportedException("Private runtime metadata ABI differs.");
        if(NativeLibrary.TryGetExport(module,"WKExtensionFrameOwnerSetRuntimeMetadataPolicyV1",out var metadata))configureMetadata=Marshal.GetDelegateForFunctionPointer<ConfigureMetadataOwner>(metadata);
    }
    internal static ExtensionFrameRuntimeNative? TryCreate(IntPtr admittedModule)=>admittedModule!=IntPtr.Zero && Exports.All(name=>NativeLibrary.TryGetExport(admittedModule,name,out _))?new(admittedModule):null;
    public void RetainOwner(IntPtr owner){if(owner==IntPtr.Zero || retainOwner(owner)!=owner)throw new InvalidOperationException("Native owner retain failed.");}
    public void ReleaseOwner(IntPtr owner)=>releaseOwner(owner);
    public bool Configure(IntPtr owner,ulong revision)=>configure(owner,revision);
    public bool SupportsMetadata=>configureMetadata!=null;
    public bool ConfigureMetadata(IntPtr owner,ulong revision,ExtensionFrameRuntimeMetadata metadata)
    {
        if(configureMetadata==null || owner==IntPtr.Zero || revision==0)return false;
        metadata.Validate();IntPtr source=IntPtr.Zero,manifest=IntPtr.Zero;
        try{
            source=ExtensionHostBridge.String(metadata.SourceId);manifest=ExtensionHostBridge.String(metadata.ManifestJSON);
            var descriptor=new MetadataDescriptor{Version=1,Size=24,SourceId=source,ManifestJSON=manifest};
            return configureMetadata(owner,revision,ref descriptor);
        }finally{if(manifest!=IntPtr.Zero)WK.WKRelease(manifest);if(source!=IntPtr.Zero)WK.WKRelease(source);}
    }
    public bool Attach(IntPtr page,Admit admit,Message message,Retired retired)
    {
        var value=new Client{Version=1,Admit=Marshal.GetFunctionPointerForDelegate(admit),Message=Marshal.GetFunctionPointerForDelegate(message),Retired=Marshal.GetFunctionPointerForDelegate(retired)};
        var buffer=Marshal.AllocHGlobal(Marshal.SizeOf<Client>());
        try{Marshal.StructureToPtr(value,buffer,false);return client(page,buffer);}finally{Marshal.FreeHGlobal(buffer);}
    }
    public bool Detach(IntPtr page)=>client(page,IntPtr.Zero);
    public void RetainDocument(IntPtr document){if(document==IntPtr.Zero || retainDocument(document)!=document)throw new InvalidOperationException("Native document retain failed.");}
    public void ReleaseDocument(IntPtr document)=>releaseDocument(document);
    public bool IsCurrent(IntPtr document)=>current(document);
    private static string Read(IntPtr value,int maximumBytes)
    {
        if(value==IntPtr.Zero)throw new InvalidDataException("Missing native document text.");
        var capacity=WK.WKStringGetMaximumUTF8CStringSize(value).ToUInt64();
        // WK's upper bound may be three times actual UTF-8 length. Bound both
        // allocation and the actual wire size; reject invalid Unicode as well.
        if(capacity<1 || capacity>(ulong)maximumBytes*3+1)throw new InvalidDataException("Native document text exceeds its bound.");
        var bytes=new byte[(int)capacity];
        try{var count=WK.WKStringGetUTF8CString(value,bytes,(UIntPtr)capacity).ToUInt64();if(count<1 || count>capacity || count-1>(ulong)maximumBytes || bytes[(int)count-1]!=0)throw new InvalidDataException("Invalid native text size.");return UTF8.GetString(bytes,0,(int)count-1);}
        finally{System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes);}
    }
    public string BorrowedJSON(IntPtr json)=>Read(json,ExtensionFrameRuntimeHost.MaximumJSONBytes);
    public string CopyState(IntPtr document){var value=state(document);try{return Read(value,16*1024);}finally{if(value!=IntPtr.Zero)WK.WKRelease(value);}}
    public bool CompleteAdmission(IntPtr document,bool accepted)=>admission(document,accepted);
    public bool CompleteMessage(IntPtr document,ulong request,ExtensionFrameMessageReply result)
    {
        IntPtr json=IntPtr.Zero,error=IntPtr.Zero;
        try{if(result.JSON!=null)json=ExtensionHostBridge.String(result.JSON);if(result.Error!=null)error=ExtensionHostBridge.String(result.Error);return reply(document,request,json,result.Undefined,error);}
        finally{if(json!=IntPtr.Zero)WK.WKRelease(json);if(error!=IntPtr.Zero)WK.WKRelease(error);}
    }
    public bool Invalidate(IntPtr document)=>invalidate(document);
}
