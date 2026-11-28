using System.Runtime.InteropServices;
using System.Text;

namespace SakerBrowser;

public sealed partial class MainWindow
{
    private IntPtr profileTaskbarWindow;

    private void ConfigureProfileTaskbarRelaunch(ProfileStore owner)
    {
        if(closing || windowCloseRequested || !ReferenceEquals(profile,owner))return;
        DisposeProfileTaskbarRelaunch();
        try{
            // Bootstrap supplies only its cached, validated installed-wrapper
            // plan. Window metadata never creates admission or guesses a profile.
            if(!ProtectedBrowserEntry.TryGetTaskbarRelaunch(owner.DirectoryPath,out var launch) || launch==null)return;
            static string Canonical(string value)=>Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
            if(!StringComparer.OrdinalIgnoreCase.Equals(Canonical(owner.DirectoryPath),Canonical(launch.ProfileDirectory)))
                throw new InvalidOperationException("The taskbar relaunch profile is no longer current.");
            if(!Path.IsPathFullyQualified(launch.Executable) || launch.Executable.Any(char.IsControl))
                throw new InvalidOperationException("The taskbar relaunch executable is invalid.");
            var arguments=launch.Arguments.ToArray();
            if(arguments.Length>16 || arguments.Any(value=>value==null || value.Any(char.IsControl)))
                throw new InvalidOperationException("The taskbar relaunch arguments are invalid.");
            var command=string.Join(" ",new[]{launch.Executable}.Concat(arguments).Select(QuoteTaskbarArgument));
            if(command.Length>32766)throw new InvalidOperationException("The taskbar relaunch command is too long.");
            var appId=ProtectedBrowserEntry.AppUserModelId(owner.DirectoryPath);
            if(appId.Length is 0 or >128 || appId.Any(char.IsWhiteSpace) || appId.Any(char.IsControl))
                throw new InvalidOperationException("The taskbar application identity is invalid.");
            var window=WinRT.Interop.WindowNative.GetWindowHandle(this);
            if(window==IntPtr.Zero)return;
            ProfileTaskbarNative.Set(window,appId,command);
            profileTaskbarWindow=window;
            Log.Write("Profile taskbar relaunch metadata configured.");
        }catch{Log.Write("Profile taskbar relaunch metadata unavailable.");}
    }

    // ShellExecute receives one command string. Always quote each argv member,
    // including the executable, using the Windows backslash-before-quote rules.
    private static string QuoteTaskbarArgument(string value)
    {
        var result=new StringBuilder("\"");var slashes=0;
        foreach(var character in value){
            if(character=='\\'){slashes++;continue;}
            if(character=='"')result.Append('\\',slashes*2+1).Append('"');
            else result.Append('\\',slashes).Append(character);
            slashes=0;
        }
        return result.Append('\\',slashes*2).Append('"').ToString();
    }
    private void DisposeProfileTaskbarRelaunch()
    {
        var window=profileTaskbarWindow;profileTaskbarWindow=IntPtr.Zero;
        if(window==IntPtr.Zero)return;
        // Normal close calls Cleanup before HWND destruction. The final Closed
        // fallback is idempotent if an abnormal teardown already removed it.
        try{ProfileTaskbarNative.Clear(window);}
        catch{Log.Write("Profile taskbar relaunch metadata cleanup unavailable.");}
    }

    private static class ProfileTaskbarNative
    {
        private static readonly Guid StoreId=new("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");
        private static readonly Guid ApplicationId=new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");
        private static readonly PropertyKey Command=new(){Format=ApplicationId,Id=2};
        private static readonly PropertyKey DisplayName=new(){Format=ApplicationId,Id=4};
        private static readonly PropertyKey Identity=new(){Format=ApplicationId,Id=5};
        [StructLayout(LayoutKind.Sequential)]
        private struct PropertyKey {internal Guid Format;internal uint Id;}
        // PROPVARIANT is 24 bytes on the project's x64 shell (and ARM64 ABI).
        // Only VT_LPWSTR strings allocated here and VT_EMPTY are ever supplied.
        [StructLayout(LayoutKind.Explicit,Size=24)]
        private struct PropertyValue
        {
            [FieldOffset(0)]internal ushort Type;
            [FieldOffset(8)]internal IntPtr Text;
        }
        [ComImport,Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IWindowPropertyStore
        {
            [PreserveSig]int GetCount(out uint count);
            [PreserveSig]int GetAt(uint index,out PropertyKey key);
            [PreserveSig]int GetValue(ref PropertyKey key,out PropertyValue value);
            [PreserveSig]int SetValue(ref PropertyKey key,ref PropertyValue value);
            [PreserveSig]int Commit();
        }
        [DllImport("shell32.dll",ExactSpelling=true)]
        private static extern int SHGetPropertyStoreForWindow(IntPtr window,ref Guid iid,[MarshalAs(UnmanagedType.Interface)]out IWindowPropertyStore store);
        private static IWindowPropertyStore Open(IntPtr window)
        {
            var iid=StoreId;Marshal.ThrowExceptionForHR(SHGetPropertyStoreForWindow(window,ref iid,out var store));return store;
        }
        private static void Write(IWindowPropertyStore store,PropertyKey key,string text)
        {
            var value=new PropertyValue{Type=31,Text=Marshal.StringToCoTaskMemUni(text)};
            try{Marshal.ThrowExceptionForHR(store.SetValue(ref key,ref value));}
            finally{Marshal.FreeCoTaskMem(value.Text);}
        }
        private static void ClearValues(IWindowPropertyStore store)
        {
            var failure=0;
            foreach(var original in new[]{Identity,Command,DisplayName}){
                var key=original;var empty=new PropertyValue();
                var result=store.SetValue(ref key,ref empty);if(result<0 && failure==0)failure=result;
            }
            Marshal.ThrowExceptionForHR(failure);
        }
        internal static void Set(IntPtr window,string appId,string command)
        {
            var store=Open(window);
            try{
                // The pair is mandatory. Publish the window-level ID last;
                // the Shell ignores relaunch properties without that exact ID.
                Write(store,Command,command);Write(store,DisplayName,SakerBrand.Name);Write(store,Identity,appId);
                // Window properties are immediate; IPropertyStore.Commit is not
                // needed. No shortcut, registry value or taskbar pin is edited.
            }catch{try{ClearValues(store);}catch{}throw;}
            finally{Marshal.FinalReleaseComObject(store);}
        }
        internal static void Clear(IntPtr window)
        {
            var store=Open(window);
            try{ClearValues(store);}finally{Marshal.FinalReleaseComObject(store);}
        }
    }
}
