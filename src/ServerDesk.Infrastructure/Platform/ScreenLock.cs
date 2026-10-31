using System.Runtime.InteropServices;

namespace ServerDesk.Infrastructure.Platform;

/// <summary>Whether the macOS login session's screen is locked (the auto-lock follows it).</summary>
public static partial class ScreenLock
{
    private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const uint Utf8 = 0x08000100; // kCFStringEncodingUTF8

    /// <summary>
    /// True while the screen is locked; false when it is not, or on other platforms (Windows
    /// reports session locks as events instead).
    /// </summary>
    public static bool IsLocked()
    {
        if (!OperatingSystem.IsMacOS()) return false;
        var session = CGSessionCopyCurrentDictionary();
        if (session == IntPtr.Zero) return false;
        var key = CFStringCreateWithCString(IntPtr.Zero, "CGSSessionScreenIsLocked", Utf8);
        try
        {
            var value = CFDictionaryGetValue(session, key);
            return value != IntPtr.Zero && CFBooleanGetValue(value);
        }
        finally
        {
            if (key != IntPtr.Zero) CFRelease(key);
            CFRelease(session);
        }
    }

    [LibraryImport(CoreGraphics)]
    private static partial IntPtr CGSessionCopyCurrentDictionary();

    [LibraryImport(CoreFoundation, StringMarshalling = StringMarshalling.Utf8)]
    private static partial IntPtr CFStringCreateWithCString(IntPtr allocator, string text, uint encoding);

    [LibraryImport(CoreFoundation)]
    private static partial IntPtr CFDictionaryGetValue(IntPtr dictionary, IntPtr key);

    [LibraryImport(CoreFoundation)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static partial bool CFBooleanGetValue(IntPtr boolean);

    [LibraryImport(CoreFoundation)]
    private static partial void CFRelease(IntPtr value);
}
