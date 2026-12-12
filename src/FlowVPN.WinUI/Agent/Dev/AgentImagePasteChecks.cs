#if FLOWVPN_AGENT_DEV && !FLOWVPN_PACKAGE
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace FlowVPN;

internal sealed partial class FluentWindow
{
    async Task CheckAgentImagePaste(Action<bool, string> check)
    {
        var prior = agentModel!;
        var textOnly = new DataPackage();
        textOnly.SetText("Текст из буфера");
        check(TryPasteAgentImage(textOnly.GetView()) == null,
            "A plain-text paste stays in the native editor");
        // Exercise the Windows bitmap transfer contract without touching the system clipboard.
        using var stream = new InMemoryRandomAccessStream();
        const int width = 240, height = 144;
        byte[] pixels = new byte[4 * width * height];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                bool bar = x is > 16 and < 220 && (x % 19 is > 2 and < 15) && y is > 25 and < 121 && y > 114 - (x * 17 / 19 % 89);
                int i = (y * width + x) * 4;
                pixels[i] = bar ? (byte)190 : (byte)(80 + x / 5);
                pixels[i + 1] = bar ? (byte)212 : (byte)(48 + y / 5);
                pixels[i + 2] = bar ? (byte)81 : (byte)35;
                pixels[i + 3] = 255;
            }
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.BmpEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, width, height, 96, 96, pixels);
        await encoder.FlushAsync();
        stream.Seek(0);
        var transfer = new DataPackage();
        transfer.SetBitmap(RandomAccessStreamReference.CreateFromStream(stream));
        transfer.SetText("Текстовое представление изображения");
        var view = transfer.GetView();
        var editor = AgentView<TextBox>("Input");
        editor.Text = "Мой черновик";
        agentModel = prior with
        {
            Images = true
        };
        string path = Path.Combine(Store.Run, "График теста.png");
        try
        {
            await TryPasteAgentImage(view)!;
            await TryPasteAgentImage(view, repeated: true)!;
            var pasted = agentAttachments.Single();
            check(pasted.Image?.MediaType == "image/png" && editor.Text == "Мой черновик" && agentQueue.Count == 0,
                "A pasted Windows bitmap becomes one normalized PNG and preserves the draft without sending it");
            await File.WriteAllBytesAsync(path, pasted.Image!.Bytes);
            await AddAgentAttachment(token => AgentAttachment.Read(path, token), image: true);
            var strip = AgentView<StackPanel>("ImageAttachments");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            while (VisualDescendants<Border>(strip).Count(b => b.Background is ImageBrush { ImageSource: not null }) < 2)
                await Task.Delay(30, timeout.Token);
            var firstTile = (Grid)strip.Children[0];
            RenderAgentControls();
            root.UpdateLayout();
            check(strip.Children.Count == 2 && ReferenceEquals(firstTile, strip.Children[0]) && firstTile.ActualHeight > 40 &&
                AgentView<ScrollViewer>("AttachmentTray").Visibility == Visibility.Visible &&
                AutomationProperties.GetName((Button)firstTile.Children[0]).Contains(pasted.Name, StringComparison.Ordinal),
                "Picked and pasted images have visible, labelled thumbnails that survive status refresh");
            var previousTheme = root.RequestedTheme;
            try
            {
                foreach (var theme in new[] { ElementTheme.Light, ElementTheme.Dark })
                {
                    root.RequestedTheme = theme;
                    root.UpdateLayout();
                    await Task.Delay(180);
                    await CaptureElement(agentPane!, "agent-image-attachments-" + theme.ToString().ToLowerInvariant());
                }
            }
            finally { root.RequestedTheme = previousTheme; }
            var remove = new ButtonAutomationPeer((Button)firstTile.Children[1]);
            ((IInvokeProvider)remove.GetPattern(PatternInterface.Invoke)).Invoke();
            while (agentAttachments.Count == 2)
                await Task.Delay(10, timeout.Token);
            check(agentAttachments.Single().Name == Path.GetFileName(path) && strip.Children.Count == 1,
                "Removing a thumbnail preserves its neighbor");

            using var rawPng = new MemoryStream(pasted.Image.Bytes).AsRandomAccessStream();
            var pngOnly = new DataPackage();
            pngOnly.SetData("PNG", rawPng);
            await TryPasteAgentImage(pngOnly.GetView())!;
            var explorer = new DataPackage();
            explorer.SetStorageItems([await Windows.Storage.StorageFile.GetFileFromPathAsync(path)]);
            await TryPasteAgentImage(explorer.GetView(), fileDropNames: () => [path, path])!;
            bool tooMany = false;
            try
            {
                await TryPasteAgentImage(view)!;
            }
            catch (InvalidOperationException) { tooMany = true; }
            check(agentAttachments.Count == 4 && tooMany && agentAttachments.All(a => a.Image?.MediaType == "image/png"),
                "Registered PNG and Explorer images share normalization and the four-attachment limit");
            agentAttachments.RemoveRange(1, 3);
            bool remoteRejected = false;
            try
            {
                await TryPasteAgentImage(explorer.GetView(), fileDropNames: () => [@"\\example.invalid\share\image.png"])!;
            }
            catch (InvalidDataException) { remoteRejected = true; }
            check(remoteRejected && agentAttachments.Count == 1, "Remote file-drop paths are rejected before file access");

            agentModel = prior with
            {
                Images = false
            };
            bool rejected = false;
            try
            {
                await TryPasteAgentImage(view)!;
            }
            catch (InvalidOperationException) { rejected = true; }
            check(rejected && agentAttachments.Count == 1, "Text-only models reject image paste before reading bitmap data");
            agentModel = prior with
            {
                Images = true
            };
            var delayed = new TaskCompletionSource<AgentAttachment>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = AddAgentAttachment(_ => delayed.Task, image: true);
            await SubmitAgentMessage();
            check(!AgentView<Button>("Send").IsEnabled && agentQueue.Count == 0 && editor.Text == "Мой черновик",
                "Enter cannot submit an incomplete attachment");
            ClearAgentConversation();
            delayed.SetResult(pasted);
            await pending;
            check(agentAttachments.Count == 0 && pendingAttachments == 0, "A completed clipboard read cannot land in a different chat");
        }
        finally
        {
            File.Delete(path);
            agentModel = prior;
            ClearAgentConversation();
            RenderAgentControls();
        }
    }
}
#endif
