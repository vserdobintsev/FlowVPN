using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;

namespace FlowVPN;

internal sealed partial class FluentWindow
{
    readonly Lazy<AgentCatalog> agentCatalog = new(() => new AgentCatalog());
    AgentCatalog AgentModels => agentCatalog.Value;
    Button agentToggle = null!;
    readonly ColumnDefinition agentColumn = new() { Width = new GridLength(0) };
    Border? agentPane;
    Border? agentScrim;
    WeakReference<Control>? agentReturnFocus;
    const double MinAgentOverviewColumn = 64;
    const double MaxAgentOverviewColumn = 376;
    const double AgentOverviewMargin = 8;
    const double AgentRailPadding = 4;
    const double AgentRailButtonHeight = 44;
    const double AgentRailInset = 1 + AgentRailPadding; // Includes the frame's one-DIP border.
    // Park the page and labelled sidebar at comfortable widths while the agent gains space.
    const double OverviewPageWidth = 864;
    const double OverviewWorkspaceWidth = 304 + OverviewPageWidth;
    const double MinAgentOverviewWindow = OverviewWorkspaceWidth + MinAgentOverviewColumn;
    bool AgentOverviewLayout => settings.AgentEnabled && !AgentPresentsExpanded;
    // Before a standalone card fits, let the header action use every extra DIP.
    double AgentShortcutSpace => agentInitialized && AgentOverviewLayout && root.ActualWidth < MinAgentOverviewWindow
        ? Math.Max(0, root.ActualWidth - OverviewWorkspaceWidth) : 0;
    Grid agentShortcutHeader = null!;
    readonly TranslateTransform agentShortcutOffset = new();
    double lastShortcutSpace = -1;
    bool agentInitialized, catalogChecking, agentEnabledChecked;
    DateTimeOffset nextAgentCatalog;
    CancellationTokenSource? agentModuleLifetime;
    readonly SemaphoreSlim agentRefreshGate = new(1);
    AgentAccount? agentAccount;
    AgentModel? agentModel;
    CancellationTokenSource? agentRun;
    string agentStatus = "";

    Grid? chatBody;
    T AgentView<T>(string name) where T : FrameworkElement =>
        (T)(agentPane!.FindName(name) ?? chatBody?.FindName(name) ??
            throw new InvalidOperationException($"Элемент чата {name} не загружен."));

    void HookAgent()
    {
        agentToggle = C<Button>("AgentToggle");
        agentShortcutHeader = C<Grid>("WorkspaceHeader");
        agentToggle.RenderTransform = agentShortcutOffset;
        agentShortcutHeader.SizeChanged += (_, _) => AlignAgentShortcutHeight();
        root.ColumnDefinitions.Add(agentColumn);
        root.KeyDown += (_, args) =>
        {
            if (args.Key == Windows.System.VirtualKey.Escape && CancelAgentPaneResize())
            {
                args.Handled = true;
                return;
            }
            if (args.Key == Windows.System.VirtualKey.Escape && !dialogOpen && agentLibraryOpen && agentPane?.Visibility == Visibility.Visible)
            {
                args.Handled = true;
                _ = AgentUi(() => ShowAgentWorkspace(false));
                return;
            }
            if (args.Key != Windows.System.VirtualKey.Escape || dialogOpen || agentScrim?.Visibility != Visibility.Visible)
                return;
            args.Handled = true;
            _ = AgentUi(() => SetAgentPane(false));
        };
        agentToggle.Click += async (_, _) => await AgentUi(() => SetAgentPane(!AgentWantsExpanded));
        AgentAccounts.Changed += AgentAccountChanged;
        AppWindow.Changed += AgentWindowChanged;
        agentInitialized = true;
        AgentSettingsChanged();
    }

    void AgentWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidPresenterChange && sender.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized })
            FinishAgentPaneTransition();
        if (!windowClosed && args.DidVisibilityChange && !sender.IsVisible)
        {
            FinishAgentPaneInteraction();
            FinishAgentPaneTransition();
            ResetAgentOverviewMotion();
        }
        if (!windowClosed && settings.AgentEnabled && (args.DidPresenterChange || args.DidSizeChange))
            Responsive();
    }

    void AgentSettingsChanged()
    {
        if (!agentInitialized || windowClosed)
            return;
        UpdateConnectionDemand();
        if (agentEnabledChecked != settings.AgentEnabled)
        {
            agentEnabledChecked = settings.AgentEnabled;
            agentModuleLifetime?.Cancel();
            agentModuleLifetime?.Dispose();
            agentModuleLifetime = settings.AgentEnabled ? CancellationTokenSource.CreateLinkedTokenSource(windowLifetime.Token) : null;
            if (settings.AgentEnabled)
            {
                nextAgentCatalog = default;
                ScheduleAgentCatalog();
            }
            else
            {
                FinishAgentPaneTransition();
                agentConnections.Clear();
                activeAgentDialog?.Hide();
                FinishAgentPaneInteraction();
                agentPaneResizeThumb = null;
                DismissAgentPermission();
                FlushAgentConversation();
                agentRun?.Cancel();
                ClearAgentConversation();
                agentAccount = null;
                agentModel = null;
                if (agentPane != null)
                {
                    root.Children.Remove(agentPane);
                    agentPane = null;
                    chatBody = null;
                }
                if (agentScrim != null)
                {
                    root.Children.Remove(agentScrim);
                    agentScrim = null;
                }
                agentReturnFocus = null;
                agentLibraryOpen = false;
                conversationNavigationKey = null;
            }
        }
        Responsive();
    }

    void AgentAccountChanged(string id)
    {
        agentConnections.Clear();
        void Update()
        {
            if (!settings.AgentEnabled || windowClosed)
                return;
            var current = AgentAccounts.List(true).FirstOrDefault(a => a.Id == id);
            if (agentAccount?.Id == id && agentAccount.SameDestination(current))
            {
                // A tabless editor adopts its model on the first keystroke. Refresh only an inherited choice.
                if (currentConversation == null && agentSelectionFromDefault && agentAccount.ModelId != current!.ModelId &&
                    !agentContextNeedsReview && EmptyAgentEditor())
                {
                    ApplyDefaultAgentSelection();
                    RenderAgentControls();
                    RefreshAgentConversationNavigation();
                    return;
                }
                agentAccount = current;
                if (current!.SameDestination(contextAccount))
                    contextAccount = current;
                SaveCurrentConversation();
                RenderAgentControls();
                return;
            }
            CancelAgentConversationMetadata(id);
            if ((conversationViewLoaded || currentConversation == null) && EmptyAgentEditor() && !agentContextNeedsReview &&
                (agentAccount == null || agentSelectionFromDefault || agentAccount.Id == id))
            {
                ApplyDefaultAgentSelection();
                SaveCurrentConversation();
                RenderAgentControls();
                RefreshAgentConversationNavigation();
                return;
            }
            if (contextAccount?.Id == id)
                agentContextNeedsReview = true;
            if (agentAccount?.Id != id)
                return;
            agentRun?.Cancel();
            agentPaused = true;
            agentStatus = "Подключение изменено. Выберите подключение, чтобы продолжить.";
            bool retainModel = current != null && agentAccount.ProviderId == current.ProviderId && agentAccount.BaseUrl == current.BaseUrl;
            agentAccount = retainModel ? current : null;
            if (!retainModel)
                agentModel = null;
            if (retainModel && agentQueue.Count == 0 && agentRun == null)
            {
                agentPaused = false;
                agentStatus = "";
            }
            agentSelectionFromDefault = false;
            SaveCurrentConversation();
            RenderAgentControls();
        }
        if (DispatcherQueue.HasThreadAccess)
            Update();
        else
            DispatcherQueue.TryEnqueue(Update);
    }

    async void ScheduleAgentCatalog()
    {
        if (agentModuleLifetime == null || windowClosed || catalogChecking || DateTimeOffset.UtcNow < nextAgentCatalog || Entry.Preview || Entry.ReleaseUiTest)
            return;
        catalogChecking = true;
        var token = agentModuleLifetime.Token;
        nextAgentCatalog = DateTimeOffset.UtcNow.AddHours(1);
        try
        {
            await Task.Run(() => AgentModels.RefreshAsync(token), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { ReportBackgroundError("agent-catalog", error); }
        finally { catalogChecking = false; }
    }

    bool? agentLayoutExpanded;
    bool AgentWantsExpanded => settings.AgentPaneOpen == true && !settings.AgentPaneCompact;
    bool AgentPresentsExpanded => settings.AgentEnabled && (agentLayoutExpanded ?? AgentWantsExpanded);

    Task SetAgentPane(bool open)
    {
        if (windowClosed || !settings.AgentEnabled)
            return Task.CompletedTask;
        bool wasOpen = AgentWantsExpanded;
        if (wasOpen == open)
        {
            if (agentTransition != null)
                return agentTransition.Done.Task;
            Responsive();
            if (open)
                FocusAgentEditor();
            return Task.CompletedTask;
        }

        bool? previous = settings.AgentPaneOpen;
        bool previousCompact = settings.AgentPaneCompact;
        settings.AgentPaneOpen = open;
        settings.AgentPaneCompact = false;
        try
        {
            Store.Save(settings);
        }
        catch { settings.AgentPaneOpen = previous; settings.AgentPaneCompact = previousCompact; throw; }

        if (!open)
        {
            FinishAgentPaneInteraction();
            activeAgentDialog?.Hide();
            DismissAgentPermission();
        }
        else if (agentTransition == null)
            RememberAgentFocus();

        if (agentTransition is { } running)
        {
            running.AimAt(open);
            if (open)
                FocusAgentEditor();
            return running.Done.Task;
        }
        if (CanAnimateAgentPane())
            return StartAgentPaneTransition(open);
        SettleAgentPane();
        return Task.CompletedTask;
    }

    void FocusAgentEditor()
    {
        if (agentLibraryOpen || inTray || agentPane == null || !AppWindow.IsVisible)
            return;
        AgentView<TextBox>("Input").Focus(FocusState.Programmatic);
        ScrollToActiveChatTab();
    }

    void SettleAgentPane(bool focusEditor = true, bool restoreFocus = true)
    {
        agentLayoutExpanded = null;
        if (windowClosed || !settings.AgentEnabled)
            return;
        if (!AgentWantsExpanded)
            agentLibraryOpen = false;
        Responsive();
        if (inTray || !AppWindow.IsVisible)
        {
            if (!AgentWantsExpanded)
                agentReturnFocus = null;
            return;
        }
        if (AgentWantsExpanded)
        {
            if (focusEditor)
                FocusAgentEditor();
        }
        else
        {
            if (restoreFocus && agentCompact)
                AgentView<Button>("ExpandOverview").Focus(FocusState.Programmatic);
            else if (restoreFocus && (agentReturnFocus == null || !agentReturnFocus.TryGetTarget(out var former) ||
                former.XamlRoot != root.XamlRoot || !former.IsEnabled || !former.Focus(FocusState.Programmatic)))
                agentToggle.Focus(FocusState.Programmatic);
            agentReturnFocus = null;
        }
    }

    bool FocusInsideAgentPane()
    {
        if (root.XamlRoot == null || agentPane == null)
            return false;
        for (var item = FocusManager.GetFocusedElement(root.XamlRoot) as DependencyObject; item != null; item = VisualTreeHelper.GetParent(item))
            if (ReferenceEquals(item, agentPane))
                return true;
        return false;
    }

    bool RememberAgentFocus()
    {
        if (root.XamlRoot == null || FocusInsideAgentPane())
            return false;
        if (FocusManager.GetFocusedElement(root.XamlRoot) is Control control)
            agentReturnFocus = new(control);
        return true;
    }

    double LayoutAgentPane()
    {
        if (!agentInitialized)
            return 0;
        // Use the viewport, never the measured card, so resizing in either direction gives the same layout.
        double overviewWidth = Math.Clamp(root.ActualWidth - OverviewWorkspaceWidth, 0, MaxAgentOverviewColumn);
        bool hasOverviewSpace = root.ActualWidth >= MinAgentOverviewWindow;
        bool expanded = AgentPresentsExpanded;
        bool overview = settings.AgentEnabled && hasOverviewSpace && !expanded;
        bool open = expanded || overview;
        bool focusToggle = agentCompact && !open && settings.AgentEnabled && FocusInsideAgentPane();
        bool focusOverview = overview && agentToggle.FocusState != FocusState.Unfocused;
        agentCompact = overview;
        agentToggle.Visibility = settings.AgentEnabled && !hasOverviewSpace ? Visibility.Visible : Visibility.Collapsed;
        if (agentToggle.Visibility == Visibility.Visible)
            SetAgentPaneCommand(agentToggle, expanded ? "\uE76B" : "\uE8BD", expanded ? "Скрыть панель чата" : "Открыть чат с агентом");
        if (open && agentPane == null)
            LoadAgentPane();
        if (expanded && agentPane != null)
            EnsureAgentChatBody();
        var bounds = AgentPaneBounds(root.ActualWidth);
        bool dock = open && bounds.Dock;
        double width = overview ? overviewWidth : expanded ? EffectiveAgentPaneWidth() : 0;
        double reserved = overview
            ? Math.Max(overviewWidth, root.ActualWidth - MaxSidebarWidth - WorkspaceContentWidth)
            : dock ? width : 0;
        if (Math.Abs(agentColumn.Width.Value - reserved) > .5)
            agentColumn.Width = new GridLength(reserved);
        if (agentPane == null || agentScrim == null)
        {
            UpdateAgentOverviewMotion(expanded, overview);
            return reserved;
        }
        bool overlay = open && !dock;
        bool enteringOverlay = overlay && agentScrim.Visibility != Visibility.Visible;
        agentPane.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        agentScrim.Visibility = overlay ? Visibility.Visible : Visibility.Collapsed;
        if (open)
        {
            Grid.SetColumn(agentPane, dock ? 2 : 0);
            Grid.SetColumnSpan(agentPane, dock ? 1 : 3);
            agentPane.HorizontalAlignment = overview ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            agentPane.Width = agentCompact ? Math.Max(0, width - AgentOverviewMargin) : width;
            UpdateAgentPaneResize(bounds.Min, bounds.Max, width);
            agentPane.TabFocusNavigation = overlay ? KeyboardNavigationMode.Cycle : KeyboardNavigationMode.Local;
            if (!agentCompact && !agentLibraryOpen && !conversationViewLoaded && conversationLoader == null)
                _ = AgentUi(LoadAgentConversations);
            ArrangeAgentWorkspace(hasOverviewSpace);
            if (focusOverview && !measuringAgentOverview && !inTray && !dialogOpen)
                AgentView<Button>("ExpandOverview").Focus(FocusState.Programmatic);
            if (enteringOverlay && !inTray && !dialogOpen && RememberAgentFocus())
            {
                Control focus = agentLibraryOpen ? AgentView<TextBox>("FindChat") : AgentView<TextBox>("Input");
                focus.Focus(FocusState.Programmatic);
            }
        }
        else
        {
            DismissAgentPermission();
            if (focusToggle && !measuringAgentOverview && !inTray && !dialogOpen)
                agentToggle.Focus(FocusState.Programmatic);
        }
        if (!measuringAgentOverview)
            updateAgentStreamVisibility?.Invoke();
        UpdateAgentOverviewMotion(expanded, overview);
        return reserved;
    }

    void ArrangeAgentShortcut(double space, double contentInset)
    {
        if (!agentInitialized || space == lastShortcutSpace)
            return;
        lastShortcutSpace = space;
        var icon = (FontIcon)agentToggle.Content;
        if (space <= 0)
        {
            agentShortcutHeader.Margin = agentToggle.Margin = new Thickness(0);
            agentToggle.ClearValue(FrameworkElement.WidthProperty);
            agentToggle.ClearValue(FrameworkElement.HeightProperty);
            agentToggle.ClearValue(FrameworkElement.StyleProperty);
            agentToggle.ClearValue(Control.CornerRadiusProperty);
            icon.ClearValue(FrameworkElement.StyleProperty);
            icon.FontSize = 16;
            agentShortcutOffset.Y = 0;
            return;
        }
        double fraction = space / MinAgentOverviewColumn;
        const double frameWidth = MinAgentOverviewColumn - AgentOverviewMargin;
        const double frameHeight = AgentRailButtonHeight + 2 * AgentRailInset;
        double travel = space + (contentInset - AgentOverviewMargin) * fraction;
        double width = 40 + (frameWidth - 40) * fraction;
        agentShortcutHeader.Margin = new Thickness(0, 0, -travel, 0);
        // The badge comes to rest at the edge of the page even as the shortcut travels past it.
        // Let the growing frame extend into the header padding without increasing the header row height.
        double bleed = -AgentRailInset * fraction;
        agentToggle.Margin = new Thickness(Math.Max(0, travel - width - 8), bleed, 0, bleed);
        agentToggle.Style = (Style)root.Resources["AgentShortcutFrame"];
        agentToggle.CornerRadius = new CornerRadius(4 + 8 * fraction);
        agentToggle.Width = width;
        agentToggle.Height = 32 + (frameHeight - 32) * fraction;
        icon.Style = (Style)root.Resources["AgentShortcutAccent"];
        icon.FontSize = 16 + 3 * fraction;
        AlignAgentShortcutHeight();
    }

    void AlignAgentShortcutHeight()
    {
        if (lastShortcutSpace <= 0)
            return;
        double headerCentre = C<Grid>("MainArea").Padding.Top + agentShortcutHeader.ActualHeight / 2;
        double railCentre = AgentOverviewMargin + AgentRailInset + AgentRailButtonHeight / 2;
        agentShortcutOffset.Y = (railCentre - headerCentre) * lastShortcutSpace / MinAgentOverviewColumn;
    }

    void LoadAgentPane()
    {
        using var stream = typeof(AgentProviderClient).Assembly.GetManifestResourceStream("FlowVPN.AgentPane.xml")!;
        using var reader = new StreamReader(stream);
        agentPane = (Border)XamlReader.Load(reader.ReadToEnd());
        agentScrim = (Border)XamlReader.Load("""
            <Border xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                Background="{ThemeResource SmokeFillColorDefaultBrush}" Visibility="Collapsed" />
            """);
        Grid.SetColumnSpan(agentScrim, 3);
        Grid.SetRowSpan(agentScrim, 2);
        agentScrim.Tapped += (_, args) =>
        {
            args.Handled = true;
            _ = AgentUi(() => SetAgentPane(false));
        };
        root.Children.Add(agentScrim);
        agentPane.HorizontalAlignment = HorizontalAlignment.Right;
        Grid.SetRowSpan(agentPane, 2);
        root.Children.Add(agentPane);
        HookAgentPaneResize();
        HookAgentWorkspace();
        // Prepare only the controls on intent. Opening the archive still requires a click.
        agentPane.PointerEntered += (_, _) => PrepareAgentEditor();
        agentPane.GotFocus += (_, _) => PrepareAgentEditor();
#if FLOWVPN_AGENT_DEV
        if (Entry.AgentLab)
            SelectAgentLabAccount();
#endif
        StartConversationIndex();
    }

    void PrepareAgentEditor()
    {
        if (agentCompact && chatBody == null && !windowClosed && !engine.WindowHidden)
            EnsureAgentChatBody();
    }

    void EnsureAgentChatBody()
    {
        if (chatBody != null || agentPane == null)
            return;
        var container = AgentView<Grid>("ChatWorkspace");
        chatBody = (Grid)((DataTemplate)container.Resources["ChatBodyTemplate"]).LoadContent();
        container.Children.Add(chatBody);
        BindAgentButton("Model", ChooseAgentModel);
        BindAgentButton("Attach", PickAgentAttachment);
        void Starter(string name, string prompt) => BindAgentButton(name, () =>
        {
            if (!CanDispatchChat)
                return Task.CompletedTask;
            var input = AgentView<TextBox>("Input");
            if (string.IsNullOrWhiteSpace(input.Text))
                input.Text = prompt;
            input.Focus(FocusState.Programmatic);
            input.SelectionStart = input.Text.Length;
            return Task.CompletedTask;
        });
        Starter("SuggestRules", "Какие приложения идут через VPN в выбранном профиле? Проверь, совпадают ли сохранённые правила с активными.");
        Starter("SuggestTraffic", "Покажи статистику трафика за последние пять минут и объясни, за какой период есть данные.");
        BindAgentButton("Enqueue", SubmitAgentMessage);
        BindAgentButton("Send", () =>
        {
            if (agentRun == null)
                return SubmitAgentMessage();
            agentPaused = true;
            agentRun.Cancel();
            return Task.CompletedTask;
        });
        HookAgentTabs();
        HookAgentPermissions();
        RefreshAgentConversationNavigation();
        AgentView<HyperlinkButton>("Plan").NavigateUri = new Uri("https://chatgpt.com/settings/usage");
        var composer = AgentView<TextBox>("Input");
        HookAgentPaste(composer);
        composer.TextChanged += (_, _) => UpdateAgentSend();
        bool composingText = false;
        composer.TextCompositionStarted += (_, _) => composingText = true;
        composer.TextCompositionEnded += (_, _) => composingText = false;
        composer.LostFocus += (_, _) => composingText = false;
        // A multiline TextBox consumes Enter during KeyDown. Intercept it before the native edit.
        composer.PreviewKeyDown += (_, args) =>
        {
            if (args.Key != Windows.System.VirtualKey.Enter)
                return;
            bool shift = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Shift)
                .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
            if (HandleAgentComposerEnter(shift, composingText, args.KeyStatus.WasKeyDown))
                args.Handled = true;
        };
        RenderAgentControls();
#if FLOWVPN_AGENT_DEV
        if (Entry.AgentLab)
            InstallAgentLab();
#endif
    }

    bool HandleAgentComposerEnter(bool shift, bool composing, bool repeated)
    {
        if (shift || composing)
            return false;
        if (!repeated)
            _ = AgentUi(SubmitAgentMessage);
        return true;
    }

    static TextBlock AgentLabel(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };

    void BindAgentButton(string name, Func<Task> action) =>
        AgentView<Button>(name).Click += async (_, _) => await AgentUi(action);

    static Button AgentButton(string label, Action click)
    {
        var button = new Button { Content = label };
        button.Click += (_, _) => click();
        return button;
    }

    async Task AgentUi(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            if (!windowClosed && agentPane != null)
            {
                agentStatus = e is InvalidOperationException or InvalidDataException or AgentProviderException ? e.Message : "Не удалось выполнить действие. Попробуйте ещё раз.";
                RenderAgentControls();
            }
        }
    }

    sealed class AgentRouteUnavailableException(string message) : InvalidOperationException(message);

    CancellationToken AgentRouteToken(string? vpnProfileId)
    {
        if (string.IsNullOrEmpty(vpnProfileId))
            return CancellationToken.None;
        if (!engine.Running || engine.ActiveProfileId != vpnProfileId || engine.Proxy == null || engine.SessionToken.IsCancellationRequested)
        {
            var profile = settings.Profiles.FirstOrDefault(p => p.Id == vpnProfileId);
            string reason = profile == null ? "VPN-профиль для этого ИИ-подключения удалён."
                : Entry.Preview ? "Для этого подключения выбран профиль «" + profile.Name + "». В режиме предпросмотра VPN выключен."
                : "Для отправки подключите VPN-профиль «" + profile.Name + "» или измените маршрут.";
            throw new AgentRouteUnavailableException(reason);
        }
        return engine.SessionToken;
    }

    readonly AgentConnectionPool agentConnections = new();

    HttpClient CreateAgentHttpClient(string? vpnProfileId, AgentAccount? owner = null)
    {
        var route = AgentRouteToken(vpnProfileId);
        route.ThrowIfCancellationRequested();
#if FLOWVPN_AGENT_DEV
        if (Entry.ReleaseUiTest && agentTestTransport != null)
            return new HttpClient(agentTestTransport, disposeHandler: false);
        if (Entry.AgentLab)
            return new HttpClient(agentLabTransport.Value, disposeHandler: false);
#endif
        if (owner != null && owner.VpnProfileId == vpnProfileId && owner.Enabled && owner.CredentialRevision.Length > 0)
            return agentConnections.Rent(owner, route, () => CreateAgentHandler(vpnProfileId));
        return new HttpClient(CreateAgentHandler(vpnProfileId)) { Timeout = TimeSpan.FromMinutes(5) };
    }

    SocketsHttpHandler CreateAgentHandler(string? vpnProfileId)
    {
        var handler = string.IsNullOrEmpty(vpnProfileId)
            ? new SocketsHttpHandler { AllowAutoRedirect = false }
            : engine.Proxy?.CreateAgentHandler() ?? throw new AgentRouteUnavailableException("VPN отключён.");
        handler.UseCookies = false;
        handler.ConnectTimeout = TimeSpan.FromSeconds(15);
        handler.MaxResponseHeadersLength = 32;
        return handler;
    }

    async Task<string> AgentBearer(AgentAccount account, HttpClient http, CancellationToken token)
    {
        if (!account.SameDestination(AgentAccounts.GetAccount(account.Id)))
            throw new InvalidOperationException("Подключение изменено.");
        if (account.ProviderId != "chatgpt")
        {
            AgentAccounts.ApplyEnvironmentHeaders(account, http);
            return AgentAccounts.GetKey(account);
        }
        await agentRefreshGate.WaitAsync(token);
        try
        {
            string saved = AgentAccounts.GetOAuthCredential(account);
            var session = ChatGptSession.Parse(saved);
            if (session.ExpiresAt < DateTimeOffset.UtcNow.AddMinutes(2))
            {
                session = await ChatGptSessionClient.RefreshAsync(http, session, token);
                AgentAccounts.SetOAuthCredential(account.Id, session.Serialize(), saved);
            }
            token.ThrowIfCancellationRequested();
            if (!account.SameDestination(AgentAccounts.GetAccount(account.Id)))
                throw new InvalidOperationException("Подключение изменено.");
            if (!session.CanUsePlan)
                throw new InvalidOperationException("Разрешите использование плана в настройках подключения ChatGPT.");
            return session.AccessToken;
        }
        finally { agentRefreshGate.Release(); }
    }

    void DisposeAgent()
    {
        agentConnections.Clear();
        FinishAgentPaneTransition();
        ResetAgentOverviewMotion();
        activeAgentDialog?.Hide();
        FinishAgentPaneInteraction();
        DismissAgentPermission();
        FlushAgentConversation();
        AgentAccounts.Changed -= AgentAccountChanged;
        AppWindow.Changed -= AgentWindowChanged;
        agentRun?.Cancel();
        agentModuleLifetime?.Cancel();
        agentModuleLifetime?.Dispose();
    }
}
