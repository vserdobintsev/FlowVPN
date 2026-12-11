namespace FlowVPN;

internal sealed record AgentChatIcon(string Id, string Glyph, string Meaning);

internal static class AgentChatIcons
{
    // IDs are persisted. Glyphs share the same mapping in Segoe Fluent Icons and Segoe MDL2 Assets.
    internal static IReadOnlyList<AgentChatIcon> All
    {
        get;
    } = Array.AsReadOnly<AgentChatIcon>(
    [
        // Connections and routing.
        new("chat", "\uE8BD", "general conversation"),
        new("vpn", "\uE705", "VPN tunnels"),
        new("network", "\uE968", "network topology"),
        new("globe", "\uE774", "internet access"),
        new("wifi", "\uE701", "wireless LAN"),
        new("ethernet", "\uE839", "wired LAN"),
        new("router", "\uEB77", "home router"),
        new("adapter", "\uEDA3", "network interfaces"),
        new("hotspot", "\uE88A", "connection sharing"),
        new("cellular", "\uEC05", "mobile data"),
        new("bluetooth", "\uE702", "wireless peripherals"),
        new("server", "\uE965", "server endpoints"),
        new("routing", "\uE816", "routes and gateways"),
        new("dns", "\uE780", "DNS name resolution"),
        new("proxy", "\uE8AB", "proxy relays"),
        new("split", "\uE8B1", "split tunneling"),
        new("layers", "\uE81E", "network layers"),
        new("filter", "\uE71C", "filtering rules"),
        new("blocklist", "\uECE4", "blocked domains"),
        new("website", "\uEB41", "sites and domains"),
        new("link", "\uE71B", "URLs and links"),
        new("location", "\uE707", "server regions"),
        new("offline", "\uE871", "lost connectivity"),
        new("cloud", "\uE753", "hosted services"),

        // Security, access and identity.
        new("shield", "\uEA18", "security policy"),
        new("firewall", "\uF0EF", "firewall rules"),
        new("lock", "\uE72E", "encryption"),
        new("key", "\uE8D7", "API keys"),
        new("certificate", "\uEB95", "TLS certificates"),
        new("fingerprint", "\uE928", "biometric sign-in"),
        new("privacy", "\uE727", "private browsing"),
        new("account", "\uE77B", "user profiles"),
        new("team", "\uE716", "shared accounts"),
        new("badge", "\uF427", "identity verification"),
        new("admin", "\uE7EF", "administrator rights"),

        // Monitoring and troubleshooting.
        new("chart", "\uE9D2", "traffic trends"),
        new("speed", "\uEC4A", "throughput"),
        new("latency", "\uE916", "latency and ping"),
        new("clock", "\uE823", "timing and timeouts"),
        new("history", "\uE81C", "past sessions"),
        new("diagnostics", "\uE9D9", "connection diagnostics"),
        new("bug", "\uEBE8", "software defects"),
        new("warning", "\uE7BA", "warnings and errors"),
        new("search", "\uE721", "investigation"),
        new("tools", "\uE90F", "troubleshooting fixes"),
        new("log", "\uF0E3", "event logs"),
        new("usage", "\uEB05", "usage breakdown"),
        new("quota", "\uE94C", "limits and quotas"),
        new("health", "\uEB51", "service health"),
        new("battery", "\uE86A", "energy efficiency"),
        new("disk", "\uEDA2", "disk space"),

        // Devices, apps and configuration.
        new("computer", "\uE7F8", "laptops and PCs"),
        new("monitor", "\uE7FB", "external displays"),
        new("phone", "\uE8EA", "smartphones"),
        new("tablet", "\uE70A", "tablets"),
        new("printer", "\uE749", "printers"),
        new("usb", "\uE88E", "USB devices"),
        new("keyboard", "\uE765", "keyboard shortcuts"),
        new("mouse", "\uE962", "pointer controls"),
        new("headset", "\uE95B", "headsets and calls"),
        new("camera", "\uE722", "image capture"),
        new("vm", "\uEEA3", "virtual machines"),
        new("apps", "\uE71D", "installed applications"),
        new("settings", "\uE713", "general settings"),
        new("tuning", "\uE9E9", "fine tuning"),
        new("module", "\uEA86", "optional modules"),
        new("package", "\uE7B8", "installation packages"),
        new("sync", "\uE895", "synchronization"),
        new("download", "\uE896", "downloads and updates"),
        new("upload", "\uE898", "uploads"),
        new("schedule", "\uE787", "schedules"),
        new("power", "\uE7E8", "startup and shutdown"),

        // Files, development and data.
        new("code", "\uE943", "source code"),
        new("terminal", "\uE756", "command line"),
        new("automation", "\uE99A", "agent automation"),
        new("document", "\uE8A5", "text documents"),
        new("folder", "\uE8B7", "file management"),
        new("archive", "\uF012", "compressed archives"),
        new("save", "\uE74E", "saving changes"),
        new("backup", "\uE78C", "backups and restore"),
        new("clipboard", "\uE77F", "clipboard contents"),
        new("attachment", "\uE723", "file attachments"),
        new("list", "\uEA37", "rule lists"),
        new("checklist", "\uE9D5", "verification steps"),
        new("book", "\uE736", "guides and documentation"),
        new("help", "\uE897", "how-to questions"),
        new("language", "\uF2B7", "language settings"),
        new("note", "\uE70B", "notes and drafts"),
        new("lightbulb", "\uEA80", "ideas and suggestions"),
        new("flag", "\uE7C1", "milestones"),
        new("star", "\uE734", "favorites"),
        new("pin", "\uE718", "pinned items"),
        new("tag", "\uE8EC", "labels and categories"),

        // Everyday uses.
        new("home", "\uE80F", "home use"),
        new("work", "\uE821", "office tasks"),
        new("travel", "\uE709", "travel and roaming"),
        new("games", "\uE7FC", "online gaming"),
        new("video", "\uE714", "video streaming"),
        new("music", "\uEC4F", "music services"),
        new("photo", "\uEB9F", "photo libraries"),
        new("mail", "\uE715", "email delivery"),
        new("meeting", "\uE8AA", "online meetings"),
        new("news", "\uF000", "news feeds"),
        new("shopping", "\uE7BF", "online shopping"),
        new("billing", "\uE8C7", "payments and billing"),
        new("notifications", "\uEA8F", "notifications"),
        new("accessibility", "\uE776", "accessibility"),
        new("theme", "\uE790", "interface themes"),
    ]);

    static readonly Dictionary<string, AgentChatIcon> ById = All.ToDictionary(icon => icon.Id, StringComparer.Ordinal);
    internal static string Choices { get; } = string.Join("\n", All.Select(icon => $"{icon.Id}: {icon.Meaning}"));

    internal static bool Contains(string key) => ById.ContainsKey(key);
    internal static string Glyph(string key) => ById.GetValueOrDefault(key, ById["chat"]).Glyph;
}
