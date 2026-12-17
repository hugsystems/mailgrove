using Mailgrove.Localization;
namespace Mailgrove.Links
{
    /// <summary>
    /// Single place for every value that depends on the (still open) product name.
    /// Renaming the product must only touch this file (plus LegacyIdentity for the clean-up of the previous name).
    /// The CLSID of the add-in is intentionally NOT here: it is AddinIds.Clsid and must not change again.
    /// </summary>
    public static class AppIdentity
    {
        // --- product ---
        public const string ProductName = "Mailgrove";
        /// <summary>Folder name below %LOCALAPPDATA% for logs of the add-in.</summary>
        public const string DataFolderName = "Mailgrove";

        // --- protocol ---
        /// <summary>URL scheme, e.g. mailgrove://search?q=...</summary>
        public const string ProtocolScheme = "mailgrove";
        public const string ProtocolDisplayName = "URL:Mailgrove";

        // --- COM add-in ---
        public const string AddinProgId = "Mailgrove.OutlookAddin";
        public const string AddinFriendlyName = "Mailgrove";
        public static string AddinDescription => Loc.Addin("Identity.AddinDescription");

        // --- registry layout, relative to HKCU\Software ---
        public const string ClassesSubKey = "Classes";
        public const string OutlookAddinsSubKey = @"Microsoft\Office\Outlook\Addins";
        public const string AutostartSubKey = @"Microsoft\Windows\CurrentVersion\Run";

        // --- app integration ---
        /// <summary>Single-instance keys of the app (Windows App SDK AppInstance). The demo mode uses its own so tests never disturb a real instance.</summary>
        public const string InstanceKeyMain = "mailgrove-main";
        public const string InstanceKeyDemo = "mailgrove-demo";
        /// <summary>Value name below HKCU\...\Run and the argument that starts the app hidden in the notification area.</summary>
        public const string AutostartValueName = ProductName;
        public const string AutostartTrayArgument = "--tray";
        /// <summary>Explicit AppUserModelID (taskbar grouping and jump list of the unpackaged app).</summary>
        public const string AppUserModelId = "Mailgrove.App";
        public const string DefaultQuickSearchHotkey = "Win+Shift+F";

        // --- UI texts (English or German, see Addin.resx) ---
        public static string RibbonGroupLabel => Loc.Addin("Identity.RibbonGroup");
        public static string RibbonSearchBoxLabel => Loc.Addin("Identity.RibbonSearchBox");
        public static string RibbonSearchButtonLabel => Loc.Addin("Identity.RibbonSearchButton");
        public static string RibbonOpenButtonLabel => Loc.Addin("Identity.RibbonOpenButton");
        public static string MenuSameSenderLabel => Loc.Addin("Identity.MenuSender");
        public static string MenuSameSubjectLabel => Loc.Addin("Identity.MenuSubject");
        public static string MenuConversationLabel => Loc.Addin("Identity.MenuConversation");
        public static string NotInstalledMessage => Loc.AddinFormat("Identity.NotInstalled", ProtocolScheme, ProductName);
        public static string NoMailSelectedMessage => Loc.Addin("Identity.NoMail");
        public static string NoSenderMessage => Loc.Addin("Identity.NoSender");
        public static string NoSubjectMessage => Loc.Addin("Identity.NoSubject");
        public static string NoSearchTextMessage => Loc.Addin("Identity.NoSearchText");
        public static string GenericErrorMessage => Loc.Addin("Identity.GenericError");
        public const string MessageBoxTitle = ProductName;

        // --- UI texts of the app ---
        public static string QuickSearchLabel => Loc.Addin("Identity.QuickSearch");
        public static string QuickSearchPlaceholder => Loc.AddinFormat("Identity.QuickSearchPlaceholder", ProductName);
        public static string JumpListSearchLabel => Loc.Addin("Identity.JumpSearch");
        public static string JumpListSearchDescription => Loc.AddinFormat("Identity.JumpDescription", ProductName);
    }
}
