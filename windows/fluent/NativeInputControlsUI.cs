using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.Globalization;

namespace SakerBrowser;

public sealed partial class MainWindow
{
    private BrowserInputPickerRequest? nativeInputControlRequest;
    private TaskCompletionSource? nativeInputDialogClosed;
    private void AttachNativeInputControls()
    {
        host!.BrowserInputPickerRequested=request=>{
            if(!DispatcherQueue.TryEnqueue(()=>ShowNativeInputControlAsync(request)))request.Complete(false);
        };
    }
    private async void ShowNativeInputControlAsync(BrowserInputPickerRequest request)
    {
        // A page can update its colour while its chooser is open. Native retires
        // that request and publishes a new one. Wait only for our own retired
        // dialog's airspace cleanup; do not queue behind unrelated app dialogs.
        if(nativeInputControlRequest is {IsCompleted:true} && nativeInputDialogClosed is {} previous)await previous.Task;
        if(closing || windowCloseRequested || !request.IsCurrent || request.Tab!=SelectedTab || appDialogActive || activeScriptRequest!=null || FileExchangeOverlayActive || menuIsOpen){request.Complete(false);return;}
        var closed=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        nativeInputControlRequest=request;nativeInputDialogClosed=closed;
        ContentDialog? dialog=null;
        void Ended(){if(dialog!=null)DispatcherQueue.TryEnqueue(()=>dialog.Hide());}
        request.Ended+=Ended;
        try{
            var body=new StackPanel {Spacing=12};
            dialog=new ContentDialog {Title=request.Kind==1?"Choose a date":"Choose a colour",PrimaryButtonText="Apply",CloseButtonText="Cancel",DefaultButton=ContentDialogButton.Primary,Content=new ScrollViewer {Content=body,MaxHeight=620,VerticalScrollBarVisibility=ScrollBarVisibility.Auto}};
            string dateValue=request.Value;uint argb=request.Argb;
            if(request.Kind==1){
                var field=new TextBox {Header="Date (YYYY-MM-DD)",Text=request.Value,PlaceholderText="YYYY-MM-DD",MaxLength=12};
                AutomationProperties.SetName(field,"Date in year-month-day format");
                var error=new TextBlock {TextWrapping=TextWrapping.Wrap};
                var calendar=new CalendarView {SelectionMode=CalendarViewSelectionMode.Single,CalendarIdentifier=CalendarIdentifiers.Gregorian,MinDate=new DateTimeOffset(1,1,1,12,0,0,TimeSpan.Zero),MaxDate=new DateTimeOffset(9999,12,31,12,0,0,TimeSpan.Zero)};
                AutomationProperties.SetName(calendar,"Choose a date");
                var uiMin=new HtmlInputDate(1,1,1);var uiMax=new HtmlInputDate(9999,12,31);
                if(HtmlInputDate.TryFromMilliseconds(request.Minimum,out var min))uiMin=min;
                else if(request.Minimum>uiMax.Milliseconds)calendar.IsEnabled=false;
                if(HtmlInputDate.TryFromMilliseconds(request.Maximum,out var max))uiMax=max;
                else if(request.Maximum<uiMin.Milliseconds)calendar.IsEnabled=false;
                if(uiMin.Milliseconds<=uiMax.Milliseconds){calendar.MinDate=uiMin.CalendarValue;calendar.MaxDate=uiMax.CalendarValue;}else calendar.IsEnabled=false;
                if(HtmlInputDate.TryParse(request.Value,out var initial) && initial.Year<=9999 && initial.Milliseconds>=uiMin.Milliseconds && initial.Milliseconds<=uiMax.Milliseconds){calendar.SelectedDates.Add(initial.CalendarValue);calendar.SetDisplayDate(initial.CalendarValue);}
                // CalendarView DateTimeOffset values are read by their displayed
                // components. Converting them to UTC/local time shifts dates.
                calendar.SelectedDatesChanged+=(sender,args)=>{if(calendar.SelectedDates.Count>0){var selected=calendar.SelectedDates[0];field.Text=new HtmlInputDate(selected.Year,selected.Month,selected.Day).ToString();}};
                calendar.CalendarViewDayItemChanging+=(sender,args)=>{var shown=args.Item.Date;args.Item.IsBlackout=!new HtmlInputDate(shown.Year,shown.Month,shown.Day).Allowed(request.Minimum,request.Maximum,request.Step,request.StepBase);};
                void Validate(){
                    var text=field.Text;var valid=text.Length==0 || HtmlInputDate.TryParse(text,out var parsed) && parsed.Allowed(request.Minimum,request.Maximum,request.Step,request.StepBase);
                    dialog.IsPrimaryButtonEnabled=valid;dateValue=text;
                    error.Text=valid?"":"Enter a valid date within this field’s range and allowed intervals.";
                }
                field.TextChanged+=(sender,args)=>Validate();
                var clear=new Button {Content="Clear date"};clear.Click+=(sender,args)=>{calendar.SelectedDates.Clear();field.Text="";};
                body.Children.Add(calendar);body.Children.Add(field);body.Children.Add(clear);body.Children.Add(error);
                body.Children.Add(new TextBlock {Text="You can type dates outside the calendar’s year range. Required fields are validated by the website.",TextWrapping=TextWrapping.Wrap,MaxWidth=360,Opacity=.7});Validate();
                dialog.Opened+=(sender,args)=>{if((request.Flags&8)!=0)field.Focus(FocusState.Programmatic);};
            }else if(request.Kind==2){
                var picker=new ColorPicker {Color=Windows.UI.Color.FromArgb((byte)(argb>>24),(byte)(argb>>16),(byte)(argb>>8),(byte)argb),IsAlphaEnabled=(request.Flags&1)!=0,IsAlphaSliderVisible=(request.Flags&1)!=0,IsAlphaTextInputVisible=(request.Flags&1)!=0,IsColorChannelTextInputVisible=true,IsHexInputVisible=true,Width=320};
                AutomationProperties.SetName(picker,"Colour");
                picker.ColorChanged+=(sender,args)=>{var color=args.NewColor;argb=((uint)color.A<<24)|((uint)color.R<<16)|((uint)color.G<<8)|color.B;};
                body.Children.Add(picker);body.Children.Add(new TextBlock {Text="The picker uses sRGB. Changing the colour converts it to this range. Cancel or applying an unchanged preview keeps the original value.",TextWrapping=TextWrapping.Wrap,MaxWidth=340,Opacity=.7});
            }else{request.Complete(false);return;}
            // Reuse the shell's modal/HWND airspace and focus restoration path.
            // No website CSS or author appearance is changed by this presenter.
            var result=await ShowAppDialogAsync(dialog,allowExtensionTabCreationWait:false);
            if(request.IsCurrent && request.Tab==SelectedTab){
                if(result==ContentDialogResult.Primary){if(request.Kind==1 && HtmlInputDate.TryParse(dateValue,out var parsed))dateValue=parsed.ToString();request.Complete(true,dateValue,argb);}
                else request.Complete(false);
            }else request.Complete(false);
        }catch(Exception error){Log.Write("Native input chooser presentation: "+error.GetType().Name);request.Complete(false);}
        finally{
            request.Ended-=Ended;request.Complete(false);
            if(ReferenceEquals(nativeInputControlRequest,request)){nativeInputControlRequest=null;nativeInputDialogClosed=null;}
            closed.TrySetResult();
        }
    }
}
