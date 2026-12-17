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
                case "MtMenuSameSender": return AddinTexts.MenuSameSenderLabel;
                case "MtMenuSameSubject": return AddinTexts.MenuSameSubjectLabel;
                case "MtMenuConversation": return AddinTexts.MenuConversationLabel;
                default: return "";
            }
        }

        public static string ScreentipFor(string? id)
        {
            switch (id)
            {
                case "MtTabToggle": case "MtSearchToggle": return AddinTexts.ToggleScreentip;
                case "MtTabOpen": return AddinTexts.OpenButtonScreentip;
                case "MtTabSender": return AddinTexts.MenuSameSenderLabel;
                case "MtTabSubject": return AddinTexts.MenuSameSubjectLabel;
                case "MtTabConversation": return AddinTexts.MenuConversationLabel;
                default: return "";
            }
        }

        public static string SupertipFor(string? id)
        {
            return id == "MtTabToggle" || id == "MtSearchToggle" ? AddinTexts.ToggleSupertip : "";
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
