namespace SakerBrowser.Extensions;

// Windows input policy shared by chrome and the WebKit child-HWND route. This
// operates on captured key state only: matching a shortcut must not query the
// engine, move focus, or synthesize a global hotkey inside a native callback.
internal static class ExtensionCommandKeyGesture
{
    internal static bool CanDispatch(uint key,bool control,bool shift,bool alt,bool wasKeyDown,bool rightAlt,bool windowsKey)
    {
        if(wasKeyDown || windowsKey || control && rightAlt)return false;
        if(!control && !alt && !(key is >=0x70 and <=0x82 or >=0xB0 and <=0xB3))return false;
        return !IsStandardReserved(key,control,shift,alt);
    }

    // The shell adds its actual IsShortcut predicate before assigning bindings.
    // These Windows/editing gestures stay available even where the application
    // has no corresponding menu command yet. Do not turn text editing, IME or
    // the system menu into extension commands merely because a package asks.
    internal static bool IsStandardReserved(uint key,bool control,bool shift,bool alt)
    {
        if(key is 0x09 or 0x0D or 0x1B or 0x20)return true; // traversal/IME/system menu
        if(!control && !alt && key is 0x70 or 0x79)return true; // Help/menu activation
        if(control && alt && key is 0x2E or >=0x25 and <=0x28)return true;
        if(alt && key==0x73)return true;
        if(alt && !control && !shift && key is 0x24 or 0x25 or 0x26 or 0x27 or 0x44 or 0x46)return true;
        if(control && !alt) {
            if(key is 0x08 or >=0x21 and <=0x28 or 0x2D or 0x2E)return true;
            if(key is 0x41 or 0x42 or 0x43 or 0x45 or 0x49 or 0x4B or 0x4E or 0x50 or 0x53 or 0x56 or 0x58 or 0x59 or 0x5A)return true;
            if(!shift && key is >=0x31 and <=0x39)return true;
        }
        return false;
    }
}
