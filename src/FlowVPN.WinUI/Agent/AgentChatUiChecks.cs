#if !FLOWVPN_PACKAGE
using System.Net;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace FlowVPN;

internal sealed partial class FluentWindow
{
    HttpMessageHandler? agentTestTransport;
    sealed class AgentChatFixture : HttpMessageHandler
    {
        public TaskCompletionSource Arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Hold;
        public bool Quota;
        public int Requests;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri?.Host != "flowvpn-agent.invalid" ||
                request.Headers.Authorization?.Parameter != "public-test-credential")
                throw new InvalidOperationException("Unexpected test destination.");
            if (request.Content != null && (await request.Content.ReadAsStringAsync(cancellationToken)).Contains(ConversationMetadataTask, StringComparison.Ordinal))
                return AgentLabTransport.MetadataReply(false);
            Requests++;
            Arrived.TrySetResult();
            if (Hold)
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            if (Quota)
                return new(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("""{"error":{"code":"insufficient_quota"}}""")
                };
            const string stream = "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"fixture response\"},\"finish_reason\":null}]}\n\n" +
                "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(stream, Encoding.UTF8, "text/event-stream")
            };
        }
    }

    async Task CheckAgentChat(Action<bool, string> check)
    {
        bool enabled = settings.AgentEnabled;
        bool? opened = settings.AgentPaneOpen;
        var priorTheme = root.RequestedTheme;
        async Task CaptureThemes(string state, bool wholeWindow = false)
        {
            Directory.CreateDirectory(Path.Combine(Store.Root, "design-preview"));
            foreach (var appearance in new[] { ElementTheme.Light, ElementTheme.Dark })
            {
                root.RequestedTheme = appearance;
                root.UpdateLayout();
                await Task.Delay(180);
                await CaptureElement(wholeWindow ? root : agentPane!, "agent-" + state + "-" + appearance.ToString().ToLowerInvariant());
            }
        }
        AgentAccount? fixture = null;
        using var handler = new AgentChatFixture { Hold = true };
        try
        {
            settings.AgentEnabled = true;
            settings.AgentPaneOpen = true;
            AgentSettingsChanged();
            root.UpdateLayout();
            check(agentPane?.Visibility == Visibility.Visible && AgentView<TextBox>("Input").ActualWidth > 0, "The optional agent pane loads its real module layout");
            await CaptureThemes("welcome");
            check(!engine.Running, "Agent chat fixture has no VPN session");
            bool blocked = false;
            try
            {
                using var unreachable = CreateAgentHttpClient("missing-profile");
            }
            catch (InvalidOperationException) { blocked = true; }
            check(blocked, "A required VPN profile prevents all provider requests when the tunnel is unavailable");
            fixture = AgentAccounts.Save(new("", "custom", "Проверка чата", "https://flowvpn-agent.invalid/v1", true, null), "public-test-credential");
            agentAccount = contextAccount = fixture;
            agentModel = new("fixture", "Тестовая модель", fixture.BaseUrl, true, false, "chat-completions");
            agentTestTransport = handler;
            await CheckAgentComposerKeys(check);
            AgentView<TextBox>("Input").Text = "Какие правила действуют?";
            var running = SubmitAgentMessage();
            await handler.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            AgentView<TextBox>("Input").Text = "Второй вопрос";
            await SubmitAgentMessage();
            check(agentRun != null && agentQueue.Count == 1 && AgentView<Button>("Send").Content.ToString() == "Стоп",
                "The chat streams one request while new input remains queued and cancellable");
            agentPaused = true;
            agentRun!.Cancel();
            await running.WaitAsync(TimeSpan.FromSeconds(5));
            check(agentPaused && agentQueue.Count == 1 && handler.Requests == 1, "Stop keeps queued messages paused");
            handler.Hold = false;
            handler.Quota = true;
            await ResumeAgentQueue();
            check(agentFailure && agentPaused && agentQueue.Count == 1 && handler.Requests == 2, "Quota failure preserves one retryable draft");
            await CaptureThemes("quota");
            handler.Quota = false;
            await ResumeAgentQueue();
            check(agentTurns.Count == 2 && agentQueue.Count == 0 && agentTurns.Last().Text == "fixture response",
                "An explicit retry completes on the original connection without duplicate history");
            await CaptureThemes("conversation", wholeWindow: true);
            await CheckAgentPaneResizing(check);
            ClearAgentConversation();
            check(contextAccount == agentAccount && agentTurns.Count == 0, "Starting a fresh chat keeps its binding to the current account");
            handler.Hold = true;
            handler.Arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
            AgentView<TextBox>("Input").Text = "Ещё вопрос";
            running = SubmitAgentMessage();
            await handler.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            AgentAccounts.SetEnabled(fixture.Id, false);
            await running.WaitAsync(TimeSpan.FromSeconds(5));
            check(agentPaused && agentAccount == null && agentQueue.Count == 1 &&
                AgentAccounts.List(true).All(a => a.Id != fixture.Id), "Disabling an account cancels the in-flight request and preserves the draft");
            Directory.CreateDirectory(Path.Combine(Store.Root, "design-preview"));
            await CaptureElement(agentPane!, "agent-chat");
        }
        finally
        {
            agentRun?.Cancel();
            agentTestTransport = null;
            if (fixture != null)
                AgentAccounts.Delete(fixture.Id);
            ClearAgentConversation();
            settings.AgentPaneOpen = opened;
            settings.AgentEnabled = enabled;
            root.RequestedTheme = priorTheme;
            AgentSettingsChanged();
            Store.Save(settings);
        }
    }

    async Task CheckAgentPaneResizing(Action<bool, string> check)
    {
        var presenter = AppWindow.Presenter as Microsoft.UI.Windowing.OverlappedPresenter;
        bool maximized = presenter?.State == Microsoft.UI.Windowing.OverlappedPresenterState.Maximized;
        if (maximized)
        {
            presenter!.Restore();
            await Task.Delay(200);
        }
        var originalSize = AppWindow.Size;
        var oldTheme = root.RequestedTheme;
        int originalPage = page;
        var host = agentPane!;
        var editor = AgentView<TextBox>("Input");
        string originalText = editor.Text;
        var history = agentTurns.ToArray();
        double scale = root.XamlRoot.RasterizationScale;
        int chrome = originalSize.Width - (int)Math.Round(root.ActualWidth * scale);
        async Task Resize(int width)
        {
            AppWindow.Resize(new((int)Math.Round(width * scale) + chrome, originalSize.Height));
            for (int n = 0; n < 100 && Math.Abs(root.ActualWidth - width) > 2; n++)
                await Task.Delay(20);
            root.UpdateLayout();
            Responsive();
            root.UpdateLayout();
            check(Math.Abs(root.ActualWidth - width) <= 2, "The window reached the requested " + width + "-DIP client width");
        }
        void CheckDock(string mode)
        {
            var scroll = C<ScrollViewer>("MainScroll");
            var main = C<Grid>("MainArea");
            var status = C<StackPanel>("OperationStatusPanel");
            var chatBounds = VisualBounds(host, root);
            var scrollBounds = VisualBounds(scroll, root);
            var pageBounds = VisualBounds(main, root);
            check(Grid.GetColumn(host) == 2 && Grid.GetColumnSpan(host) == 1 && Grid.GetColumn(scroll) == 1 &&
                Grid.GetColumn(status) == 1 && agentScrim?.Visibility == Visibility.Collapsed &&
                Math.Abs(chatBounds.Top - scrollBounds.Top) < 1 && Math.Abs(chatBounds.Right - root.ActualWidth) < 1 &&
                Math.Abs(scrollBounds.Right - chatBounds.Left) < 1 && pageBounds.Right <= chatBounds.Left + 1 &&
                status.Margin.Left + status.Width <= scrollBounds.Width + 1 &&
                (status.Visibility != Visibility.Visible || VisualBounds(status, root).Right <= chatBounds.Left + 1) &&
                main.ActualWidth >= 619 && Math.Abs(agentColumn.ActualWidth - host.ActualWidth) < 1,
                "Page viewport and agent occupy adjacent, non-overlapping columns in the " + mode + " window");
        }
        try
        {
            SelectPage(0);
            editor.Text = "Черновик после изменения ширины окна";
            await SetAgentPane(false);
            agentToggle.Focus(FocusState.Programmatic);
            await SetAgentPane(true);
            root.RequestedTheme = ElementTheme.Light;
            await Resize(1160);
            CheckDock("normal");
            check(compact && C<ColumnDefinition>("SidebarColumn").ActualWidth == 80, "A normal window docks chat beside the compact navigation rail");
            await CaptureElement(root, "agent-layout-normal");

            await Resize(1450);
            CheckDock("wide");
            await CaptureElement(root, "agent-layout-wide");

            await Resize(860);
            var scrim = agentScrim!;
            var scrimBounds = VisualBounds(scrim, root);
            var chat = VisualBounds(host, root);
            check(scrim.Visibility == Visibility.Visible && agentColumn.ActualWidth < 1 && Grid.GetColumnSpan(host) == 3 &&
                Math.Abs(scrimBounds.Width - root.ActualWidth) < 1 && Math.Abs(scrimBounds.Height - root.ActualHeight) < 1 &&
                chat.Left > 0 && Math.Abs(chat.Right - root.ActualWidth) < 1 && host.TabFocusNavigation == KeyboardNavigationMode.Cycle,
                "The narrow chat overlays a full-window dismiss layer without reserving an empty column");
            await CaptureElement(root, "agent-layout-overlay");
            await SetAgentPane(false);
            root.UpdateLayout();
            check(scrim.Visibility == Visibility.Collapsed && agentColumn.ActualWidth < 1 && agentToggle.FocusState != FocusState.Unfocused,
                "Closing the overlay removes its dismiss layer and returns keyboard focus to the opening control");
            await SetAgentPane(true);
            await Resize(1160);
            CheckDock("restored");
            check(ReferenceEquals(host, agentPane) && ReferenceEquals(editor, AgentView<TextBox>("Input")) &&
                editor.Text == "Черновик после изменения ширины окна" && agentTurns.SequenceEqual(history),
                "Docking, overlay, dismissal and reopening preserve the transcript and draft");
        }
        finally
        {
            editor.Text = originalText;
            root.RequestedTheme = oldTheme;
            AppWindow.Resize(originalSize);
            if (maximized)
                presenter!.Maximize();
            SelectPage(originalPage);
            await Task.Delay(150);
            Responsive();
            root.UpdateLayout();
        }
        if (!maximized)
            check(AppWindow.Size.Width == originalSize.Width && AppWindow.Size.Height == originalSize.Height,
                "The resize check restores the original window dimensions");
    }
}
#endif
