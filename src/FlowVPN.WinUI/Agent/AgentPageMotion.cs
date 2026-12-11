using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace FlowVPN;

internal sealed partial class FluentWindow
{
    AgentPageSlide? agentPageSlide;
    (double Left, double Inset) MeasureAgentPageEdge() =>
        (VisualBounds(C<ScrollViewer>("MainScroll"), root).Left, C<Grid>("MainArea").Padding.Left);

    sealed class SlidingPageElement(FrameworkElement element, double left)
    {
        readonly Transform originalTransform = element.RenderTransform;
        readonly RectangleGeometry originalClip = element.Clip;
        readonly TranslateTransform translation = new();
        readonly RectangleGeometry clip = new();

        public void Attach()
        {
            element.RenderTransform = translation;
            element.Clip = clip;
        }

        public void Draw(double offset, double right, double height)
        {
            // XAML applies this transform and clip to pointer hit testing as well as painting.
            translation.X = offset;
            clip.Rect = new Rect(0, 0, Math.Max(0, right - left - offset), height);
        }

        public void Restore()
        {
            element.RenderTransform = originalTransform;
            element.Clip = originalClip;
        }
    }

    sealed record AgentPageSlide(double SidebarDelta, double ContentDelta, double DockLeft, double DockedSidebar,
        SlidingPageElement Page, SlidingPageElement Status, Border Sidebar, Border Fill,
        RectangleGeometry SidebarClip, RectangleGeometry? FormerSidebarClip, ScaleTransform FillScale);

    void BeginAgentPageMotion((double Left, double Inset) closedEdge, (double Left, double Inset) expandedEdge)
    {
        EndAgentPageMotion();
        double sidebarDelta = closedEdge.Left - expandedEdge.Left;
        if (Math.Abs(sidebarDelta) < .5 || agentPane is not { } pane)
            return;

        var sidebar = C<Border>("SidebarSurface");
        var fillScale = new ScaleTransform { ScaleX = 0 };
        var fill = new Border
        {
            Background = sidebar.Background,
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Left,
            Width = Math.Max(0, sidebarDelta),
            RenderTransform = fillScale
        };
        Grid.SetColumn(fill, 1);
        Grid.SetRowSpan(fill, 2);
        var status = C<StackPanel>("OperationStatusPanel");
        var pageLayer = new SlidingPageElement(C<ScrollViewer>("MainScroll"), expandedEdge.Left);
        var statusLayer = new SlidingPageElement(status, expandedEdge.Left + status.Margin.Left);
        var sidebarClip = new RectangleGeometry();
        agentPageSlide = new(sidebarDelta, sidebarDelta + closedEdge.Inset - expandedEdge.Inset,
            VisualBounds(pane, root).Left, expandedEdge.Left, pageLayer, statusLayer, sidebar, fill,
            sidebarClip, sidebar.Clip, fillScale);
        root.Children.Insert(0, fill);
        if (sidebarDelta < 0)
            sidebar.Clip = sidebarClip;
        pageLayer.Attach();
        statusLayer.Attach();
    }

    void DrawAgentPageMotion(double expandedFraction)
    {
        if (agentPageSlide is not { } slide || agentPane == null)
            return;
        double remaining = 1 - Math.Clamp(expandedFraction, 0, 1);
        double offset = slide.ContentDelta * remaining;
        // The chat's horizontal reveal can finish ahead of its vertical reveal.
        double right = Math.Min(root.ActualWidth, slide.DockLeft + agentPane.Translation.X);
        double height = root.ActualHeight;
        slide.Page.Draw(offset, right, height);
        slide.Status.Draw(offset, right, height);
        slide.FillScale.ScaleX = remaining;
        if (slide.SidebarDelta < 0)
            slide.SidebarClip.Rect = new Rect(0, 0, slide.DockedSidebar + slide.SidebarDelta * remaining, height);
    }

    void EndAgentPageMotion()
    {
        if (agentPageSlide is not { } slide)
            return;
        agentPageSlide = null;
        slide.Page.Restore();
        slide.Status.Restore();
        if (slide.SidebarDelta < 0)
            slide.Sidebar.Clip = slide.FormerSidebarClip;
        root.Children.Remove(slide.Fill);
    }
}
