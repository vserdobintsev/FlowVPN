using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace FlowVPN;

internal sealed partial class FluentWindow
{
    const double AgentPaneKeyboardStep = 16;
    AgentPaneResizeThumb? agentPaneResizeThumb;
    double? agentWidthPreview, agentDragOrigin;
    double agentDragViewport, agentDragScale;
    bool agentResizeFrame;
    DispatcherTimer? agentWidthKeyTimer;

    // With 700 DIP left for the workspace, Responsive reserves 80 for the navigation rail and 620 for the page.
    static (double Min, double Max, bool Dock) AgentPaneBounds(double viewport)
    {
        double min = Math.Min(376, viewport);
        bool dock = viewport >= 376 + 700;
        double max = dock ? viewport - 700 : Math.Max(min, viewport - 32);
        return (min, max, dock);
    }

    double EffectiveAgentPaneWidth()
    {
        double viewport = root.ActualWidth;
        if (agentDragOrigin.HasValue && (Math.Abs(agentDragViewport - viewport) > .5 ||
            agentDragScale != (root.XamlRoot?.RasterizationScale ?? 1)))
            AbortAgentPaneDrag();
        var bounds = AgentPaneBounds(viewport);
        double automatic = Math.Clamp(viewport * .29, 376, 480);
        var requested = agentCompact ? null : agentWidthPreview ?? settings.AgentPaneWidth;
        return Math.Clamp(requested is > 0 && double.IsFinite(requested.Value) ? requested.Value : automatic, bounds.Min, bounds.Max);
    }

    void HookAgentPaneResize()
    {
        var panel = AgentView<Grid>("AgentPaneLayout");
        var thumb = agentPaneResizeThumb = new AgentPaneResizeThumb(this);
        var pad = panel.Padding;
        thumb.Margin = new Thickness(-pad.Left, -pad.Top, 0, -pad.Bottom);
        Grid.SetRowSpan(thumb, panel.RowDefinitions.Count);
        panel.Children.Add(thumb);
        bool pointerReleased = false;
        long gesture = 0;
        thumb.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) =>
        {
            pointerReleased = true;
            if (!thumb.DragThumb.IsDragging)
                EndAgentPaneResize(false);
        }), true);
        thumb.DragThumb.DragStarted += (_, _) =>
        {
            if (agentDragOrigin.HasValue)
                AbortAgentPaneDrag(releaseCapture: false);
            gesture++;
            pointerReleased = false;
            thumb.Focus(FocusState.Pointer);
            BeginAgentPaneResize();
        };
        thumb.DragThumb.DragDelta += (_, args) => MoveAgentPaneResize(args.HorizontalChange);
        thumb.DragThumb.DragCompleted += (_, args) =>
        {
            if (args.Canceled)
            {
                EndAgentPaneResize(true);
                return;
            }
            // WinUI also reports Canceled=false on unexpected capture loss. Wait for the release event to bubble.
            long completed = gesture;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (completed == gesture && ReferenceEquals(thumb, agentPaneResizeThumb))
                    EndAgentPaneResize(!pointerReleased);
            });
        };
        thumb.AddHandler(UIElement.DoubleTappedEvent, new DoubleTappedEventHandler((_, args) => { args.Handled = true; ResetAgentPaneWidth(); }), true);
        thumb.KeyDown += (_, args) => { if (HandleAgentPaneResizeKey(args.Key)) args.Handled = true; };
    }

    void UpdateAgentPaneResize(double min, double max, double width)
    {
        if (agentPaneResizeThumb is not { } thumb)
            return;
        thumb.Visibility = !agentCompact && max - min > .5 ? Visibility.Visible : Visibility.Collapsed;
        thumb.UpdateRange(min, max, width);
    }

    void BeginAgentPaneResize()
    {
        FinishAgentPaneTransition();
        if (agentCompact || agentPane?.Visibility != Visibility.Visible || agentDragOrigin.HasValue)
            return;
        CommitAgentPaneKeyboard();
        agentDragViewport = root.ActualWidth;
        agentDragScale = root.XamlRoot?.RasterizationScale ?? 1;
        agentDragOrigin = agentWidthPreview = EffectiveAgentPaneWidth();
    }

    void MoveAgentPaneResize(double deltaX)
    {
        if (!agentDragOrigin.HasValue || !double.IsFinite(deltaX) || deltaX == 0)
            return;
        var bounds = AgentPaneBounds(root.ActualWidth);
        // Thumb normalizes native pointer events to the transform at drag start, even as its left edge moves.
        agentWidthPreview = Math.Clamp(agentWidthPreview!.Value - deltaX, bounds.Min, bounds.Max);
        if (agentResizeFrame)
            return;
        agentResizeFrame = true;
        CompositionTarget.Rendering += RenderAgentPaneResize;
    }

    void RenderAgentPaneResize(object? sender, object args)
    {
        StopAgentResizeFrame();
        if (!windowClosed && !inTray && agentDragOrigin.HasValue)
            Responsive();
    }

    void StopAgentResizeFrame()
    {
        if (!agentResizeFrame)
            return;
        agentResizeFrame = false;
        CompositionTarget.Rendering -= RenderAgentPaneResize;
    }

    void EndAgentPaneResize(bool cancel)
    {
        if (agentDragOrigin is not { } origin)
            return;
        var requested = agentWidthPreview;
        AbortAgentPaneDrag();
        if (!cancel && requested.HasValue && Math.Abs(requested.Value - origin) > .5)
            PersistAgentPaneWidth(requested);
        if (!windowClosed)
            Responsive();
    }

    void AbortAgentPaneDrag(bool releaseCapture = true)
    {
        StopAgentResizeFrame();
        if (!agentDragOrigin.HasValue)
            return;
        agentDragOrigin = agentWidthPreview = null;
        if (releaseCapture && agentPaneResizeThumb?.DragThumb is { IsDragging: true } thumb)
        {
            thumb.CancelDrag();
            thumb.ReleasePointerCaptures();
        }
    }

    bool CancelAgentPaneResize()
    {
        if (agentDragOrigin == null && agentWidthPreview == null)
            return false;
        agentWidthKeyTimer?.Stop();
        agentWidthPreview = null;
        AbortAgentPaneDrag();
        if (!windowClosed)
            Responsive();
        return true;
    }

    void FinishAgentPaneInteraction()
    {
        AbortAgentPaneDrag();
        CommitAgentPaneKeyboard();
    }

    void ResetAgentPaneWidth()
    {
        FinishAgentPaneTransition();
        agentWidthKeyTimer?.Stop();
        AbortAgentPaneDrag();
        agentWidthPreview = null;
        PersistAgentPaneWidth(null);
        if (!windowClosed)
            Responsive();
    }

    bool HandleAgentPaneResizeKey(VirtualKey key)
    {
        if (key == VirtualKey.Escape)
            return CancelAgentPaneResize();
        if (agentCompact || agentPane?.Visibility != Visibility.Visible || agentDragOrigin.HasValue)
            return false;
        if (key is VirtualKey.Enter or VirtualKey.Left or VirtualKey.Right or VirtualKey.Home or VirtualKey.End)
            FinishAgentPaneTransition();
        if (!AgentWantsExpanded)
            return false;
        if (key == VirtualKey.Enter)
        {
            ResetAgentPaneWidth();
            return true;
        }
        var bounds = AgentPaneBounds(root.ActualWidth);
        double width = EffectiveAgentPaneWidth();
        double next = key switch
        {
            VirtualKey.Left => width + AgentPaneKeyboardStep,
            VirtualKey.Right => width - AgentPaneKeyboardStep,
            VirtualKey.Home => bounds.Min,
            VirtualKey.End => bounds.Max,
            _ => double.NaN
        };
        if (double.IsNaN(next))
            return false;
        next = Math.Clamp(next, bounds.Min, bounds.Max);
        if (Math.Abs(next - width) < .5)
            return true;
        agentWidthPreview = next;
        if (agentWidthKeyTimer == null)
        {
            agentWidthKeyTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(360) };
            agentWidthKeyTimer.Tick += (_, _) => CommitAgentPaneKeyboard();
        }
        agentWidthKeyTimer.Stop();
        agentWidthKeyTimer.Start();
        Responsive();
        return true;
    }

    void CommitAgentPaneKeyboard()
    {
        agentWidthKeyTimer?.Stop();
        if (agentDragOrigin.HasValue || agentWidthPreview is not { } width)
            return;
        agentWidthPreview = null;
        PersistAgentPaneWidth(width);
    }

    void PersistAgentPaneWidth(double? width)
    {
        double? previous = settings.AgentPaneWidth;
        if (previous == width)
            return;
        settings.AgentPaneWidth = width;
        try
        {
            Store.Save(settings);
        }
        catch (Exception error)
        {
            settings.AgentPaneWidth = previous;
            ReportBackgroundError("agent-pane-width", error);
            if (!windowClosed && agentPane != null)
            {
                agentStatus = "Не удалось сохранить выбранную ширину панели.";
                RenderAgentControls();
            }
        }
    }

    sealed class AgentPaneResizeThumb : ContentControl
    {
        readonly FluentWindow host;
        bool over;
        readonly Border grip;
        internal readonly Thumb DragThumb;
        internal double Minimum, Maximum, Value;
        internal bool CanResize => IsEnabled && Visibility == Visibility.Visible && Maximum > Minimum &&
            host.settings.AgentEnabled && !host.inTray && !host.windowClosed && !host.agentCompact &&
            host.agentPane?.Visibility == Visibility.Visible && ReferenceEquals(host.agentPaneResizeThumb, this);

        internal AgentPaneResizeThumb(FluentWindow host)
        {
            this.host = host;
            Name = "AgentPaneResize";
            Width = 16;
            HorizontalAlignment = HorizontalAlignment.Left;
            VerticalAlignment = VerticalAlignment.Stretch;
            HorizontalContentAlignment = HorizontalAlignment.Stretch;
            VerticalContentAlignment = VerticalAlignment.Stretch;
            IsTabStop = true;
            UseSystemFocusVisuals = true;
            IsDoubleTapEnabled = true;
            ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
            AutomationProperties.SetAutomationId(this, Name);
            AutomationProperties.SetName(this, "Ширина панели агента");
            const string help = "Перетащите границу или нажмите стрелку влево или вправо. Home и End задают минимальную и максимальную ширину. Двойной щелчок или Enter возвращают автоматическую ширину.";
            AutomationProperties.SetHelpText(this, help);
            ToolTipService.SetToolTip(this, help);
            var area = (Grid)XamlReader.Load("""
                <Grid xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
                  <Thumb IsTabStop="False" IsDoubleTapEnabled="True" AutomationProperties.AccessibilityView="Raw">
                    <Thumb.Template><ControlTemplate TargetType="Thumb"><Grid Background="Transparent"/></ControlTemplate></Thumb.Template>
                  </Thumb>
                  <Border Width="3" Height="44" CornerRadius="2" Opacity="0" IsHitTestVisible="False"
                      Background="{ThemeResource AccentTextFillColorPrimaryBrush}"
                      HorizontalAlignment="Center" VerticalAlignment="Center"/>
                </Grid>
                """);
            DragThumb = (Thumb)area.Children[0];
            grip = (Border)area.Children[1];
            Content = area;
            PointerEntered += (_, _) => { over = true; UpdateGrip(); };
            PointerExited += (_, _) => { over = false; UpdateGrip(); };
            GotFocus += (_, _) => UpdateGrip();
            LostFocus += (_, _) => UpdateGrip();
            DragThumb.DragStarted += (_, _) => UpdateGrip();
            DragThumb.DragCompleted += (_, _) => UpdateGrip();
        }

        void UpdateGrip()
        {
            grip.Opacity = over || DragThumb.IsDragging || FocusState == FocusState.Keyboard ? 1 : 0;
        }

        internal void UpdateRange(double min, double max, double value)
        {
            double old = Value;
            Minimum = min;
            Maximum = max;
            Value = value;
            if (old != value && FrameworkElementAutomationPeer.FromElement(this) is AgentPaneResizePeer peer)
                peer.RaisePropertyChangedEvent(RangeValuePatternIdentifiers.ValueProperty, old, value);
        }

        internal void SetAutomationValue(double value)
        {
            if (!double.IsFinite(value) || value < Minimum || value > Maximum)
                throw new ArgumentOutOfRangeException(nameof(value));
            host.FinishAgentPaneTransition();
            if (!CanResize)
                throw new InvalidOperationException("Ширину панели сейчас нельзя изменить.");
            host.AbortAgentPaneDrag();
            host.agentWidthKeyTimer?.Stop();
            host.agentWidthPreview = null;
            host.PersistAgentPaneWidth(value);
            host.Responsive();
        }

        protected override AutomationPeer OnCreateAutomationPeer() => new AgentPaneResizePeer(this);
    }

    sealed class AgentPaneResizePeer(AgentPaneResizeThumb thumb) : FrameworkElementAutomationPeer(thumb), IRangeValueProvider
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Thumb;
        protected override object GetPatternCore(PatternInterface pattern) => pattern == PatternInterface.RangeValue ? this : base.GetPatternCore(pattern);
        public double Minimum => thumb.Minimum;
        public double Maximum => thumb.Maximum;
        public double Value => thumb.Value;
        public double SmallChange => AgentPaneKeyboardStep;
        public double LargeChange => AgentPaneKeyboardStep * 4;
        public bool IsReadOnly => !thumb.CanResize;
        public void SetValue(double value)
        {
            if (IsReadOnly)
                throw new InvalidOperationException("Ширину панели сейчас нельзя изменить.");
            thumb.SetAutomationValue(value);
        }
    }
}
