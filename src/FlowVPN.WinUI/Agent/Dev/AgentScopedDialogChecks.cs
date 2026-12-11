#if FLOWVPN_AGENT_DEV && !FLOWVPN_PACKAGE
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace FlowVPN;

internal sealed partial class FluentWindow
{
    ContentDialog? FindAgentTestDialog(params string[] titles) =>
        agentDialogHost?.Children.OfType<ContentDialog>().SingleOrDefault(d => d.IsLoaded && d.Title is string title && titles.Contains(title));

    static class AgentLabKeys
    {
        [DllImport("user32.dll", ExactSpelling = true)] internal static extern nint GetFocus();
        [DllImport("user32.dll", ExactSpelling = true)] internal static extern bool IsChild(nint parent, nint target);
        [DllImport("user32.dll", ExactSpelling = true)] internal static extern bool PostMessageW(nint target, uint message, nuint key, nint scan);
    }

    // Deliver a real Windows key pair only to this fixture's focus HWND. Never use global keyboard injection.
    void PostAgentLabEscape()
    {
        if (!Entry.AgentLabVerify || !Entry.Preview)
            throw new InvalidOperationException("Expected an isolated test window.");
        var window = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var focused = AgentLabKeys.GetFocus();
        if (focused == 0 || focused != window && !AgentLabKeys.IsChild(window, focused))
            throw new InvalidOperationException("The keyboard focus is outside the test window.");
        if (!AgentLabKeys.PostMessageW(focused, 0x100, 0x1b, 0x00010001) ||
            !AgentLabKeys.PostMessageW(focused, 0x101, 0x1b, unchecked((int)0xc0010001)))
            throw new InvalidOperationException("Unable to post Escape to the test window.");
    }

    async Task CheckAgentModelDialog(Action<bool, string> check)
    {
        if (!Entry.AgentLabVerify || !Entry.Preview || !AgentChatIsVisible || engine.Running || engine.Busy)
            throw new InvalidOperationException("Model dialog checks require the isolated chat.");
        var presenter = AppWindow.Presenter as OverlappedPresenter;
        bool maximized = presenter?.State == OverlappedPresenterState.Maximized;
        if (maximized)
        {
            presenter!.Restore();
            await Task.Delay(200);
        }
        var originalSize = AppWindow.Size;
        double scale = root.XamlRoot.RasterizationScale;
        int chrome = originalSize.Width - (int)Math.Round(root.ActualWidth * scale);
        var model = AgentView<Button>("Model");
        var composer = AgentView<Border>("ComposerSurface");
        var transcript = AgentView<ScrollViewer>("TranscriptScroll");
        var originalModel = agentModel;
        var originalAccount = agentAccount;
        var chatId = CurrentAgentConversationId;
        var savedRows = conversationLines.ToArray();
        var editor = AgentView<TextBox>("Input");
        var savedInput = editor.Text;
        const string draft = "Черновик за окном выбора модели";
        ContentDialog? Picker() => FindAgentTestDialog("Выбор модели", "Подключение и модель");

        async Task WaitFor(Func<bool> ready, string step)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            try
            {
                while (!ready())
                {
                    root.UpdateLayout();
                    await Task.Delay(18, timeout.Token);
                }
            }
            catch (OperationCanceledException)
            {
                var focus = FocusManager.GetFocusedElement(root.XamlRoot) as FrameworkElement;
                throw new InvalidOperationException("Chat-scoped dialog check timed out: " + step +
                    $"; viewport={root.ActualWidth:F1}x{root.ActualHeight:F1} DIP; frame={AppWindow.Size.Width}x{AppWindow.Size.Height} px; scale={scale}; chrome={chrome}; focused=" +
                    (focus == null ? "none" : focus.GetType().Name + " " + focus.Name));
            }
        }
        async Task Resize(int width)
        {
            AppWindow.Resize(new((int)Math.Round(width * scale) + chrome, originalSize.Height));
            await WaitFor(() => Math.Abs(root.ActualWidth - width) < 2, $"resize window to {width} DIP");
            root.UpdateLayout();
            Responsive();
            root.UpdateLayout();
        }
        static void Press(Button button) =>
            ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
        static bool Near(double x, double y) => Math.Abs(x - y) < 1.5;
        static bool SameRect(Rect a, Rect b) => Near(a.X, b.X) && Near(a.Y, b.Y) && Near(a.Width, b.Width) && Near(a.Height, b.Height);
        bool FocusWithin(DependencyObject element)
        {
            for (var current = FocusManager.GetFocusedElement(root.XamlRoot) as DependencyObject; current != null; current = VisualTreeHelper.GetParent(current))
                if (ReferenceEquals(current, element))
                    return true;
            return false;
        }
        async Task<ContentDialog> Open()
        {
            check(model.Focus(FocusState.Keyboard), "The model chooser is reachable from the keyboard");
            Press(model);
            ContentDialog? dialog = null;
            await WaitFor(() => (dialog = Picker()) != null &&
                VisualDescendants<Button>(dialog).Any(b => b.Name == "CloseButton" && b.ActualWidth > 0), "show model chooser inside the chat overlay");
            await WaitFor(() => FocusWithin(dialog!), "focus the opened model chooser");
            return dialog!;
        }
        async Task CheckPosition(ContentDialog dialog, string where)
        {
            root.UpdateLayout();
            var card = VisualDescendants<FrameworkElement>(dialog).FirstOrDefault(e => e.Name == "BackgroundElement" && e.ActualWidth > 0) ?? dialog;
            var panel = VisualBounds(agentPane!, root);
            var content = VisualBounds(card, root);
            var input = VisualBounds(composer, root);
            check(content.Width > 0 && content.Height > 0 && content.Left >= panel.Left - 1 && content.Right <= panel.Right + 1 &&
                content.Top >= panel.Top - 1 && content.Bottom <= input.Top + 1 && input.Top - content.Bottom < 48,
                "The native model chooser is anchored inside the pane above the composer " + where);
            await WaitFor(() => FocusWithin(dialog), "move keyboard focus inside the model chooser " + where);
            check(agentDialogHost!.IsHitTestVisible, "The open model chooser keeps keyboard focus " + where);
        }
        try
        {
            await Resize(1450);
            editor.Text = draft;
            root.UpdateLayout();
            var originalComposer = VisualBounds(composer, root);
            var originalTranscript = VisualBounds(transcript, root);
            var dialog = await Open();
            await CheckPosition(dialog, "in the wide window");
            check(SameRect(originalComposer, VisualBounds(composer, root)) && SameRect(originalTranscript, VisualBounds(transcript, root)),
                "Opening the model chooser leaves the transcript and composer in their original positions");
            var account = VisualDescendants<ComboBox>(dialog).FirstOrDefault(box => AutomationProperties.GetAutomationId(box) == "AgentModelAccount");
            var search = VisualDescendants<TextBox>(dialog).Single(box => AutomationProperties.GetAutomationId(box) == "AgentModelId");
            check((AgentAccounts.List(true).Count == 1 || account?.SelectedItem is AgentAccount) &&
                dialog.PrimaryButtonText == "Выбрать" && dialog.CloseButtonText == "Отмена",
                "The inline chooser exposes the current provider, model field and native actions");
            search.Text = "ui-dismiss-fixture";
            await Task.Delay(260);
            await CaptureElement(root, "agent-dialog-model-wide");
            await Resize(860);
            check(ReferenceEquals(dialog, Picker()) && search.Text == "ui-dismiss-fixture",
                "Resizing keeps the existing chooser and its unsaved model field");
            await CheckPosition(dialog, "in the narrow window");
            var narrowComposer = VisualBounds(composer, root);
            var narrowTranscript = VisualBounds(transcript, root);
            await CaptureElement(root, "agent-dialog-model-narrow");
            PostAgentLabEscape();
            await WaitFor(() => !dialogOpen && Picker() == null, "dismiss native chooser with Escape");
            await WaitFor(() => FocusWithin(model), "return focus to the model button after Escape");
            check(SameRect(narrowComposer, VisualBounds(composer, root)) && SameRect(narrowTranscript, VisualBounds(transcript, root)) &&
                agentModel == originalModel && agentAccount == originalAccount, "Escape preserves layout, model and provider");
            dialog = await Open();
            var close = VisualDescendants<Button>(dialog).Single(b => b.Name == "CloseButton");
            Press(close);
            await WaitFor(() => !dialogOpen && Picker() == null && FocusWithin(model), "cancel and restore focus");
            check(editor.Text == draft && chatId == CurrentAgentConversationId && savedRows.SequenceEqual(conversationLines) &&
                agentModel == originalModel && agentAccount == originalAccount, "Cancelling the model chooser preserves the conversation and draft");
        }
        finally
        {
            Picker()?.Hide();
            editor.Text = savedInput;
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
