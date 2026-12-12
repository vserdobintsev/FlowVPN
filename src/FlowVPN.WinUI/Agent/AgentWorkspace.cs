using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace FlowVPN;

internal sealed partial class FluentWindow
{
    enum AgentOverviewFormat
    {
        Rail, Compact, Full
    }
    AgentOverviewFormat CurrentAgentOverviewFormat
    {
        get; set;
    }
    (bool Overview, AgentOverviewFormat Format, bool RailCaption, bool ShowModel)? overviewAppearance;
    (string Id, string Title, string Icon)[] recentOverviewKey = [];
    bool agentCompact, agentLibraryOpen;
    bool activeTabScrollQueued;
    bool previousTabStripPressWasFree, bothTabStripPressesWereFree;
    bool AgentChatIsVisible => !windowClosed && !inTray && agentPane?.Visibility == Visibility.Visible && !agentCompact && !agentLibraryOpen;
    (string Id, string Title, string Icon, bool Selected)[]? conversationNavigationKey;

    void HookAgentWorkspace()
    {
        overviewAppearance = null;
        recentOverviewKey = [];
        BindAgentButton("Fresh", async () =>
        {
            await NewAgentConversation();
            await ShowAgentWorkspace(false);
        });
        BindAgentButton("LibraryCommand", () => ShowAgentWorkspace(!agentLibraryOpen));
        BindAgentButton("BackToChat", () => ShowAgentWorkspace(false));
        BindAgentButton("ExpandOverview", () => ShowAgentWorkspace(false));
        BindAgentButton("CompactCommand", () => SetAgentPane(false));
        AgentView<TextBox>("FindChat").TextChanged += (_, _) => FillAgentLibrary();
        AgentView<ListView>("SavedChats").ContainerContentChanging += BindSavedChatRow;
    }

    void HookAgentTabs()
    {
        var transcript = AgentView<ScrollViewer>("TranscriptScroll");
        bool prependQueued = false;
        transcript.ViewChanged += (_, args) =>
        {
            if (args.IsIntermediate || prependQueued || transcript.VerticalOffset > TranscriptPrefetch || displayRows <= TranscriptTail)
                return;
            // Changing the panel during ViewChanged postpones measurement and invalidates the reading anchor.
            var binding = CurrentChatBinding;
            prependQueued = DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                prependQueued = false;
                if (binding == CurrentChatBinding)
                    FillTranscriptViewport(transcript, restore: false);
            });
        };
        transcript.SizeChanged += (_, _) =>
        {
            if (transcript.ScrollableHeight <= TranscriptPrefetch && displayRows > TranscriptTail)
                QueueTranscriptScroll(transcript, restore: true);
        };
        var tabs = AgentView<StackPanel>("ChatTabs");
        AgentView<ScrollViewer>("TabScroller").SizeChanged += (_, args) =>
        {
            // Keep the empty tail hit-testable inside the scroller, including after a pane resize.
            tabs.MinWidth = args.NewSize.Width;
            ScrollToActiveChatTab();
        };
        var surface = AgentView<Grid>("TabStripSurface");
        previousTabStripPressWasFree = bothTabStripPressesWereFree = false;
        agentPane!.AddHandler(UIElement.PointerPressedEvent,
            new PointerEventHandler((_, args) => RememberTabStripPress(args.OriginalSource)), true);
        surface.AddHandler(UIElement.DoubleTappedEvent, new DoubleTappedEventHandler((_, args) =>
        {
            if (OpenLibraryFromTabStrip(args.OriginalSource))
                args.Handled = true;
        }), true);
    }

    bool IsFreeTabStripSurface(object source) => agentPane != null &&
        (ReferenceEquals(source, AgentView<Grid>("TabStripSurface")) || ReferenceEquals(source, AgentView<StackPanel>("ChatTabs")));

    void RememberTabStripPress(object source)
    {
        bool free = IsFreeTabStripSurface(source);
        bothTabStripPressesWereFree = previousTabStripPressWasFree && free;
        previousTabStripPressWasFree = free;
    }

    bool OpenLibraryFromTabStrip(object source)
    {
        bool open = bothTabStripPressesWereFree && IsFreeTabStripSurface(source) && AgentChatIsVisible &&
            !dialogOpen && !conversationNavigating && !agentEditing;
        previousTabStripPressWasFree = bothTabStripPressesWereFree = false;
        if (open)
            _ = AgentUi(() => ShowAgentWorkspace(true));
        return open;
    }

    async Task ShowAgentWorkspace(bool library)
    {
        if (library)
            DismissAgentPermission();
        agentLibraryOpen = library;
        var opening = SetAgentPane(true);
        var focusWhenOpening = library && root.XamlRoot is { } xamlRoot ? FocusManager.GetFocusedElement(xamlRoot) : null;
        await opening;
        if (windowClosed || agentPane == null || !AgentWantsExpanded || agentLibraryOpen != library)
            return;
        RefreshAgentConversationNavigation();
        if (library && !inTray && AppWindow.IsVisible && !dialogOpen && root.XamlRoot != null &&
            ReferenceEquals(focusWhenOpening, FocusManager.GetFocusedElement(root.XamlRoot)))
            AgentView<TextBox>("FindChat").Focus(FocusState.Programmatic);
    }

    void ArrangeAgentWorkspace(bool hasOverviewSpace)
    {
        var host = agentPane!;
        host.VerticalAlignment = agentCompact ? VerticalAlignment.Top : VerticalAlignment.Stretch;
        host.Margin = agentCompact ? new Thickness(0, AgentOverviewMargin, AgentOverviewMargin, 0) : new Thickness(0);
        var chrome = AgentView<Border>("AgentPaneChrome");
        chrome.CornerRadius = new CornerRadius(agentCompact ? 12 : 0);
        chrome.BorderThickness = agentCompact ? new Thickness(1) : new Thickness(1, 0, 0, 0);
        AgentView<Grid>("AgentPaneLayout").Margin = chrome.BorderThickness;
        var workspace = AgentView<Grid>("ChatWorkspace");
        var workspaceState = !agentCompact && !agentLibraryOpen ? Visibility.Visible : Visibility.Collapsed;
        if (workspace.Visibility != workspaceState)
        {
            workspace.Visibility = workspaceState;
            if (workspaceState == Visibility.Visible)
                ScrollToActiveChatTab();
        }
        AgentView<Grid>("ChatLibrary").Visibility = !agentCompact && agentLibraryOpen ? Visibility.Visible : Visibility.Collapsed;
        RestoreAgentTranscriptAfterTray();
        var overview = AgentView<ScrollViewer>("AgentOverview");
        var next = agentCompact ? Visibility.Visible : Visibility.Collapsed;
        if (overview.Visibility != next)
            overview.Visibility = next;
        ArrangeAgentOverview();
        var collapse = AgentView<Button>("CompactCommand");
        collapse.Visibility = agentCompact ? Visibility.Collapsed : Visibility.Visible;
        SetAgentPaneCommand(collapse, hasOverviewSpace ? "\uE70E" : "\uE711",
            hasOverviewSpace ? "Свернуть чат до обзора" : "Скрыть панель чата");
    }

    void ArrangeAgentOverview()
    {
        // Width is the width just assigned by the host, before ActualWidth catches up.
        double column = agentPane!.Width + AgentOverviewMargin;
        var format = !agentCompact || column >= 272 ? AgentOverviewFormat.Full :
            column >= 160 ? AgentOverviewFormat.Compact : AgentOverviewFormat.Rail;
        bool rail = format == AgentOverviewFormat.Rail;
        bool railCaption = rail && column >= 104;
        bool showModel = !rail && column >= 216;
        var appearance = (agentCompact, format, railCaption, showModel);
        if (overviewAppearance == appearance)
            return;
        overviewAppearance = appearance;
        CurrentAgentOverviewFormat = format;
        var header = AgentView<Grid>("AgentPaneHeader");
        var library = AgentView<Button>("LibraryCommand");
        var fresh = AgentView<Button>("Fresh");
        var recent = AgentView<StackPanel>("OverviewRecentGroup");
        var entry = AgentView<Button>("ExpandOverview");
        var focused = root.XamlRoot == null ? null : FocusManager.GetFocusedElement(root.XamlRoot) as Control;
        var focusState = focused?.FocusState ?? FocusState.Unfocused;
        bool moveFocus = false;
        if (agentCompact && format != AgentOverviewFormat.Full && !measuringAgentOverview && !inTray && !dialogOpen)
            for (DependencyObject? item = focused; item != null; item = VisualTreeHelper.GetParent(item))
                if (ReferenceEquals(item, fresh) || ReferenceEquals(item, library) || ReferenceEquals(item, recent))
                {
                    moveFocus = true;
                    break;
                }

        var layout = AgentView<Grid>("AgentPaneLayout");
        layout.Padding = rail ? new Thickness(AgentRailPadding) : agentCompact ? new Thickness(10, 14, 10, 12) : new Thickness(16, 14, 16, 12);
        layout.RowSpacing = rail ? 0 : 8;
        header.Visibility = rail ? Visibility.Collapsed : Visibility.Visible;
        AgentView<TextBlock>("OverviewTitle").Text = format == AgentOverviewFormat.Compact ? "Агент" : "Агент FlowVPN";
        library.Visibility = fresh.Visibility = format == AgentOverviewFormat.Full ? Visibility.Visible : Visibility.Collapsed;
        AgentView<StackPanel>("OverviewBody").Padding = rail ? new Thickness(0) : new Thickness(0, 0, 0, 4);
        AgentView<TextBlock>("OverviewCount").Visibility = rail ? Visibility.Collapsed : Visibility.Visible;
        entry.Style = (Style)agentPane.Resources[rail ? "SmallCommand" : "Starter"];
        entry.HorizontalAlignment = HorizontalAlignment.Stretch;
        entry.Height = rail ? AgentRailButtonHeight : double.NaN;
        AgentView<FontIcon>("OverviewEntryIcon").Visibility = rail ? Visibility.Visible : Visibility.Collapsed;
        var caption = AgentView<TextBlock>("OverviewEntryLabel");
        caption.Text = rail ? "Чат" : "Открыть чат";
        caption.Visibility = rail && !railCaption ? Visibility.Collapsed : Visibility.Visible;
        if (agentCompact)
            FillAgentOverview();
        if (moveFocus)
            entry.Focus(focusState == FocusState.Keyboard ? FocusState.Keyboard : FocusState.Programmatic);
    }

    static void SetAgentPaneCommand(Button button, string glyph, string action)
    {
        var icon = (FontIcon)button.Content;
        if (icon.Glyph != glyph)
            icon.Glyph = glyph;
        if (AutomationProperties.GetName(button) == action)
            return;
        AutomationProperties.SetName(button, action);
        ToolTipService.SetToolTip(button, action);
    }

    void ScrollToActiveChatTab()
    {
        if (!AgentChatIsVisible || activeTabScrollQueued)
            return;
        activeTabScrollQueued = DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            activeTabScrollQueued = false;
            if (!AgentChatIsVisible || currentConversation == null)
                return;
            var strip = AgentView<StackPanel>("ChatTabs");
            var scroll = AgentView<ScrollViewer>("TabScroller");
            scroll.UpdateLayout();
            var tab = strip.Children.OfType<Grid>().FirstOrDefault(t => Equals(t.Tag, currentConversation));
            if (tab == null || tab.ActualWidth == 0 || scroll.ViewportWidth <= 0)
                return;
            var start = tab.TransformToVisual(strip).TransformPoint(default).X;
            var end = start + tab.ActualWidth;
            if (start < scroll.HorizontalOffset)
                scroll.ChangeView(start, null, null, true);
            else if (end > scroll.HorizontalOffset + scroll.ViewportWidth)
                scroll.ChangeView(end - scroll.ViewportWidth, null, null, true);
        });
    }


    void RefreshAgentConversationNavigation()
    {
        if (agentPane == null || windowClosed)
            return;
        if (chatBody == null)
        {
            if (agentCompact)
                FillAgentOverview();
            return;
        }
        var tabs = AgentView<StackPanel>("ChatTabs");
        var open = OpenAgentConversations;
        var identity = open.Select(c => (c.Id, c.Title, c.Icon, c.Id == CurrentAgentConversationId)).ToArray();
        if (conversationNavigationKey == null || !conversationNavigationKey.SequenceEqual(identity))
        {
            conversationNavigationKey = identity;
            tabs.Children.Clear();
            foreach (var chat in open)
            {
                bool active = chat.Id == CurrentAgentConversationId;
                var tab = new Grid { Tag = chat.Id, ColumnSpacing = 1, CornerRadius = new CornerRadius(8), Padding = new Thickness(1) };
                tab.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                tab.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var pick = ChatLink(chat, () => ActivateSavedChat(chat.Id), 117);
                var close = ChatIconButton("\uE711", "Закрыть вкладку «" + chat.Title + "»", async () =>
                {
                    await CloseAgentConversation(chat.Id);
                    if (OpenAgentConversations.Count == 0)
                        await ShowAgentWorkspace(true);
                });
                close.MinWidth = 24;
                close.Width = 24;
                close.Height = 28;
                pick.ContextFlyout = ChatActionsMenu(chat);
                pick.KeyDown += async (_, args) =>
                {
                    if (args.Key != Windows.System.VirtualKey.F2)
                        return;
                    args.Handled = true;
                    await AgentUi(() => PromptChatTitle(chat.Id));
                };
                if (active)
                {
                    tab.Style = (Style)agentPane.Resources["ActiveChatTab"];
                    AutomationProperties.SetItemStatus(pick, "Текущий чат");
                }
                else
                    tab.Background = tabs.Background; // Keep the inactive tab's padding inside its own hit target.
                Grid.SetColumn(close, 1);
                tab.Children.Add(pick);
                tab.Children.Add(close);
                tabs.Children.Add(tab);
            }
            AgentView<ScrollViewer>("TabScroller").Visibility = open.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            ScrollToActiveChatTab();
        }
        if (agentCompact)
            FillAgentOverview();
        if (agentLibraryOpen)
            FillAgentLibrary();
    }

    async Task ActivateSavedChat(string id)
    {
        EnsureAgentChatBody();
        await OpenAgentConversation(id);
        if (CurrentAgentConversationId == id)
            await ShowAgentWorkspace(false);
    }

    async Task PromptChatTitle(string id)
    {
        if (!conversations.TryGetValue(id, out var chat) || !chat.CanRename)
            return;
        var input = new TextBox { MaxLength = 100, Header = "Название чата", Text = chat.Title };
        input.SelectAll();
        if (await Dialog("Переименовать чат", input, "Сохранить", fromAgentChat: true) == ContentDialogResult.Primary)
            RenameAgentConversation(id, input.Text);
    }

    MenuFlyout ChatActionsMenu(AgentConversationInfo chat)
    {
        var menu = Menu(true, ("Переименовать", () => PromptChatTitle(chat.Id)),
            ("Повторить подбор названия и значка", () => RetryAgentConversationMetadata(chat.Id)),
            ("Удалить чат", async () =>
            {
                await DeleteAgentConversation(chat.Id);
                if (OpenAgentConversations.Count == 0 && !agentLibraryOpen)
                    await ShowAgentWorkspace(true);
            }
        ));
        var rename = (MenuFlyoutItem)menu.Items[0];
        var retry = (MenuFlyoutItem)menu.Items[1];
        rename.IsEnabled = chat.CanRename;
        rename.Icon = new FontIcon { Glyph = "\uE70F", FontSize = 16 };
        retry.Icon = new FontIcon { Glyph = "\uE72C", FontSize = 16 };
        ((MenuFlyoutItem)menu.Items[2]).Icon = new FontIcon { Glyph = "\uE74D", FontSize = 16 };
        menu.Items.Insert(2, new MenuFlyoutSeparator());
        retry.Visibility = Visibility.Collapsed;
        menu.Opening += (_, _) =>
        {
            if (!conversations.TryGetValue(chat.Id, out var current))
                return;
            rename.IsEnabled = current.CanRename;
            rename.Text = current.CanRename ? "Переименовать" : conversationMetadata.ContainsKey(chat.Id)
                ? "Модель подбирает название и значок…" : current.MetadataAttempted
                ? "Название и значок пока не получены" : "Переименование после ответа модели";
            retry.Visibility = !current.CanRename && CanRetryConversationMetadata(chat.Id) ? Visibility.Visible : Visibility.Collapsed;
        };
        return menu;
    }

    Button ChatIconButton(string glyph, string name, Func<Task> action)
    {
        var button = new Button { Style = (Style)agentPane!.Resources["SmallCommand"], Content = new FontIcon { Glyph = glyph, FontSize = 13 } };
        AutomationProperties.SetName(button, name);
        ToolTipService.SetToolTip(button, name);
        button.Click += async (_, _) => await AgentUi(action);
        return button;
    }

    Button ChatLink(AgentConversationInfo chat, Func<Task> action, double maxTitleWidth = double.PositiveInfinity)
    {
        var label = new TextBlock
        {
            Text = chat.Title,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = maxTitleWidth,
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 13
        };
        var row = new Grid { ColumnSpacing = 7 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.Children.Add(new FontIcon { Glyph = chat.Icon, FontSize = 14 });
        Grid.SetColumn(label, 1);
        row.Children.Add(label);
        var button = new Button
        {
            Content = row,
            Style = (Style)agentPane!.Resources["SmallCommand"],
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(7, 2, 7, 2)
        };
        AutomationProperties.SetName(button, chat.Title);
        ToolTipService.SetToolTip(button, chat.Title);
        button.Click += async (_, _) => await AgentUi(action);
        return button;
    }

    static string CountNoun(long count, string singular, string few, string many)
    {
        long tail = count % 10;
        return count + " " + (count % 100 is >= 11 and <= 14 ? many : tail == 1 ? singular : tail is >= 2 and <= 4 ? few : many);
    }

    void FillAgentOverview()
    {
        var all = AllAgentConversations;
        var model = AgentView<TextBlock>("OverviewModel");
        model.Text = agentAccount == null ? "" : agentAccount.Name + (agentModel == null ? "" : " · " + agentModel.Name);
        ToolTipService.SetToolTip(model, model.Text.Length > 0 ? model.Text : null);
        model.Visibility = overviewAppearance?.ShowModel == true && model.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        string chats = CountNoun(all.Length, "чат", "чата", "чатов");
        string totals = chats + "  ·  " +
            CountNoun(archiveMessageCount, "сообщение", "сообщения", "сообщений");
        if (!conversationIndexLoaded)
            totals = chats = "Загрузка…";
        bool full = CurrentAgentOverviewFormat == AgentOverviewFormat.Full;
        var count = AgentView<TextBlock>("OverviewCount");
        count.Text = full ? totals : chats;
        ToolTipService.SetToolTip(count, totals);
        AutomationProperties.SetName(count, totals);
        AgentView<StackPanel>("OverviewRecentGroup").Visibility = full && all.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (!full)
            return;

        var recent = AgentView<StackPanel>("RecentChats");
        var latest = all.AsSpan(0, Math.Min(3, all.Length));
        bool unchanged = recentOverviewKey.Length == latest.Length;
        for (int i = 0; unchanged && i < latest.Length; i++)
            unchanged = recentOverviewKey[i] == (latest[i].Id, latest[i].Title, latest[i].Icon);
        if (unchanged)
            return;
        recentOverviewKey = all.Take(3).Select(c => (c.Id, c.Title, c.Icon)).ToArray();
        var focused = root.XamlRoot == null ? null : FocusManager.GetFocusedElement(root.XamlRoot) as Button;
        var previous = focused != null && recent.Children.Contains(focused) ? focused.Tag as string : null;
        var focusState = focused?.FocusState ?? FocusState.Unfocused;
        recent.Children.Clear();
        foreach (var chat in latest)
        {
            var link = ChatLink(chat, () => ActivateSavedChat(chat.Id));
            link.Tag = chat.Id;
            recent.Children.Add(link);
        }
        if (previous != null && !inTray && !dialogOpen)
        {
            var next = recent.Children.OfType<Button>().FirstOrDefault(b => Equals(b.Tag, previous)) ?? AgentView<Button>("ExpandOverview");
            next.Focus(focusState == FocusState.Keyboard ? FocusState.Keyboard : FocusState.Programmatic);
        }
    }

    void FillAgentLibrary()
    {
        if (!agentLibraryOpen || agentPane == null)
            return;
        var query = AgentView<TextBox>("FindChat").Text.Trim();
        var all = AllAgentConversations;
        var items = query.Length == 0 ? all : all.Where(c => c.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToArray();
        var notice = AgentView<TextBlock>("ChatStorageNotice");
        notice.Text = ConversationStorageNotice;
        notice.Visibility = notice.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        AgentView<ListView>("SavedChats").ItemsSource = items;
        var empty = AgentView<TextBlock>("LibraryEmpty");
        empty.Visibility = items.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        empty.Text = !conversationIndexLoaded ? "Загрузка истории…" :
            query.Length == 0 ? "Здесь появятся сохранённые чаты." : "Чатов с таким названием нет.";
    }

    void BindSavedChatRow(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.Item is not AgentConversationInfo chat)
            return;
        if (args.ItemContainer.ContentTemplateRoot is not Grid row)
        {
            if (args.Phase == 0)
                args.RegisterUpdateCallback(BindSavedChatRow);
            return;
        }
        row.Children.Clear();
        if (row.ColumnDefinitions.Count == 0)
        {
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        }
        var open = ChatLink(chat, () => ActivateSavedChat(chat.Id));
        var line = (Grid)open.Content;
        var name = (TextBlock)line.Children[1];
        var labels = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        line.Children.Remove(name);
        labels.Children.Add(name);
        var date = chat.UpdatedAt.ToLocalTime();
        string stamp = date.Date == DateTime.Today ? "Сегодня, " + date.ToString("HH:mm") : date.ToString("d MMM yyyy");
        labels.Children.Add(new TextBlock
        {
            Text = stamp + " · " + CountNoun(chat.MessageCount, "сообщение", "сообщения", "сообщений"),
            FontSize = 12,
            Opacity = .72,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        Grid.SetColumn(labels, 1);
        line.Children.Add(labels);
        open.Height = 52;
        open.ContextFlyout = ChatActionsMenu(chat);
        var more = new Button { Style = (Style)agentPane!.Resources["SmallCommand"], Content = new FontIcon { Glyph = "\uE712", FontSize = 16 }, Flyout = ChatActionsMenu(chat) };
        string title = "Действия с чатом «" + chat.Title + "»";
        AutomationProperties.SetName(more, title);
        ToolTipService.SetToolTip(more, title);
        Grid.SetColumn(more, 1);
        row.Children.Add(open);
        row.Children.Add(more);
    }
}
