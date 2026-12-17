namespace Mailgrove.OutlookAddin
{
    /// <summary>
    /// The CLSID is a fixed identity of the add-in and must never change again (independent of the product name).
    /// It is new since the rename to Mailgrove; the CLSID of the Mailtresor add-in is only known to <see cref="Mailgrove.Links.LegacyIdentity"/> (clean-up).
    /// </summary>
    public static class AddinIds
    {
        public const string Clsid = "E9F6F679-47B0-42F8-AAE3-866D616B1E87";
        public const string ClsidBraced = "{" + Clsid + "}";

        /// <summary>
        /// The ActiveX host of the task pane (Outlook creates it by ProgID, <c>ICTPFactory.CreateCTP</c>). Fixed identity like the add-in CLSID.
        /// </summary>
        public const string PaneClsid = "5B2D8E0C-7A41-4C6E-9F3A-0D6C1B8E4A27";
        public const string PaneClsidBraced = "{" + PaneClsid + "}";
        public const string PaneProgId = "Mailgrove.OutlookAddin.Pane";
    }
}
