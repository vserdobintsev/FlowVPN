#if FLOWVPN_AGENT_DEV && !FLOWVPN_PACKAGE
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace FlowVPN;

internal sealed partial class FluentWindow
{
    async Task CheckAdaptiveAgentOverview(Action<bool, string> check)
    {
        if (!Entry.AgentLabVerify || !Entry.Preview || !AgentChatIsVisible || engine.Running || engine.Busy)
            throw new InvalidOperationException("Adaptive layout checks require an open synthetic conversation.");
        var presenter = AppWindow.Presenter as OverlappedPresenter;
        bool maximized = presenter?.State == OverlappedPresenterState.Maximized;
        if (maximized)
        {
            presenter!.Restore();
            await Task.Delay(200);
        }
        var originalSize = AppWindow.Size;
        var theme = root.RequestedTheme;
        var pane = agentPane!;
        var editor = AgentView<TextBox>("Input");
        var collapse = AgentView<Button>("CompactCommand");
        var header = (Grid)collapse.Parent;
        string previousInput = editor.Text;
        const string draft = "Черновик при смене размера окна";
        var id = CurrentAgentConversationId;
        var messages = conversationLines.ToArray();
        var open = conversationTabs.ToArray();
        double scale = root.XamlRoot.RasterizationScale;
        int chrome = originalSize.Width - (int)Math.Round(root.ActualWidth * scale);
        async Task WaitFor(Func<bool> condition, string step)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            try
            {
                while (!condition())
                {
                    root.UpdateLayout();
                    await Task.Delay(20, timeout.Token);
                }
            }
            catch (OperationCanceledException) { throw new InvalidOperationException("Adaptive overview check timed out: " + step); }
        }
        async Task Resize(int width)
        {
            AppWindow.Resize(new((int)Math.Round(width * scale) + chrome, originalSize.Height));
            await WaitFor(() => Math.Abs(root.ActualWidth - width) < 1, "resize client to " + width + " DIPs");
            root.UpdateLayout();
            Responsive();
            root.UpdateLayout();
        }
        async Task Press(Button button)
        {
            await WaitFor(() => button.IsLoaded && button.Visibility == Visibility.Visible && button.ActualWidth > 0 && button.IsEnabled,
                "show " + button.Name);
            ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
        }
        bool OverviewVisible() => pane.Visibility == Visibility.Visible && agentCompact &&
            AgentView<ScrollViewer>("AgentOverview").Visibility == Visibility.Visible && !AgentChatIsVisible;
        bool IdleWithShortcut() => pane.Visibility == Visibility.Collapsed &&
            agentToggle.Visibility == Visibility.Visible && agentToggle.ActualWidth > 0;
        bool SameConversation() => id == CurrentAgentConversationId && open.SequenceEqual(conversationTabs) &&
            messages.SequenceEqual(conversationLines) && editor.Text == draft;
        static bool Near(double a, double b) => Math.Abs(a - b) <= 1;
        static Windows.UI.Color Ink(FontIcon icon) => icon.Foreground is SolidColorBrush ink && ink.Color.A != 0
            ? ink.Color : throw new InvalidOperationException("The visible chat glyph has no resolved foreground color.");
        Point Center(FrameworkElement control)
        {
            var box = VisualBounds(control, root);
            return new Point(box.X + box.Width / 2, box.Y + box.Height / 2);
        }
        static bool ActionMatches(Button button, string glyph, string label)
        {
            var tip = ToolTipService.GetToolTip(button);
            return button.Visibility == Visibility.Visible && button.Content is FontIcon icon && icon.Glyph == glyph &&
                AutomationProperties.GetName(button) == label && Equals(tip is ToolTip tooltip ? tooltip.Content : tip, label);
        }
        try
        {
            root.RequestedTheme = ElementTheme.Light;
            editor.Text = draft;
            await Resize(860);
            await Press(collapse);
            await WaitFor(IdleWithShortcut, "close compact chat");
            int firstOverview = (int)MinAgentOverviewWindow;
            int approachStart = (int)OverviewWorkspaceWidth;
            await Resize(approachStart);
            await WaitFor(IdleWithShortcut, "hide overview below its space threshold");
            var status = C<StackPanel>("OperationStatusPanel");
            var pageCard = C<Border>("ConnectionCard");
            var operation = BeginOperation(OperationKind.BaseRules, "Проверка расположения строки состояния", () => { });
            root.UpdateLayout();
            var initialStatus = VisualBounds(status, root);
            var baseline = VisualBounds(pageCard, root);
            double baselineSidebar = C<ColumnDefinition>("SidebarColumn").ActualWidth, statusInset = status.Margin.Left;
            byte[] idle = File.ReadAllBytes(Store.SettingsPath);
            try
            {
                Point? previousCenter = null;
                int previousWidth = 0;
                var shortcutColors = new List<Windows.UI.Color>();
                foreach (int width in new[] { approachStart, (approachStart + firstOverview) / 2, firstOverview - 1,
                    firstOverview, firstOverview - 1, firstOverview })
                {
                    await Resize(width);
                    bool shouldShow = width >= firstOverview;
                    await WaitFor(() => shouldShow ? OverviewVisible() : IdleWithShortcut(), "lay out the single chat entry");
                    var entry = shouldShow ? AgentView<Button>("ExpandOverview") : agentToggle;
                    var current = Center(entry);
                    var box = VisualBounds(entry, root);
                    if (!shouldShow && width > approachStart)
                        shortcutColors.Add(Ink((FontIcon)agentToggle.Content));
                    if (shouldShow)
                    {
                        var railColor = Ink(AgentView<FontIcon>("OverviewEntryIcon"));
                        check(shortcutColors.Count > 0 && shortcutColors.All(c => c.Equals(railColor)),
                            "The approach shortcut and rail glyph render the same accent foreground in the light theme");
                    }
                    var measuredStatus = VisualBounds(status, root);
                    var measuredCard = VisualBounds(pageCard, root);
                    check(entry.IsTabStop && entry.IsEnabled && root.ActualWidth - box.Right is >= -1 and <= 29 &&
                        (shouldShow ? agentToggle.Visibility == Visibility.Collapsed : agentColumn.ActualWidth <= 1),
                        $"The visible chat entry stays near the window edge without a hidden column at {width} DIP");
                    check(status.Visibility == Visibility.Visible && measuredStatus.Height > 0 && Near(measuredStatus.Left, initialStatus.Left) &&
                        Near(measuredStatus.Right, initialStatus.Right) && Near(measuredCard.Left, baseline.Left) &&
                        Near(measuredCard.Right, baseline.Right) && Near(measuredCard.Top, baseline.Top) && Near(measuredCard.Height, baseline.Height) &&
                        Near(C<ColumnDefinition>("SidebarColumn").ActualWidth, baselineSidebar),
                        $"The status and sidebar stay aligned and the actual profile card preserves all bounds at {width} DIP");
                    if (previousCenter is { } last && Math.Abs(width - previousWidth) == 1)
                        check(Math.Abs(current.X - last.X) <= 3 && Math.Abs(current.Y - last.Y) <= 3,
                            "Changing between the header button and rail preserves the entry center in both dimensions");
                    previousCenter = current;
                    previousWidth = width;
                }
            }
            finally
            {
                CompleteOperation(operation, "Проверка завершена", "", InfoBarSeverity.Success);
                operationSlots[OperationKind.BaseRules].Bar.IsOpen = false;
            }
            await Resize(1440);
            await WaitFor(OverviewVisible, "show the overview with a labelled sidebar and a two-column workspace");
            check(Near(C<ColumnDefinition>("SidebarColumn").ActualWidth, baselineSidebar) && Near(VisualBounds(pageCard, root).Width, baseline.Width) &&
                agentToggle.Visibility == Visibility.Collapsed, "At 1440 DIP the overview fits beside the profile and its labelled sidebar");
            await Resize(1707);
            await WaitFor(OverviewVisible, "show overview in unused desktop space");
            var main = VisualBounds(C<Grid>("MainArea"), root);
            var overview = VisualBounds(pane, root);
            check(Near(main.Left, 360) && VisualBounds(pageCard, root).Width >= baseline.Width && Near(C<ColumnDefinition>("SidebarColumn").ActualWidth, 360) &&
                Near(status.Width, main.Width - 2 * statusInset) && Near(status.Margin.Left, statusInset) && main.Right <= overview.Left + 1 &&
                overview.Right <= root.ActualWidth && overview.Height < root.ActualHeight,
                "Once the overview reaches full width the workspace can grow with its status bar aligned");
            check(agentToggle.Visibility == Visibility.Collapsed && collapse.Visibility == Visibility.Collapsed &&
                header.Children.OfType<Button>().Count(b => b.Visibility == Visibility.Visible) == 2 &&
                AgentView<Grid>("ChatWorkspace").Visibility == Visibility.Collapsed &&
                AgentView<StackPanel>("RecentChats").Children.Count == 3 && AgentView<TextBlock>("OverviewCount").Text.Length > 0,
                "The wide window shows recent chats and counts with no redundant agent button");
            await Task.Delay(280);
            await CaptureElement(root, "agent-overview-adaptive-wide");
            await CaptureElement(pane, "agent-workspace-overview-light");
            root.RequestedTheme = ElementTheme.Dark;
            root.UpdateLayout();
            await Task.Delay(180);
            await CaptureElement(pane, "agent-workspace-overview-dark");
            await Resize((approachStart + firstOverview) / 2);
            await WaitFor(IdleWithShortcut, "show dark approach shortcut");
            var darkShortcut = Ink((FontIcon)agentToggle.Content);
            await CaptureElement(root, "agent-overview-approach-dark");
            await Resize(firstOverview);
            await WaitFor(OverviewVisible, "show dark rail entry");
            check(darkShortcut.Equals(Ink(AgentView<FontIcon>("OverviewEntryIcon"))),
                "The dark theme uses the same resolved accent color on the approach shortcut and rail");
            await Resize(1707);
            await WaitFor(OverviewVisible, "restore the full overview after the dark accent check");
            root.RequestedTheme = ElementTheme.Light;

            check(AgentView<Button>("LibraryCommand").Focus(FocusState.Keyboard), "The full overview history action accepts keyboard focus");
            await Resize(1328);
            await WaitFor(() => AgentView<Button>("ExpandOverview").FocusState != FocusState.Unfocused,
                "keep focus on the shared chat action when the history action disappears");
            await Resize(860);
            await WaitFor(IdleWithShortcut, "replace overview with shortcut");
            check(agentToggle.FocusState != FocusState.Unfocused, "The shortcut retains keyboard access when the whole overview disappears");
            check(agentScrim?.Visibility == Visibility.Collapsed && File.ReadAllBytes(Store.SettingsPath).SequenceEqual(idle) &&
                ActionMatches(agentToggle, "\uE8BD", "Открыть чат с агентом"),
                "Shrinking the automatic overview releases the page and preserves preferences on disk");
            await Task.Delay(180);
            await CaptureElement(root, "agent-overview-adaptive-narrow");
            await Press(agentToggle);
            await WaitFor(() => AgentChatIsVisible && editor.ActualWidth > 0, "open full chat directly");
            check(AgentView<ScrollViewer>("AgentOverview").Visibility == Visibility.Collapsed && SameConversation() &&
                header.Children.OfType<Button>().Count(b => b.Visibility == Visibility.Visible) == 3 &&
                ActionMatches(collapse, "\uE711", "Скрыть панель чата") && ActionMatches(agentToggle, "\uE76B", "Скрыть панель чата"),
                "One press opens the narrow conversation with its draft and a close button in its header");
            await CaptureElement(header, "agent-header-narrow-open");
            byte[] expanded = File.ReadAllBytes(Store.SettingsPath);
            await Resize(1707);
            check(AgentChatIsVisible && agentToggle.Visibility == Visibility.Collapsed && agentScrim?.Visibility == Visibility.Collapsed &&
                ActionMatches(collapse, "\uE70E", "Свернуть чат до обзора") && header.Children.OfType<Button>().Count(b => b.Visibility == Visibility.Visible) == 3 &&
                VisualBounds(C<ScrollViewer>("MainScroll"), root).Right <= VisualBounds(pane, root).Left + 1,
                "An explicitly opened chat remains expanded beside the page when the window widens");
            await CaptureElement(header, "agent-header-wide-open");
            await Resize(860);
            check(AgentChatIsVisible && SameConversation() && File.ReadAllBytes(Store.SettingsPath).SequenceEqual(expanded) &&
                ActionMatches(collapse, "\uE711", "Скрыть панель чата"),
                "Resizing an explicit chat preserves its tab, transcript, input and on-disk preferences");
            await Press(collapse);
            await WaitFor(IdleWithShortcut, "close the chat from its header");
            check(ActionMatches(agentToggle, "\uE8BD", "Открыть чат с агентом"), "Closing the narrow pane restores the chat opening icon and accessible name");
            await Press(agentToggle);
            await WaitFor(() => AgentChatIsVisible, "reopen before desktop transition");
            await Resize(1707);
            await Press(AgentView<Button>("CompactCommand"));
            await WaitFor(OverviewVisible, "return to the desktop overview");
            await Press(AgentView<Button>("ExpandOverview"));
            await WaitFor(() => AgentChatIsVisible, "expand the desktop overview");
            check(SameConversation(), "The overview expands directly into the previous active conversation");
        }
        finally
        {
            editor.Text = previousInput;
            root.RequestedTheme = theme;
            AppWindow.Resize(originalSize);
            if (maximized)
                presenter!.Maximize();
            await Task.Delay(150);
            Responsive();
            root.UpdateLayout();
        }
    }
}
#endif
