#if FLOWVPN_AGENT_DEV && !FLOWVPN_PACKAGE
using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace FlowVPN;

internal sealed partial class FluentWindow
{
    sealed record ChatMotionFrame(double Ms, double Width, double Height, double TranslationX, double TranslationY,
        double RightInset, double BottomInset, double PaneOpacity, double ContentOpacity, double ScrimOpacity, bool ShowsScrim);
    sealed record ChatFrameImage(int Width, int Height, int SourceWidth, int SourceHeight);

    static (double Right, double Bottom) ChatClipInsets(Border pane) => pane.Clip is RectangleGeometry shape
        ? (Math.Max(0, pane.ActualWidth - shape.Rect.Width), Math.Max(0, pane.ActualHeight - shape.Rect.Height))
        : (0, 0);

    async Task CheckAgentChatTransitions(Action<bool, string> check)
    {
        if (!Entry.AgentLabVerify || !Entry.Preview || engine.Running || engine.Busy || !AgentChatIsVisible)
            throw new InvalidOperationException("Explicit transitions require an open, isolated lab conversation.");
        var pane = agentPane!;
        var openOverview = AgentView<Button>("ExpandOverview");
        var close = AgentView<Button>("CompactCommand");
        var input = AgentView<TextBox>("Input");
        var main = C<Grid>("MainArea");
        var id = CurrentAgentConversationId;
        var lines = conversationLines.ToArray();
        var tabs = conversationTabs.ToArray();
        var oldInput = input.Text;
        const string draft = "Черновик при открытии и закрытии чата";
        var presenter = AppWindow.Presenter as OverlappedPresenter;
        bool maximized = presenter?.State == OverlappedPresenterState.Maximized;
        var entryViewport = (Width: root.ActualWidth, Height: root.ActualHeight);
        if (maximized)
        {
            presenter!.Restore();
            await Task.Delay(160);
        }
        var initialSize = AppWindow.Size;
        var restoredViewport = (Width: root.ActualWidth, Height: root.ActualHeight);
        bool? initialMotion = motion.TestEnabled;
        double scale = root.XamlRoot.RasterizationScale;
        int chrome = initialSize.Width - (int)Math.Round(root.ActualWidth * scale);
        var metrics = new List<object>();
        int frames = 0;
        var chatBody = AgentView<Grid>("ChatWorkspace");
        List<ChatMotionFrame>? recording = null;
        long recordingSince = 0;
        void Rendered(object? sender, object args)
        {
            if (!AgentPaneTransitionRunning)
                return;
            frames++;
            if (recording == null)
                return;
            var clip = ChatClipInsets(pane);
            recording.Add(new(Math.Round(Stopwatch.GetElapsedTime(recordingSince).TotalMilliseconds, 2),
                pane.ActualWidth, pane.ActualHeight, pane.Translation.X, pane.Translation.Y, clip.Right, clip.Bottom,
                pane.Opacity, chatBody.Opacity, agentScrim!.Opacity, agentScrim.Visibility == Visibility.Visible));
        }
        static bool MovesInOrder(IEnumerable<double> values, bool increasing, double minimumTravel, double tolerance)
        {
            var v = values.Select(x => increasing ? x : -x).ToArray();
            if (v.Length < 3 || v[^1] - v[0] < minimumTravel)
                return false;
            return v.Any(x => x > v[0] + tolerance && x < v[^1] - tolerance) &&
                v.Zip(v.Skip(1)).All(p => p.Second >= p.First - tolerance);
        }
        async Task Wait(Func<bool> ready, string description)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            try
            {
                while (!ready())
                    await Task.Delay(8, timeout.Token);
            }
            catch (OperationCanceledException)
            {
                var focused = FocusManager.GetFocusedElement(root.XamlRoot) as FrameworkElement;
                throw new InvalidOperationException($"Explicit chat transition timed out: {description}; focus={focused?.Name} ({focused?.GetType().Name})");
            }
        }
        async Task Resize(int width)
        {
            AppWindow.Resize(new((int)Math.Round(width * scale) + chrome, initialSize.Height));
            await Wait(() => Math.Abs(root.ActualWidth * scale - Math.Round(width * scale)) <= .65, "resize to " + width);
            root.UpdateLayout();
        }
        static bool Near(double x, double y) => Math.Abs(x - y) <= 1;
        static bool Same(Rect a, Rect b) => Near(a.X, b.X) && Near(a.Y, b.Y) && Near(a.Width, b.Width) && Near(a.Height, b.Height);
        bool HasOverview(int width) => width >= MinAgentOverviewWindow;
        Button EntryAt(int width) => HasOverview(width) ? openOverview : agentToggle;
        bool ChatUnchanged() => id == CurrentAgentConversationId && lines.SequenceEqual(conversationLines) &&
            tabs.SequenceEqual(conversationTabs) && input.Text == draft;
        bool Resting(int width) => settings.AgentPaneOpen != true && !AgentChatIsVisible && !agentLibraryOpen &&
            agentCompact == HasOverview(width) && (pane.Visibility == Visibility.Visible) == HasOverview(width) &&
            (agentToggle.Visibility == Visibility.Visible) != HasOverview(width) && agentScrim?.Visibility == Visibility.Collapsed;
        bool ExpandedAt(int width)
        {
            bool docked = AgentPaneBounds(width).Dock;
            var box = VisualBounds(pane, root);
            return settings.AgentPaneOpen == true && AgentChatIsVisible && Near(box.Right, root.ActualWidth) &&
                Near(box.Y, 0) && Near(box.Height, root.ActualHeight) && Near(box.Width, EffectiveAgentPaneWidth()) &&
                (agentScrim?.Visibility == Visibility.Visible) != docked &&
                (docked ? VisualBounds(main, root).Right <= box.Left + 1 && Near(agentColumn.ActualWidth, box.Width) :
                    Near(agentColumn.ActualWidth, 0) && VisualBounds(main, root).Right > box.Left + 1);
        }
        async Task Click(Button button, bool opening, int width)
        {
            await Wait(() => !AgentPaneTransitionRunning && button.IsLoaded && button.Visibility == Visibility.Visible &&
                button.IsEnabled && button.ActualWidth > 0, "enable " + button.Name);
            button.Focus(FocusState.Keyboard);
            int initial = frames;
            long start = recordingSince = Stopwatch.GetTimestamp();
            var samples = new List<ChatMotionFrame>();
            recording = samples;
            ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
            await Wait(() => !AgentPaneTransitionRunning && (opening ? ExpandedAt(width) : Resting(width)), button.Name);
            recording = null;
            int animatedFrames = frames - initial;
            check(animatedFrames > 0 && ChatUnchanged(), $"The {width}-DIP {button.Name} action renders the transition and preserves the conversation");
            bool fromOverview = HasOverview(width);
            string direction = opening ? "opening" : "closing";
            bool overlay = !AgentPaneBounds(width).Dock;
            check(MovesInOrder(samples.Select(s => fromOverview ? s.BottomInset : s.TranslationX), !opening, 8, .8),
                $"Three or more measured frames show {width}-DIP {direction} travelling {(fromOverview ? "vertically from the overview" : "horizontally from the edge")}");
            if (fromOverview)
                check(MovesInOrder(samples.Select(s => s.RightInset), !opening, 8, .8) &&
                    MovesInOrder(samples.Select(s => s.ContentOpacity), opening, .2, .01),
                    $"The {width}-DIP overview changes its visible width and reveals or withdraws the transcript progressively");
            else
                check(samples.All(s => Math.Abs(s.BottomInset) <= 1 && Math.Abs(s.RightInset - s.TranslationX) <= 1),
                    $"The {width}-DIP edge transition clips at the viewport edge and keeps the pane at its full visible height");
            check(overlay ? samples.All(s => s.ShowsScrim) && MovesInOrder(samples.Select(s => s.ScrimOpacity), opening, .1, .01)
                          : samples.All(s => !s.ShowsScrim),
                $"The {width}-DIP {direction} uses the appropriate overlay dimming");
            int keep = Math.Min(7, samples.Count);
            var timeline = Enumerable.Range(0, keep)
                .Select(i => samples[(int)Math.Round(i * (samples.Count - 1d) / Math.Max(1, keep - 1))]).ToArray();
            metrics.Add(new
            {
                width,
                action = opening ? "open" : "close",
                button = button.Name,
                frames = animatedFrames,
                elapsedMs = Math.Round(Stopwatch.GetElapsedTime(start).TotalMilliseconds, 1),
                timeline
            });
        }
        async Task RunOverlapping(bool firstOpen, int width)
        {
            int initial = frames;
            var first = SetAgentPane(firstOpen);
            await Wait(() => AgentPaneTransitionRunning && frames > initial, "first frame before reversing");
            var last = SetAgentPane(!firstOpen);
            await Task.WhenAll(first, last).WaitAsync(TimeSpan.FromSeconds(5));
            await Wait(() => !AgentPaneTransitionRunning && (firstOpen ? Resting(width) : ExpandedAt(width)), "last request wins");
            // Give the superseded animation time to post its original completion.
            await Task.Delay(300);
            check(!AgentPaneTransitionRunning && (firstOpen ? Resting(width) : ExpandedAt(width)) && ChatUnchanged(),
                $"Reversing {(firstOpen ? "opening" : "closing")} on a rendered frame at {width} DIP keeps the last requested state");
        }
        CompositionTarget.Rendering += Rendered;
        try
        {
            input.Text = draft;
            motion.TestEnabled = false;
            await SetAgentPane(false);
            motion.TestEnabled = true;
            int approachMidpoint = (int)((OverviewWorkspaceWidth + MinAgentOverviewWindow) / 2);
            foreach (int width in new[] { 860, 1160, approachMidpoint, 1232, 1328, 1440 })
            {
                await Resize(width);
                await Wait(() => !AgentPaneTransitionRunning && Resting(width), "idle at " + width);
                var baseline = VisualBounds(main, root);
                var mini = HasOverview(width) ? VisualBounds(pane, root) : default;
                await Click(EntryAt(width), true, width);
                await Wait(() => input.FocusState != FocusState.Unfocused, "focus the open composer");
                check(close.Content is FontIcon icon &&
                    icon.Glyph == (HasOverview(width) ? "\uE70E" : "\uE711") &&
                    AutomationProperties.GetName(close) == (HasOverview(width) ? "Свернуть чат до обзора" : "Скрыть панель чата"),
                    $"The {width}-DIP chat focuses its composer and exposes its labelled close or collapse button");
                await Click(close, false, width);
                await Wait(() => EntryAt(width).FocusState != FocusState.Unfocused, "return focus to " + EntryAt(width).Name);
                root.UpdateLayout();
                check(Same(baseline, VisualBounds(main, root)) && (!HasOverview(width) || Same(mini, VisualBounds(pane, root))),
                    $"The {width}-DIP close restores the exact page and entry geometry");
                if (width == 1160)
                {
                    await Click(agentToggle, true, width);
                    await Click(agentToggle, false, width);
                }
            }

            // Reverse in both directions, with and without an overview as the resting destination.
            foreach (int width in new[] { 860, 1440 })
            {
                await Resize(width);
                await RunOverlapping(true, width);
                await SetAgentPane(true);
                await RunOverlapping(false, width);
                await SetAgentPane(false);
            }
            await Resize(860);
            await Wait(() => Resting(860) && agentToggle.ActualWidth > 0, "make the shortcut available before the resize scenario");
            check(agentToggle.Focus(FocusState.Keyboard), "The narrow opening shortcut owns keyboard focus before resizing the active transition");
            int beforeResize = frames;
            var opening = SetAgentPane(true);
            await Wait(() => AgentPaneTransitionRunning && frames > beforeResize, "resize an opening overlay");
            await Resize(1440);
            await opening.WaitAsync(TimeSpan.FromSeconds(5));
            await Wait(() => !AgentPaneTransitionRunning && ExpandedAt(1440), "rebase to the dock");
            beforeResize = frames;
            var closing = SetAgentPane(false);
            await Wait(() => AgentPaneTransitionRunning && frames > beforeResize, "resize a closing dock");
            await Resize(860);
            await closing.WaitAsync(TimeSpan.FromSeconds(5));
            await Wait(() => !AgentPaneTransitionRunning && Resting(860), "finish at current narrow width");
            check(ChatUnchanged(), "Resizing during both transitions preserves the exact conversation, open tabs and draft");
            await Wait(() => agentToggle.FocusState != FocusState.Unfocused, "restore keyboard focus to the original narrow shortcut after resizing");
            check(ReferenceEquals(agentToggle, FocusManager.GetFocusedElement(root.XamlRoot)),
                "Closing into the resized window returns keyboard focus to the narrow opening shortcut");

            motion.TestEnabled = false;
            int reducedStart = frames;
            foreach (int width in new[] { 860, 1440 })
            {
                await Resize(width);
                var show = SetAgentPane(true);
                check(!AgentPaneTransitionRunning, $"Reduced motion immediately opens the {width}-DIP chat");
                await show;
                await Wait(() => ExpandedAt(width), "settle reduced-motion open");
                var hide = SetAgentPane(false);
                check(!AgentPaneTransitionRunning, $"Reduced motion immediately closes the {width}-DIP chat");
                await hide;
                await Wait(() => Resting(width), "settle reduced-motion close");
            }
            check(frames == reducedStart && ChatUnchanged(), "Reduced motion produces no animated transition frames and retains the draft");
            Store.Atomic(Path.Combine(Store.Data, "agent-chat-transitions.json"),
                JsonSerializer.SerializeToUtf8Bytes(new
                {
                    samples = metrics,
                    tunnelStarted = engine.Running
                }, Store.JsonOptions));
            if (Environment.GetEnvironmentVariable("FLOWVPN_AGENT_MOTION_SHOTS") == "1")
            {
                motion.TestEnabled = true;
                var captures = new List<object>();
                foreach (int width in new[] { 860, 1232, 1440 })
                {
                    await Resize(width);
                    await Wait(() => Resting(width) && overviewMotionBatch == null, "settle the visual review entry");
                    double miniHeight = HasOverview(width) ? pane.ActualHeight : 0;
                    var formerClip = root.Clip;
                    try
                    {
                        root.Clip = new RectangleGeometry { Rect = new Rect(0, 0, root.ActualWidth, root.ActualHeight) };
                        captures.Add(await CaptureChatTransition(width, true, miniHeight));
                        captures.Add(await CaptureChatTransition(width, false, miniHeight));
                    }
                    finally { root.Clip = formerClip; }
                }
                Store.Atomic(Path.Combine(Store.Data, "agent-chat-motion-shots.json"),
                    JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        renderer = "RenderTargetBitmap",
                        captures
                    }, Store.JsonOptions));
            }
        }
        finally
        {
            CompositionTarget.Rendering -= Rendered;
            motion.TestEnabled = false;
            try
            {
                AppWindow.Resize(initialSize);
                await Wait(() => AppWindow.Size.Width == initialSize.Width && AppWindow.Size.Height == initialSize.Height &&
                    Near(root.ActualWidth, restoredViewport.Width) && Near(root.ActualHeight, restoredViewport.Height),
                    "restore both native frame and XAML viewport");
                if (maximized)
                {
                    presenter!.Maximize();
                    await Wait(() => presenter.State == OverlappedPresenterState.Maximized && Near(root.ActualWidth, entryViewport.Width) &&
                        Near(root.ActualHeight, entryViewport.Height), "restore the maximized viewport");
                }
                await SetAgentPane(true);
                input.Text = oldInput;
                root.UpdateLayout();
            }
            finally { motion.TestEnabled = initialMotion; }
        }
    }

    async Task<object> CaptureChatTransition(int width, bool opening, double miniHeight)
    {
        var pane = agentPane!;
        string direction = opening ? "open" : "close";
        string prefix = $"agent-motion-{width}-{direction}";
        var captures = new List<(string Name, double Progress, double Ms, double X, double Y, double Right, double Bottom, Task<ChatFrameImage> Saved)>();
        long start = Stopwatch.GetTimestamp();
        var motionTask = SetAgentPane(opening);
        double distance = miniHeight > 0 ? pane.ActualHeight - miniHeight : pane.ActualWidth;
        void Rendered(object? sender, object args)
        {
            if (!AgentPaneTransitionRunning || captures.Count == 2 || distance < 1)
                return;
            var clip = ChatClipInsets(pane);
            double remaining = (miniHeight > 0 ? clip.Bottom : pane.Translation.X) / distance;
            double progress = opening ? 1 - remaining : remaining;
            if (progress < (captures.Count == 0 ? .28 : .65) || progress > .92 ||
                (captures.Count > 0 && progress - captures[^1].Progress < .16))
                return;
            string name = $"{prefix}-{captures.Count + 1:D2}";
            captures.Add((name, progress, Stopwatch.GetElapsedTime(start).TotalMilliseconds, pane.Translation.X, pane.Translation.Y,
                clip.Right, clip.Bottom, CaptureChatViewport(name)));
        }
        // Register after the real rendering handler, then request the live frame immediately.
        // Encoding happens asynchronously. This pass runs after the complete numerical measurement.
        CompositionTarget.Rendering += Rendered;
        try
        {
            await motionTask.WaitAsync(TimeSpan.FromSeconds(6));
        }
        finally { CompositionTarget.Rendering -= Rendered; }
        var images = await Task.WhenAll(captures.Select(s => s.Saved));
        root.UpdateLayout();
        string final = prefix + "-settled";
        var finalImage = await CaptureChatViewport(final);
        static string Hash(string name)
        {
            using var image = File.OpenRead(Path.Combine(Store.Root, "design-preview", name + ".png"));
            return Convert.ToHexString(SHA256.HashData(image));
        }
        string finalHash = Hash(final);
        var seen = new HashSet<string>();
        var shots = captures.Select((s, i) =>
        {
            string hash = Hash(s.Name);
            return new
            {
                file = "design-preview/" + s.Name + ".png",
                progress = Math.Round(s.Progress, 3),
                ms = Math.Round(s.Ms, 1),
                x = s.X,
                y = s.Y,
                rightInset = s.Right,
                bottomInset = s.Bottom,
                image = images[i],
                identicalToFinal = hash == finalHash,
                identicalToEarlierFrame = !seen.Add(hash)
            };
        }).ToArray();
        return new
        {
            width,
            direction,
            shots,
            missedIntermediateFrame = shots.Length == 0,
            final = "design-preview/" + final + ".png",
            finalImage
        };
    }

    async Task<ChatFrameImage> CaptureChatViewport(string name)
    {
        double scale = root.XamlRoot.RasterizationScale;
        int width = (int)Math.Round(root.ActualWidth * scale), height = (int)Math.Round(root.ActualHeight * scale);
        var bitmap = new RenderTargetBitmap();
        await bitmap.RenderAsync(root);
        int sourceWidth = bitmap.PixelWidth, sourceHeight = bitmap.PixelHeight;
        if (sourceWidth < width || sourceHeight < height)
            throw new InvalidOperationException($"{name}: image {sourceWidth}x{sourceHeight} does not cover the {width}x{height} client.");
        var buffer = await bitmap.GetPixelsAsync();
        var pixels = new byte[buffer.Length];
        using (var reader = DataReader.FromBuffer(buffer))
            reader.ReadBytes(pixels);
        // RenderTargetBitmap can allocate beyond the physical window for a translated child.
        // Copy native client pixels from its top-left origin. No resampling or composition replay.
        if (sourceWidth != width || sourceHeight != height)
        {
            var client = new byte[checked(4 * width * height)];
            for (int row = 0; row < height; row++)
                System.Buffer.BlockCopy(pixels, 4 * row * sourceWidth, client, 4 * row * width, 4 * width);
            pixels = client;
        }
        using var output = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)width, (uint)height, 96, 96, pixels);
        await encoder.FlushAsync();
        output.Seek(0);
        using var encoded = new DataReader(output);
        uint length = checked((uint)output.Size);
        await encoded.LoadAsync(length);
        var png = new byte[length];
        encoded.ReadBytes(png);
        int pngWidth = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4));
        int pngHeight = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4));
        if (pngWidth != width || pngHeight != height)
            throw new InvalidDataException($"{name}: encoded PNG is {pngWidth}x{pngHeight}; expected {width}x{height}.");
        Store.Atomic(Path.Combine(Store.Root, "design-preview", name + ".png"), png);
        return new(pngWidth, pngHeight, sourceWidth, sourceHeight);
    }
}
#endif
