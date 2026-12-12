#if FLOWVPN_AGENT_DEV && !FLOWVPN_PACKAGE
using System.Text.Json;

namespace FlowVPN;

internal sealed partial class FluentWindow
{
    static void CheckAgentConversationIcons(Action<bool, string> check)
    {
        var all = AgentChatIcons.All;
        check(all.Count >= 100 && all.Select(i => i.Id).Distinct(StringComparer.Ordinal).Count() == all.Count &&
            all.Select(i => i.Glyph).Distinct(StringComparer.Ordinal).Count() == all.Count &&
            all.All(i => i.Id.All(char.IsAsciiLetterLower) && i.Glyph is [>= '\uE000' and <= '\uF8FF'] &&
                AgentChatIcons.Glyph(i.Id) == i.Glyph && !string.IsNullOrWhiteSpace(i.Meaning)),
            "The chat icon catalog has distinct stable IDs, Fluent glyphs and model descriptions");
        string[] originalIds = ["chat", "network", "globe", "wifi", "shield", "lock", "key", "server", "chart", "speed",
            "clock", "history", "search", "diagnostics", "tools", "settings", "apps", "code", "document", "folder",
            "list", "book", "lightbulb", "flag", "star", "link", "sync", "download", "mail", "computer", "pin", "cloud"];
        check(originalIds.All(AgentChatIcons.Contains) && AgentChatIcons.Glyph("unknown") == AgentChatIcons.Glyph("chat"),
            "Previously saved conversation icon IDs still resolve");
        var choices = AgentChatIcons.Choices.Split('\n').ToHashSet(StringComparer.Ordinal);
        check(choices.Count == all.Count && all.All(i => choices.Contains($"{i.Id}: {i.Meaning}")) &&
            ConversationMetadataInstructions.StartsWith(ConversationMetadataTask, StringComparison.Ordinal) &&
            ConversationMetadataInstructions.EndsWith(AgentChatIcons.Choices, StringComparison.Ordinal) &&
            ConversationMetadataInstructions.Length < 3500,
            "The metadata instruction lists each ID with its meaning within a compact prompt");
        check(all.All(i =>
        {
            string json = JsonSerializer.Serialize(new
            {
                icon = i.Id,
                title = "Проверка маршрута"
            });
            return TryReadConversationMetadata(json, out string title, out string id) && title == "Проверка маршрута" && id == i.Id;
        }), "Every catalog ID is accepted with a valid Unicode title in either JSON property order");
        string[] rejected =
        [
            """{"title":"A","icon":"NOT-REGISTERED"}""",
            """{"title":"A","icon":"VPN"}""",
            """{"title":"A","icon":"vpn","extra":false}""",
            """{"title":"A","icon":"vpn","icon":"chat"}""",
            """{"title":"A","icon":null}""",
            """{"title":"","icon":"vpn"}""",
            """{"title":"one\nline","icon":"vpn"}""",
            """{"title":"one\u2029line","icon":"vpn"}""",
            """{"title":"\uD800","icon":"vpn"}""",
            """{"icon":"vpn"}""",
            """[{"title":"A","icon":"vpn"}]""",
            """Here is the result: {"title":"A","icon":"vpn"}""",
            "```json\n{\"title\":\"A\",\"icon\":\"vpn\"}\n```"
        ];
        check(rejected.All(json => !TryReadConversationMetadata(json, out var title, out var icon) &&
            title == "" && icon == ""), "Invalid metadata never returns a partial title or icon");
    }
}
#endif
