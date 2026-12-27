using System.Runtime.CompilerServices;
using SakerBrowser.Extensions;
using Microsoft.UI.System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace SakerBrowser;

public sealed partial class MainWindow : IExtensionThemeHost
{
    private sealed class ThemeElementValues
    {
        internal readonly Dictionary<DependencyProperty,object> Properties=[];
        internal readonly Dictionary<string,(bool Present,object? Value)> Resources=new(StringComparer.Ordinal);
    }
    private sealed record ThemePresenterStyle(WeakReference<FlyoutBase> Owner,DependencyProperty Property,Style? Baseline);
    // A popup or rebuilt start-page child must not be retained by a theme.
    // Weak owners allow reset to restore only the UI objects still alive.
    private readonly ConditionalWeakTable<DependencyObject,ThemeElementValues> themeElementValues=new();
    private readonly List<WeakReference<DependencyObject>> themeElements=[];
    private readonly ConditionalWeakTable<Style,ThemePresenterStyle> themePresenterStyles=new();
    private ThemeSettings? extensionThemeSettings;
    private ExtensionThemeSnapshot? extensionThemeSnapshot;
    private Action? restoreThemeCaption;
    private bool extensionThemeUiDisposed;
    private bool themeVisualRefreshInProgress;
    private HashSet<FrameworkElement>? themeResourceRefreshScopes;

    private bool InitializeExtensionThemeUI()
    {
        if(extensionThemeSettings!=null)return true;
        try{
            // AccessibilitySettings.HighContrastChanged requires CoreWindow;
            // WinUI desktop instead has this per-AppWindow notification API.
            extensionThemeSettings=ThemeSettings.CreateForWindowId(AppWindow.Id);
            extensionThemeSettings.Changed+=ExtensionContrastChanged;
            RootGrid.ActualThemeChanged+=ExtensionSystemThemeChanged;
            return true;
        }catch(Exception error){extensionThemeSettings=null;Log.Write("Extension theme UI unavailable: "+error.GetType().Name);return false;}
    }
    private void ExtensionContrastChanged(ThemeSettings sender,object args)
        =>DispatcherQueue.TryEnqueue(()=>{if(!extensionThemeUiDisposed && !closing)RefreshExtensionThemeVisuals();});
    private void ExtensionSystemThemeChanged(FrameworkElement sender,object args)
    {if(!extensionThemeUiDisposed && !closing && !themeVisualRefreshInProgress)RefreshExtensionThemeVisuals();}
    void IExtensionThemeHost.ApplyTheme(ExtensionThemeSnapshot? snapshot)
    {
        if(!DispatcherQueue.HasThreadAccess)throw new InvalidOperationException("Browser theme UI belongs to its dispatcher.");
        if(extensionThemeUiDisposed){if(snapshot!=null)throw new InvalidOperationException("Browser theme UI is closed.");return;}
        if(extensionThemeSettings==null)throw new NotSupportedException("Browser theme notifications are unavailable.");
        if(closing && snapshot!=null)throw new InvalidOperationException("The browser window is closing.");
        var previous=extensionThemeSnapshot;
        try{PaintExtensionTheme(snapshot);extensionThemeSnapshot=snapshot;}
        catch{PaintExtensionTheme(previous);throw;}
    }
    void IExtensionThemeHost.RevokeTheme(ExtensionThemeSnapshot? snapshot)
    {
        if(!DispatcherQueue.HasThreadAccess)throw new InvalidOperationException("Browser theme UI belongs to its dispatcher.");
        if(extensionThemeUiDisposed){extensionThemeSnapshot=null;return;}
        // Revocation changes authority even if a native/XAML restoration fails.
        // Contrast/system refreshes and the owner's bounded restore retries
        // must repaint this desired state, never revive the revoked snapshot.
        extensionThemeSnapshot=snapshot;
        if(extensionThemeSettings==null)throw new NotSupportedException("Browser theme notifications are unavailable.");
        if(closing && snapshot!=null)throw new InvalidOperationException("The browser window is closing.");
        PaintExtensionTheme(snapshot);
    }
    private static SolidColorBrush ThemeBrush(ExtensionThemeColor color)=>new(Windows.UI.Color.FromArgb(color.A,color.R,color.G,color.B));
    private ThemeElementValues ThemeValues(DependencyObject owner)
    {
        if(themeElementValues.TryGetValue(owner,out var existing))return existing;
        var created=new ThemeElementValues();themeElementValues.Add(owner,created);themeElements.Add(new(owner));
        if(themeElements.Count%128==0)themeElements.RemoveAll(value=>!value.TryGetTarget(out _));
        return created;
    }
    private void ThemeProperty(DependencyObject owner,DependencyProperty property,object value)
    {
        var values=ThemeValues(owner);if(!values.Properties.ContainsKey(property))values.Properties[property]=owner.ReadLocalValue(property);
        owner.SetValue(property,value);
    }
    private void ThemeResource(FrameworkElement owner,string key,object value)
    {
        var values=ThemeValues(owner);if(!values.Resources.ContainsKey(key))values.Resources[key]=(owner.Resources.ContainsKey(key),owner.Resources.ContainsKey(key)?owner.Resources[key]:null);
        owner.Resources[key]=value;themeResourceRefreshScopes?.Add(owner);
    }
    private void RestoreExtensionThemeVisuals()
    {
        var entries=new List<(DependencyObject Owner,ThemeElementValues Values)>();
        foreach(var weak in themeElements)if(weak.TryGetTarget(out var owner) && themeElementValues.TryGetValue(owner,out var values))entries.Add((owner,values));
        // Every resource scope must return to baseline BEFORE a local value is
        // cleared: ClearValue can immediately resolve its style's ThemeResource.
        // Clearing first captures the revoked custom brush as a fresh default.
        foreach(var entry in entries)if(entry.Owner is FrameworkElement element && entry.Values.Resources.Count!=0){
            foreach(var pair in entry.Values.Resources){if(pair.Value.Present)element.Resources[pair.Key]=pair.Value.Value!;else element.Resources.Remove(pair.Key);}
            themeResourceRefreshScopes?.Add(element);
        }
        foreach(var entry in entries){
            foreach(var pair in entry.Values.Properties){if(ReferenceEquals(pair.Value,DependencyProperty.UnsetValue))entry.Owner.ClearValue(pair.Key);else entry.Owner.SetValue(pair.Key,pair.Value);}
        }
        themeElementValues.Clear();themeElements.Clear();restoreThemeCaption?.Invoke();restoreThemeCaption=null;
    }
    private void RefreshExtensionThemeVisuals()
    {
        if(themeVisualRefreshInProgress)return;
        try{PaintExtensionTheme(extensionThemeSnapshot);}catch(Exception error){Log.Write("Extension theme refresh: "+error.GetType().Name);}
    }
    private void PaintExtensionTheme(ExtensionThemeSnapshot? snapshot)
    {
        if(themeVisualRefreshInProgress)throw new InvalidOperationException("Browser theme painting is already in progress.");
        var refreshScopes=new HashSet<FrameworkElement>();
        themeVisualRefreshInProgress=true;themeResourceRefreshScopes=refreshScopes;
        try{
        // A complete update first removes the old override. Clearing a local
        // value restores the actual style/ThemeResource rather than a captured
        // system color, so later Windows light/dark changes still work.
        RestoreExtensionThemeVisuals();
        if(snapshot==null || extensionThemeSettings?.HighContrast!=false)return;
        var colors=snapshot.Colors;
        if(colors.TryGetValue("frame",out var frame)){
            var brush=ThemeBrush(frame);ThemeProperty(RootGrid,Panel.BackgroundProperty,brush);ThemeProperty(BrowserTabs,Control.BackgroundProperty,brush);
            foreach(var item in BrowserTabs.TabItems.OfType<TabViewItem>())ThemeProperty(item,Control.BackgroundProperty,brush);
            foreach(var key in new[]{"TabViewBackground","TabViewItemHeaderBackground","TabViewItemHeaderBackgroundPointerOver","TabViewItemHeaderBackgroundPressed","TabViewItemHeaderDragBackground"})ThemeResource(BrowserTabs,key,brush);
            ThemeResource(BrowserTabs,"TabViewItemHeaderBackgroundSelected",ThemeBrush(colors.GetValueOrDefault("toolbar",frame)));
        }
        if(colors.TryGetValue("tab_background_text",out var tabText)){
            var brush=ThemeBrush(tabText);
            // These are actual keys in the pinned WinUI2.6.4 generic.xaml.
            // Keep the stock templates, hit targets, disabled and focus states.
            foreach(var key in new[]{"TabViewItemHeaderForeground","TabViewItemHeaderForegroundPressed","TabViewItemHeaderForegroundSelected","TabViewItemHeaderForegroundPointerOver","TabViewButtonForeground","TabViewButtonForegroundPressed","TabViewButtonForegroundPointerOver","TabViewItemHeaderCloseButtonForeground","TabViewItemHeaderCloseButtonForegroundPressed","TabViewItemHeaderCloseButtonForegroundPointerOver","TabViewItemHeaderPressedCloseButtonForeground","TabViewItemHeaderPointerOverCloseButtonForeground","TabViewItemHeaderSelectedCloseButtonForeground"})ThemeResource(BrowserTabs,key,brush);
        }
        if(colors.TryGetValue("toolbar",out var toolbar))ThemeProperty(NavigationBar,Panel.BackgroundProperty,ThemeBrush(toolbar));
        var hasToolbarText=colors.TryGetValue("toolbar_text",out var toolbarText);
        if(!hasToolbarText && colors.TryGetValue("toolbar",out var toolbarBackground)){toolbarText=ReadableToolbarText(toolbarBackground,colors);hasToolbarText=true;}
        if(hasToolbarText){
            var brush=ThemeBrush(toolbarText);
            foreach(var key in new[]{"ButtonForeground","ButtonForegroundPointerOver","ButtonForegroundPressed"})ThemeResource(NavigationBar,key,brush);
            foreach(var control in new Control[]{BackButton,ForwardButton,ReloadButton,ExtensionsButton,LibraryButton,MenuButton,ZoomButton})ThemeProperty(control,Control.ForegroundProperty,brush);
        }
        if(colors.TryGetValue("toolbar_field",out var field)){
            var brush=ThemeBrush(field);ThemeProperty(AddressBox,Control.BackgroundProperty,brush);
            foreach(var key in new[]{"TextControlBackground","TextControlBackgroundPointerOver","TextControlBackgroundFocused"})ThemeResource(AddressBox,key,brush);
        }
        if(colors.TryGetValue("toolbar_field_text",out var fieldText)){
            var brush=ThemeBrush(fieldText);ThemeProperty(AddressBox,Control.ForegroundProperty,brush);
            foreach(var key in new[]{"TextControlForeground","TextControlForegroundPointerOver","TextControlForegroundFocused"})ThemeResource(AddressBox,key,brush);
        }
        if(colors.TryGetValue("tab_loading",out var loading))ThemeProperty(LoadingBar,Control.ForegroundProperty,ThemeBrush(loading));
        ApplyExtensionCaptionColors(colors);
        ApplyExtensionPopupResources(colors);
        ApplyExtensionThemeToFlyout(LibraryMenu,snapshot);ApplyExtensionThemeToFlyout(BrowserMenu,snapshot);ApplyExtensionThemeToFlyout(ZoomFlyout,snapshot);
        foreach(var flyout in chromeFlyouts.ToArray())ApplyExtensionThemeToFlyout(flyout,snapshot);
        ApplyExtensionThemeToStartPage(snapshot);
        // Deprecated accentcolor/textcolor are ignored by Firefox itself.
        // sidebar* remains declarative metadata: this shell has no sidebar.
        // Webpage/extension DOM and native OS context menus are not recolored.
        }finally{
            try{RefreshExtensionThemeConsumers(refreshScopes);}
            finally{themeResourceRefreshScopes=null;themeVisualRefreshInProgress=false;}
        }
    }
    private void RefreshExtensionThemeConsumers(HashSet<FrameworkElement> scopes)
    {
        if(scopes.Count==0 || closing || extensionThemeUiDisposed)return;
        var refreshTabs=scopes.Contains(BrowserTabs);
        var refreshAddress=scopes.Contains(AddressBox);
        var refreshNavigation=refreshAddress || scopes.Contains(NavigationBar);
        var refreshPopups=scopes.Contains(RootGrid);
        var nativeFocus=NativeWindow.GetFocus();
        var focused=RootGrid.XamlRoot==null?null:FocusManager.GetFocusedElement(RootGrid.XamlRoot) as Control;
        var focusState=focused?.FocusState??FocusState.Unfocused;
        var selectionStart=AddressBox.SelectionStart;var selectionLength=AddressBox.SelectionLength;
        try{
            // A ThemeResource caches its original dictionary as well as its
            // value. A theme walk refreshes style/visual-state references; a
            // fresh instance of the SAME stock template also retargets parts
            // that first resolved to framework resources before our local
            // overrides existed. Outer controls, their data and events stay.
            if(refreshTabs){
                ReevaluateExtensionThemeScope(BrowserTabs);
                foreach(var item in BrowserTabs.TabItems.OfType<TabViewItem>().Where(value=>value.IsLoaded).ToArray()){RefreshTabTemplate(item);RefreshTabGrouping(item);}
            }
            if(refreshNavigation)ReevaluateExtensionThemeScope(NavigationBar);
            if(refreshAddress)RefreshExtensionStockTemplate(AddressBox);
            if(refreshPopups && RootGrid.XamlRoot is {} xamlRoot)foreach(var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(xamlRoot).ToArray()){
                // These are actual WinUI chrome presenters in this window.
                // ContentDialogs, native HWND menus and document views are not
                // replaced or traversed by this correction.
                if(popup.Child is MenuFlyoutPresenter menu){RebindExtensionPresenterStyle(menu);ReevaluateExtensionThemeScope(menu);RefreshExtensionStockTemplate(menu);}
                else if(popup.Child is FlyoutPresenter flyout){RebindExtensionPresenterStyle(flyout);ReevaluateExtensionThemeScope(flyout);RefreshExtensionStockTemplate(flyout);}
            }
        }finally{
            if(nativeFocus!=IntPtr.Zero && focused is {IsLoaded:true} && focusState!=FocusState.Unfocused)focused.Focus(focusState);
            // Text is owned by the existing TextBox, never reassigned. Restore
            // its selection after the stock ContentElement is reattached.
            if(refreshAddress)AddressBox.Select(selectionStart,selectionLength);
            // XAML can retain its last focus target while the native document
            // HWND owns keyboard input. Do not steal that input when restoring
            // a retemplated XAML control's logical focus.
            if(nativeFocus!=IntPtr.Zero && NativeWindow.GetFocus()!=nativeFocus)WK.SetFocus(nativeFocus);
        }
    }
    private static void ReevaluateExtensionThemeScope(FrameworkElement scope)
    {
        var original=scope.ReadLocalValue(FrameworkElement.RequestedThemeProperty);
        try{scope.RequestedTheme=scope.ActualTheme==ElementTheme.Dark?ElementTheme.Light:ElementTheme.Dark;}
        finally{
            // Preserve both inheritance (UnsetValue) and an explicit Default,
            // Light or Dark; this never changes an OS/application preference.
            if(ReferenceEquals(original,DependencyProperty.UnsetValue))scope.ClearValue(FrameworkElement.RequestedThemeProperty);else scope.SetValue(FrameworkElement.RequestedThemeProperty,original);
        }
    }
    private static void RefreshExtensionStockTemplate(Control control)
    {
        if(control.Template==null || !control.IsLoaded)return;
        var original=control.ReadLocalValue(Control.TemplateProperty);
        try{control.Template=null;}
        finally{if(ReferenceEquals(original,DependencyProperty.UnsetValue))control.ClearValue(Control.TemplateProperty);else control.SetValue(Control.TemplateProperty,original);}
        control.ApplyTemplate();
    }
    // A tab's icon and outline are single objects, which its template shows through
    // bindings. The replaced template stays bound for a while, and then both would
    // show the same object, which XAML refuses. So let the old one go first.
    private static void RefreshTabTemplate(TabViewItem item)
    {
        var icon=item.IconSource;item.IconSource=null;
        if(VisualTreeHelper.GetChildrenCount(item)!=0 && VisualTreeHelper.GetChild(item,0) is FrameworkElement old){
            (old.FindName("IconControl") as ContentControl)?.ClearValue(ContentControl.ContentProperty);
            (old.FindName("SelectedBackgroundPath") as Microsoft.UI.Xaml.Shapes.Path)?.ClearValue(Microsoft.UI.Xaml.Shapes.Path.DataProperty);
        }
        try{RefreshExtensionStockTemplate(item);}finally{item.IconSource=icon;}
    }
    private void RebindExtensionPresenterStyle(Control presenter)
    {
        // Some Flyout paths copy the presenter Style only when opening. Retire
        // an old copy after an update/reset only when this bridge created it;
        // never clear an unrelated popup's style. Weak owners retain no menus.
        if(presenter.Style is not {} applied || !themePresenterStyles.TryGetValue(applied,out var owned))return;
        var current=owned.Owner.TryGetTarget(out var flyout)?flyout.GetValue(owned.Property) as Style:owned.Baseline;
        if(current==null)presenter.ClearValue(FrameworkElement.StyleProperty);else if(!ReferenceEquals(current,applied))presenter.Style=current;
    }
    private ExtensionThemeColor ReadableToolbarText(ExtensionThemeColor background,IReadOnlyDictionary<string,ExtensionThemeColor> colors)
    {
        // The browser chooses a readable default for its own glyphs when the
        // theme supplies a toolbar but omits toolbar_text. This derived color
        // is presentation only and is never added to theme.getCurrent data.
        double red=RootGrid.ActualTheme==ElementTheme.Dark?0:255,green=red,blue=red;
        void Composite(ExtensionThemeColor color){var alpha=color.A/255.0;red=color.R*alpha+red*(1-alpha);green=color.G*alpha+green*(1-alpha);blue=color.B*alpha+blue*(1-alpha);}
        if(colors.TryGetValue("frame",out var frame))Composite(frame);Composite(background);
        static double Linear(double channel){channel/=255;return channel<=0.04045?channel/12.92:Math.Pow((channel+0.055)/1.055,2.4);}
        var luminance=0.2126*Linear(red)+0.7152*Linear(green)+0.0722*Linear(blue);
        return luminance>0.179?new(0,0,0,255):new(255,255,255,255);
    }
    private void ApplyExtensionCaptionColors(IReadOnlyDictionary<string,ExtensionThemeColor> colors)
    {
        if(!colors.ContainsKey("frame") && !colors.ContainsKey("tab_background_text"))return;
        var bar=AppWindow.TitleBar;var background=bar.BackgroundColor;var foreground=bar.ForegroundColor;var buttonBackground=bar.ButtonBackgroundColor;var buttonForeground=bar.ButtonForegroundColor;var inactiveBackground=bar.InactiveBackgroundColor;var inactiveButtonBackground=bar.ButtonInactiveBackgroundColor;
        restoreThemeCaption=()=>{bar.BackgroundColor=background;bar.ForegroundColor=foreground;bar.ButtonBackgroundColor=buttonBackground;bar.ButtonForegroundColor=buttonForeground;bar.InactiveBackgroundColor=inactiveBackground;bar.ButtonInactiveBackgroundColor=inactiveButtonBackground;};
        if(colors.TryGetValue("frame",out var frame)){var color=Windows.UI.Color.FromArgb(frame.A,frame.R,frame.G,frame.B);bar.BackgroundColor=bar.ButtonBackgroundColor=bar.InactiveBackgroundColor=bar.ButtonInactiveBackgroundColor=color;}
        if(colors.TryGetValue("tab_background_text",out var text)){var color=Windows.UI.Color.FromArgb(text.A,text.R,text.G,text.B);bar.ForegroundColor=bar.ButtonForegroundColor=color;}
    }
    private void ApplyExtensionPopupResources(IReadOnlyDictionary<string,ExtensionThemeColor> colors)
    {
        if(colors.TryGetValue("popup",out var background))foreach(var key in new[]{"MenuFlyoutPresenterBackground","FlyoutPresenterBackground"})ThemeResource(RootGrid,key,ThemeBrush(background));
        if(colors.TryGetValue("popup_text",out var text))foreach(var key in new[]{"MenuFlyoutItemForeground","MenuFlyoutItemForegroundPointerOver","MenuFlyoutItemForegroundPressed","MenuFlyoutSubItemForeground","MenuFlyoutSubItemForegroundPointerOver","MenuFlyoutSubItemForegroundPressed","MenuFlyoutSubItemForegroundSubMenuOpened"})ThemeResource(RootGrid,key,ThemeBrush(text));
    }
    private void ApplyExtensionThemeToFlyout(FlyoutBase flyout,ExtensionThemeSnapshot? snapshot=null)
    {
        snapshot??=extensionThemeSnapshot;if(snapshot==null || extensionThemeSettings?.HighContrast!=false)return;
        var colors=snapshot.Colors;if(!colors.ContainsKey("popup") && !colors.ContainsKey("popup_text"))return;
        var property=flyout is MenuFlyout?MenuFlyout.MenuFlyoutPresenterStyleProperty:flyout is Flyout?Flyout.FlyoutPresenterStyleProperty:null;if(property==null)return;
        var values=ThemeValues(flyout);if(!values.Properties.ContainsKey(property))values.Properties[property]=flyout.ReadLocalValue(property);
        var original=values.Properties[property];var style=new Style{TargetType=flyout is MenuFlyout?typeof(MenuFlyoutPresenter):typeof(FlyoutPresenter),BasedOn=ReferenceEquals(original,DependencyProperty.UnsetValue)?null:original as Style};
        if(colors.TryGetValue("popup",out var background))style.Setters.Add(new Setter(Control.BackgroundProperty,ThemeBrush(background)));
        if(colors.TryGetValue("popup_text",out var text))style.Setters.Add(new Setter(Control.ForegroundProperty,ThemeBrush(text)));
        themePresenterStyles.Add(style,new(new(flyout),property,original as Style));
        flyout.SetValue(property,style);
    }
    private void ApplyExtensionThemeToStartPage(ExtensionThemeSnapshot? snapshot=null)
    {
        snapshot??=extensionThemeSnapshot;if(snapshot==null || extensionThemeSettings?.HighContrast!=false || startPage==null)return;
        if(startPageScrollViewer!=null && snapshot.Colors.TryGetValue("ntp_background",out var background))ThemeProperty(startPageScrollViewer,Control.BackgroundProperty,ThemeBrush(background));
        if(!snapshot.Colors.TryGetValue("ntp_text",out var text))return;var foreground=ThemeBrush(text);
        void Visit(UIElement element){if(element is TextBlock block)ThemeProperty(block,TextBlock.ForegroundProperty,foreground);else if(element is Control control)ThemeProperty(control,Control.ForegroundProperty,foreground);if(element is Panel panel)foreach(var child in panel.Children)Visit(child);}
        Visit(startPage);
    }
    private void DisposeExtensionThemeUI()
    {
        if(extensionThemeUiDisposed)return;extensionThemeUiDisposed=true;
        try{if(extensionThemeSettings!=null)extensionThemeSettings.Changed-=ExtensionContrastChanged;}catch(Exception error){Log.Write("Extension theme notification cleanup: "+error.GetType().Name);}
        RootGrid.ActualThemeChanged-=ExtensionSystemThemeChanged;extensionThemeSettings=null;extensionThemeSnapshot=null;
        // Closed can arrive after the native AppWindow has been destroyed.
        // A caption setter may then refuse cleanup, but it must not abort the
        // rest of browser/engine disposal for a window no longer displayed.
        try{RestoreExtensionThemeVisuals();}catch(Exception error){themeElementValues.Clear();themeElements.Clear();restoreThemeCaption=null;Log.Write("Extension theme visual cleanup: "+error.GetType().Name);}finally{themePresenterStyles.Clear();}
    }
}
