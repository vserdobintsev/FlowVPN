namespace FlowVPN;

internal static class SettingsEdits
{
    static void Persist(Settings settings, Action restore) => Persist(() => Store.Save(settings), restore);

    internal static void Persist(Action save, Action restore)
    {
        try
        {
            save();
        }
        catch { restore(); throw; }
    }

    internal static void AddProfile(Settings settings, VpnProfile profile, bool completeOnboarding)
    {
        string previous = settings.SelectedProfileId;
        bool completed = settings.ProfileOnboardingCompleted;
        settings.Profiles.Add(profile);
        settings.SelectedProfileId = profile.Id;
        settings.ProfileOnboardingCompleted |= completeOnboarding;
        Persist(settings, () =>
        {
            settings.Profiles.Remove(profile);
            settings.SelectedProfileId = previous;
            settings.ProfileOnboardingCompleted = completed;
        });
    }

    internal static void DeleteProfile(Settings settings, VpnProfile profile)
    {
        int index = settings.Profiles.IndexOf(profile);
        if (index < 0)
            return;
        string previous = settings.SelectedProfileId;
        settings.Profiles.RemoveAt(index);
        if (previous == profile.Id)
            settings.SelectedProfileId = settings.Profiles.FirstOrDefault()?.Id ?? "";
        Persist(settings, () =>
        {
            settings.Profiles.Insert(index, profile);
            settings.SelectedProfileId = previous;
        });
    }

    internal static void RenameSource(Settings settings, VpnSource source, string name)
    {
        string previous = source.Name;
        source.Name = name;
        Persist(settings, () => source.Name = previous);
    }

    internal static void DeleteSource(Settings settings, VpnSource source)
    {
        if (settings.Profiles.Any(profile => profile.SourceId == source.Id))
            throw new InvalidOperationException("Подключение используется профилем. Сначала выберите другой источник в этом профиле.");
        int index = settings.Sources.IndexOf(source);
        if (index < 0)
            return;
        settings.Sources.RemoveAt(index);
        Persist(settings, () => settings.Sources.Insert(index, source));
    }

    internal static (int Added, int Duplicates, VpnSource? Selected, bool NeedsModule) ImportSources(Settings settings, IReadOnlyList<VpnSource> sources)
    {
        var previous = settings.Sources;
        var merged = new List<VpnSource>(previous);
        VpnSource? selected = null;
        bool needsModule = false;
        foreach (var source in sources)
        {
            needsModule |= ModuleTransport.RequiredModule(source) != null;
            selected = merged.FirstOrDefault(item => Store.SameSource(item, source));
            if (selected != null)
                continue;
            merged.Add(source);
            selected = source;
        }
        int added = merged.Count - previous.Count;
        if (added != 0)
        {
            settings.Sources = merged;
            Persist(settings, () => settings.Sources = previous);
        }
        return (added, sources.Count - added, selected, needsModule);
    }
}
