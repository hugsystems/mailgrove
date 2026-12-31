using System;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Windows.Forms;
using Mailgrove.Localization;

namespace Mailgrove.OutlookAddin
{
    /// <summary>Texts of the add-in's own surface (ribbon, pane) in the current UI language (Addin.resx). Everything the user sees must say "Mailgrove", never "archive" alone.</summary>
    internal static class AddinTexts
    {
        public const string Brand = "Mailgrove";
        public const string PaneTitle = "Mailgrove";
        public const string RibbonTabLabel = "Mailgrove";
        public const string RibbonGroupLabel = "Mailgrove";
        public static string RibbonMailGroupLabel { get { return Loc.Addin("Ribbon.MailGroup"); } }
        public static string ToggleLabel { get { return Loc.Addin("Ribbon.Toggle"); } }
        public static string ToggleScreentip { get { return Loc.Addin("Ribbon.ToggleScreentip"); } }
        public static string ToggleSupertip { get { return Loc.Addin("Ribbon.ToggleSupertip"); } }
        public static string OpenButtonLabel { get { return Loc.Addin("Ribbon.Open"); } }
        public static string OpenButtonScreentip { get { return Loc.Addin("Ribbon.OpenScreentip"); } }
        public static string OpenButtonSupertip { get { return Loc.Addin("Ribbon.OpenSupertip"); } }
        public static string MenuLabel { get { return Loc.Addin("Ribbon.Menu"); } }
        /// <summary>Title of the tool tip on the tab and label in the context menu.</summary>
        public static string SameSenderTitle { get { return Loc.Addin("Ribbon.SenderScreentip"); } }
        public static string SameSubjectTitle { get { return Loc.Addin("Ribbon.SubjectScreentip"); } }
        public static string ConversationTitle { get { return Loc.Addin("Ribbon.ConversationScreentip"); } }
        public static string SameSenderSupertip { get { return Loc.Addin("Ribbon.SenderSupertip"); } }
        public static string SameSubjectSupertip { get { return Loc.Addin("Ribbon.SubjectSupertip"); } }
        public static string ConversationSupertip { get { return Loc.Addin("Ribbon.ConversationSupertip"); } }
        public static string SenderButtonLabel { get { return Loc.Addin("Ribbon.Sender"); } }
        public static string SubjectButtonLabel { get { return Loc.Addin("Ribbon.Subject"); } }
        public static string ConversationButtonLabel { get { return Loc.Addin("Ribbon.Conversation"); } }

        public static string SearchPlaceholder { get { return Loc.Addin("Pane.SearchPlaceholder"); } }
        public static string IdleTitle { get { return Loc.Addin("Pane.IdleTitle"); } }
        public static string IdleHint { get { return Loc.Addin("Pane.IdleHint"); } }
    }

    /// <summary>The Mailgrove logo (embedded PNGs from the app's assets) for the ribbon.</summary>
    internal static class Branding
    {
        private const string Prefix = "Mailgrove.OutlookAddin.Assets.";

        /// <summary>Image ids used in Ribbon.xml (<c>image="mailgrove-32"</c>), answered by <c>loadImage</c>.</summary>
        public static bool IsKnownImageId(string? id) { return id == "mailgrove-16" || id == "mailgrove-32" || id == "mailgrove-256"; }

        /// <summary>A new bitmap (the caller owns it), or null if the resource is missing.</summary>
        public static Bitmap? Load(string imageId)
        {
            if (!IsKnownImageId(imageId)) return null;
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(Prefix + imageId + ".png"))
            {
                if (s == null) return null;
                using (var raw = new Bitmap(s))
                    return new Bitmap(raw);   // detached from the stream
            }
        }
    }

    /// <summary>Turns a bitmap into the OLE picture (IPictureDisp) that ribbon <c>loadImage</c> callbacks must return, without the Office/stdole PIA.</summary>
    internal sealed class PictureConverter : AxHost
    {
        private PictureConverter() : base("") { }

        public static object? ToPictureDisp(Image image)
        {
            return GetIPictureDispFromPicture(image);
        }
    }
}
