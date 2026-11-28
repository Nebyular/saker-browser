using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Printing;
using Windows.Data.Pdf;
using Windows.Graphics.Printing;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;

namespace SakerBrowser;

public sealed partial class MainWindow
{
    private CancellationTokenSource? browserPrintCancellation;
    private bool browserPrintDialogActive,windowsPrintActive;
    private PrintManager? browserPrintManager;
    private PrintDocument? browserPrintDocument;
    private IPrintDocumentSource? browserPrintSource;
    private readonly List<FrameworkElement> browserPrintSheets=[];
    private readonly List<ImageSource> browserPrintImages=[];
    private void AttachBrowserPrinting()
    {
        host!.BrowserPrintRequested=(tab,generation,frame)=>DispatcherQueue.TryEnqueue(()=>{
            if(!closing && SelectedTab==tab && !tab.Closed && tab.DocumentGeneration==generation && frame==PageToolsNative.WKPageGetMainFrame(tab.Page))ShowBrowserPrintPreview();
        });
    }
    private void MenuPrintPage(object sender,RoutedEventArgs args)=>MenuAction(()=>ShowBrowserPrintPreview());
    private void MenuSavePagePDF(object sender,RoutedEventArgs args)=>MenuAction(()=>ShowBrowserPrintPreview(true));
    private void UpdateBrowserDocumentCommands()
    {
        var enabled=host!=null && !closing && !browserPrintDialogActive && !windowsPrintActive && SelectedTab is {Closed:false,IsExtensionHost:false,Loading:false,RendererTerminated:false,Error:""};
        if(PrintPageMenuItem!=null)PrintPageMenuItem.IsEnabled=enabled;
        if(SavePagePDFMenuItem!=null)SavePagePDFMenuItem.IsEnabled=enabled;
        if(SiteInformationButton!=null)SiteInformationButton.IsEnabled=host!=null && SelectedTab is {Closed:false,IsExtensionHost:false};
    }
    private async void ShowBrowserPrintPreview(bool savePreferred=false)
    {
        if(closing || browserPrintDialogActive || windowsPrintActive || appDialogActive || activeScriptRequest!=null || FileExchangeOverlayActive || host==null || SelectedTab is not {Closed:false,IsExtensionHost:false,Loading:false,Error:""} tab)return;
        var owner=host;var generation=tab.DocumentGeneration;var title=tab.Title;
        bool Current()=>!closing && ReferenceEquals(host,owner) && !tab.Closed && tab.DocumentGeneration==generation && !tab.RendererTerminated;
        browserPrintDialogActive=true;browserPrintCancellation=new();var cancellation=browserPrintCancellation;
        PdfDocument? pdf=null;InMemoryRandomAccessStream? pdfStream=null;byte[]? pdfBytes=null;uint previewPage=0;long previewEpoch=0;
        var paper=new ComboBox{Header="Paper",ItemsSource=new[]{"A4","Letter"},SelectedIndex=0,MinWidth=150};
        var landscape=new CheckBox{Content="Landscape",VerticalAlignment=VerticalAlignment.Bottom};
        var update=new Button{Content="Update preview",VerticalAlignment=VerticalAlignment.Bottom};
        var previous=new Button{Content="Previous page",IsEnabled=false};var next=new Button{Content="Next page",IsEnabled=false};var pageLabel=Label("Preparing…");
        var image=new Image{Width=480,MaxHeight=620,Stretch=Stretch.Uniform};var status=Label("Preparing print layout…");
        var options=new StackPanel{Orientation=Orientation.Horizontal,Spacing=10};options.Children.Add(paper);options.Children.Add(landscape);options.Children.Add(update);
        var navigation=new StackPanel{Orientation=Orientation.Horizontal,Spacing=8};navigation.Children.Add(previous);navigation.Children.Add(pageLabel);navigation.Children.Add(next);
        var body=new StackPanel{Spacing=10,MinWidth=500,MaxWidth=680};body.Children.Add(options);body.Children.Add(status);body.Children.Add(navigation);body.Children.Add(image);
        body.Children.Add(Label("PDF keeps text and graphics sharp. Printing uses the same page layout."));
        var firstPage=new NumberBox{Header="Print from page",Minimum=1,Maximum=500,Value=1,SpinButtonPlacementMode=NumberBoxSpinButtonPlacementMode.Compact};
        var lastPage=new NumberBox{Header="Through page",Minimum=1,Maximum=500,Value=1,SpinButtonPlacementMode=NumberBoxSpinButtonPlacementMode.Compact};
        var range=new StackPanel{Orientation=Orientation.Horizontal,Spacing=8};range.Children.Add(firstPage);range.Children.Add(lastPage);body.Children.Add(range);
        body.Children.Add(Label("Windows printing accepts up to 50 pages per job with a 128 MiB rendered-page budget. Save PDF supports up to 500 pages / 64 MiB."));
        var dialog=new ContentDialog{Title="Print preview",Content=new ScrollViewer{Content=body,MaxHeight=540},PrimaryButtonText=savePreferred?"Save PDF…":"Print…",SecondaryButtonText=savePreferred?"Print…":"Save PDF…",CloseButtonText="Cancel",DefaultButton=ContentDialogButton.Close,IsPrimaryButtonEnabled=false,IsSecondaryButtonEnabled=false};
        dialog.Closed+=(_,_)=>cancellation.Cancel();
        async Task ShowPage()
        {
            if(pdf==null || !Current() || cancellation.IsCancellationRequested)return;
            var document=pdf;var index=previewPage;var epoch=++previewEpoch;
            using var page=document.GetPage(index);using var rendered=new InMemoryRandomAccessStream();
            await page.RenderToStreamAsync(rendered,new PdfPageRenderOptions{DestinationWidth=720});
            if(cancellation.IsCancellationRequested || !Current() || !ReferenceEquals(document,pdf) || epoch!=previewEpoch)return;
            rendered.Seek(0);var bitmap=new BitmapImage();await bitmap.SetSourceAsync(rendered);image.Source=bitmap;
            pageLabel.Text=$"Page {previewPage+1} of {pdf.PageCount}";previous.IsEnabled=previewPage>0;next.IsEnabled=previewPage+1<pdf.PageCount;
        }
        async Task Generate()
        {
            previewEpoch++;update.IsEnabled=false;previous.IsEnabled=next.IsEnabled=false;dialog.IsPrimaryButtonEnabled=dialog.IsSecondaryButtonEnabled=false;
            try {
                var width=paper.SelectedIndex==1?612f:595.276f;var height=paper.SelectedIndex==1?792f:841.89f;if(landscape.IsChecked==true)(width,height)=(height,width);
                var bytes=await owner.CreateBrowserPDFAsync(tab,width,height,cancellation.Token);
                if(!Current() || cancellation.IsCancellationRequested)return;
                var stream=await PDFStream(bytes);var loaded=await PdfDocument.LoadFromStreamAsync(stream);
                if(!Current() || cancellation.IsCancellationRequested){stream.Dispose();return;}
                if(loaded.PageCount==0 || loaded.PageCount>500){stream.Dispose();throw new InvalidDataException("Invalid PDF page count.");}
                pdfStream?.Dispose();pdfStream=stream;pdf=loaded;pdfBytes=bytes;previewPage=0;lastPage.Value=loaded.PageCount;firstPage.Maximum=lastPage.Maximum=loaded.PageCount;
                await ShowPage();status.Text=$"{loaded.PageCount} pages · {bytes.Length/1024:N0} KiB. Review the preview before saving or printing.";dialog.IsPrimaryButtonEnabled=dialog.IsSecondaryButtonEnabled=true;
            }catch(OperationCanceledException){status.Text="Printing cancelled because the page changed or the preview closed.";}
            catch(Exception error){status.Text=error.Message;Log.Write("Browser print generation: "+error.GetType().Name);}
            finally{update.IsEnabled=!cancellation.IsCancellationRequested && Current();}
        }
        previous.Click+=async(_,_)=>{if(previewPage==0)return;previous.IsEnabled=next.IsEnabled=false;previewPage--;try{await ShowPage();}catch{status.Text="The PDF preview could not be rendered.";}};
        next.Click+=async(_,_)=>{if(pdf==null || previewPage+1>=pdf.PageCount)return;previous.IsEnabled=next.IsEnabled=false;previewPage++;try{await ShowPage();}catch{status.Text="The PDF preview could not be rendered.";}};
        update.Click+=async(_,_)=>await Generate();
        try {
            var shown=ShowAppDialogAsync(dialog,allowExtensionTabCreationWait:false);await Generate();var result=await shown;
            if(result==ContentDialogResult.None || !Current() || pdfBytes==null || pdf==null)return;
            // Closing the preview cancels only its generation, not the user's
            // explicit subsequent save/print action on this frozen document.
            var save=result==(savePreferred?ContentDialogResult.Primary:ContentDialogResult.Secondary);
            if(save)await SaveBrowserPDFAsync(pdfBytes,title,Current);
            else {
                var first=(uint)Math.Clamp(double.IsFinite(firstPage.Value)?firstPage.Value:1,1,pdf.PageCount);
                var last=(uint)Math.Clamp(double.IsFinite(lastPage.Value)?lastPage.Value:pdf.PageCount,first,pdf.PageCount);
                await PrintBrowserPDFAsync(pdf,first-1,last-first+1,title,Current);
            }
        }catch(Exception error){Log.Write("Browser print preview: "+error.GetType().Name);if(!closing)StatusText.Text="Printing could not complete: "+error.Message;}
        finally{pdfStream?.Dispose();cancellation.Cancel();cancellation.Dispose();if(ReferenceEquals(browserPrintCancellation,cancellation))browserPrintCancellation=null;browserPrintDialogActive=false;if(!closing){UpdateBrowserDocumentCommands();PumpWebsitePermissions();}}
    }
    private static async Task<InMemoryRandomAccessStream> PDFStream(byte[] bytes)
    {var stream=new InMemoryRandomAccessStream();using(var writer=new DataWriter(stream)){writer.WriteBytes(bytes);await writer.StoreAsync();writer.DetachStream();}stream.Seek(0);return stream;}
    private async Task SaveBrowserPDFAsync(byte[] bytes,string title,Func<bool> current)
    {
        if(!current())return;FileExchangeOverlayActive=true;UpdateOverlaySuppression();
        try {
            var name=new string(title.Where(value=>!Path.GetInvalidFileNameChars().Contains(value) && !char.IsControl(value)).Take(100).ToArray()).Trim();
            var picker=new FileSavePicker{SuggestedStartLocation=PickerLocationId.DocumentsLibrary,SuggestedFileName=string.IsNullOrWhiteSpace(name)?"Web page":name,DefaultFileExtension=".pdf"};picker.FileTypeChoices.Add("PDF document",new List<string>{".pdf"});WinRT.Interop.InitializeWithWindow.Initialize(picker,WinRT.Interop.WindowNative.GetWindowHandle(this));
            var file=await picker.PickSaveFileAsync();if(file==null || !current())return;
            // The picker owns overwrite consent. A transacted stream keeps the
            // existing destination intact until all original PDF bytes commit.
            using var transaction=await file.OpenTransactedWriteAsync();transaction.Stream.Size=0;
            using(var writer=new DataWriter(transaction.Stream)){writer.WriteBytes(bytes);await writer.StoreAsync();await writer.FlushAsync();writer.DetachStream();}
            if(!current())return;await transaction.CommitAsync();if(!closing)StatusText.Text="PDF saved.";
        }finally{FileExchangeOverlayActive=false;UpdateOverlaySuppression();}
    }
    private async Task PrintBrowserPDFAsync(PdfDocument pdf,uint first,uint count,string title,Func<bool> current)
    {
        if(!current())return;if(!PrintManager.IsSupported())throw new InvalidOperationException("Windows printing is not available. Save the PDF instead.");
        if(count>50)throw new InvalidOperationException("Choose no more than 50 pages for this Windows print job, or save the complete PDF.");
        ReleaseWindowsPrinting();windowsPrintActive=true;UpdateBrowserDocumentCommands();
        long pixels=0;
        try {
            for(uint index=first;index<first+count;index++){
                if(!current())throw new OperationCanceledException();using var page=pdf.GetPage(index);
                // 144-DPI PDF rendering bounds print memory and preserves the
                // original print layout. The saved PDF remains full vector.
                var width=(uint)Math.Ceiling(page.Size.Width*1.5);var height=(uint)Math.Ceiling(page.Size.Height*1.5);pixels+=checked((long)width*height);
                if(pixels>128L*1024*1024/4)throw new InvalidOperationException("This print range exceeds the 128 MiB rendered-page budget. Choose fewer pages or save PDF.");
                using var rendered=new InMemoryRandomAccessStream();await page.RenderToStreamAsync(rendered,new PdfPageRenderOptions{DestinationWidth=width,DestinationHeight=height});rendered.Seek(0);var bitmap=new BitmapImage();await bitmap.SetSourceAsync(rendered);browserPrintImages.Add(bitmap);
            }
            if(!current())throw new OperationCanceledException();
            browserPrintDocument=new PrintDocument();browserPrintSource=browserPrintDocument.DocumentSource;browserPrintDocument.Paginate+=PaginateBrowserPDF;browserPrintDocument.GetPreviewPage+=PreviewBrowserPDF;browserPrintDocument.AddPages+=AddBrowserPDFPages;
            browserPrintManager=PrintManagerInterop.GetForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this));
            browserPrintManager.PrintTaskRequested+=BrowserPrintTaskRequested;
            // The system controls printer, copies, orientation, page ranges and
            // Microsoft Print to PDF. Never launch a printer without its UI.
            if(!await PrintManagerInterop.ShowPrintUIForWindowAsync(WinRT.Interop.WindowNative.GetWindowHandle(this)))ReleaseWindowsPrinting();
        }catch{ReleaseWindowsPrinting();throw;}
    }
    private void BrowserPrintTaskRequested(PrintManager sender,PrintTaskRequestedEventArgs args)
    {
        var source=browserPrintSource;if(source==null)return;
        var task=args.Request.CreatePrintTask(SakerBrand.Name+" document",requested=>requested.SetSource(source));
        task.Completed+=(_,result)=>DispatcherQueue.TryEnqueue(()=>{if(!closing)StatusText.Text=result.Completion switch{PrintTaskCompletion.Failed=>"Windows could not print the document.",PrintTaskCompletion.Canceled=>"Printing cancelled.",_=>"Document sent to Windows printing."};ReleaseWindowsPrinting();});
    }
    private void PaginateBrowserPDF(object sender,PaginateEventArgs args)
    {
        if(browserPrintDocument==null)return;browserPrintSheets.Clear();var description=((PrintTaskOptions)args.PrintTaskOptions).GetPageDescription(0);
        foreach(var source in browserPrintImages){
            var sheet=new Grid{Width=description.PageSize.Width,Height=description.PageSize.Height,Background=new SolidColorBrush(Microsoft.UI.Colors.White)};
            var image=new Image{Source=source,Stretch=Stretch.Uniform,Width=description.ImageableRect.Width,Height=description.ImageableRect.Height,HorizontalAlignment=HorizontalAlignment.Left,VerticalAlignment=VerticalAlignment.Top,Margin=new Thickness(description.ImageableRect.X,description.ImageableRect.Y,0,0)};sheet.Children.Add(image);sheet.Measure(description.PageSize);sheet.Arrange(new Windows.Foundation.Rect(0,0,description.PageSize.Width,description.PageSize.Height));sheet.UpdateLayout();browserPrintSheets.Add(sheet);
        }
        browserPrintDocument.SetPreviewPageCount(browserPrintSheets.Count,PreviewPageCountType.Final);
    }
    private void PreviewBrowserPDF(object sender,GetPreviewPageEventArgs args)
    {if(browserPrintDocument!=null && args.PageNumber>0 && args.PageNumber<=browserPrintSheets.Count)browserPrintDocument.SetPreviewPage(args.PageNumber,browserPrintSheets[args.PageNumber-1]);}
    private void AddBrowserPDFPages(object sender,AddPagesEventArgs args)
    {if(browserPrintDocument==null)return;foreach(var page in browserPrintSheets)browserPrintDocument.AddPage(page);browserPrintDocument.AddPagesComplete();}
    private void ReleaseWindowsPrinting()
    {
        if(browserPrintManager!=null){browserPrintManager.PrintTaskRequested-=BrowserPrintTaskRequested;browserPrintManager=null;}
        if(browserPrintDocument!=null){browserPrintDocument.Paginate-=PaginateBrowserPDF;browserPrintDocument.GetPreviewPage-=PreviewBrowserPDF;browserPrintDocument.AddPages-=AddBrowserPDFPages;browserPrintDocument=null;}
        browserPrintSource=null;browserPrintSheets.Clear();browserPrintImages.Clear();windowsPrintActive=false;if(!closing){UpdateBrowserDocumentCommands();PumpWebsitePermissions();}
    }
    private void DisposeBrowserPrintingUI(){browserPrintCancellation?.Cancel();ReleaseWindowsPrinting();}
}
