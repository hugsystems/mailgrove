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

    private const int NotFound = unchecked((int)0x8004010F);         // MAPI_E_NOT_FOUND
    private const int ObjectDeleted = unchecked((int)0x8004010A);    // MAPI_E_OBJECT_DELETED
    private const int MemberNotFound = unchecked((int)0x80020003);   // DISP_E_MEMBERNOTFOUND
    private const int UnknownName = unchecked((int)0x80020006);      // DISP_E_UNKNOWNNAME

    /// <summary>The object an id names does not exist (any more). Only the unambiguous codes: a general COM error proves nothing.</summary>
    public static bool IsObjectGone(COMException ex) => ex.HResult is NotFound or ObjectDeleted;

    /// <summary>
    /// Reads a date and keeps "there is none" apart from "it could not be read": a missing member, a missing MAPI property and an empty value
    /// are no date (both null); every other error comes back as <c>Failure</c>. "Outlook is gone" propagates.
    /// </summary>
    public static (DateTime? Value, Exception? Failure) Date(Func<object?> read)
    {
        try
        {
            return read() switch
            {
                null => (null, null),
                DateTime d => (d, null),
                var other => (null, new InvalidCastException("Not a date: " + other.GetType().Name)),
            };
        }
        catch (RuntimeBinderException) { return (null, null); }
        catch (COMException ex) when (ex.HResult is NotFound or MemberNotFound or UnknownName) { return (null, null); }
        catch (COMException ex) when (!OutlookRpc.IsServerGone(ex)) { return (null, ex); }
        catch (InvalidCastException ex) { return (null, ex); }
    }

    public static T? Optional<T>(Func<T?> read)
    {
        try { return read(); }
        catch (RuntimeBinderException) { return default; }
        catch (COMException ex) when (!OutlookRpc.IsServerGone(ex)) { return default; }   // "Outlook is gone" is not "no value"
        catch (InvalidCastException) { return default; }
    }
}
