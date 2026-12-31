using Mailgrove.Localization;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Xml.Linq;
using Mailgrove.Links;
using Mailgrove.OutlookAddin;
using Xunit;

namespace Mailgrove.OutlookAddin.Tests
{
    public class RibbonXmlTests
    {
        private static readonly XNamespace Ui = "http://schemas.microsoft.com/office/2009/07/customui";

        // idMso values that really exist in the classic Outlook explorer ribbon / context menus.
        private static readonly HashSet<string> KnownIdMso = new HashSet<string> { "TabMail", "ContextMenuMailItem" };

        private static XDocument Doc() { return XDocument.Parse(RibbonXml.Load()); }

        /// <summary>The text of a control: the XML names the getLabel callback, the callback answers by control id.</summary>
        private static string? Label(XElement e)
        {
            Assert.Equal("GetLabel", (string?)e.Attribute("getLabel"));
            return RibbonXml.LabelFor((string?)e.Attribute("id"));
        }

        [Fact]
        public void Xml_is_well_formed_with_office_2009_customui_namespace_and_no_open_placeholders()
        {
            var xml = RibbonXml.Load();
            var doc = XDocument.Parse(xml);
            Assert.Equal(Ui + "customUI", doc.Root!.Name);
            Assert.DoesNotContain("${", xml);
        }

        [Fact]
        public void Template_resource_is_embedded()
        {
            var names = typeof(RibbonXml).Assembly.GetManifestResourceNames();
            Assert.Contains(RibbonXml.ResourceName, names);
        }

        [Fact]
        public void Own_tab_is_called_Mailgrove_and_holds_the_toggle_and_the_open_button_with_the_logo()
        {
            var tab = Doc().Descendants(Ui + "tab").Single(t => t.Attribute("idMso") == null);
            Assert.Equal("Mailgrove", Label(tab));
            var group = tab.Elements(Ui + "group").First();
            Assert.Equal("Mailgrove", Label(group));
            var toggle = group.Elements(Ui + "toggleButton").Single();
            Assert.Equal(AddinTexts.ToggleLabel, Label(toggle));
            Assert.Equal("mailgrove-32", (string?)toggle.Attribute("image"));
            Assert.Equal("GetPanePressed", (string?)toggle.Attribute("getPressed"));
            Assert.Equal("OnTogglePane", (string?)toggle.Attribute("onAction"));
            Assert.Equal(new[] { AddinTexts.OpenButtonLabel }, group.Elements(Ui + "button").Select(Label).ToArray());
            Assert.Equal(new[] { AddinTexts.SenderButtonLabel, AddinTexts.SubjectButtonLabel, AddinTexts.ConversationButtonLabel },
                tab.Elements(Ui + "group").Last().Elements(Ui + "button").Select(Label).ToArray());
        }

        [Fact]
        public void Mail_tab_has_one_Mailgrove_group_with_the_big_toggle_and_no_search_box_that_does_nothing()
        {
            var tab = Doc().Descendants(Ui + "tab").Single(t => (string?)t.Attribute("idMso") == "TabMail");
            var group = tab.Elements(Ui + "group").Single();
            Assert.Equal("Mailgrove", Label(group));
            var toggle = group.Elements(Ui + "toggleButton").Single();
            Assert.Equal(AddinTexts.ToggleLabel, Label(toggle));
            Assert.Equal("large", (string?)toggle.Attribute("size"));
            Assert.Empty(Doc().Descendants(Ui + "editBox"));
            Assert.DoesNotContain("Search archive", RibbonXml.Load());
        }

        [Fact]
        public void Every_image_the_ribbon_names_is_an_embedded_logo()
        {
            var ids = Doc().Descendants().Select(e => (string?)e.Attribute("image")).Where(i => i != null).Distinct().ToList();
            Assert.NotEmpty(ids);
            foreach (var id in ids)
                using (var bitmap = Branding.Load(id!))
                {
                    Assert.NotNull(bitmap);
                    Assert.Equal(id == "mailgrove-16" ? 16 : 32, bitmap!.Width);
                }
            Assert.Equal("OnLoadImage", (string?)Doc().Root!.Attribute("loadImage"));
        }

        [Fact]
        public void Mail_context_menu_has_three_Mailgrove_entries()
        {
            var menu = Doc().Descendants(Ui + "contextMenu").Single();
            Assert.Equal("ContextMenuMailItem", (string?)menu.Attribute("idMso"));
            var submenu = menu.Elements(Ui + "menu").Single();   // one line in Outlook's menu, the entries behind it
            Assert.Equal("Search Mailgrove", Label(submenu));
            Assert.Empty(menu.Elements(Ui + "button"));
            var labels = submenu.Elements(Ui + "button").Select(Label).ToArray();
            Assert.Equal(new[] { "Emails from this sender", "Emails with this subject", "Emails in this conversation" }, labels);
            using (Loc.Scope("de"))
                Assert.Equal(new[] { "E-Mails von diesem Absender", "E-Mails mit diesem Betreff", "E-Mails in dieser Unterhaltung" }, menu.Descendants(Ui + "button").Select(Label).ToArray());
        }

        [Fact]
        public void Only_known_idMso_values_are_used()
        {
            var used = Doc().Descendants().SelectMany(e => e.Attributes()).Where(a => a.Name.LocalName.Equals("idMso", StringComparison.Ordinal)).Select(a => a.Value).ToList();
            Assert.NotEmpty(used);
            Assert.All(used, v => Assert.Contains(v, KnownIdMso));
        }

        // Symbols that Microsoft lists for Outlook's explorer window (OfficeDev/office-fluent-ui-command-identifiers) and that have a picture.
        private static readonly HashSet<string> KnownImageMso = new HashSet<string> { "WebOpenInNewWindow", "QuickSearchFrom", "QuickSearchSubject", "ArrangeByConversation" };

        [Fact]
        public void Commands_have_an_office_symbol_of_their_own_and_only_Mailgrove_itself_has_the_logo()
        {
            foreach (var part in Doc().Descendants().Where(e => e.Name == Ui + "tab" || e.Name == Ui + "contextMenu"))
            {
                var commands = part.Descendants().Where(e => e.Name == Ui + "button" || e.Name == Ui + "toggleButton" || e.Name == Ui + "menu").ToList();
                var symbols = commands.Select(e => (string?)e.Attribute("imageMso") ?? (string?)e.Attribute("image")).ToList();
                Assert.DoesNotContain(null, symbols);
                Assert.Equal(symbols.Count, symbols.Distinct().Count());
            }
            Assert.All(Doc().Descendants().Attributes("imageMso"), a => Assert.Contains(a.Value, KnownImageMso));
            Assert.Equal(new[] { "MtTabToggle", "MtSearchToggle", "MtMenu" }, Doc().Descendants().Where(e => e.Attribute("image") != null).Select(e => (string?)e.Attribute("id")).ToArray());
        }

        [Fact]
        public void Every_ribbon_command_has_a_tool_tip_with_a_title_without_period_and_a_description_in_sentences()
        {
            foreach (var lang in new[] { "en", "de" })
                using (Loc.Scope(lang))
                    foreach (var e in Doc().Descendants(Ui + "ribbon").Single().Descendants().Where(x => x.Attribute("onAction") != null))
                    {
                        var id = (string?)e.Attribute("id");
                        Assert.Equal("GetScreentip", (string?)e.Attribute("getScreentip"));
                        Assert.Equal("GetSupertip", (string?)e.Attribute("getSupertip"));
                        Assert.NotEmpty(RibbonXml.ScreentipFor(id));
                        Assert.False(RibbonXml.ScreentipFor(id).EndsWith("."), id + " title " + lang);
                        Assert.EndsWith(".", RibbonXml.SupertipFor(id));
                    }
        }

        [Fact]
        public void Custom_control_ids_are_unique_and_not_idMso()
        {
            var ids = Doc().Descendants().Select(e => (string?)e.Attribute("id")).Where(i => i != null).ToList();
            Assert.NotEmpty(ids);
            Assert.Equal(ids.Count, ids.Distinct().Count());
            Assert.All(ids, i => Assert.StartsWith("Mt", i));
        }

        [Fact]
        public void Every_callback_attribute_has_a_matching_public_method_on_the_addin_class_with_the_right_shape()
        {
            var callbackAttrs = new[] { "onAction", "onChange", "getText", "getLabel", "getVisible", "getEnabled", "getPressed", "onLoad", "loadImage" };
            var found = Doc().Descendants().SelectMany(e => e.Attributes()).Where(a => callbackAttrs.Contains(a.Name.LocalName)).ToList();
            Assert.NotEmpty(found);
            foreach (var a in found)
            {
                var m = typeof(Connect).GetMethod(a.Value, BindingFlags.Public | BindingFlags.Instance);
                Assert.True(m != null, "no public method " + a.Value + " for " + a.Name.LocalName);
                var p = m!.GetParameters();
                switch (a.Name.LocalName)
                {
                    case "loadImage": Assert.Equal(typeof(string), p.Single().ParameterType); break;
                    case "onLoad": Assert.Single(p); break;
                    case "getPressed": Assert.Equal(typeof(IRibbonControl), p.Single().ParameterType); Assert.Equal(typeof(bool), m.ReturnType); break;
                    case "onAction":
                        Assert.Equal(typeof(IRibbonControl), p[0].ParameterType);
                        // a toggle button's onAction also gets the new state
                        var isToggle = a.Parent!.Name.LocalName == "toggleButton";
                        Assert.Equal(isToggle ? 2 : 1, p.Length);
                        if (isToggle) Assert.Equal(typeof(bool), p[1].ParameterType);
                        break;
                    default: Assert.Equal(typeof(IRibbonControl), p[0].ParameterType); break;
                }
            }
        }

        [Fact]
        public void The_callbacks_answer_label_screentip_and_supertip_in_the_current_language()
        {
            Assert.Equal("Mailgrove search", RibbonXml.LabelFor("MtTabToggle"));
            Assert.Equal("Show or hide Mailgrove search", RibbonXml.ScreentipFor("MtTabToggle"));
            Assert.NotEmpty(RibbonXml.SupertipFor("MtSearchToggle"));
            Assert.Equal("", RibbonXml.LabelFor("unknown"));
            using (Loc.Scope("de"))
            {
                Assert.Equal("Mailgrove-Suche", RibbonXml.LabelFor("MtTabToggle"));
                Assert.Equal("Ähnliche E-Mails suchen", RibbonXml.LabelFor("MtTabGroupMail"));
            }
        }

        [Fact]
        public void GetCustomUI_returns_xml_only_for_explorer_ribbon()
        {
            var c = new Connect();
            Assert.NotNull(((IRibbonExtensibility)c).GetCustomUI(RibbonXml.ExplorerRibbonId));
            Assert.Null(((IRibbonExtensibility)c).GetCustomUI("Microsoft.Outlook.Mail.Read"));
            Assert.Null(((IRibbonExtensibility)c).GetCustomUI(""));
        }
    }
}
