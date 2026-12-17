using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Mailgrove.OutlookAddin
{
    /// <summary>
    /// Reads mail properties from Outlook objects via late binding (dynamic), so no PIA is needed and
    /// any Outlook version works. All intermediate COM objects are released in Dispose.
    /// The context object is owned by Outlook and is never released here.
    /// </summary>
    internal sealed class ComMailItemData : IMailItemData
    {
        // Expected COM fallbacks are logged (no mail content), so a silent "no item" can be diagnosed.
        private static readonly IAddinLog Log = FileLog.CreateDefault();

        private const string PrSenderSmtpAddress = "http://schemas.microsoft.com/mapi/proptag/0x5D01001F";
        private const string PrSmtpAddress = "http://schemas.microsoft.com/mapi/proptag/0x39FE001F";

        private readonly dynamic _item;
        private readonly List<object> _owned;

        private ComMailItemData(object item, List<object> owned) { _item = item; _owned = owned; }

        /// <summary>Selection (context menu), Inspector (open mail) or Explorer (ribbon) -> the first mail, or null.</summary>
        public static IMailItemData? FromContext(object? context)
        {
            if (context == null) return null;
            var owned = new List<object>();
            try
            {
                var item = ResolveItem(context, owned, allowExplorer: true);
                if (item == null) { ReleaseAll(owned); return null; }
                return new ComMailItemData(item, owned);
            }
            catch (Exception)
            {
                ReleaseAll(owned);
                return null;
            }
        }

        private static object? ResolveItem(dynamic context, List<object> owned, bool allowExplorer)
        {
            // Selection: Count + Item(1)
            try
            {
                int count = context.Count;
                if (count < 1) return null;
                object first = context.Item(1);
                owned.Add(first);
                return first;
            }
            catch (Exception ex) { Log.Info("No selection on this context (" + ex.GetType().Name + "), trying the inspector."); }

            // Inspector: CurrentItem
            try
            {
                object? current = context.CurrentItem;
                if (current != null) { owned.Add(current); return current; }
            }
            catch (Exception ex) { Log.Info("No current item on this context (" + ex.GetType().Name + "), trying the explorer."); }

            // Explorer: Selection
            if (allowExplorer)
            {
                try
                {
                    object? selection = context.Selection;
                    if (selection != null)
                    {
                        owned.Add(selection);
                        return ResolveItem(selection, owned, allowExplorer: false);
                    }
                }
                catch (Exception ex) { Log.Info("No selection on the explorer (" + ex.GetType().Name + ")."); }
            }
            return null;
        }

        public string? SenderEmailType { get { return GetString(() => _item.SenderEmailType); } }
        public string? SenderEmailAddress { get { return GetString(() => _item.SenderEmailAddress); } }
        public string? SenderName { get { return GetString(() => _item.SenderName); } }
        public string? Subject { get { return GetString(() => _item.Subject); } }
        public string? ConversationTopic { get { return GetString(() => _item.ConversationTopic); } }

        public string? GetExchangePrimarySmtp()
        {
            try
            {
                object? sender = _item.Sender; // AddressEntry
                if (sender == null) return null;
                _owned.Add(sender);
                dynamic entry = sender;
                try
                {
                    object? user = entry.GetExchangeUser();
                    if (user != null)
                    {
                        _owned.Add(user);
                        string? smtp = ((dynamic)user).PrimarySmtpAddress;
                        if (!string.IsNullOrWhiteSpace(smtp)) return smtp;
                    }
                }
                catch (Exception) { }
                try
                {
                    object? list = entry.GetExchangeDistributionList();
                    if (list != null)
                    {
                        _owned.Add(list);
                        string? smtp = ((dynamic)list).PrimarySmtpAddress;
                        if (!string.IsNullOrWhiteSpace(smtp)) return smtp;
                    }
                }
                catch (Exception) { }
                return null;
            }
            catch (Exception) { return null; }
        }

        public string? GetPropertyAccessorSmtp()
        {
            var viaItem = TryProperty(() => _item.PropertyAccessor, PrSenderSmtpAddress);
            if (viaItem != null) return viaItem;
            return TryProperty(() => _item.Sender.PropertyAccessor, PrSmtpAddress);
        }

        private string? TryProperty(Func<object?> getAccessor, string schema)
        {
            try
            {
                var accessor = getAccessor();
                if (accessor == null) return null;
                _owned.Add(accessor);
                string? value = ((dynamic)accessor).GetProperty(schema) as string;
                return string.IsNullOrWhiteSpace(value) ? null : value;
            }
            catch (Exception) { return null; }
        }

        private static string? GetString(Func<object?> read)
        {
            try { return read() as string; }
            catch (Exception) { return null; }
        }

        public void Dispose()
        {
            ReleaseAll(_owned);
            _owned.Clear();
        }

        private static void ReleaseAll(List<object> owned)
        {
            for (var i = owned.Count - 1; i >= 0; i--)
            {
                try { if (Marshal.IsComObject(owned[i])) Marshal.FinalReleaseComObject(owned[i]); }
                catch (Exception) { }
            }
        }
    }
}
