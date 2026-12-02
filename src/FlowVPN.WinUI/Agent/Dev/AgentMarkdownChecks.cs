#if FLOWVPN_AGENT_DEV && !FLOWVPN_PACKAGE
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;

namespace FlowVPN;

internal sealed partial class FluentWindow
{
    async Task CheckAgentMarkdown(Action<bool, string> check)
    {
        const string sample = """
            ## Инструменты FlowVPN

            **Состояние и профили**

            - `vpn_status` — статус движка и активный профиль.
            - `vpn_profiles` — сохранённые профили.

            > Для текущего сеанса доступна *сводка*.

            ~~~json
            {"running":false}
            ~~~

            | Инструмент | Доступ |
            | --- | --- |
            | vpn_status | Чтение |
            """;
        var view = new AgentMarkdownView(_ => { });
        view.Render(sample);
        var feed = AgentView<StackPanel>("Transcript");
        var welcome = AgentView<StackPanel>("StartHere");
        var oldVisibility = welcome.Visibility;
        var oldTheme = root.RequestedTheme;
        feed.Children.Add(view.Element);
        welcome.Visibility = Visibility.Collapsed;
        try
        {
            root.UpdateLayout();
            check(view.Element.Children[0] is TextBlock title &&
                  AutomationProperties.GetHeadingLevel(title) == AutomationHeadingLevel.Level2 && title.Text == "Инструменты FlowVPN",
                  "Markdown headings are native accessible headings");
            var children = VisualDescendants<TextBlock>(view.Element).ToArray();
            check(children.Any(t => t.Inlines.OfType<Span>().Any(s => s.FontWeight.Weight == FontWeights.Bold.Weight)) &&
                  children.Count(t => t.Text == "•") == 2 &&
                  children.Any(t => t.Inlines.OfType<Run>().Any(r => r.Text == "vpn_status" && r.FontFamily.Source.Contains("Mono"))),
                  "The tools example displays emphasis, real list markers and monospace names without Markdown punctuation");
            check(children.Any(t => t.Text.Contains("{\"running\":false}")) &&
                  children.Any(t => t.Text == "Доступ" && t.FontWeight.Weight == FontWeights.SemiBold.Weight) &&
                  VisualDescendants<Button>(view.Element).Any(b => AutomationProperties.GetName(b) == "Скопировать код"),
                  "Fenced code retains its contents and copy command; pipe tables have styled native cells");

            foreach (var theme in new[] { ElementTheme.Light, ElementTheme.Dark })
            {
                root.RequestedTheme = theme;
                root.UpdateLayout();
                await Task.Delay(100);
                await CaptureElement(agentPane!, "agent-markdown-" + theme.ToString().ToLowerInvariant());
            }
        }
        finally
        {
            feed.Children.Remove(view.Element);
            welcome.Visibility = oldVisibility;
            root.RequestedTheme = oldTheme;
        }
        view.Render("**Состояние**\n\nТек", streaming: true);
        var prefix = view.Element.Children[0];
        view.Render("**Состояние**\n\nТекст", streaming: true);
        check(ReferenceEquals(prefix, view.Element.Children[0]) && view.Text.EndsWith("Текст"),
              "A streaming delta preserves completed Markdown controls and the original source");
        view.Render("[справка](https://example.org/guide) [команда](file:///C:/test) ![описание](https://example.org/image.png) <script>alert(1)</script>");
        var links = VisualDescendants<TextBlock>(view.Element).SelectMany(t => t.Inlines).OfType<Hyperlink>().ToArray();
        check(links.Length == 1 && links[0].NavigateUri.AbsoluteUri == "https://example.org/guide" &&
              !VisualDescendants<Image>(view.Element).Any(),
              "Only explicit web links become hyperlinks; images and raw HTML create no external content");
        string nested = string.Concat(Enumerable.Repeat("> ", 64)) + "текст";
        view.Render(nested);
        check(view.Element.Children.Count == 1 && view.Element.Children[0] is TextBlock fallback && fallback.Text == nested,
              "An excessively nested response remains readable and copyable without failing the chat run");
    }
}
#endif
