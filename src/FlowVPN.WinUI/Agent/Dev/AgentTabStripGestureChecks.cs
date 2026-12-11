#if FLOWVPN_AGENT_DEV && !FLOWVPN_PACKAGE
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace FlowVPN;

internal sealed partial class FluentWindow
{
    async Task CheckAgentTabStripGesture(Action<bool, string> check)
    {
        var savedTabs = conversationTabs.ToArray();
        var original = CurrentAgentConversationId;
        var surface = AgentView<Grid>("TabStripSurface");
        var scroller = AgentView<ScrollViewer>("TabScroller");
        var strip = AgentView<StackPanel>("ChatTabs");
        var libraryButton = AgentView<Button>("LibraryCommand");
        double savedMaxWidth = scroller.MaxWidth;
        string? added = null;
        bool DoubleClick(object first, object second)
        {
            RememberTabStripPress(first);
            RememberTabStripPress(second);
            return OpenLibraryFromTabStrip(second);
        }
        UIElement TopHit(double x, double y)
        {
            root.UpdateLayout();
            var point = surface.TransformToVisual(null).TransformPoint(new Point(x, y));
            return VisualTreeHelper.FindElementsInHostCoordinates(point, surface).First();
        }
        try
        {
            await ShowAgentWorkspace(false);
            root.UpdateLayout();
            check(AgentChatIsVisible && savedTabs.Length == 1 && libraryButton.IsTabStop &&
                AutomationProperties.GetName(libraryButton) == "Все чаты", "The explicit library command remains accessible alongside the tab shortcut");
            var tab = (Grid)strip.Children.Single();
            var pick = tab.Children.OfType<Button>().First();
            var close = tab.Children.OfType<Button>().Last();
            var tail = TopHit(surface.ActualWidth - 4, surface.ActualHeight / 2);
            check(IsFreeTabStripSurface(tail) && surface.ActualWidth > tab.ActualWidth + 3,
                "The free area after the last tab occupies the remainder of the actual viewport");
            check(!DoubleClick(pick, pick) && !DoubleClick(close, close) && !DoubleClick(tab, tab) &&
                !DoubleClick(pick, tail) && !DoubleClick(AgentView<Button>("Fresh"), tail) && !agentLibraryOpen,
                "Tab titles, close buttons, padding and mixed clicks starting on another command cannot open the library");
            RememberTabStripPress(close);
            RememberTabStripPress(tail);
            check(!OpenLibraryFromTabStrip(tail), "One free press following a tab close cannot count as a free double click");
            conversationNavigating = true;
            try
            {
                check(!DoubleClick(tail, tail) && !agentLibraryOpen, "A double click cannot interrupt an ongoing tab transition");
            }
            finally { conversationNavigating = false; }
            check(DoubleClick(tail, tail) && agentLibraryOpen && CurrentAgentConversationId == original,
                "Double-clicking the empty tail opens the library without changing the current chat");
            await ShowAgentWorkspace(false);
            await NewAgentConversation();
            added = CurrentAgentConversationId!;
            root.UpdateLayout();
            var first = (Grid)strip.Children[0];
            var second = (Grid)strip.Children[1];
            var right = first.TransformToVisual(surface).TransformPoint(new Point(first.ActualWidth, 0)).X;
            var left = second.TransformToVisual(surface).TransformPoint(default).X;
            var gap = TopHit((left + right) / 2, 12);
            check(left > right && IsFreeTabStripSurface(gap), "The actual spacing between adjacent tab cards is free strip surface");
            scroller.MaxWidth = 96;
            root.UpdateLayout();
            var bar = VisualDescendants<ScrollBar>(scroller).FirstOrDefault(b => b.Orientation == Orientation.Horizontal);
            check(scroller.ScrollableWidth > 0 && bar != null && !DoubleClick(bar, bar) &&
                VisualDescendants<RepeatButton>(bar).All(button => !DoubleClick(button, button)) &&
                !DoubleClick(scroller, scroller), "Overflow scrolling and its arrow controls keep their own gestures");
            scroller.MaxWidth = savedMaxWidth;
            await NavigateConversation(added, close: true, delete: true);
            added = null;
            foreach (var id in savedTabs)
                await CloseAgentConversation(id);
            await ShowAgentWorkspace(false);
            root.UpdateLayout();
            var empty = TopHit(surface.ActualWidth / 2, surface.ActualHeight / 2);
            check(conversationTabs.Count == 0 && surface.ActualHeight >= 32 && IsFreeTabStripSurface(empty) &&
                DoubleClick(empty, empty) && agentLibraryOpen, "An entirely empty tab row still opens the saved-chat library");
        }
        finally
        {
            scroller.MaxWidth = savedMaxWidth;
            if (added != null)
                await NavigateConversation(added, close: true, delete: true);
            foreach (var id in savedTabs)
                await OpenAgentConversation(id);
            if (original != null)
                await OpenAgentConversation(original);
            await ShowAgentWorkspace(false);
        }
    }
}
#endif
