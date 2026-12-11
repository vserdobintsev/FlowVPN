#if FLOWVPN_AGENT_DEV && !FLOWVPN_PACKAGE
using System.Diagnostics;
using System.Text.Json;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace FlowVPN;

internal sealed partial class FluentWindow
{
    async Task CheckAgentOverviewMotion(Action<bool, string> check)
    {
        if (!Entry.AgentLabVerify || !Entry.Preview || !settings.AgentEnabled || engine.Running || engine.Busy)
            throw new InvalidOperationException("Motion checks require an isolated, idle agent lab.");
        var presenter = AppWindow.Presenter as OverlappedPresenter;
        bool maximized = presenter?.State == OverlappedPresenterState.Maximized;
        if (maximized)
        {
            presenter!.Restore();
            await Task.Delay(180);
        }
        var initialSize = AppWindow.Size;
        double scale = root.XamlRoot.RasterizationScale;
        int chrome = initialSize.Width - (int)Math.Round(root.ActualWidth * scale);
        int threshold = (int)MinAgentOverviewWindow;
        bool? originalOpen = settings.AgentPaneOpen, overrideMotion = motion.TestEnabled;
        bool originalCompact = settings.AgentPaneCompact;
        var times = new List<object>();
        int renderedFrames = 0;
        int framesWithMovingBackground = 0;
        void Rendered(object? sender, object args)
        {
            renderedFrames++;
            if (overviewFrameVisual != null)
                framesWithMovingBackground++;
        }
        async Task Until(Func<bool> ready, string description)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                while (!ready())
                    await Task.Delay(6, timeout.Token);
            }
            catch (OperationCanceledException) { throw new InvalidOperationException("Motion check timed out: " + description); }
        }
        async Task Resize(int width)
        {
            AppWindow.Resize(new((int)Math.Round(width * scale) + chrome, initialSize.Height));
            await Until(() => Math.Abs(root.ActualWidth * scale - Math.Round(width * scale)) <= .6 &&
                (!settings.AgentEnabled || settings.AgentPaneOpen == true ||
                    (width >= threshold ? agentCompact : !agentCompact)), "resize to " + width);
        }
        bool Interactive(OverviewPresentation state)
        {
            bool overview = state != OverviewPresentation.Shortcut;
            return lastOverviewPresentation == state &&
                (agentPane?.Visibility == Visibility.Visible) == overview &&
                (agentToggle.Visibility == Visibility.Visible) != overview &&
                (overview ? AgentView<Button>("ExpandOverview").IsEnabled && agentPane!.IsHitTestVisible :
                    agentToggle.IsEnabled && agentToggle.IsHitTestVisible);
        }
        async Task MeasureTransition(int width, OverviewPresentation state, bool expectMovingBackground = false)
        {
            long start = Stopwatch.GetTimestamp();
            int firstBackgroundFrame = framesWithMovingBackground;
            await Resize(width);
            var batch = overviewMotionBatch;
            int firstFrame = renderedFrames;
            check(batch != null && overviewMotionVisual != null && overviewFadeVisual != null && Interactive(state),
                "Incoming " + state + " is immediately interactive while its compositor animations run");
            var sidebar = C<ColumnDefinition>("SidebarColumn");
            var main = C<Grid>("MainArea");
            var before = (Sidebar: sidebar.ActualWidth, Main: main.ActualWidth);
            Responsive();
            check(ReferenceEquals(batch, overviewMotionBatch), "Layout within " + state + " does not restart its animation");
            await Until(() => overviewMotionBatch == null, "native completion for " + state);
            double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            int frames = renderedFrames - firstFrame;
            check(frames > 0 && elapsed < 2500 && Interactive(state) &&
                Math.Abs(before.Sidebar - sidebar.ActualWidth) <= 1 && Math.Abs(before.Main - main.ActualWidth) <= 1,
                "Native completion leaves the page in place and " + state + " actionable");
            int backgroundFrames = framesWithMovingBackground - firstBackgroundFrame;
            if (expectMovingBackground)
                check(backgroundFrames > 0, state + " changes the decorative card height across rendered frames");
            times.Add(new
            {
                width,
                state = state.ToString(),
                elapsedMs = Math.Round(elapsed, 1),
                frames,
                backgroundFrames
            });
        }
        CompositionTarget.Rendering += Rendered;
        try
        {
            motion.TestEnabled = true;
            settings.AgentPaneOpen = false;
            settings.AgentPaneCompact = false;
            settings.AgentEnabled = false;
            AgentSettingsChanged();
            await Resize(threshold + 1);
            settings.AgentEnabled = true;
            AgentSettingsChanged();
            root.UpdateLayout();
            check(Interactive(OverviewPresentation.Rail) && overviewMotionBatch == null &&
                agentPane!.Opacity == 1 && AgentView<Button>("ExpandOverview").ActualWidth > 0,
                "Enabling the module at a wide viewport shows the complete entry on its first layout");
            await MeasureTransition(threshold - 1, OverviewPresentation.Shortcut);
            await Task.Delay(220);
            agentToggle.Focus(FocusState.Keyboard);
            await MeasureTransition(threshold, OverviewPresentation.Rail);
            check(AgentView<Button>("ExpandOverview").FocusState != FocusState.Unfocused,
                "Keyboard focus follows the chat entry into the rail");
            await Task.Delay(220);
            await Resize(threshold - 1);
            check(overviewMotionBatch != null && agentToggle.FocusState != FocusState.Unfocused,
                "Closing the rail restores focus to the shortcut while its icon enters");
            await Resize(threshold);
            check(Interactive(OverviewPresentation.Rail) && overviewMotionBatch == null,
                "Reversing one DIP mid-animation cancels the first batch without flashing the returning card");
            await Task.Delay(220);
            await MeasureTransition((int)OverviewWorkspaceWidth + 160, OverviewPresentation.Compact, expectMovingBackground: true);
            await Task.Delay(220);
            await MeasureTransition(threshold, OverviewPresentation.Rail, expectMovingBackground: true);
            await Task.Delay(220);
            await Resize((int)OverviewWorkspaceWidth + 160);
            check(Interactive(OverviewPresentation.Compact) && overviewMotionBatch != null,
                "The first intermediate overview animates newly revealed details");
            await Resize((int)OverviewWorkspaceWidth + 272);
            await Resize(threshold);
            await Resize(threshold - 1);
            await Task.Delay(250);
            check(Interactive(OverviewPresentation.Shortcut) && overviewMotionBatch == null,
                "Rapid resizing through all formats leaves a single shortcut and no stale animation");
            motion.TestEnabled = false;
            await Resize(threshold);
            check(Interactive(OverviewPresentation.Rail) && overviewMotionBatch == null,
                "Reduced motion directly reveals the target layout");
            await SetAgentPane(true);
            check(AgentChatIsVisible && lastOverviewPresentation == OverviewPresentation.Expanded && overviewMotionBatch == null,
                "Explicit chat opening retains its independent transition");
            Store.Atomic(Path.Combine(Store.Data, "agent-overview-motion.json"),
                JsonSerializer.SerializeToUtf8Bytes(new
                {
                    samples = times,
                    tunnelStarted = engine.Running
                }, Store.JsonOptions));
        }
        finally
        {
            CompositionTarget.Rendering -= Rendered;
            ResetAgentOverviewMotion();
            motion.TestEnabled = overrideMotion;
            settings.AgentEnabled = true;
            settings.AgentPaneOpen = originalOpen;
            settings.AgentPaneCompact = originalCompact;
            Store.Save(settings);
            AgentSettingsChanged();
            AppWindow.Resize(initialSize);
            if (maximized)
                presenter!.Maximize();
            await Task.Delay(170);
        }
    }
}
#endif
