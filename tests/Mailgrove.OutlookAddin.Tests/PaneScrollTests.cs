using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using Mailgrove.OutlookAddin.Pane;
using Xunit;

namespace Mailgrove.OutlookAddin.Tests
{
    /// <summary>L1 open point: the pane has no stacked scroll areas. Only the hit list and the preview text scroll, each on its own.</summary>
    public class PaneScrollTests
    {
        [Fact]
        public void No_container_of_the_pane_scrolls_and_only_the_list_and_the_preview_body_have_scroll_bars()
        {
            Sta.Run(() =>
            {
                var h = ViewHarness.Create(PaneTheme.Light, new Size(420, 780));
                var all = ViewHarness.All(h.View).ToList();

                foreach (var scrollable in all.OfType<ScrollableControl>().Where(c => c.AutoScroll))
                    Assert.Fail("Container " + scrollable.GetType().Name + " '" + scrollable.Name + "' scrolls on its own (stacked scroll area).");

                var list = all.OfType<ListBox>().Single();
                Assert.False(list.HorizontalScrollbar);
                var body = all.OfType<RichTextBox>().Single();
                Assert.Equal(RichTextBoxScrollBars.Vertical, body.ScrollBars);
            });
        }
    }
}
