using System.Diagnostics;
using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace FlowVPN;

internal sealed partial class FluentWindow
{
    AgentPaneTransition? agentTransition;
    bool AgentPaneTransitionRunning => agentTransition != null;
    bool measuringAgentOverview;
    DependencyObject? agentFocusAtMotionStart;

    bool CanAnimateAgentPane() => (motion.TestEnabled ?? motion.Enabled) && root.IsLoaded &&
        !inTray && AppWindow.IsVisible && root.ActualWidth > 0 && root.ActualHeight > 0;

    // Progress is shared by reveal and dismissal. A second click reverses the same path
    // from the last presented frame, including the scrim and the page next to the chat.
    sealed class AgentPaneTransition(Border host, Border scrim, FrameworkElement content, Rect expanded,
        Rect? overview, bool opening)
    {
        public readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly RectangleGeometry clip = new();
        readonly RectangleGeometry? previousClip = host.Clip;
        // The icon rail travels furthest on both axes. A full card already has its header in place.
        readonly double openingMilliseconds = overview is { } card
            ? 255 + 45 * Math.Clamp(1 - card.Width / expanded.Width, 0, 1) : 245;
        long lastTick = Stopwatch.GetTimestamp();
        double position = opening ? 0 : 1;
        bool towardOpen = opening;

        public void AimAt(bool open)
        {
            towardOpen = open;
            lastTick = Stopwatch.GetTimestamp();
        }

        public bool Advance()
        {
            var now = Stopwatch.GetTimestamp();
            var elapsed = Stopwatch.GetElapsedTime(lastTick, now).TotalMilliseconds;
            lastTick = now;
            double duration = towardOpen ? openingMilliseconds : openingMilliseconds * .84;
            position = Math.Clamp(position + (towardOpen ? 1 : -1) * elapsed / duration, 0, 1);
            return position == (towardOpen ? 1 : 0);
        }

        static double Ease(double t) => t * t * (3 - 2 * t);

        public double Draw()
        {
            double progress = Ease(position);
            float remaining = (float)(1 - progress);
            double width, height;
            if (overview is { } card)
            {
                // The narrow rail gains width before the transcript unfolds. On wider cards
                // the shared header is already readable and most of the travel is vertical.
                float narrow = (float)Math.Clamp(1 - card.Width / expanded.Width, 0, 1);
                float horizontal = (float)(1 - Ease(Math.Min(1, position * (1 + .32 * narrow))));
                host.Translation = new((float)(card.X - expanded.X) * horizontal,
                    (float)(card.Y - expanded.Y) * remaining, 0);
                width = expanded.Width - Math.Max(0, expanded.Width - card.Width) * horizontal;
                height = expanded.Height - Math.Max(0, expanded.Height - card.Height) * remaining;
                content.Translation = new(0, -10 * remaining, 0);
                content.Opacity = Ease(Math.Clamp((position - .07) / .73, 0, 1));
            }
            else
            {
                host.Translation = new((float)expanded.Width * remaining, 0, 0);
                scrim.Opacity = progress;
                width = expanded.Width * progress;
                height = expanded.Height;
            }
            // The same XAML clip governs drawing, pointer input and the client-area capture.
            clip.Rect = new Rect(0, 0, width, height);
            if (!ReferenceEquals(host.Clip, clip))
                host.Clip = clip;
            return progress;
        }

        public void Reset()
        {
            host.Translation = content.Translation = Vector3.Zero;
            content.Opacity = scrim.Opacity = 1;
            host.Clip = previousClip;
        }
    }

    Task StartAgentPaneTransition(bool open)
    {
        // Measure the actual return destination. A conversation can gain a title and recent
        // rows while open, and the user can resize or move the window to a different display.
        bool hasOverview = root.ActualWidth >= MinAgentOverviewWindow;
        bool dock = AgentPaneBounds(root.ActualWidth).Dock;
        Rect? card = null;
        (double Left, double Inset) closedPageEdge = default;
        try
        {
            if (agentCompact && agentPane != null)
                motion.Stop(AgentView<StackPanel>("OverviewBody"));
            if (dock)
            {
                if (!open)
                {
                    measuringAgentOverview = true;
                    agentLayoutExpanded = false;
                    Responsive();
                }
                // On opening use the geometry the user actually clicked. Only closing has
                // just switched the layout to the destination that needs measuring.
                if (!open)
                    root.UpdateLayout();
                closedPageEdge = MeasureAgentPageEdge();
                if (hasOverview && agentPane is { Visibility: Visibility.Visible } mini)
                    card = VisualBounds(mini, root);
            }
            measuringAgentOverview = false;
            agentLayoutExpanded = true;
            Responsive();
            root.UpdateLayout();
            var host = agentPane!;
            var bounds = VisualBounds(host, root);
            if (bounds.Width <= 0 || bounds.Height <= 0)
            {
                SettleAgentPane();
                return Task.CompletedTask;
            }
            StopAgentOverviewMotion();
            var body = AgentView<Grid>(agentLibraryOpen ? "ChatLibrary" : "ChatWorkspace");
            var current = agentTransition = new(host, agentScrim!, body, bounds, card, open);
            if (dock)
                BeginAgentPageMotion(closedPageEdge, MeasureAgentPageEdge());
            DrawAgentPageMotion(current.Draw());
            if (open)
                FocusAgentEditor();
            agentFocusAtMotionStart = FocusManager.GetFocusedElement(root.XamlRoot) as DependencyObject;
            root.SizeChanged += AgentMotionViewportChanged;
            motion.AnimationsDisabled += FinishAgentPaneTransition;
            CompositionTarget.Rendering += RenderAgentPaneTransition;
            return current.Done.Task;
        }
        catch
        {
            measuringAgentOverview = false;
            if (agentTransition != null)
                FinishAgentPaneTransition();
            else
                SettleAgentPane();
            throw;
        }
    }

    void RenderAgentPaneTransition(object? sender, object args)
    {
        if (agentTransition is not { } current)
            return;
        bool finished = current.Advance();
        DrawAgentPageMotion(current.Draw());
        if (finished)
            FinishAgentPaneTransition(revealOverview: true);
    }

    void AgentMotionViewportChanged(object sender, SizeChangedEventArgs args)
    {
        if (!AgentWantsExpanded && root.ActualWidth < MinAgentOverviewWindow)
            agentReturnFocus = new(agentToggle);
        FinishAgentPaneTransition();
    }

    void FinishAgentPaneTransition() => FinishAgentPaneTransition(revealOverview: false);

    void FinishAgentPaneTransition(bool revealOverview)
    {
        if (agentTransition is not { } current)
            return;
        agentTransition = null;
        CompositionTarget.Rendering -= RenderAgentPaneTransition;
        root.SizeChanged -= AgentMotionViewportChanged;
        motion.AnimationsDisabled -= FinishAgentPaneTransition;
        try
        {
            EndAgentPageMotion();
            current.Reset();
            // If the user moved focus to the page during dismissal, leave it there.
            var focused = root.XamlRoot == null ? null : FocusManager.GetFocusedElement(root.XamlRoot);
            bool restoreFocus = focused == null || ReferenceEquals(focused, agentFocusAtMotionStart) || FocusInsideAgentPane();
            agentFocusAtMotionStart = null;
            SettleAgentPane(focusEditor: false, restoreFocus: restoreFocus);
            if (revealOverview && !windowClosed && !inTray && agentCompact && agentPane?.Visibility == Visibility.Visible)
                motion.RevealDetails(AgentView<StackPanel>("OverviewBody"));
            current.Done.TrySetResult();
        }
        catch (Exception error) { current.Done.TrySetException(error); }
    }
}
