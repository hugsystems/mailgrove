using System.Runtime.InteropServices;
using Mailgrove.Links;

namespace Mailgrove.App.Services.Integration;

/// <summary>
/// Jump list with the task "Im Archiv suchen" for the unpackaged app (ICustomDestinationList; the WinRT JumpList class
/// only works for packaged apps). The task starts the app with <c>mailgrove://search</c>, which a running instance receives
/// through the single-instance hand-over and answers by focusing the search box. The list belongs to an AppUserModelID.
/// </summary>
public static class JumpListBuilder
{
    /// <summary>Gives the process its AppUserModelID (taskbar grouping and jump list). Call before the first window exists.</summary>
    public static void SetProcessAppId(string? appId = null) =>
        SetCurrentProcessExplicitAppUserModelID(appId ?? AppIdentity.AppUserModelId);

    public static string SearchLinkArgument => AppIdentity.ProtocolScheme + "://search";

    /// <summary>Writes the jump list of <paramref name="appId"/> (default: the app's own id) with the search task.</summary>
    public static void Apply(string exePath, string? appId = null)
    {
        var id = appId ?? AppIdentity.AppUserModelId;
        var list = (ICustomDestinationList)new CDestinationList();
        try
        {
            list.SetAppID(id);
            var iid = typeof(IObjectArray).GUID;
            Check(list.BeginList(out _, ref iid, out _));
            var tasks = (IObjectCollection)new CEnumerableObjectCollection();
            tasks.AddObject(CreateLink(exePath, SearchLinkArgument, AppIdentity.JumpListSearchLabel, AppIdentity.JumpListSearchDescription));
            Check(list.AddUserTasks((IObjectArray)tasks));
            list.CommitList();
        }
        catch
        {
            try { list.AbortList(); } catch { /* nothing to abort */ }
            throw;
        }
    }

    /// <summary>Removes the jump list of an id (tests clean up the id they used).</summary>
    public static void Delete(string appId)
    {
        var list = (ICustomDestinationList)new CDestinationList();
        list.DeleteList(appId);
    }

    private static IShellLinkW CreateLink(string exePath, string arguments, string title, string description)
    {
        var link = (IShellLinkW)new CShellLink();
        Check(link.SetPath(exePath));
        Check(link.SetArguments(arguments));
        Check(link.SetDescription(description));
        Check(link.SetIconLocation(exePath, 0));
        var store = (IPropertyStore)link;
        var key = new PropertyKey(new Guid("F29F85E0-4FF9-1068-AB91-08002B27B3D9"), 2);   // PKEY_Title: the text of the entry
        var value = PropVariant.FromString(title);
        try { Check(store.SetValue(ref key, ref value)); Check(store.Commit()); }
        finally { value.Free(); }
        return link;
    }

    private static void Check(int hresult)
    {
        if (hresult < 0) Marshal.ThrowExceptionForHR(hresult);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern void SetCurrentProcessExplicitAppUserModelID([MarshalAs(UnmanagedType.LPWStr)] string appId);

    // ---- COM declarations (shobjidl.h)

    [ComImport, Guid("77F10CF0-3DB5-4966-B520-B7C54FD35ED6")] private class CDestinationList { }
    [ComImport, Guid("2D3468C1-36A7-43B6-AC24-D3F02FD9607A")] private class CEnumerableObjectCollection { }
    [ComImport, Guid("00021401-0000-0000-C000-000000000046")] private class CShellLink { }

    [ComImport, Guid("6332DEBF-87B5-4670-90C0-5E57B408A49E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICustomDestinationList
    {
        void SetAppID([MarshalAs(UnmanagedType.LPWStr)] string appId);
        [PreserveSig] int BeginList(out uint maxSlots, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object removed);
        [PreserveSig] int AppendCategory([MarshalAs(UnmanagedType.LPWStr)] string category, IObjectArray items);
        void AppendKnownCategory(int category);
        [PreserveSig] int AddUserTasks(IObjectArray tasks);
        void CommitList();
        void GetRemovedDestinations(ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object removed);
        void DeleteList([MarshalAs(UnmanagedType.LPWStr)] string appId);
        void AbortList();
    }

    [ComImport, Guid("92CA9DCD-5622-4BBA-A805-5E9F541BD8C9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IObjectArray
    {
        void GetCount(out uint count);
        void GetAt(uint index, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object item);
    }

    [ComImport, Guid("5632B1A4-E38A-400A-928A-D4CD63230295"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IObjectCollection
    {
        // IObjectArray (base) first, then the own methods: the vtable order of the COM interface.
        void GetCount(out uint count);
        void GetAt(uint index, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object item);
        void AddObject([MarshalAs(UnmanagedType.Interface)] object item);
        void AddFromArray(IObjectArray source);
        void RemoveObjectAt(uint index);
        void Clear();
    }

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        [PreserveSig] int GetPath([MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder file, int maxPath, IntPtr findData, uint flags);
        [PreserveSig] int GetIDList(out IntPtr pidl);
        [PreserveSig] int SetIDList(IntPtr pidl);
        [PreserveSig] int GetDescription([MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder name, int maxName);
        [PreserveSig] int SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
        [PreserveSig] int GetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder dir, int maxPath);
        [PreserveSig] int SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string dir);
        [PreserveSig] int GetArguments([MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder args, int maxPath);
        [PreserveSig] int SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
        [PreserveSig] int GetHotkey(out ushort hotkey);
        [PreserveSig] int SetHotkey(ushort hotkey);
        [PreserveSig] int GetShowCmd(out int showCmd);
        [PreserveSig] int SetShowCmd(int showCmd);
        [PreserveSig] int GetIconLocation([MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder iconPath, int maxPath, out int icon);
        [PreserveSig] int SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string iconPath, int icon);
        [PreserveSig] int SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string relativePath, uint reserved);
        [PreserveSig] int Resolve(IntPtr hwnd, uint flags);
        [PreserveSig] int SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
        [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value);
        [PreserveSig] int Commit();
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PropertyKey
    {
        public Guid FormatId;
        public uint PropertyId;
        public PropertyKey(Guid formatId, uint propertyId) { FormatId = formatId; PropertyId = propertyId; }
    }

    /// <summary>The part of PROPVARIANT that a string needs (VT_LPWSTR = 31); 24 bytes like the native struct on x64.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public IntPtr Pointer;

        public static PropVariant FromString(string text) => new() { Type = 31, Pointer = Marshal.StringToCoTaskMemUni(text) };

        public void Free()
        {
            if (Pointer != IntPtr.Zero) Marshal.FreeCoTaskMem(Pointer);
        }
    }
}
