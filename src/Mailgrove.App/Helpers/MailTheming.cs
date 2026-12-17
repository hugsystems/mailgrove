using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mailgrove.App.Helpers;

/// <summary>Dark-mode treatment and term highlighting for the (already sanitized) mail HTML shown in WebView2.</summary>
public static class MailTheming
{
    public const string DarkBackground = "#202020";

    // Base stylesheet that the HTML renderer adds around every mail; it must not count as "the mail has its own colors".
    private static readonly Regex BaseStyle = new(@"<style>\s*html\{background:#fff;color:#1b1b1b\}.*?</style>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Own colors: legacy attributes (bgcolor, background, text, color on font), inline/embedded CSS with color or background.
    private static readonly Regex OwnColors = new(
        @"\b(bgcolor|background|text|link|vlink)\s*=|<font\b[^>]*\bcolor\s*=|(^|[;{\s""'])(background(-color|-image)?|color)\s*:",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private const string DarkCss =
        "<style id=\"mt-dark\">:root{color-scheme:dark}html{background:" + DarkBackground + " !important;color:#e8e8e8 !important}" +
        "body{background:transparent !important;color:#e8e8e8 !important}a{color:#8ab4f8 !important}" +
        "blockquote{color:#b8b8b8 !important;border-left-color:#5a5a5a !important}hr{border-color:#555 !important}</style>";

    /// <summary>
    /// True when the mail defines colors itself (then it stays light, so that author-chosen text/background pairs remain readable).
    /// </summary>
    public static bool HasOwnColors(string html) => OwnColors.IsMatch(BaseStyle.Replace(html, ""));

    /// <summary>
    /// Returns the HTML to display and whether the dark treatment was applied. In dark mode, mails without own colors
    /// get a dark page; mails with own colors are shown unchanged on a light page.
    /// </summary>
    public static (string Html, bool Dark) Apply(string html, bool appIsDark)
    {
        if (!appIsDark || html.Length == 0 || HasOwnColors(html)) return (html, false);
        var head = html.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
        if (head >= 0) return (html.Insert(head, DarkCss), true);
        var body = html.IndexOf("<body", StringComparison.OrdinalIgnoreCase);
        return body >= 0 ? (html.Insert(body, DarkCss), true) : (DarkCss + html, true);
    }

    /// <summary>
    /// Script for ExecuteScriptAsync: wraps hits of the terms in &lt;mark&gt; (text nodes only, case/diacritic-insensitive).
    /// Terms are passed as JSON, so no term can break out of the script.
    /// </summary>
    public static string BuildHighlightScript(IEnumerable<string> terms, string background, string foreground)
    {
        var json = JsonSerializer.Serialize(terms.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).ToArray());
        var bg = JsonSerializer.Serialize(background);
        var fg = JsonSerializer.Serialize(foreground);
        return "(function(terms,bg,fg){" +
            "function fold(s){var o='';for(var i=0;i<s.length;i++){var d=s[i].normalize('NFD');o+=(d.length?d[0]:s[i]).toLowerCase();}return o;}" +
            "var ft=terms.map(fold).filter(function(t){return t.length>0;});if(!ft.length)return 0;" +
            "var st=document.getElementById('mt-mark-style');if(!st){st=document.createElement('style');st.id='mt-mark-style';" +
            "st.textContent='mark.mt-hit{background:'+bg+' !important;color:'+fg+' !important;border-radius:2px}';(document.head||document.documentElement).appendChild(st);}" +
            "var w=document.createTreeWalker(document.body||document.documentElement,NodeFilter.SHOW_TEXT,null);var nodes=[];var n;" +
            "while(n=w.nextNode()){var p=n.parentNode&&n.parentNode.nodeName;if(p==='SCRIPT'||p==='STYLE'||p==='NOSCRIPT'||p==='TEXTAREA'||p==='TITLE')continue;if(n.nodeValue&&n.nodeValue.trim())nodes.push(n);}" +
            "var count=0;nodes.forEach(function(node){var text=node.nodeValue;var f=fold(text);var hit=new Array(text.length).fill(false);var any=false;" +
            "ft.forEach(function(t){var at=0;while((at=f.indexOf(t,at))>=0){for(var k=at;k<at+t.length;k++)hit[k]=true;at+=t.length;any=true;}});" +
            "if(!any)return;var frag=document.createDocumentFragment();var i=0;" +
            "while(i<text.length){var j=i;while(j<text.length&&hit[j]===hit[i])j++;var part=text.substring(i,j);" +
            "if(hit[i]){var m=document.createElement('mark');m.className='mt-hit';m.textContent=part;frag.appendChild(m);count++;}else frag.appendChild(document.createTextNode(part));i=j;}" +
            "node.parentNode.replaceChild(frag,node);});return count;})(" + json + "," + bg + "," + fg + ");";
    }
}
