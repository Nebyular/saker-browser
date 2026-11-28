using System.Collections.Concurrent;
using System.Runtime.InteropServices;
namespace SakerBrowser;

internal sealed partial class EngineTab {internal BrowserPrintingNative.PrintFrame? BrowserPrintFrame;}
internal sealed partial class WebKitHost
{
    private sealed record BrowserPDFOperation(WebKitHost Host,EngineTab Tab,long Generation,IntPtr Page,TaskCompletionSource<byte[]> Completion);
    private static readonly ConcurrentDictionary<long,BrowserPDFOperation> browserPDFOperations=new();
    private static readonly BrowserPrintingNative.PDFCompleted browserPDFCompleted=BrowserPDFCompleted;
    private static long browserPDFOperationId;
    internal Action<EngineTab,long,IntPtr>? BrowserPrintRequested;
    private void AttachBrowserPrintingClient(EngineTab tab,IntPtr[] pointers)
    {
        tab.BrowserPrintFrame=(page,frame,_)=>{
            if(disposed || tab.Closed || tab.IsExtensionHost || tab.RendererTerminated || tab.Page!=page || frame!=PageToolsNative.WKPageGetMainFrame(page))return;
            // Never hold window.print's synchronous native UI callback open.
            // The shell queues an exact-generation preview after it returns.
            BrowserPrintRequested?.Invoke(tab,tab.DocumentGeneration,frame);
        };
        pointers[34]=Marshal.GetFunctionPointerForDelegate(tab.BrowserPrintFrame);
    }
    internal async Task<byte[]> CreateBrowserPDFAsync(EngineTab tab,float width,float height,CancellationToken cancellation)
    {
        RequireLiveTab(tab);
        if(tab.IsExtensionHost || tab.Loading || tab.RendererTerminated || tab.Error!="" || browserPDFOperations.Count>=4)throw new InvalidOperationException("This page is not ready to print.");
        var id=Interlocked.Increment(ref browserPDFOperationId);var completion=new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation=new BrowserPDFOperation(this,tab,tab.DocumentGeneration,tab.Page,completion);
        if(!browserPDFOperations.TryAdd(id,operation))throw new InvalidOperationException();
        void Cancel(){if(browserPDFOperations.ContainsKey(id))BrowserPrintingNative.WKPageCancelBrowserPDFV1(operation.Page);}
        var dispatcher=Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread()??throw new InvalidOperationException("Printing requires the browser UI thread.");
        using var cancellationRegistration=cancellation.Register(()=>dispatcher.TryEnqueue(Cancel));
        try {
            BrowserPrintingNative.WKPageCreateBrowserPDFV1(tab.Page,PageToolsNative.WKPageGetMainFrame(tab.Page),width,height,0,0,browserPDFCompleted,new IntPtr(id));
            var bytes=await completion.Task.WaitAsync(TimeSpan.FromSeconds(45),cancellation);
            cancellation.ThrowIfCancellationRequested();
            if(disposed || tab.Closed || tab.DocumentGeneration!=operation.Generation)throw new OperationCanceledException();
            return bytes;
        }catch{Cancel();throw;}
    }
    private static void BrowserPDFCompleted(IntPtr data,uint status,IntPtr context)
    {
        if(!browserPDFOperations.TryRemove(context.ToInt64(),out var request))return;
        try {
            if(status==1 || request.Host.disposed || request.Tab.Closed || request.Tab.DocumentGeneration!=request.Generation){request.Completion.TrySetCanceled();return;}
            if(status!=0 || data==IntPtr.Zero)throw new InvalidOperationException(status==3?"This document exceeds the 500-page or 64 MiB PDF limit.":"WebKit could not produce this print document.");
            var size=BrowserPrintingNative.WKDataGetSize(data).ToUInt64();if(size<5 || size>64*1024*1024)throw new InvalidDataException("Invalid PDF output size.");
            var bytes=new byte[(int)size];Marshal.Copy(BrowserPrintingNative.WKDataGetBytes(data),bytes,0,bytes.Length);
            if(bytes[0]!='%' || bytes[1]!='P' || bytes[2]!='D' || bytes[3]!='F' || bytes[4]!='-')throw new InvalidDataException("The engine did not return a PDF document.");
            request.Completion.TrySetResult(bytes);
        }catch(Exception error){request.Completion.TrySetException(error);}
    }
    private void CancelBrowserPrintRequests(EngineTab tab)
    {foreach(var request in browserPDFOperations.Values.Where(value=>ReferenceEquals(value.Host,this) && value.Tab==tab).ToArray()){request.Completion.TrySetCanceled();BrowserPrintingNative.WKPageCancelBrowserPDFV1(request.Page);}}
    private void DisposeBrowserPrinting(){foreach(var tab in tabs.ToArray())CancelBrowserPrintRequests(tab);BrowserPrintRequested=null;}
}
