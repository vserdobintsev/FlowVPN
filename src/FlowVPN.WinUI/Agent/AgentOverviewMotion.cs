using System.Diagnostics;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;

namespace FlowVPN;

internal sealed partial class FluentWindow
{
    enum OverviewPresentation
    {
        None, Shortcut, Rail, Compact, Full, Expanded
    }
    OverviewPresentation lastOverviewPresentation;
    long lastOverviewCrossing;
    CompositionScopedBatch? overviewMotionBatch;
    Visual? overviewMotionVisual;
    Visual? overviewFadeVisual;
    Border? pendingOverviewFrame;
    Visual? overviewFrameVisual;

    void UpdateAgentOverviewMotion(bool expanded, bool overview)
    {
        if (!settings.AgentEnabled || windowClosed || inTray || !root.IsLoaded || !AppWindow.IsVisible)
        {
            ResetAgentOverviewMotion();
            return;
        }
        var next = expanded ? OverviewPresentation.Expanded : !overview ? OverviewPresentation.Shortcut :
            CurrentAgentOverviewFormat switch
            {
                AgentOverviewFormat.Rail => OverviewPresentation.Rail,
                AgentOverviewFormat.Compact => OverviewPresentation.Compact,
                _ => OverviewPresentation.Full
            };
        var previous = lastOverviewPresentation;
        if (previous == next)
            return;
        lastOverviewPresentation = next;
        StopAgentOverviewMotion();
        // Initial layout, module activation and an explicit open use their own final presentation.
        if (previous is OverviewPresentation.None or OverviewPresentation.Expanded || next == OverviewPresentation.Expanded)
        {
            lastOverviewCrossing = 0;
            return;
        }
        bool rapidReversal = lastOverviewCrossing != 0 && Stopwatch.GetElapsedTime(lastOverviewCrossing) < TimeSpan.FromMilliseconds(190);
        lastOverviewCrossing = Stopwatch.GetTimestamp();
        if (rapidReversal || !(motion.TestEnabled ?? motion.Enabled))
            return;

        // Revealed content changes contrast in place. Only decorative glyphs or labels move:
        // every button remains hittable at the position announced to accessibility clients.
        var moving = next switch
        {
            OverviewPresentation.Shortcut => (FrameworkElement)agentToggle.Content,
            OverviewPresentation.Rail => AgentView<FrameworkElement>("OverviewEntryIcon"),
            _ => AgentView<FrameworkElement>("OverviewCount")
        };
        bool sameEntry = (previous, next) is (OverviewPresentation.Shortcut, OverviewPresentation.Rail)
            or (OverviewPresentation.Rail, OverviewPresentation.Shortcut);
        var surface = sameEntry && overview ? AgentView<Border>("AgentPaneChrome") :
            previous == OverviewPresentation.Shortcut ? agentPane! :
            next == OverviewPresentation.Full && AgentView<FrameworkElement>("OverviewRecentGroup").Visibility == Visibility.Visible
                ? AgentView<FrameworkElement>("OverviewRecentGroup") : moving;
        var compositor = ElementCompositionPreview.GetElementVisual(surface).Compositor;
        ElementCompositionPreview.SetIsTranslationEnabled(moving, true);
        var shiftVisual = ElementCompositionPreview.GetElementVisual(moving);
        var fadeVisual = ElementCompositionPreview.GetElementVisual(surface);
        var duration = TimeSpan.FromMilliseconds(overview ? 180 : 125);
        var ease = compositor.CreateCubicBezierEasingFunction(new(.2f, .78f), new(.32f, 1));
        var slide = compositor.CreateVector3KeyFrameAnimation();
        // At the first breakpoint the existing glyph is already at the rail's centre.
        slide.InsertKeyFrame(0, sameEntry ? Vector3.Zero : overview ? new Vector3(7, -3, 0) : new Vector3(4, 0, 0));
        slide.InsertKeyFrame(1, Vector3.Zero, ease);
        slide.Duration = duration;
        slide.StopBehavior = AnimationStopBehavior.SetToFinalValue;
        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0, previous == OverviewPresentation.Shortcut ? .82f : overview ? .35f : .75f);
        fade.InsertKeyFrame(1, 1, ease);
        fade.Duration = duration;
        fade.StopBehavior = AnimationStopBehavior.SetToFinalValue;
        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        overviewMotionBatch = batch;
        overviewMotionVisual = shiftVisual;
        overviewFadeVisual = fadeVisual;
        if (overview && !sameEntry)
        {
            pendingOverviewFrame = AgentView<Border>("AgentPaneChrome");
            pendingOverviewFrame.SizeChanged += AnimateOverviewFrameSize;
        }
        motion.AnimationsDisabled += StopAgentOverviewMotion;
        batch.Completed += (_, _) =>
        {
            if (ReferenceEquals(batch, overviewMotionBatch))
                StopAgentOverviewMotion();
        };
        shiftVisual.StartAnimation("Translation", slide);
        fadeVisual.StartAnimation("Opacity", fade);
        batch.End();
    }

    void AnimateOverviewFrameSize(object sender, SizeChangedEventArgs args)
    {
        if (sender is not Border frame || !ReferenceEquals(frame, pendingOverviewFrame) || args.NewSize.Height < 1)
            return;
        frame.SizeChanged -= AnimateOverviewFrameSize;
        pendingOverviewFrame = null;
        var remaining = TimeSpan.FromMilliseconds(180) - Stopwatch.GetElapsedTime(lastOverviewCrossing);
        if (remaining.TotalMilliseconds < 30 || Math.Abs(args.PreviousSize.Height - args.NewSize.Height) < 2)
            return;
        // The background alone interpolates between the outgoing and the newly arranged heights.
        // Its upper edge stays fixed. Text, width and input targets are already at their final geometry.
        float ratio = args.PreviousSize.Height > 0 ? (float)(args.PreviousSize.Height / args.NewSize.Height) : .8f;
        var visual = overviewFrameVisual = ElementCompositionPreview.GetElementVisual(frame);
        var ease = visual.Compositor.CreateCubicBezierEasingFunction(new(.2f, .78f), new(.32f, 1));
        var shape = visual.Compositor.CreateVector3KeyFrameAnimation();
        shape.InsertKeyFrame(0, new Vector3(1, Math.Clamp(ratio, .16f, 5f), 1));
        shape.InsertKeyFrame(1, Vector3.One, ease);
        shape.Duration = remaining;
        shape.StopBehavior = AnimationStopBehavior.SetToFinalValue;
        visual.StartAnimation("Scale", shape);
    }

    void StopAgentOverviewMotion()
    {
        if (overviewMotionBatch == null)
            return;
        overviewMotionBatch = null;
        motion.AnimationsDisabled -= StopAgentOverviewMotion;
        pendingOverviewFrame?.SizeChanged -= AnimateOverviewFrameSize;
        pendingOverviewFrame = null;
        if (overviewFrameVisual != null)
        {
            overviewFrameVisual.StopAnimation("Scale");
            overviewFrameVisual.Scale = Vector3.One;
            overviewFrameVisual = null;
        }
        overviewMotionVisual!.StopAnimation("Translation");
        overviewMotionVisual.Properties.InsertVector3("Translation", Vector3.Zero);
        overviewFadeVisual!.StopAnimation("Opacity");
        overviewFadeVisual.Opacity = 1;
        overviewMotionVisual = overviewFadeVisual = null;
    }

    void ResetAgentOverviewMotion()
    {
        StopAgentOverviewMotion();
        lastOverviewPresentation = OverviewPresentation.None;
        lastOverviewCrossing = 0;
    }
}
