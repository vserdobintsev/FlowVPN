using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
namespace FlowVPN;

internal sealed partial class FluentWindow
{
    void AttachProfileActions(ListViewItem item, VpnProfile profile, Grid host)
    {
        var gear = new Button
        {
            Content = new FontIcon { Glyph = "\uE713", FontSize = 14 },
            Width = 28,
            Height = 30,
            MinWidth = 0,
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(7),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        ToolTipService.SetToolTip(gear, "Название и оформление профиля");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(gear, "Изменить профиль «" + profile.Name + "»");
        bool pointerOver = false;
        void UpdateVisibility()
        {
            bool visible = !compact && (pointerOver || item.FocusState == FocusState.Keyboard || gear.FocusState == FocusState.Keyboard);
            gear.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            // Reserve the action slot so hovering never changes text truncation.
            if (host.Children[0] is FrameworkElement normal)
                normal.Margin = compact ? new Thickness(0) : new Thickness(0, 0, 32, 0);
        }
        item.PointerEntered += (_, _) => { pointerOver = true; UpdateVisibility(); };
        item.PointerExited += (_, _) => { pointerOver = false; UpdateVisibility(); };
        item.PointerCanceled += (_, _) => { pointerOver = false; UpdateVisibility(); };
        // Wait for both focus properties to settle when focus moves from the row to its button.
        // Property callbacks also cover a change of input mode on an already focused row.
        item.RegisterPropertyChangedCallback(UIElement.FocusStateProperty, (_, _) => DispatcherQueue.TryEnqueue(UpdateVisibility));
        gear.RegisterPropertyChangedCallback(UIElement.FocusStateProperty, (_, _) => DispatcherQueue.TryEnqueue(UpdateVisibility));
        gear.Click += async (_, _) => { try { await EditProfileIdentity(profile); } catch (Exception e) { await Message(e.Message); } };
        host.SizeChanged += (_, _) => UpdateVisibility();
        host.Children.Add(gear);
        UpdateVisibility();
        item.ContextFlyout = ProfileActions(profile);
    }
    bool TrySaveSetting(Action edit, Action rollback, Action? restoreControls = null)
    {
        edit();
        try
        {
            SettingsEdits.Persist(() => Store.Save(settings), rollback);
            return true;
        }
        catch (Exception error)
        {
            // Finish the native selection callback before restoring its controls or showing a dialog.
            DispatcherQueue.TryEnqueue(async () =>
            {
                if (windowClosed)
                    return;
                if (restoreControls == null)
                    SelectPage(page);
                else
                {
                    bool previous = binding;
                    binding = true;
                    try
                    {
                        restoreControls();
                    }
                    finally { binding = previous; }
                }
                await Message(ProfileSaveError(error), "Не удалось сохранить настройки");
            });
            return false;
        }
    }

    static string ProfileSaveError(Exception error) => error switch
    {
        IOException when (error.HResult & 0xffff) is 32 or 33 => "Файл настроек сейчас занят. Повторите попытку чуть позже.",
        IOException when (error.HResult & 0xffff) is 39 or 112 => "На диске нет места для записи настроек. Освободите место и повторите попытку.",
        UnauthorizedAccessException => "Нет доступа к файлу настроек. Проверьте права на запись.",
        IOException => "Не удалось записать файл настроек. Проверьте доступ к папке приложения и повторите попытку.",
        _ => error.Message
    };

    void SelectProfile(VpnProfile profile, int destination = 0)
    {
        if (windowClosed || !settings.Profiles.Contains(profile))
            return;
        string previous = settings.SelectedProfileId;
        if (previous != profile.Id && !TrySaveSetting(() => settings.SelectedProfileId = profile.Id, () => settings.SelectedProfileId = previous))
            return;
        SelectPage(destination);
        SetTrayState();
    }

    void ChangeProfileMode(ComboBox sender)
    {
        if (binding || windowClosed || Profile is not { } profile || sender.SelectedIndex is < 0 or > 2)
            return;
        string mode = sender.SelectedIndex switch
        {
            1 => "exclude",
            2 => "all",
            _ => "include"
        };
        string previous = profile.Mode;
        if (previous == mode || !TrySaveSetting(() => profile.Mode = mode, () => profile.Mode = previous))
            return;
        BindProfile();
        if (engine.ActiveProfileId == profile.Id)
            Pending();
    }
    MenuFlyout ProfileActions(VpnProfile profile) => Menu(
        ("Название и оформление…", () => EditProfileIdentity(profile)),
        ("Настройки профиля", () => { SelectProfile(profile, 4); return Task.CompletedTask; }
    ),
        ("Создать копию", () => { DuplicateProfile(profile); return Task.CompletedTask; }
    ),
        ("Удалить профиль", () => DeleteProfile(profile)));
    void DuplicateProfile(VpnProfile profile)
    {
        var copy = System.Text.Json.JsonSerializer.Deserialize<VpnProfile>(System.Text.Json.JsonSerializer.Serialize(profile))!;
        copy.Id = Guid.NewGuid().ToString("N");
        copy.Name += " · копия";
        SettingsEdits.AddProfile(settings, copy, completeOnboarding: false);
        BindAll();
        SelectPage(4);
    }
    async Task DeleteProfile(VpnProfile profile)
    {
        if (engine.Busy)
        {
            await Message("Дождитесь завершения подключения или отключения.");
            return;
        }
        if (engine.ActiveProfileId == profile.Id)
        {
            await Message("Сначала отключите этот профиль.");
            return;
        }
        if (await Dialog("Удалить профиль?", new TextBlock { Text = "«" + profile.Name + "» будет удалён. Общие подключения и база блокировок сохранятся.", TextWrapping = TextWrapping.Wrap, MaxWidth = 440 }, "Удалить") != ContentDialogResult.Primary)
            return;
        if (windowClosed)
            return;
        if (engine.Busy || engine.ActiveProfileId == profile.Id)
        {
            await Message("Сначала отключите этот профиль.");
            return;
        }
        SettingsEdits.DeleteProfile(settings, profile);
        BindAll();
        SelectPage(0);
    }
    void HookProfileSettings()
    {
        C<ScrollViewer>("ProfileSettingsScroll").SizeChanged += (_, _) => LayoutProfileSettings();
        Hook("EditIdentityButton", EditProfileIcon);
        Hook("ProfileSitesButton", EditDomains);
        Hook("ProfileReconnectButton", () => Connect(reconnect: true));
        Hook("ProfileAppsButton", () => { SelectPage(0); return Task.CompletedTask; });
        Hook("DuplicateProfileButton", () => { if (Profile != null) DuplicateProfile(Profile); return Task.CompletedTask; });
        Hook("DeleteProfileButton", () => Profile == null ? Task.CompletedTask : DeleteProfile(Profile));
        C<ComboBox>("ProfileSourceCombo").SelectionChanged += (_, _) => ChangeProfileSource(C<ComboBox>("ProfileSourceCombo"));
        C<ComboBox>("ProfileModeCombo").SelectionChanged += (sender, _) => ChangeProfileMode((ComboBox)sender);
    }
    void BindProfileSettings(VpnProfile? profile)
    {
        C<TextBlock>("IdentityName").Text = profile?.Name ?? "Создайте профиль";
        C<Border>("IdentityGlyph").Child = profile == null ? null : ProfileGlyph(profile, false);
        C<ComboBox>("ProfileModeCombo").SelectedIndex = profile?.Mode == "all" ? 2 : profile?.Mode == "exclude" ? 1 : 0;
        foreach (string name in new[] { "EditIdentityButton", "ProfileSitesButton", "ProfileAppsButton", "DuplicateProfileButton", "DeleteProfileButton" })
            C<Button>(name).IsEnabled = profile != null;
        C<TextBlock>("ProfileSitesLabel").Text = "Сайты через VPN" + (profile?.Domains.Count > 0 ? " · " + profile.Domains.Count : "");
    }

    void RefreshProfileSourceOptions()
    {
        foreach (string name in new[] { "SourceCombo", "ProfileSourceCombo" })
        {
            var combo = C<ComboBox>(name);
            bool sameCatalog = combo.Items.Count == settings.Sources.Count;
            for (int index = 0; sameCatalog && index < settings.Sources.Count; index++)
                sameCatalog = combo.Items[index] is ComboBoxItem { Tag: string id } && id == settings.Sources[index].Id;
            if (!sameCatalog)
            {
                // Only an explicit catalog change recreates containers. Never reset an open
                // selector's collection while WinUI is committing a selected item.
                combo.IsDropDownOpen = false;
                combo.Items.Clear();
                foreach (var source in settings.Sources)
                    combo.Items.Add(new ComboBoxItem { Tag = source.Id });
            }
            for (int index = 0; index < settings.Sources.Count; index++)
            {
                var source = settings.Sources[index];
                var item = (ComboBoxItem)combo.Items[index];
                string label = source.Name + " · " + ConnectionTypeLabel(source);
                if (!Equals(item.Content, label))
                    item.Content = label;
            }
        }
    }

    void BindProfileSourceSelection(VpnProfile? profile)
    {
        bool previous = binding;
        binding = true;
        try
        {
            foreach (string name in new[] { "SourceCombo", "ProfileSourceCombo" })
            {
                var combo = C<ComboBox>(name);
                var selected = combo.Items.OfType<ComboBoxItem>().FirstOrDefault(item => item.Tag is string id && id == profile?.SourceId);
                if (!ReferenceEquals(combo.SelectedItem, selected))
                    combo.SelectedItem = selected;
            }
        }
        finally { binding = previous; }
    }

    static void CommitProfileSource(VpnProfile profile, string sourceId, Action persist)
    {
        string previous = profile.SourceId;
        profile.SourceId = sourceId;
        SettingsEdits.Persist(persist, () => profile.SourceId = previous);
    }

    void ChangeProfileSource(ComboBox sender)
    {
        if (binding || windowClosed || Profile is not { } profile || sender.SelectedItem is not ComboBoxItem { Tag: string sourceId }
            || profile.SourceId == sourceId || !settings.Sources.Any(source => source.Id == sourceId))
            return;
        Exception? saveError = null;
        try
        {
            CommitProfileSource(profile, sourceId, () => Store.Save(settings));
        }
        catch (Exception error) { saveError = error; }
        if (saveError != null)
        {
            // Roll back the control after the native selection callback has returned.
            // Opening a dialog or resetting selection from inside that callback is avoidable reentrancy.
            DispatcherQueue.TryEnqueue(async () =>
            {
                if (windowClosed)
                    return;
                BindProfileSourceSelection(Profile);
                await Message(ProfileSaveError(saveError), "Не удалось сохранить подключение");
            });
            return;
        }
        BindProfileSourceSelection(profile);
        RefreshProfileSourceLabel(profile);
        Pending(profile);
    }

    void RefreshProfileSourceLabel(VpnProfile profile)
    {
        string kind = settings.Sources.FirstOrDefault(source => source.Id == profile.SourceId)?.Kind ?? "Нет подключения";
        if (profileSourceLabels.TryGetValue(profile.Id, out var label))
            label.Text = kind;
        var item = C<ListView>("ProfileList").Items.OfType<ListViewItem>().FirstOrDefault(candidate => ReferenceEquals(candidate.Tag, profile));
        if (item != null)
            ToolTipService.SetToolTip(item, profile.Name + " · " + kind);
    }
}
