using System.Runtime.InteropServices;
using Microsoft.CSharp.RuntimeBinder;

namespace Mailgrove.Sources.Outlook;

/// <summary>
/// Reads optional Outlook item properties. Not every archivable item class has every property:
/// a ReportItem (delivery report) has no To/CC/Sender, some meeting items lack fields. With late binding a missing
/// member throws <see cref="RuntimeBinderException"/>, an unset one a <see cref="COMException"/>. Both mean "no value";
/// one odd item must never stop the whole account.
/// </summary>
internal static class ComRead
{
    /// <summary>An error that means "this one object cannot be read" (not "Outlook is gone", which must propagate).</summary>
    public static bool IsReadFailure(Exception ex) =>
        !OutlookRpc.IsServerGone(ex) && ex is COMException or RuntimeBinderException or InvalidCastException;

    public static T? Optional<T>(Func<T?> read)
    {
        try { return read(); }
        catch (RuntimeBinderException) { return default; }
        catch (COMException ex) when (!OutlookRpc.IsServerGone(ex)) { return default; }   // "Outlook is gone" is not "no value"
        catch (InvalidCastException) { return default; }
    }
}
