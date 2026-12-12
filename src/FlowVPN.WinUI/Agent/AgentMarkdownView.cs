using System.Globalization;
using Markdig;
using Markdig.Extensions.EmphasisExtras;
using Markdig.Extensions.Tables;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using MdBlock = Markdig.Syntax.Block;

namespace FlowVPN;

// Untrusted Markdown is parsed as data. Only the fixed templates below are XAML.
internal sealed class AgentMarkdownView(Action<string> copy)
{
    static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder { MaximumNestingDepth = 40 }
        .DisableHtml().UsePipeTables().UseEmphasisExtras(EmphasisExtraOptions.Strikethrough).Build();
    static readonly FontFamily CodeFont = new("Cascadia Mono, Consolas");
    readonly List<(Type Kind, SourceSpan Span)> blocks = [];
    internal StackPanel Element { get; } = new() { Spacing = 7 };
    internal string Text { get; private set; } = "";
    const int MaxFormattedChars = 96 * 1024;
    const int MaxNodes = 1200;

    internal void Render(string source, bool streaming = false)
    {
        if (source.Length == 0)
        {
            Text = source;
            Element.Children.Clear();
            blocks.Clear();
            return;
        }
        // Preserve completed block controls as a stream grows. Final rendering resolves
        // reference links whose definitions may have arrived later in the response.
        var previous = Text;
        Text = source;
        if (source.Length > MaxFormattedChars)
        {
            Plain(source);
            return;
        }
        MarkdownDocument document;
        try
        {
            document = Markdown.Parse(source, Pipeline);
        }
        catch (ArgumentException)
        {
            // Markdig rejects excessive nesting. Keep the complete reply readable and copyable.
            Plain(source);
            return;
        }
        if (document.Descendants().Take(MaxNodes + 1).Count() > MaxNodes)
        {
            Plain(source);
            return;
        }

        int kept = 0;
        if (streaming && source.StartsWith(previous, StringComparison.Ordinal))
        {
            while (kept < blocks.Count && kept < document.Count)
            {
                var block = document[kept];
                if (blocks[kept].Kind != block.GetType() || blocks[kept].Span != block.Span)
                    break;
                kept++;
            }
        }
        // In plain fallback there is one text control and no entry in blocks.
        while (Element.Children.Count > kept)
            Element.Children.RemoveAt(Element.Children.Count - 1);
        if (blocks.Count > kept)
            blocks.RemoveRange(kept, blocks.Count - kept);
        for (int i = kept; i < document.Count; i++)
        {
            var block = document[i];
            // Definitions can affect the document without occupying a visible row.
            var control = Block(block) ?? new Border { Visibility = Visibility.Collapsed };
            Element.Children.Add(control);
            blocks.Add((block.GetType(), block.Span));
        }
    }

    void Plain(string source)
    {
        if (blocks.Count == 0 && Element.Children.Count == 1 && Element.Children[0] is TextBlock old)
            old.Text = source;
        else
        {
            blocks.Clear();
            Element.Children.Clear();
            Element.Children.Add(Label(source));
        }
    }

    static TextBlock Label(string text = "") => new()
    {
        Text = text,
        IsTextSelectionEnabled = true,
        TextWrapping = TextWrapping.Wrap,
        FontSize = 14,
        LineHeight = 20
    };

    UIElement? Block(MdBlock block)
    {
        switch (block)
        {
            case HeadingBlock heading:
                var title = Paragraph(heading);
                title.FontSize = heading.Level switch
                {
                    1 => 21,
                    2 => 18,
                    3 => 16,
                    _ => 14
                };
                title.LineHeight = title.FontSize + 6;
                title.FontWeight = FontWeights.SemiBold;
                title.Margin = new Thickness(0, 4, 0, 0);
                AutomationProperties.SetHeadingLevel(title, (AutomationHeadingLevel)heading.Level);
                return title;
            case ParagraphBlock paragraph:
                return Paragraph(paragraph);
            case CodeBlock code:
                return Code(code);
            case ListBlock list:
                return List(list);
            case QuoteBlock quote:
                var frame = (Border)XamlReader.Load("""
                    <Border xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" Padding="10,2,4,2"
                            BorderThickness="3,0,0,0" BorderBrush="{ThemeResource AccentTextFillColorPrimaryBrush}"/>
                    """);
                frame.Child = Children(quote);
                return frame;
            case Table table:
                return TableView(table);
            case ThematicBreakBlock:
                return (Border)XamlReader.Load("""
                    <Border xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" Height="1"
                            Margin="0,4" Background="{ThemeResource DividerStrokeColorDefaultBrush}"/>
                    """);
            default:
                return null;
        }
    }

    StackPanel Children(ContainerBlock container)
    {
        var panel = new StackPanel { Spacing = 4 };
        foreach (var block in container)
            if (Block(block) is { } child)
                panel.Children.Add(child);
        return panel;
    }

    static TextBlock Paragraph(LeafBlock leaf)
    {
        var text = Label();
        if (leaf.Inline?.FirstChild is LiteralInline { NextSibling: null } only)
            text.Text = only.Content.ToString();
        else if (leaf.Inline != null)
            Inlines(leaf.Inline, text.Inlines);
        return text;
    }

    StackPanel List(ListBlock list)
    {
        var panel = new StackPanel { Spacing = list.IsLoose ? 6 : 3 };
        long.TryParse(list.OrderedStart, NumberStyles.None, CultureInfo.InvariantCulture, out long index);
        foreach (var item in list.OfType<ListItemBlock>())
        {
            var row = new Grid { ColumnSpacing = 6 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var marker = Label(list.IsOrdered ? index++.ToString(CultureInfo.InvariantCulture) + "." : "•");
            marker.MinWidth = 12;
            marker.TextAlignment = TextAlignment.Right;
            marker.IsTextSelectionEnabled = false;
            row.Children.Add(marker);
            var contents = Children(item);
            Grid.SetColumn(contents, 1);
            row.Children.Add(contents);
            panel.Children.Add(row);
        }
        return panel;
    }

    UIElement Code(CodeBlock code)
    {
        string body = code.Lines.ToString();
        var card = (Border)XamlReader.Load("""
            <Border xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" Padding="10,6,8,9"
                    CornerRadius="8" BorderThickness="1" Background="{ThemeResource CardBackgroundFillColorDefaultBrush}"
                    BorderBrush="{ThemeResource CardStrokeColorDefaultBrush}"/>
            """);
        var group = new StackPanel { Spacing = 3 };
        var top = new Grid();
        string language = (code as FencedCodeBlock)?.Info?.Trim() ?? "";
        var caption = Label(language.Length > 0 ? language : "Код");
        caption.FontSize = 12;
        caption.VerticalAlignment = VerticalAlignment.Center;
        caption.FontWeight = FontWeights.SemiBold;
        caption.TextTrimming = TextTrimming.CharacterEllipsis;
        caption.TextWrapping = TextWrapping.NoWrap;
        caption.Margin = new Thickness(0, 0, 36, 0);
        top.Children.Add(caption);
        var button = CopyButton("Скопировать код", () => copy(body));
        button.HorizontalAlignment = HorizontalAlignment.Right;
        top.Children.Add(button);
        group.Children.Add(top);
        var text = Label(body);
        text.FontFamily = CodeFont;
        text.FontSize = 13;
        group.Children.Add(text);
        card.Child = group;
        return card;
    }

    internal static Button CopyButton(string title, Action action)
    {
        var button = new Button
        {
            Width = 28,
            Height = 26,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(0),
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0)),
            BorderThickness = new Thickness(0),
            Content = new FontIcon { Glyph = "\uE8C8", FontSize = 13 }
        };
        AutomationProperties.SetName(button, title);
        ToolTipService.SetToolTip(button, title);
        button.Click += (_, _) => action();
        return button;
    }

    UIElement TableView(Table table)
    {
        var grid = new Grid { ColumnSpacing = 1, RowSpacing = 1 };
        // Keep wide tables inside the message; the page itself never scrolls horizontally.
        int count = Math.Max(1, table.ColumnDefinitions.Count);
        for (int c = 0; c < count; c++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        int rowIndex = 0;
        foreach (var row in table.OfType<TableRow>())
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            int column = 0;
            foreach (var cell in row.OfType<TableCell>())
            {
                if (column >= count)
                    break;
                var border = (Border)XamlReader.Load("""
                    <Border xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" Padding="7,4"
                            Background="{ThemeResource CardBackgroundFillColorDefaultBrush}"/>
                    """);
                var content = Children(cell);
                content.MaxWidth = 200;
                if (row.IsHeader)
                    foreach (var label in content.Children.OfType<TextBlock>())
                        label.FontWeight = FontWeights.SemiBold;
                border.Child = content;
                Grid.SetRow(border, rowIndex);
                Grid.SetColumn(border, column++);
                grid.Children.Add(border);
            }
            rowIndex++;
        }
        return new ScrollViewer
        {
            Content = grid,
            HorizontalScrollMode = ScrollMode.Enabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            IsTabStop = false
        };
    }

    static void Inlines(ContainerInline parent, InlineCollection output)
    {
        foreach (var inline in parent)
        {
            switch (inline)
            {
                case LiteralInline literal:
                    output.Add(new Run { Text = literal.Content.ToString() });
                    break;
                case CodeInline code:
                    output.Add(new Run { Text = code.Content, FontFamily = CodeFont });
                    break;
                case LineBreakInline:
                    output.Add(new LineBreak());
                    break;
                case HtmlEntityInline entity:
                    output.Add(new Run { Text = entity.Transcoded.ToString() });
                    break;
                case EmphasisInline emphasis:
                    var span = new Span();
                    if (emphasis.DelimiterChar == '~')
                        span.TextDecorations = Windows.UI.Text.TextDecorations.Strikethrough;
                    else if (emphasis.DelimiterCount == 2)
                        span.FontWeight = FontWeights.Bold;
                    else
                        span.FontStyle = Windows.UI.Text.FontStyle.Italic;
                    Inlines(emphasis, span.Inlines);
                    output.Add(span);
                    break;
                case LinkInline link when !link.IsImage && SafeUrl(link.Url) is { } target:
                    var hyperlink = Link(target);
                    Inlines(link, hyperlink.Inlines);
                    output.Add(hyperlink);
                    break;
                case AutolinkInline auto:
                    if (!auto.IsEmail && SafeUrl(auto.Url) is { } autoUri)
                    {
                        var anchored = Link(autoUri);
                        anchored.Inlines.Add(new Run { Text = auto.Url });
                        output.Add(anchored);
                    }
                    else
                        output.Add(new Run { Text = auto.Url });
                    break;
                case ContainerInline container:
                    // Images become their alt text. Rejected URI schemes retain the human-readable label.
                    Inlines(container, output);
                    break;
            }
        }
    }

    static Uri? SafeUrl(string? input) =>
        input is { Length: > 0 and <= 2048 } && !input.Any(char.IsControl) &&
        Uri.TryCreate(input, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" &&
        uri.Host.Length > 0 && uri.UserInfo.Length == 0 ? uri : null;

    static Hyperlink Link(Uri target)
    {
        var link = new Hyperlink { NavigateUri = target };
        ToolTipService.SetToolTip(link, target.AbsoluteUri);
        AutomationProperties.SetHelpText(link, target.AbsoluteUri);
        return link;
    }
}
