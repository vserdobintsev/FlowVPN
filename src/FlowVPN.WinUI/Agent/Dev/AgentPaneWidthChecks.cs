#if FLOWVPN_AGENT_DEV && !FLOWVPN_PACKAGE
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Windows.System;

namespace FlowVPN;

internal sealed partial class FluentWindow
{
    async Task CheckAgentPaneWidth(Action<bool, string> check)
    {
        if (!Entry.AgentLabVerify || !Entry.Preview || !AgentChatIsVisible || engine.Running || engine.Busy)
            throw new InvalidOperationException("Pane width checks need the isolated chat window.");
        var presenter = AppWindow.Presenter as OverlappedPresenter;
        bool maximized = presenter?.State == OverlappedPresenterState.Maximized;
        if (maximized)
        {
            presenter!.Restore();
            await Task.Delay(200);
        }
        var size = AppWindow.Size;
        double scale = root.XamlRoot.RasterizationScale;
        int chrome = size.Width - (int)Math.Round(root.ActualWidth * scale);
        var pane = agentPane!;
        var active = CurrentAgentConversationId;
        var messages = conversationLines.ToArray();
        void Layout()
        {
            root.UpdateLayout();
            Responsive();
            root.UpdateLayout();
        }
        static bool Near(double x, double y) => Math.Abs(x - y) <= 1;
        async Task WaitFor(Func<bool> predicate, string label)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                while (!predicate())
                {
                    await Task.Delay(20, timeout.Token);
                    root.UpdateLayout();
                }
            }
            catch (OperationCanceledException) { throw new InvalidOperationException("Splitter check timed out: " + label); }
        }
        async Task Resize(double width)
        {
            AppWindow.Resize(new((int)Math.Round(width * scale) + chrome, size.Height));
            await WaitFor(() => Math.Abs(root.ActualWidth - width) <= 2, "resize window to " + width);
            Layout();
        }
        void Docked(string step)
        {
            var main = VisualBounds(C<ScrollViewer>("MainScroll"), root);
            var chat = VisualBounds(pane, root);
            check(agentScrim?.Visibility == Visibility.Collapsed && Near(main.Right, chat.Left) &&
                Near(chat.Right, root.ActualWidth) && main.Width >= 619 && Near(agentColumn.ActualWidth, chat.Width),
                "The resized chat and page occupy adjacent columns " + step);
        }
        try
        {
            await Resize(1450);
            ResetAgentPaneWidth();
            await WaitFor(() => Store.Load().AgentPaneWidth == null, "reset preferred width");
            Layout();
            var thumb = agentPaneResizeThumb ?? throw new InvalidOperationException("Missing pane splitter");
            check(thumb.IsLoaded && thumb.IsTabStop && thumb.ActualWidth > 0 && AutomationProperties.GetAutomationId(thumb) == "AgentPaneResize" &&
                VisualDescendants<Thumb>(thumb).Any(t => t.IsLoaded && t.IsHitTestVisible && t.ActualWidth > 0),
                "The docked pane has a keyboard-accessible splitter");
            var grip = VisualBounds(thumb, root);
            var edge = VisualBounds(pane, root).Left;
            check(edge >= grip.Left - 2 && edge <= grip.Right + 2, "The splitter hit target sits on the visible pane edge");
            var peer = FrameworkElementAutomationPeer.CreatePeerForElement(thumb);
            var range = peer?.GetPattern(PatternInterface.RangeValue) as IRangeValueProvider ??
                throw new InvalidOperationException("The splitter does not expose a native UI Automation RangeValue.");
            double automatic = pane.ActualWidth;
            double minimum = range.Minimum, maximum = range.Maximum;
            check(!range.IsReadOnly && Near(minimum, 376) && Near(maximum, root.ActualWidth - 700) && Near(range.Value, automatic),
                "UI Automation reports the pane width and its available range in DIPs");

            BeginAgentPaneResize();
            MoveAgentPaneResize(-32);
            MoveAgentPaneResize(-16);
            await WaitFor(() => Near(pane.ActualWidth, automatic + 48), "render frame after both pointer deltas");
            check(Near(pane.ActualWidth, automatic + 48) && Near(range.Value, pane.ActualWidth) && Store.Load().AgentPaneWidth == null,
                "Dragging left grows the live pane by the pointer displacement without writing during the gesture");
            Docked("while dragging");
            EndAgentPaneResize(false);
            await WaitFor(() => Store.Load().AgentPaneWidth is double w && Near(w, automatic + 48), "save completed drag");

            byte[] beforeCancel = File.ReadAllBytes(Store.SettingsPath);
            BeginAgentPaneResize();
            MoveAgentPaneResize(-34);
            await WaitFor(() => Near(pane.ActualWidth, automatic + 82), "render cancellation preview");
            check(Near(pane.ActualWidth, automatic + 82), "The next drag previews its own new width");
            check(HandleAgentPaneResizeKey(VirtualKey.Escape), "Escape is handled while resizing");
            Layout();
            await Task.Delay(550);
            check(Near(pane.ActualWidth, automatic + 48) && beforeCancel.SequenceEqual(File.ReadAllBytes(Store.SettingsPath)),
                "Cancelling a drag restores the committed width without rewriting settings");

            check(thumb.Focus(FocusState.Keyboard) && HandleAgentPaneResizeKey(VirtualKey.Home), "Home is handled by the focused splitter");
            Layout();
            check(Near(pane.ActualWidth, minimum), "Home selects the minimum width");
            check(HandleAgentPaneResizeKey(VirtualKey.End), "End is handled by the focused splitter");
            Layout();
            check(Near(pane.ActualWidth, maximum), "End preserves space for the page at maximum width");
            check(HandleAgentPaneResizeKey(VirtualKey.Right), "The right arrow is handled by the focused splitter");
            Layout();
            check(Near(pane.ActualWidth, maximum - 16), "The right arrow moves the dividing edge by one keyboard step");
            double chosen = Math.Round(maximum - 58);
            range.SetValue(chosen);
            Layout();
            await WaitFor(() => Store.Load().AgentPaneWidth is double w && Near(w, chosen), "save UI Automation value");
            await Resize(1130);
            check(Near(pane.ActualWidth, root.ActualWidth - 700) && Near(Store.Load().AgentPaneWidth!.Value, chosen),
                "A smaller dock clamps the pane without replacing the user's preferred width");
            Docked("in the constrained dock");
            await Resize(860);
            check(agentScrim?.Visibility == Visibility.Visible && agentColumn.ActualWidth < 1 && Near(Store.Load().AgentPaneWidth!.Value, chosen),
                "Entering the narrow overlay keeps the saved width");
            await Resize(1450);
            check(Near(pane.ActualWidth, chosen), "Widening the window restores the preferred width");
            Docked("after restoring the wide window");
            await CaptureElement(root, "agent-workspace-resized-wide");
            await ShowAgentWorkspace(true);
            Layout();
            check(agentLibraryOpen && Near(pane.ActualWidth, chosen) && AgentView<ListView>("SavedChats").ActualWidth > 0,
                "The archive uses the same manually selected panel width");
            await Resize(1707);
            await SetAgentPane(false);
            Layout();
            check(agentCompact && pane.ActualWidth < chosen && thumb.Visibility == Visibility.Collapsed &&
                Near(Store.Load().AgentPaneWidth!.Value, chosen), "The compact overview uses its own width and hides the splitter");
            await ShowAgentWorkspace(false);
            Layout();
            check(AgentChatIsVisible && Near(pane.ActualWidth, chosen) && thumb.Visibility == Visibility.Visible &&
                active == CurrentAgentConversationId && messages.SequenceEqual(conversationLines),
                "Expanding the overview restores both the active chat and its manual width");
            await Resize(1450);
            ResetAgentPaneWidth();
            Layout();
            await WaitFor(() => Store.Load().AgentPaneWidth == null, "clear manual width");
            check(Near(pane.ActualWidth, automatic), "Reset restores automatic sizing and clears the saved preference");
            range.SetValue(minimum + 64);
            await WaitFor(() => Store.Load().AgentPaneWidth is double w && Near(w, minimum + 64), "commit final restart fixture");
            check(ReferenceEquals(pane, agentPane) && active == CurrentAgentConversationId && messages.SequenceEqual(conversationLines),
                "Layout changes preserve the active conversation and its transcript");
        }
        finally
        {
            AppWindow.Resize(size);
            if (maximized)
                presenter!.Maximize();
            await Task.Delay(150);
            Layout();
        }
    }
}
#endif
