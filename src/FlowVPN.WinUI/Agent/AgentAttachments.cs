using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Forms = System.Windows.Forms;

namespace FlowVPN;

internal sealed record AgentAttachment(string Name, string? Text, AgentImage? Image)
{
    public int Cost => Image?.Bytes.Length ?? (Text?.Length ?? 0) * 2;

    internal static async Task<AgentAttachment> Read(string path, CancellationToken token)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
        string extension = Path.GetExtension(path).ToLowerInvariant(), name = Path.GetFileName(path);
        if (extension is ".jpeg" or ".jpg" or ".png")
        {
            if (file.Length is 0 or > 5 * 1024 * 1024) throw new InvalidDataException("Выберите изображение до 5 МиБ.");
            using var source = file.AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(source).AsTask(token);
            if (decoder.DecoderInformation.CodecId != BitmapDecoder.PngDecoderId && decoder.DecoderInformation.CodecId != BitmapDecoder.JpegDecoderId ||
                (long)decoder.PixelWidth * decoder.PixelHeight > 12_000_000)
                throw new InvalidDataException("Поддерживаются PNG и JPEG до 12 мегапикселей.");
            using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied).AsTask(token);
            using var output = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output).AsTask(token);
            encoder.SetSoftwareBitmap(bitmap);
            double scale = Math.Min(1, 1600d / Math.Max(bitmap.PixelWidth, bitmap.PixelHeight));
            encoder.BitmapTransform.ScaledWidth = (uint)Math.Max(1, bitmap.PixelWidth * scale);
            encoder.BitmapTransform.ScaledHeight = (uint)Math.Max(1, bitmap.PixelHeight * scale);
            await encoder.FlushAsync().AsTask(token);
            if (output.Size > 4 * 1024 * 1024) throw new InvalidDataException("Изображение после обработки превышает 4 МиБ. Выберите меньший фрагмент.");
            output.Seek(0);
            using var reader = output.AsStreamForRead();
            byte[] png = new byte[checked((int)output.Size)];
            await reader.ReadExactlyAsync(png, token);
            return new(name, null, new AgentImage("image/png", png));
        }
        if (extension is not (".txt" or ".md" or ".log" or ".json" or ".csv" or ".yaml" or ".yml" or ".xml" or ".ini" or ".conf"))
            throw new InvalidDataException("Выберите текстовый файл, PNG или JPEG.");
        if (file.Length > 128 * 1024) throw new InvalidDataException("Текстовый файл слишком велик. Выберите фрагмент до 128 КиБ.");
        using var textReader = new StreamReader(file, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true);
        string text;
        try { text = await textReader.ReadToEndAsync(token); }
        catch (DecoderFallbackException) { throw new InvalidDataException("Сохраните текстовый файл в UTF-8."); }
        if (text.Length > 64000 || text.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')))
            throw new InvalidDataException("Допускается обычный текст до 64 000 знаков.");
        return new(name, text, null);
    }
}

internal sealed partial class FluentWindow
{
    readonly List<AgentAttachment> agentAttachments = [];

    async Task PickAgentAttachment()
    {
        if (agentAttachments.Count >= 4) throw new InvalidOperationException("В одном сообщении можно прикрепить до четырёх файлов.");
        using var picker = new Forms.OpenFileDialog { Multiselect = false,
            Filter = "Текст и изображения|*.txt;*.md;*.log;*.json;*.csv;*.yaml;*.yml;*.xml;*.ini;*.conf;*.png;*.jpg;*.jpeg" };
        if (picker.ShowDialog(new HwndOwner(this)) != Forms.DialogResult.OK || agentModuleLifetime == null) return;
        string? chat = CurrentAgentConversationId;
        var token = agentModuleLifetime.Token;
        var attachment = await AgentAttachment.Read(picker.FileName, token);
        token.ThrowIfCancellationRequested();
        if (chat != CurrentAgentConversationId || conversationNavigating) return;
        if (attachment.Image != null && agentModel?.Images != true) throw new InvalidOperationException("Сначала выберите модель, которая принимает изображения.");
        if (AgentMemoryCost() + attachment.Cost > 12 * 1024 * 1024) throw new InvalidOperationException("Лимит вложений чата достигнут. Уберите вложение или начните новый чат.");
        agentAttachments.Add(attachment);
        RenderAgentControls();
    }

    async Task PreviewAgentAttachment(AgentAttachment file)
    {
        if (file.Text is string text)
        {
            await Dialog(file.Name, new ScrollViewer { Content = AgentLabel(text), MaxHeight = 300 }, "Закрыть", false, fromAgentChat: true);
            return;
        }
        if (file.Image == null) return;
        using var stream = new MemoryStream(file.Image.Bytes);
        using var random = stream.AsRandomAccessStream();
        var bitmap = new BitmapImage { DecodePixelWidth = 480 };
        await bitmap.SetSourceAsync(random);
        await Dialog(file.Name, new Image { Source = bitmap, MaxHeight = 340 }, "Закрыть", false, fromAgentChat: true);
    }
}
