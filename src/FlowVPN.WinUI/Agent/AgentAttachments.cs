using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Forms = System.Windows.Forms;

namespace FlowVPN;

internal sealed record AgentAttachment(string Name, string? Text, AgentImage? Image)
{
    const uint MaxFileBytes = 5 * 1024 * 1024;
    const uint MaxPixels = 12_000_000;
    internal static bool HasImageExtension(string path) => Path.GetExtension(path).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg";

    internal static async Task<AgentAttachment> Read(string path, CancellationToken token)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
        string extension = Path.GetExtension(path).ToLowerInvariant(), name = Path.GetFileName(path);
        if (HasImageExtension(path))
        {
            using var source = file.AsRandomAccessStream();
            return await ReadImage(source, name, clipboard: false, token);
        }
        if (extension is not (".txt" or ".md" or ".log" or ".json" or ".csv" or ".yaml" or ".yml" or ".xml" or ".ini" or ".conf"))
            throw new InvalidDataException("Выберите текстовый файл, PNG или JPEG.");
        if (file.Length > 128 * 1024)
            throw new InvalidDataException("Текстовый файл слишком велик. Выберите фрагмент до 128 КиБ.");
        using var textReader = new StreamReader(file, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true);
        string text;
        try
        {
            text = await textReader.ReadToEndAsync(token);
        }
        catch (DecoderFallbackException) { throw new InvalidDataException("Сохраните текстовый файл в UTF-8."); }
        if (text.Length > 64000 || text.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')))
            throw new InvalidDataException("Допускается обычный текст до 64 000 знаков.");
        return new(name, text, null);
    }

    internal static async Task<AgentAttachment> ReadImage(IRandomAccessStream source, string name, bool clipboard, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // Windows commonly presents a screenshot as an uncompressed BMP.
        ulong maxInput = clipboard ? MaxPixels * 4 + 1024 * 1024 : MaxFileBytes;
        if (source.Size is 0 || source.Size > maxInput)
            throw new InvalidDataException("Изображение слишком велико. Выберите меньший фрагмент.");
        source.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(source).AsTask(token);
        var codec = decoder.DecoderInformation.CodecId;
        bool raw = clipboard && codec == BitmapDecoder.BmpDecoderId;
        if (!raw && (codec != BitmapDecoder.PngDecoderId && codec != BitmapDecoder.JpegDecoderId || source.Size > MaxFileBytes))
            throw new InvalidDataException("Выберите изображение PNG или JPEG до 5 МиБ.");
        if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0 || (ulong)decoder.PixelWidth * decoder.PixelHeight > MaxPixels)
            throw new InvalidDataException("Выберите изображение до 12 мегапикселей.");
        double scale = Math.Min(1, 1600d / Math.Max(decoder.PixelWidth, decoder.PixelHeight));
        var transform = new BitmapTransform
        {
            ScaledWidth = (uint)Math.Max(1, decoder.PixelWidth * scale),
            ScaledHeight = (uint)Math.Max(1, decoder.PixelHeight * scale)
        };
        using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb).AsTask(token);
        using var output = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output).AsTask(token);
        encoder.SetSoftwareBitmap(bitmap);
        await encoder.FlushAsync().AsTask(token);
        if (output.Size > 4 * 1024 * 1024)
            throw new InvalidDataException("Изображение после обработки превышает 4 МиБ. Выберите меньший фрагмент.");
        output.Seek(0);
        using var reader = output.AsStreamForRead();
        byte[] png = new byte[checked((int)output.Size)];
        await reader.ReadExactlyAsync(png, token);
        return new(name, null, new AgentImage("image/png", png));
    }
}

internal sealed partial class FluentWindow
{
    readonly List<AgentAttachment> agentAttachments = [];
    readonly SemaphoreSlim attachmentReader = new(1);
    int pendingAttachments, attachmentDraft;

    async Task PickAgentAttachment()
    {
        CheckAttachmentSlots();
        using var picker = new Forms.OpenFileDialog
        {
            Multiselect = false,
            Filter = "Текст и изображения|*.txt;*.md;*.log;*.json;*.csv;*.yaml;*.yml;*.xml;*.ini;*.conf;*.png;*.jpg;*.jpeg"
        };
        if (picker.ShowDialog(new HwndOwner(this)) != Forms.DialogResult.OK || agentModuleLifetime == null)
            return;
        var path = picker.FileName;
        await AddAgentAttachment(token => AgentAttachment.Read(path, token), AgentAttachment.HasImageExtension(path));
    }

    void CheckAttachmentSlots(int requested = 1)
    {
        if (requested > 4 - pendingAttachments - agentAttachments.Count)
            throw new InvalidOperationException("В одном сообщении можно прикрепить до четырёх файлов.");
    }

    void HookAgentPaste(TextBox composer)
    {
        bool PasteImage(bool repeated)
        {
            Task? work;
            try
            {
                work = TryPasteAgentImage(Clipboard.GetContent(), repeated,
                    () => [.. Forms.Clipboard.GetFileDropList().Cast<string>()]);
            }
            catch (Exception error) when (error is ExternalException or UnauthorizedAccessException or InvalidOperationException) { return false; }
            if (work == null)
                return false;
            _ = AgentUi(() => work);
            return true;
        }

        // The native text editor can disable Paste for image-only clipboards.
        composer.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Windows.System.VirtualKey.V)
                return;
            static bool Down(Windows.System.VirtualKey key) => Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key)
                .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
            if (Down(Windows.System.VirtualKey.Control) && !Down(Windows.System.VirtualKey.Menu) && !Down(Windows.System.VirtualKey.Shift))
                e.Handled = PasteImage(e.KeyStatus.WasKeyDown);
        };
        composer.Paste += (_, e) => { if (PasteImage(false)) e.Handled = true; };
    }

    Task? TryPasteAgentImage(DataPackageView content, bool repeated = false, Func<string[]>? fileDropNames = null)
    {
        bool bitmap = content.Contains(StandardDataFormats.Bitmap);
        if (bitmap || content.Contains("PNG"))
        {
            if (repeated)
                return Task.CompletedTask;
            return AddAgentAttachment(async token =>
            {
                object data = bitmap ? await content.GetBitmapAsync().AsTask(token) : await content.GetDataAsync("PNG").AsTask(token);
                const string name = "Изображение из буфера.png";
                if (data is IRandomAccessStream borrowed)
                {
                    // Some clipboard owners expose a seekable stream that cannot be cloned.
                    // The DataPackage retains this instance for subsequent paste gestures.
                    ulong position = borrowed.Position;
                    try
                    {
                        return await AgentAttachment.ReadImage(borrowed, name, clipboard: true, token);
                    }
                    finally { borrowed.Seek(position); }
                }
                using var stream = data switch
                {
                    IRandomAccessStreamReference reference => await reference.OpenReadAsync().AsTask(token),
                    IBuffer buffer when buffer.Length <= 5 * 1024 * 1024 => BufferedPng(buffer),
                    _ => throw new InvalidDataException("Не удалось прочитать изображение из буфера.")
                };
                return await AgentAttachment.ReadImage(stream, name, clipboard: true, token);
            }, image: true);
        }
        if (fileDropNames == null || !content.Contains(StandardDataFormats.StorageItems))
            return null;
        // CF_HDROP contains path strings. Reading those strings does not resolve shell/UNC items.
        var names = fileDropNames();
        if (names.Length == 0 || !names.All(AgentAttachment.HasImageExtension))
            return null;
        if (repeated)
            return Task.CompletedTask;
        return AddAgentAttachments(async token =>
        {
            List<AgentAttachment> files = [];
            foreach (var name in names)
            {
                token.ThrowIfCancellationRequested();
                if (!LocalPathPolicy.TryFile(name, out string path, allowLocalLinks: false) ||
                    File.GetAttributes(path).HasFlag(FileAttributes.Offline))
                    throw new InvalidDataException("Для вставки выберите изображение, сохранённое на локальном диске.");
                files.Add(await AgentAttachment.Read(path, token));
            }
            return files;
        }, image: true, slots: names.Length);
    }

    static IRandomAccessStream BufferedPng(IBuffer buffer)
    {
        using var reader = DataReader.FromBuffer(buffer);
        byte[] bytes = new byte[checked((int)buffer.Length)];
        reader.ReadBytes(bytes);
        return new MemoryStream(bytes, writable: false).AsRandomAccessStream();
    }

    Task AddAgentAttachment(Func<CancellationToken, Task<AgentAttachment>> read, bool image) =>
        AddAgentAttachments(async token => [await read(token)], image, 1);

    async Task AddAgentAttachments(Func<CancellationToken, Task<List<AgentAttachment>>> read, bool image, int slots)
    {
        if (agentModuleLifetime == null || conversationNavigating || conversationLoader != null || windowClosed)
            return;
        void CheckModel()
        {
            if (image && agentModel?.Images != true)
                throw new InvalidOperationException("Сначала выберите модель, которая принимает изображения.");
        }
        CheckAttachmentSlots(slots);
        CheckModel();
        int draft = attachmentDraft;
        var account = agentAccount;
        var token = agentModuleLifetime.Token;
        bool Current() => draft == attachmentDraft && agentAccount == account &&
            !conversationNavigating && !windowClosed && !token.IsCancellationRequested;
        pendingAttachments += slots;
        UpdateAgentSend();
        try
        {
            await attachmentReader.WaitAsync(token);
            List<AgentAttachment> attachments;
            try
            {
                if (!Current())
                    return;
                attachments = await read(token);
            }
            finally { attachmentReader.Release(); }
            if (!Current())
                return;
            CheckModel();
            CheckAgentDraftBudget(new(AgentView<TextBox>("Input").Text.Trim(), [.. agentAttachments, .. attachments], new()));
            agentAttachments.AddRange(attachments);
            SaveCurrentConversation();
        }
        catch (Exception) when (!Current()) { }
        catch (COMException e) { throw new InvalidDataException("Не удалось прочитать изображение. Скопируйте его ещё раз или выберите файл.", e); }
        finally
        {
            if (draft == attachmentDraft)
            {
                pendingAttachments -= slots;
                RenderAgentControls();
            }
        }
    }

    void RenderAgentAttachments()
    {
        AgentView<ScrollViewer>("AttachmentTray").Visibility = agentAttachments.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        var files = AgentView<StackPanel>("Attachments");
        var images = AgentView<StackPanel>("ImageAttachments");
        void Remove(AgentAttachment file)
        {
            if (!CanDispatchChat || !agentAttachments.Remove(file))
                return;
            SaveCurrentConversation();
            RenderAgentControls();
        }
        // Keep the same buttons and decoded thumbnails across provider/status updates.
        foreach (var panel in new[] { files, images })
            for (int i = panel.Children.Count - 1; i >= 0; i--)
                if (panel.Children[i] is FrameworkElement { Tag: AgentAttachment tag } && !agentAttachments.Exists(f => ReferenceEquals(f, tag)))
                    panel.Children.RemoveAt(i);
        foreach (var file in agentAttachments)
        {
            var panel = file.Image == null ? files : images;
            if (panel.Children.OfType<FrameworkElement>().Any(e => ReferenceEquals(e.Tag, file)))
                continue;
            var row = file.Image != null ? AgentImageTile(file, () => Remove(file)) :
                AgentRow(file.Name, () => PreviewAgentAttachment(file), () => Remove(file));
            row.Tag = file;
            panel.Children.Add(row);
        }
        AgentView<ScrollViewer>("ImageStrip").Visibility = images.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        files.Visibility = files.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    Grid AgentImageTile(AgentAttachment file, Action remove)
    {
        var card = new Grid { Width = 108 };
        var image = new Border
        {
            Height = 52,
            CornerRadius = new CornerRadius(6),
            Child = new FontIcon { Glyph = "\uEB9F", FontSize = 18 }
        };
        var label = new TextBlock
        {
            Text = file.Name,
            FontSize = 11,
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(2, 0, 2, 0)
        };
        var content = new StackPanel { Spacing = 2 };
        content.Children.Add(image);
        content.Children.Add(label);
        var open = new Button
        {
            Content = content,
            Padding = new Thickness(3),
            CornerRadius = new CornerRadius(8),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetName(open, "Просмотреть изображение " + file.Name);
        ToolTipService.SetToolTip(open, file.Name);
        open.Click += async (_, _) => await AgentUi(() => PreviewAgentAttachment(file));
        var close = new Button
        {
            Style = (Style)agentPane!.Resources["ImageRemove"],
            Margin = new Thickness(0, 5, 5, 0),
            Content = new FontIcon { Glyph = "\uE711", FontSize = 10 },
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top
        };
        AutomationProperties.SetName(close, "Убрать " + file.Name);
        ToolTipService.SetToolTip(close, "Убрать изображение");
        close.Click += (_, _) => remove();
        card.Children.Add(open);
        card.Children.Add(close);
        _ = LoadThumbnail();
        return card;

        async Task LoadThumbnail()
        {
            try
            {
                var bitmap = await AttachmentBitmap(file.Image!, 192);
                image.Background = new ImageBrush { ImageSource = bitmap, Stretch = Stretch.UniformToFill };
                image.Child = null;
            }
            catch (Exception e) when (e is COMException or IOException or ArgumentException or InvalidDataException)
            {
                // Restored drafts still have their filename, preview and removal controls.
            }
        }
    }

    static async Task<BitmapImage> AttachmentBitmap(AgentImage image, int maxEdge)
    {
        // All stored images are normalized PNGs. Bound the longest decoded side for tall screenshots too.
        var bytes = image.Bytes;
        if (bytes.Length < 24)
            throw new InvalidDataException("Не удалось прочитать изображение.");
        uint width = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16, 4));
        uint height = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(20, 4));
        if (width == 0 || height == 0 || width > 1600 || height > 1600)
            throw new InvalidDataException("Некорректный размер изображения.");
        var bitmap = new BitmapImage();
        if (width > height)
            bitmap.DecodePixelWidth = Math.Min((int)width, maxEdge);
        else
            bitmap.DecodePixelHeight = Math.Min((int)height, maxEdge);
        using var stream = new MemoryStream(bytes, writable: false);
        using var random = stream.AsRandomAccessStream();
        await bitmap.SetSourceAsync(random);
        return bitmap;
    }

    async Task PreviewAgentAttachment(AgentAttachment file)
    {
        if (!CanDispatchChat || !agentAttachments.Contains(file))
            return;
        if (file.Text is string text)
        {
            await Dialog(file.Name, new ScrollViewer { Content = AgentLabel(text), MaxHeight = 300 }, "Закрыть", false, fromAgentChat: true);
            return;
        }
        if (file.Image == null)
            return;
        int draft = attachmentDraft;
        var bitmap = await AttachmentBitmap(file.Image, 900);
        if (draft != attachmentDraft || !CanDispatchChat || !agentAttachments.Contains(file))
            return;
        await Dialog(file.Name, new Image { Source = bitmap, MaxHeight = 340 }, "Закрыть", false, fromAgentChat: true);
    }
}
