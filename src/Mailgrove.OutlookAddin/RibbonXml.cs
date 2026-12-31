using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security;
using System.Text;
using Mailgrove.Links;

namespace Mailgrove.OutlookAddin
{
    internal static class RibbonXml
    {
        public const string ResourceName = "Mailgrove.OutlookAddin.Ribbon.xml";
        /// <summary>The ribbon id of the main Outlook window (Explorer); there the Start tab and the mail context menu live.</summary>
        public const string ExplorerRibbonId = "Microsoft.Outlook.Explorer";

        /// <summary>The ribbon definition. Labels are not in it: Office asks for them through the getLabel, getScreentip and getSupertip callbacks.</summary>
        public static string Load()
        {
            return ReadTemplate();
        }

        /// <summary>Label of the control with this id in the current UI language, or an empty string for an unknown id.</summary>
        public static string LabelFor(string? id)
        {
            switch (id)
            {
                case "MtTab": return AddinTexts.RibbonTabLabel;
                case "MtTabGroupPane": case "MtGroupArchive": return AddinTexts.RibbonGroupLabel;
                case "MtTabGroupMail": return AddinTexts.RibbonMailGroupLabel;
                case "MtTabToggle": case "MtSearchToggle": return AddinTexts.ToggleLabel;
                case "MtTabOpen": return AddinTexts.OpenButtonLabel;
                case "MtTabSender": return AddinTexts.SenderButtonLabel;
                case "MtTabSubject": return AddinTexts.SubjectButtonLabel;
                case "MtTabConversation": return AddinTexts.ConversationButtonLabel;
                case "MtMenu": return AddinTexts.MenuLabel;
                case "MtMenuSameSender": return AddinTexts.SameSenderTitle;
                case "MtMenuSameSubject": return AddinTexts.SameSubjectTitle;
                case "MtMenuConversation": return AddinTexts.ConversationTitle;
                default: return "";
            }
        }

        public static string ScreentipFor(string? id)
        {
            switch (id)
            {
                case "MtTabToggle": case "MtSearchToggle": return AddinTexts.ToggleScreentip;
                case "MtTabOpen": return AddinTexts.OpenButtonScreentip;
                case "MtTabSender": return AddinTexts.SameSenderTitle;
                case "MtTabSubject": return AddinTexts.SameSubjectTitle;
                case "MtTabConversation": return AddinTexts.ConversationTitle;
                default: return "";
            }
        }

        public static string SupertipFor(string? id)
        {
            switch (id)
            {
                case "MtTabToggle": case "MtSearchToggle": return AddinTexts.ToggleSupertip;
                case "MtTabOpen": return AddinTexts.OpenButtonSupertip;
                case "MtTabSender": return AddinTexts.SameSenderSupertip;
                case "MtTabSubject": return AddinTexts.SameSubjectSupertip;
                case "MtTabConversation": return AddinTexts.ConversationSupertip;
                default: return "";
            }
        }

        private static string ReadTemplate()
        {
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName))
            {
                if (s == null) throw new InvalidOperationException("Embedded resource missing: " + ResourceName);
                using (var r = new StreamReader(s, Encoding.UTF8)) return r.ReadToEnd();
            }
        }
    }
}
