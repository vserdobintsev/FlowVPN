using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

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
        if (!Entry.VisualTest && !settings.Profiles.Any(profile => profile.Apps.Count > 0))
            return;
        try
        {
            detectedPresets = await DiscoverPresets(windowLifetime.Token);
            if (windowClosed)
                return;
            if (CatalogRuleMigration.Apply(settings.Profiles.SelectMany(p => p.Apps), detectedPresets))
                Store.Save(settings);
            ReleaseAppCards(releaseHeaders: true); // Preserve any selection and expansion made during startup.
            BindAll();
        }
        catch (OperationCanceledException) when (windowClosed) { }
        catch (Exception error) when (!Entry.VisualTest && !Entry.ReleaseUiTest)
        {
            ReportBackgroundError("catalog", error);
        }
    }

    sealed class ApplicationCardView(Expander card)
    {
        public readonly Expander Card = card;
        public readonly CheckBox Selection = (CheckBox)card.FindName("AppCardSelect");
        public readonly TextBlock Name = (TextBlock)card.FindName("AppCardName");
        public readonly TextBlock Components = (TextBlock)card.FindName("AppCardComponents");
        public readonly FontIcon Glyph = (FontIcon)card.FindName("AppCardGlyph");
        public readonly Image Icon = (Image)card.FindName("AppCardIcon");
        public ApplicationGroup? Group;
        public CancellationTokenSource? IconRequest;
    }

    readonly record struct ApplicationScrollPosition(string? AnchorId, double AnchorTop, double ListOffset, double PageOffset);

    const int MaxEagerApplicationGroups = 12;
    readonly HashSet<string> selectedApplications = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> expandedApplications = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<ApplicationCardView> realizedApplicationCards = [];
    List<ApplicationGroup> applicationGroups = [];
    string? boundAppsProfileId;
    ApplicationScrollPosition? savedApplicationScroll;
    int applicationScrollVersion;
    bool appDetailsReleased, appsNeedBinding;

    void HookApplicationCards() => C<ListView>("AppList").ContainerContentChanging += ChangeApplicationCard;

    void DisposeApplicationCards()
    {
        C<ListView>("AppList").ContainerContentChanging -= ChangeApplicationCard;
        ClearApplicationCards();
    }

    void ReleaseAppCards(bool releaseHeaders)
    {
        var list = C<ListView>("AppList");
        if (list.Items.Count == 0)
            return;
        if (page == 0)
            savedApplicationScroll ??= CaptureApplicationScroll(list);
        applicationScrollVersion++;
        appDetailsReleased = true;
        if (page == 0 && !releaseHeaders && !appsNeedBinding)
        {
            // Limit retained icons to the same budget as a short list. A virtualized
            // list can realize many more rows than the user can see.
            var viewport = list.ItemsSource == null ? null : ApplicationListViewport(list);
            int remaining = MaxEagerApplicationGroups;
            foreach (var view in realizedApplicationCards)
            {
                bool keep = list.ItemsSource == null;
                if (!keep && remaining > 0 && viewport != null && view.Card.XamlRoot != null &&
                    view.Icon.Source is Microsoft.UI.Xaml.Media.Imaging.BitmapImage { PixelWidth: > 0 and <= 96, PixelHeight: > 0 and <= 96 })
                {
                    double top = view.Card.TransformToVisual(viewport).TransformPoint(default).Y;
                    keep = top < viewport.ViewportHeight && top + view.Card.ActualHeight > 0;
                    if (keep)
                        remaining--;
                }
                ReleaseApplicationCardAssets(view, keepIcon: keep);
            }
        }
        else
        {
            ClearApplicationCards();
            if (list.ItemsSource != null)
                list.ItemsSource = null;
            else
                list.Items.Clear();
            applicationGroups = [];
            appsNeedBinding = true;
        }
    }

    void RestoreAppCards()
    {
        if (page != 0)
            return;
        if (appsNeedBinding)
            BindApplications(Profile);
        else if (appDetailsReleased)
        {
            appDetailsReleased = false;
            bool virtualized = C<ListView>("AppList").ItemsSource != null;
            foreach (var view in realizedApplicationCards)
                if (!virtualized || view.Card.IsExpanded)
                    RestoreApplicationCardAssets(view);
            RestoreApplicationScroll(retainedItems: true);
            if (virtualized)
                DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
                {
                    if (windowClosed || inTray || appDetailsReleased || appsNeedBinding)
                        return;
                    foreach (var view in realizedApplicationCards)
                        RestoreApplicationCardAssets(view);
                });
        }
    }

    void RememberApplicationScroll()
    {
        applicationScrollVersion++;
        var list = C<ListView>("AppList");
        if (list.Items.Count > 0)
            savedApplicationScroll ??= CaptureApplicationScroll(list);
    }

    bool SameApplicationGroups(List<ApplicationGroup> groups)
    {
        if (applicationGroups.Count != groups.Count)
            return false;
        for (int index = 0; index < groups.Count; index++)
        {
            var old = applicationGroups[index];
            var next = groups[index];
            if (old.Id != next.Id || old.Name != next.Name || old.IconPath != next.IconPath ||
                !old.Rules.SequenceEqual(next.Rules))
                return false;
        }
        return true;
    }

    void BindApplications(VpnProfile? profile)
    {
        bool profileChanged = boundAppsProfileId != profile?.Id;
        if (profileChanged)
        {
            boundAppsProfileId = null;
            applicationScrollVersion++;
            selectedApplications.Clear();
            expandedApplications.Clear();
            savedApplicationScroll = null;
        }
        if (inTray || page != 0)
        {
            appsNeedBinding = true;
            return;
        }
        var list = C<ListView>("AppList");
        var groups = ApplicationGroups.Create(profile?.Apps ?? [], detectedPresets);
        bool virtualize = groups.Count > MaxEagerApplicationGroups;
        bool wasVirtualized = list.ItemsSource != null;
        if (!profileChanged && !appDetailsReleased && list.Items.Count > 0 && SameApplicationGroups(groups))
        {
            appsNeedBinding = false;
            UpdateApplicationSelection();
            RestoreApplicationScroll();
            return;
        }
        if (!profileChanged && list.Items.Count > 0)
            savedApplicationScroll ??= CaptureApplicationScroll(list);

        appsNeedBinding = appDetailsReleased = false;
        boundAppsProfileId = profile?.Id;
        applicationScrollVersion++;
        ClearApplicationCards();
        var currentIds = groups.Select(group => group.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        selectedApplications.IntersectWith(currentIds);
        expandedApplications.IntersectWith(currentIds);
        applicationGroups = groups;
        var template = (DataTemplate)list.Resources["AppCardTemplate"];
        if (virtualize)
        {
            if (!wasVirtualized)
            {
                list.Items.Clear();
                list.ClearValue(ItemsControl.ItemsPanelProperty);
                list.ItemTemplate = template;
            }
            list.ItemsSource = groups;
        }
        else
        {
            if (wasVirtualized)
                list.ItemsSource = null;
            else
                list.Items.Clear();
            list.ItemTemplate = null;
            list.ItemsPanel = (ItemsPanelTemplate)list.Resources["AppCardEagerPanel"];
            foreach (var group in groups)
            {
                var view = CreateApplicationCardView((Expander)template.LoadContent());
                var container = new ListViewItem { Content = view.Card, Style = list.ItemContainerStyle };
                BindApplicationCard(container, view, group);
                list.Items.Add(container);
            }
        }
        C<TextBlock>("RuleCount").Text = (groups.Any(g => detectedPresets.Any(p => p.Id == g.Id && p.Definition.ParentId.Length > 0)) ? "Приложений и расширений: " : "Приложений: ") + groups.Count;
        ToolTipService.SetToolTip(C<TextBlock>("RuleCount"), "Компоненты каждого приложения собраны в одну раскрываемую карточку.");
        list.Visibility = groups.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        C<TextBlock>("EmptyApps").Visibility = groups.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateApplicationSelection();
        RestoreApplicationScroll();
    }

    void ChangeApplicationCard(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (sender.ItemsSource == null)
            return;
        var container = args.ItemContainer;
        if (args.InRecycleQueue)
        {
            if (container.Tag is ApplicationCardView recycled)
            {
                ClearApplicationCard(recycled);
                realizedApplicationCards.Remove(recycled);
            }
            return;
        }
        if (windowClosed || args.Item is not ApplicationGroup group ||
            args.Phase != 0 && !ReferenceEquals(group, sender.ItemFromContainer(container)))
            return;
        if (container.ContentTemplateRoot is not Expander card)
        {
            if (args.Phase == 0)
                args.RegisterUpdateCallback(ChangeApplicationCard);
            return;
        }
        var view = container.Tag as ApplicationCardView;
        if (view == null || view.Card != card)
        {
            if (view != null)
            {
                ClearApplicationCard(view);
                realizedApplicationCards.Remove(view);
            }
            container.Tag = view = CreateApplicationCardView(card);
        }
        if (ReferenceEquals(view.Group, group))
            return;
        ClearApplicationCard(view);
        BindApplicationCard(container, view, group);
    }

    void BindApplicationCard(DependencyObject container, ApplicationCardView view, ApplicationGroup group)
    {
        view.Name.Text = group.Name;
        view.Components.Text = "Компонентов: " + group.Rules.Count;
        view.Selection.IsChecked = selectedApplications.Contains(group.Id);
        view.Card.IsExpanded = expandedApplications.Contains(group.Id);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(view.Selection, "Выбрать приложение «" + group.Name + "»");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(container, group.Name + ", компонентов: " + group.Rules.Count);
        view.Group = group;
        realizedApplicationCards.Add(view);
        if (!inTray && !appDetailsReleased)
            RestoreApplicationCardAssets(view);
    }

    ApplicationCardView CreateApplicationCardView(Expander card)
    {
        var view = new ApplicationCardView(card);
        view.Icon.Tag = view.Glyph;
        void SelectionChanged(object sender, RoutedEventArgs args)
        {
            if (view.Group is not { } group)
                return;
            if (view.Selection.IsChecked == true)
                selectedApplications.Add(group.Id);
            else
                selectedApplications.Remove(group.Id);
            UpdateApplicationSelection();
        }
        view.Selection.Checked += SelectionChanged;
        view.Selection.Unchecked += SelectionChanged;
        card.RegisterPropertyChangedCallback(Expander.IsExpandedProperty, (_, _) =>
        {
            if (view.Group is not { } group)
                return;
            if (card.IsExpanded)
            {
                expandedApplications.Add(group.Id);
                if (!inTray && !appDetailsReleased)
                    card.Content ??= ApplicationDetails(group);
            }
            else
            {
                expandedApplications.Remove(group.Id);
                card.Content = null;
            }
        });
        return view;
    }

    void UpdateApplicationSelection()
    {
        int count = selectedApplications.Count;
        C<TextBlock>("RemoveAppsText").Text = count > 0 ? $"Убрать · {count}" : "Убрать";
        C<Button>("RemoveApps").IsEnabled = count > 0 && Profile?.Mode != "all";
    }

    void ClearApplicationCards()
    {
        foreach (var view in realizedApplicationCards)
            ClearApplicationCard(view);
        realizedApplicationCards.Clear();
    }

    static void ClearApplicationCard(ApplicationCardView view)
    {
        view.Group = null;
        ReleaseApplicationCardAssets(view);
    }

    static void ReleaseApplicationCardAssets(ApplicationCardView view, bool keepIcon = false)
    {
        var pendingIcon = view.IconRequest;
        view.IconRequest = null;
        pendingIcon?.Cancel();
        view.Card.Content = null;
        if (keepIcon)
            return;
        view.Icon.Source = null;
        view.Glyph.Visibility = Visibility.Visible;
    }

    void RestoreApplicationCardAssets(ApplicationCardView view)
    {
        if (view.Group is not { } group)
            return;
        if (view.Card.IsExpanded)
            view.Card.Content ??= ApplicationDetails(group);
        if (group.IconPath.Length > 0 && view.Icon.Source == null && view.IconRequest == null)
            _ = LoadApplicationIcon(view, group);
    }

    async Task LoadApplicationIcon(ApplicationCardView view, ApplicationGroup group)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(windowLifetime.Token);
        view.IconRequest = request;
        var app = new CatalogApp { Name = group.Name, Path = group.IconPath, IconPath = group.IconPath, Rules = group.Rules };
        try
        {
            await LoadCatalogIcons([new(app.Id, view.Icon)], [app], request.Token);
        }
        finally { if (ReferenceEquals(view.IconRequest, request)) view.IconRequest = null; }
    }

    static ScrollViewer? ApplicationListViewport(ListView list)
    {
        for (DependencyObject? element = list.ItemsPanelRoot; element != null && element != list; element = VisualTreeHelper.GetParent(element))
            if (element is ScrollViewer viewer)
                return viewer;
        return null;
    }

    static Expander? ApplicationCardAt(ListView list, int index) =>
        list.ContainerFromIndex(index) is ListViewItem container
            ? container.ContentTemplateRoot as Expander ?? container.Content as Expander
            : null;

    int ApplicationAnchorIndex(string? id) =>
        applicationGroups.FindIndex(group => StringComparer.OrdinalIgnoreCase.Equals(group.Id, id));

    ApplicationScrollPosition? CaptureApplicationScroll(ListView list)
    {
        if (ApplicationListViewport(list) is not { } viewer)
            return null;
        ApplicationGroup? anchor = null;
        double anchorTop = double.PositiveInfinity;
        foreach (var view in realizedApplicationCards)
        {
            if (view.Group == null || view.Card.XamlRoot == null)
                continue;
            double top = view.Card.TransformToVisual(viewer).TransformPoint(new Point()).Y;
            if (top >= viewer.ViewportHeight || top + view.Card.ActualHeight <= 0 || top >= anchorTop)
                continue;
            anchor = view.Group;
            anchorTop = top;
        }
        return new(anchor?.Id, anchor == null ? 0 : anchorTop, viewer.VerticalOffset, C<ScrollViewer>("MainScroll").VerticalOffset);
    }

    bool ApplicationScrollAlreadyRestored(ApplicationScrollPosition position)
    {
        var list = C<ListView>("AppList");
        var viewer = ApplicationListViewport(list);
        if (viewer == null || Math.Abs(viewer.VerticalOffset - position.ListOffset) > .5 ||
            Math.Abs(C<ScrollViewer>("MainScroll").VerticalOffset - position.PageOffset) > .5)
            return false;
        if (position.ListOffset == 0)
            return true;

        int anchorIndex = ApplicationAnchorIndex(position.AnchorId);
        if (anchorIndex < 0 || ApplicationCardAt(list, anchorIndex) is not { XamlRoot: not null } card)
            return false;
        // Reattaching a detail above the viewport can move the anchor during the next layout.
        for (int i = 0; i < anchorIndex; i++)
            if (expandedApplications.Contains(applicationGroups[i].Id))
                return false;
        return Math.Abs(card.TransformToVisual(viewer).TransformPoint(new Point()).Y - position.AnchorTop) <= .5;
    }

    void RestoreApplicationScroll(bool retainedItems = false)
    {
        if (savedApplicationScroll is not { } position)
            return;
        if (retainedItems && ApplicationScrollAlreadyRestored(position))
        {
            savedApplicationScroll = null;
            return;
        }
        int version = applicationScrollVersion;
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (version != applicationScrollVersion || windowClosed || inTray || page != 0)
                return;
            savedApplicationScroll = null;
            var list = C<ListView>("AppList");
            int anchorIndex = ApplicationAnchorIndex(position.AnchorId);
            list.UpdateLayout();
            if (anchorIndex >= 0 && ApplicationCardAt(list, anchorIndex) is not { XamlRoot: not null })
            {
                list.ScrollIntoView(list.Items[anchorIndex], ScrollIntoViewAlignment.Leading);
                list.UpdateLayout();
            }
            if (ApplicationListViewport(list) is { } viewer)
            {
                double offset = position.ListOffset;
                if (anchorIndex >= 0 && ApplicationCardAt(list, anchorIndex) is { XamlRoot: not null } card)
                    offset = viewer.VerticalOffset + card.TransformToVisual(viewer).TransformPoint(new Point()).Y - position.AnchorTop;
                viewer.ChangeView(null, Math.Clamp(offset, 0, viewer.ScrollableHeight), null, true);
            }
            var pageScroll = C<ScrollViewer>("MainScroll");
            pageScroll.ChangeView(null, Math.Min(position.PageOffset, pageScroll.ScrollableHeight), null, true);
        });
    }
    StackPanel ApplicationDetails(ApplicationGroup group)
    {
        var detail = new StackPanel { Spacing = 14 };
        foreach (var rule in group.Rules)
        {
            var component = new Grid { ColumnSpacing = 10 };
            component.ColumnDefinitions.Add(new()
            {
                Width = new GridLength(1, GridUnitType.Star)
            });
            component.ColumnDefinitions.Add(new()
            {
                Width = GridLength.Auto
            });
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
            remove.Click += (_, _) =>
            {
                if (Profile is { } current && current.Apps.Contains(rule))
                    SaveProfileApps(current, current.Apps.FindAll(app => app != rule));
            };
            Grid.SetColumn(remove, 1);
            component.Children.Add(remove);
            detail.Children.Add(component);
        }
        return detail;
    }
    void RemoveApplications()
    {
        if (Profile is not { } profile || profile.Mode == "all" || profile.Id != boundAppsProfileId)
            return;
        var removed = applicationGroups.Where(group => selectedApplications.Contains(group.Id)).SelectMany(group => group.Rules).ToHashSet();
        if (removed.Count != 0)
            SaveProfileApps(profile, profile.Apps.FindAll(rule => !removed.Contains(rule)));
    }

    void AddProfileApps(VpnProfile profile, IEnumerable<AppRule> rules)
    {
        // Merging an existing pattern can also change its group and display metadata.
        var candidate = new VpnProfile { Apps = profile.Apps.ConvertAll(rule => rule.Copy()) };
        ApplicationGroups.Add(candidate, rules);
        SaveProfileApps(profile, candidate.Apps);
    }

    void SaveProfileApps(VpnProfile profile, List<AppRule> updated)
    {
        var previous = profile.Apps;
        if (!TrySaveSetting(() => profile.Apps = updated, () => profile.Apps = previous))
            return;
        BindProfile();
        Pending(profile);
    }
}
