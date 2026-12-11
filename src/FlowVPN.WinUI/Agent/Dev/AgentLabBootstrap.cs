#if FLOWVPN_AGENT_DEV
namespace FlowVPN;

internal static class AgentLabBootstrap
{
    private const string SourceId = "00000000000000000000f10a1ab00000";

    // Entry has already selected and validated the developer-only data root and initialized Store.
    internal static void Initialize()
    {
        if (!Entry.AgentLab)
            throw new InvalidOperationException("Сначала откройте лабораторию агента.");
        var settings = Store.Load();
        bool changed = false;
        if (settings.Sources.All(s => s.Id != SourceId))
        {
            settings.Sources.Add(new VpnSource { Id = SourceId, Name = "Источник лаборатории", Kind = "Outline", Origin = "Локальный пример" });
            changed = true;
        }
        void Profile(string id, string name)
        {
            if (settings.Profiles.Any(p => p.Id == id))
                return;
            settings.Profiles.Add(new VpnProfile { Id = id, Name = name, SourceId = SourceId, Icon = "network" });
            changed = true;
        }
        Profile(AgentLabFixtures.PrimaryProfile, "Лаборатория · основной профиль");
        Profile(AgentLabFixtures.SecondaryProfile, "Лаборатория · резервный профиль");
        if (!settings.Profiles.Any(p => p.Id == settings.SelectedProfileId))
        {
            settings.SelectedProfileId = AgentLabFixtures.PrimaryProfile;
            changed = true;
        }
        if (!File.Exists(Store.SettingsPath))
        {
            settings.AgentEnabled = true;
            settings.ProfileOnboardingCompleted = true;
            settings.StartInTray = false;
            settings.AutoUpdateRules = false;
            settings.Updates.CheckWhileOpen = false;
            settings.BaseRulesEnabled = false;
            changed = true;
        }
        if (changed)
            Store.Save(settings);

        var accounts = AgentAccounts.List();
        void Account(string url, string name, string key)
        {
            if (accounts.Any(a => a.BaseUrl == url))
                return;
            AgentAccounts.Save(new("", "custom", name, url, true, null, ModelId: AgentLabFixtures.Model), key);
        }
        Account(AgentLabFixtures.Primary, "Лаборатория · основное", AgentLabFixtures.PrimaryKey);
        Account(AgentLabFixtures.Secondary, "Лаборатория · резервное", AgentLabFixtures.SecondaryKey);
    }
}
#endif
