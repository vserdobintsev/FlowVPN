using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace FlowVPN;

internal sealed partial class FluentWindow
{
    Grid? agentDialogHost;
    ContentDialog? activeAgentDialog;

    async Task<ContentDialogResult> ShowAgentModal(ContentDialog dialog, CancellationToken cancellation)
    {
        if (windowClosed || inTray || cancellation.IsCancellationRequested || !AppWindow.IsVisible ||
            !settings.AgentEnabled || agentPane is not { Visibility: Visibility.Visible } pane)
            return ContentDialogResult.None;
        // A scoped dialog anchors to the live composer in its settled position.
        // A dismissal already in progress takes precedence over a late dialog request.
        if (AgentPaneTransitionRunning && !AgentWantsExpanded)
            return ContentDialogResult.None;
        Task? opening = agentCompact ? SetAgentPane(true) : null;
        FinishAgentPaneTransition();
        if (opening != null)
            await opening;
        if (windowClosed || inTray || cancellation.IsCancellationRequested || !AppWindow.IsVisible ||
            !AgentPresentsExpanded || !ReferenceEquals(agentPane, pane) || pane.XamlRoot == null ||
            pane.Visibility != Visibility.Visible)
            return ContentDialogResult.None;
        var composer = AgentView<Border>("ComposerSurface");
        var previousFocus = FocusManager.GetFocusedElement(root.XamlRoot) as Control;
        var layer = new Canvas { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        Grid.SetColumnSpan(layer, root.ColumnDefinitions.Count);
        Grid.SetRowSpan(layer, Math.Max(1, root.RowDefinitions.Count));
        var host = new Grid { TabFocusNavigation = KeyboardNavigationMode.Cycle };
        layer.Children.Add(host);
        dialog.Style = (Style)pane.Resources["ChatDialog"];
        dialog.VerticalAlignment = VerticalAlignment.Bottom;
        dialog.HorizontalAlignment = HorizontalAlignment.Center;
        dialog.TabFocusNavigation = KeyboardNavigationMode.Cycle;
        dialog.Resources["ContentDialogMinWidth"] = 0d;
        dialog.Resources["ContentDialogMinHeight"] = 0d;
        dialog.Resources["ContentDialogPadding"] = new Thickness(12);
        dialog.Resources["ContentDialogTitleMargin"] = new Thickness(0, 0, 0, 6);

        static bool Inside(DependencyObject? item, DependencyObject parent)
        {
            for (; item != null; item = VisualTreeHelper.GetParent(item))
                if (ReferenceEquals(item, parent))
                    return true;
            return false;
        }
        void FocusDialog()
        {
            if (ReferenceEquals(activeAgentDialog, dialog) && dialog.IsLoaded &&
                !Inside(FocusManager.GetFocusedElement(root.XamlRoot) as DependencyObject, dialog) &&
                FocusManager.FindFirstFocusableElement(dialog) is UIElement first)
                first.Focus(FocusState.Programmatic);
        }
        void Opened(ContentDialog sender, ContentDialogOpenedEventArgs args) => FocusDialog();
        void KeepFocus(UIElement sender, GettingFocusEventArgs args)
        {
            if (args.NewFocusedElement is DependencyObject next && Inside(next, root) && !Inside(next, dialog) &&
                FocusManager.FindFirstFocusableElement(dialog) is DependencyObject first)
                args.TrySetNewFocusedElement(first);
        }
        void OnKeyDown(object sender, KeyRoutedEventArgs args)
        {
            if (args.Key != Windows.System.VirtualKey.Escape ||
                VisualDescendants<ComboBox>(dialog).Any(box => box.IsDropDownOpen))
                return;
            args.Handled = true;
            dialog.Hide();
        }

        void Position(object? sender, object args)
        {
            if (windowClosed || inTray || pane.XamlRoot == null || pane.Visibility != Visibility.Visible)
                return;
            var bounds = VisualBounds(pane, root);
            var input = VisualBounds(composer, root);
            bool hasInput = !agentLibraryOpen && composer.ActualWidth > 0;
            double left = hasInput ? input.Left : bounds.Left + 12;
            double top = bounds.Top + 8;
            double width = Math.Max(1, hasInput ? input.Width : bounds.Width - 24);
            double height = Math.Max(1, (hasInput ? input.Top - 6 : bounds.Bottom - 12) - top);
            if (Canvas.GetLeft(host) != left)
                Canvas.SetLeft(host, left);
            if (Canvas.GetTop(host) != top)
                Canvas.SetTop(host, top);
            if (host.Width != width)
                host.Width = width;
            if (host.Height != height)
                host.Height = height;
            if (dialog.Width != Math.Min(width, 480))
                dialog.Width = Math.Min(width, 480);
            if (dialog.MaxHeight != height)
                dialog.MaxHeight = height;
        }

        agentDialogHost = host;
        activeAgentDialog = dialog;
        try
        {
            root.Children.Add(layer);
            host.Children.Add(dialog);
            root.LayoutUpdated += Position;
            dialog.Opened += Opened;
            layer.PreviewKeyDown += OnKeyDown;
            root.GettingFocus += KeepFocus;
            root.UpdateLayout();
            Position(null, EventArgs.Empty);
            var showing = dialog.ShowAsync(ContentDialogPlacement.InPlace);
            dialog.UpdateLayout();
            FocusDialog();
            return await showing;
        }
        finally
        {
            root.LayoutUpdated -= Position;
            dialog.Opened -= Opened;
            layer.PreviewKeyDown -= OnKeyDown;
            root.GettingFocus -= KeepFocus;
            activeAgentDialog = null;
            agentDialogHost = null;
            host.Children.Remove(dialog);
            root.Children.Remove(layer);
            if (!inTray && !windowClosed && AppWindow.IsVisible && AgentWantsExpanded && settings.AgentEnabled &&
                ReferenceEquals(pane, agentPane) && !agentCompact && pane.Visibility == Visibility.Visible &&
                (previousFocus == null || previousFocus.XamlRoot != root.XamlRoot || !previousFocus.IsEnabled ||
                    !previousFocus.Focus(FocusState.Programmatic)))
                AgentView<TextBox>(agentLibraryOpen ? "FindChat" : "Input").Focus(FocusState.Programmatic);
        }
    }
}
