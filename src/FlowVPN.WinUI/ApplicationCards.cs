using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
namespace FlowVPN;

internal sealed partial class FluentWindow
{
    List<DetectedPreset> detectedPresets = [];
    Task<List<DetectedPreset>>? presetScan;

    // The UI starts all scans. Share an ongoing inventory, but always discover
    // again on a later refresh so installations and removals become visible.
    Task<List<DetectedPreset>> DiscoverPresets(CancellationToken token)
    {
        if (presetScan is not { IsCompleted: false })
            presetScan = Task.Run(() => AppPresets.Discover(windowLifetime.Token), windowLifetime.Token);
        return presetScan.WaitAsync(token);
    }

    async Task InitializePresets()
    {
        if (!Entry.VisualTest && !settings.Profiles.Any(profile => profile.Apps.Count > 0)) return;
        try
        {
            detectedPresets = await DiscoverPresets(windowLifetime.Token);
            if (windowClosed) return;
            if (CatalogRuleMigration.Apply(settings.Profiles.SelectMany(p => p.Apps), detectedPresets)) Store.Save(settings);
            ReleaseAppCards(releaseHeaders: true); // Preserve any selection and expansion made during startup.
            BindAll();
        }
        catch (OperationCanceledException) when (windowClosed) { }
        catch (Exception error) when (!Entry.VisualTest && !Entry.ReleaseUiTest)
        {
            ReportBackgroundError("catalog", error);
        }
    }
    CancellationTokenSource? groupIcons;
    readonly HashSet<ApplicationGroup> selectedApplications = [];
    readonly List<(ApplicationGroup Group, Expander Card, Image Icon)> applicationCards = [];
    Dictionary<string, (bool Selected, bool Expanded)>? savedAppCards;
    string? savedCardsProfileId, boundAppsProfileId;
    bool appDetailsReleased, appsNeedBinding;

    void ReleaseAppCards(bool releaseHeaders)
    {
        if (savedAppCards != null) return;
        groupIcons?.Cancel();
        groupIcons?.Dispose();
        groupIcons = null;
        var list = C<ListView>("AppList");
        // Keep the current list's lightweight headers and scroll position for a
        // quick return. Under pressure, even those containers can be rebuilt.
        if (page == 0 && !releaseHeaders && !appsNeedBinding)
        {
            foreach (var (_, card, image) in applicationCards)
            {
                if (card.Content != null) card.Content = null;
                if (image.Source == null) continue;
                image.Source = null;
                if (image.Tag is FontIcon placeholder) placeholder.Visibility = Visibility.Visible;
            }
            appDetailsReleased = true;
            return;
        }
        savedCardsProfileId = boundAppsProfileId;
        savedAppCards = new(StringComparer.OrdinalIgnoreCase);
        foreach (var item in list.Items.OfType<ListViewItem>())
            if (item.Tag is ApplicationGroup group && item.Content is Expander expander &&
                (expander.IsExpanded || selectedApplications.Contains(group)))
                savedAppCards[group.Id] = (selectedApplications.Contains(group), expander.IsExpanded);
        selectedApplications.Clear();
        applicationCards.Clear();
        list.Items.Clear();
    }

    void RestoreAppCards()
    {
        if (page != 0) return;
        if (appsNeedBinding || savedAppCards != null) BindApplications(Profile);
        else if (appDetailsReleased)
        {
            appDetailsReleased = false;
            groupIcons = new();
            foreach (var (group, card, image) in applicationCards)
            {
                if (card.IsExpanded) card.Content = ApplicationDetails(group);
                LoadApplicationIcon(group, image, groupIcons.Token);
            }
        }
    }

    void BindApplications(VpnProfile? profile)
    {
        if (inTray || page != 0) { appsNeedBinding = true; return; }
        appsNeedBinding = appDetailsReleased = false;
        boundAppsProfileId = profile?.Id;
        var saved = savedCardsProfileId == profile?.Id ? savedAppCards : null;
        savedAppCards = null;
        savedCardsProfileId = null;
        groupIcons?.Cancel();
        groupIcons?.Dispose();
        groupIcons = new();
        var list = C<ListView>("AppList");
        selectedApplications.Clear();
        applicationCards.Clear();
        list.Items.Clear();
        var groups = ApplicationGroups.Create(profile?.Apps ?? [], detectedPresets);
        foreach (var group in groups)
            list.Items.Add(ApplicationCard(group, groupIcons.Token, saved?.GetValueOrDefault(group.Id) ?? default));
        C<TextBlock>("RuleCount").Text = (groups.Any(g => detectedPresets.Any(p => p.Id == g.Id && p.Definition.ParentId.Length > 0)) ? "Приложений и расширений: " : "Приложений: ") + groups.Count;
        ToolTipService.SetToolTip(C<TextBlock>("RuleCount"), "Компоненты каждого приложения собраны в одну раскрываемую карточку.");
        list.Visibility = groups.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        C<TextBlock>("EmptyApps").Visibility = groups.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        C<Button>("RemoveApps").IsEnabled = selectedApplications.Count > 0;
    }
    ListViewItem ApplicationCard(ApplicationGroup group, CancellationToken token, (bool Selected, bool Expanded) state)
    {
        var header = new Grid { ColumnSpacing = 12, MinHeight = 42, HorizontalAlignment = HorizontalAlignment.Stretch };
        header.ColumnDefinitions.Add(new()
        {
            Width = new GridLength(30)
        });
        header.ColumnDefinitions.Add(new()
        {
            Width = new GridLength(36)
        });
        header.ColumnDefinitions.Add(new()
        {
            Width = new GridLength(1, GridUnitType.Star)
        });
        var selection = new CheckBox { MinWidth = 0, Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Center };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(selection, "Выбрать приложение «" + group.Name + "»");
        selection.Checked += (_, _) => { selectedApplications.Add(group); C<Button>("RemoveApps").IsEnabled = true; };
        selection.Unchecked += (_, _) => { selectedApplications.Remove(group); C<Button>("RemoveApps").IsEnabled = selectedApplications.Count > 0; };
        if (state.Selected) selection.IsChecked = true;
        header.Children.Add(selection);
        var placeholder = new FontIcon { Glyph = "\uE71D", FontSize = 22, Opacity = .55 };
        var image = new Image { Width = 32, Height = 32, Tag = placeholder };
        var icon = new Grid { Width = 36, Height = 36 };
        icon.Children.Add(placeholder);
        icon.Children.Add(image);
        Grid.SetColumn(icon, 1);
        header.Children.Add(icon);
        var labels = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(Text(group.Name, 14, true));
        labels.Children.Add(new TextBlock { Text = "Компонентов: " + group.Rules.Count, FontSize = 12, Opacity = .65 });
        Grid.SetColumn(labels, 2);
        header.Children.Add(labels);
        var expander = new Expander
        {
            Header = header,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        expander.Expanding += (_, _) => expander.Content ??= ApplicationDetails(group);
        if (state.Expanded)
        {
            expander.Content = ApplicationDetails(group);
            expander.IsExpanded = true;
        }
        // Expander has a fixed header template width unless explicitly stretched to its list item.
        var item = new ListViewItem
        {
            Content = expander,
            Tag = group,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(0),
            Margin = new Thickness(0, 3, 0, 3)
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(item, group.Name + ", компонентов: " + group.Rules.Count);
        applicationCards.Add((group, expander, image));
        LoadApplicationIcon(group, image, token);
        return item;
    }
    void LoadApplicationIcon(ApplicationGroup group, Image image, CancellationToken token)
    {
        if (group.IconPath.Length == 0) return;
        var app = new CatalogApp { Name = group.Name, Path = group.IconPath, IconPath = group.IconPath, Rules = group.Rules };
        _ = LoadCatalogIcons([new(app.Id, image)], [app], token);
    }
    StackPanel ApplicationDetails(ApplicationGroup group)
    {
        var detail = new StackPanel { Spacing = 14 };
        foreach (var rule in group.Rules)
        {
            var component = new Grid { ColumnSpacing = 10 };
            component.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            component.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            component.Children.Add(ComponentPresentation.Create(rule));
            var remove = new Button
            {
                Content = new FontIcon { Glyph = "\uE74D", FontSize = 14 },
                VerticalAlignment = VerticalAlignment.Top,
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0)
            };
            ToolTipService.SetToolTip(remove, "Убрать компонент из профиля");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(remove, "Убрать компонент: " + rule.Name);
            remove.Click += (_, _) => { if (Profile != null) { Profile.Apps.Remove(rule); Save(); BindProfile(); } };
            Grid.SetColumn(remove, 1);
            component.Children.Add(remove);
            detail.Children.Add(component);
        }
        return detail;
    }
    void RemoveApplications()
    {
        if (Profile == null)
            return;
        var groups = selectedApplications.ToArray();
        foreach (var group in groups)
            foreach (var rule in group.Rules)
                Profile.Apps.Remove(rule);
        Save();
        BindProfile();
    }
}
