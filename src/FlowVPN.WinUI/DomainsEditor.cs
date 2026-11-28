using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace FlowVPN;

internal sealed class DomainEditConnection(VpnProfile profile, Func<string?> activeProfile, Func<bool> available,
    Func<VpnProfile, Task> reconnect)
{
    public bool CanRestart => available() && activeProfile() == profile.Id;

    public Task Restart() => CanRestart ? reconnect(profile) : Task.CompletedTask;
}

internal sealed partial class FluentWindow
{
    sealed class DomainEntry(string text)
    {
        public string Text = text;
        public string? Host;
        public string? Match;
    }
    async Task EditDomains()
    {
        var profile = Profile;
        if (profile == null || dialogOpen)
            return;
        var editedSession = engine.SessionToken;
        await EditProfileDomains(profile, new(profile, () => engine.Running ? engine.ActiveProfileId : null,
            () => !windowClosed && !Entry.Preview && !engine.Busy && !preparingConnection && !stagingUpdate &&
                !editedSession.IsCancellationRequested && settings.Profiles.Contains(profile),
            edited => Connect(edited, reconnect: true)));
    }

    async Task EditProfileDomains(VpnProfile profile, DomainEditConnection connection)
    {
        var domainSelection = BaseDomainSelection.From(settings);
        DomainCoverage? coverage = null;
        bool loadingCoverage = settings.BaseRulesEnabled && domainSelection.Categories.Count > 0;
        string coverageStatus = "";
        using var coverageLifetime = CancellationTokenSource.CreateLinkedTokenSource(windowLifetime.Token);
        var entries = profile.Domains.Select(d => new DomainEntry(d)).ToList();
        var rows = new Dictionary<DomainEntry, (Border Card, TextBox Input, FontIcon Indicator, Button Remove)>();
        var input = new TextBox { PlaceholderText = "Домен или ссылка", HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(input, "Добавить адрес сайта");
        var add = new Button { Content = new FontIcon { Glyph = "\uE710", FontSize = 16 }, Width = 36, Height = 32 };
        ToolTipService.SetToolTip(add, "Добавить адрес");
        AutomationProperties.SetName(add, "Добавить адрес");
        var inputRow = new Grid { ColumnSpacing = 8 };
        inputRow.ColumnDefinitions.Add(new()
        {
            Width = new GridLength(1, GridUnitType.Star)
        });
        inputRow.ColumnDefinitions.Add(new()
        {
            Width = GridLength.Auto
        });
        inputRow.Children.Add(input);
        Grid.SetColumn(add, 1);
        inputRow.Children.Add(add);
        var paste = new Button { Content = CommandContent("\uE77F", "Вставить список") };
        var removeDuplicates = new Button { Content = CommandContent("\uE74D", "Удалить дубликаты"), Visibility = Visibility.Collapsed };
        var toolbar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        toolbar.Children.Add(paste);
        toolbar.Children.Add(removeDuplicates);
        var list = new ListView
        {
            SelectionMode = ListViewSelectionMode.None,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(0),
            MaxHeight = Math.Clamp(root.ActualHeight - 370, 155, 300)
        };
        var hint = new TextBlock { Text = "Вставляйте ссылки целиком или списком. Поддомены включаются автоматически.", FontSize = 12, Opacity = .7, TextWrapping = TextWrapping.Wrap };
        var status = new TextBlock { FontSize = 12, Opacity = .75, TextWrapping = TextWrapping.Wrap };
        var panel = new StackPanel { Width = Math.Min(480, Math.Max(320, root.ActualWidth - 120)), Spacing = 12 };
        panel.Children.Add(hint);
        panel.Children.Add(inputRow);
        panel.Children.Add(toolbar);
        panel.Children.Add(list);
        panel.Children.Add(status);
        var saveError = new InfoBar { Severity = InfoBarSeverity.Error, IsClosable = false };
        panel.Children.Add(saveError);
        bool splitSave = connection.CanRestart;
        bool saved = false, restartAfterSave = false;
        var saveOptions = new MenuFlyout();
        var saveOption = new MenuFlyoutItem { Text = "Сохранить" };
        saveOptions.Items.Add(saveOption);
        var saveWithRestart = new SplitButton
        {
            Content = "Сохранить с перезапуском",
            Flyout = saveOptions,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center
        };
        var cancel = new Button { Content = "Отмена", HorizontalAlignment = HorizontalAlignment.Stretch };
        if (splitSave)
        {
            var actions = new Grid { ColumnSpacing = 8 };
            actions.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            actions.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            actions.Children.Add(saveWithRestart);
            Grid.SetColumn(cancel, 1);
            actions.Children.Add(cancel);
            panel.Children.Add(actions);
        }
        var dialog = new ContentDialog
        {
            XamlRoot = root.XamlRoot,
            RequestedTheme = root.ActualTheme,
            Title = "Сайты через VPN",
            Content = panel,
            PrimaryButtonText = splitSave ? "" : "Сохранить",
            CloseButtonText = splitSave ? "" : "Отмена",
            DefaultButton = splitSave ? ContentDialogButton.None : ContentDialogButton.Primary
        };
        int duplicates = 0, invalid = 0;
        bool rebuilding = false, closed = false;
        var markedBrush = root.ActualTheme == ElementTheme.Dark ? Color(67, 42, 45) : Color(255, 235, 238);
        void Validate()
        {
            if (rebuilding || closed)
                return;
            invalid = duplicates = 0;
            foreach (var entry in entries)
                ValidateEntry(entry);
            UpdateSummary();
        }
        void ValidateEntry(DomainEntry entry)
        {
            var parsed = DomainInput.Parse(entry.Text);
            string? host = entry.Host = parsed.InvalidLines.Count == 0 && parsed.Domains.Count == 1 ? parsed.Domains[0] : null;
            string? match = entry.Match = host == null ? null : coverage?.Match(host);
            var row = rows[entry];
            if (host == null)
                invalid++;
            if (match != null)
                duplicates++;
            bool marked = match != null || host == null;
            row.Card.Background = marked ? markedBrush : null;
            row.Indicator.Visibility = marked ? Visibility.Visible : Visibility.Collapsed;
            string message = host == null ? "Не удалось распознать домен. Можно вставить полный адрес сайта."
                : match != null ? $"Уже покрыт общими доменными правилами: {match}. Дополнительное правило не требуется, пока база включена." : "";
            ToolTipService.SetToolTip(row.Card, message.Length > 0 ? message : null);
            AutomationProperties.SetHelpText(row.Input, message);
        }
        void UpdateSummary()
        {
            removeDuplicates.Visibility = coverage != null && duplicates > 0 ? Visibility.Visible : Visibility.Collapsed;
            dialog.IsPrimaryButtonEnabled = invalid == 0;
            saveWithRestart.IsEnabled = invalid == 0;
            status.Text = invalid > 0 ? $"Проверьте адреса: {invalid}" : duplicates > 0 ? $"Уже в общей базе: {duplicates} · в sing-box повторно не отправляются"
                : $"Домены профиля: {entries.Count}" + (!settings.BaseRulesEnabled ? " · общая база выключена" : domainSelection.Categories.Count == 0 ? " · общие доменные категории не выбраны" :
                    loadingCoverage ? " · проверяем совпадения с базой…" : coverageStatus);
        }
        void ReadEdit(DomainEntry entry, TextBox edit)
        {
            if (rebuilding || closed || !rows.TryGetValue(entry, out var current) || current.Input != edit || entry.Text == edit.Text) return;
            if (entry.Host == null) invalid--;
            if (entry.Match != null) duplicates--;
            entry.Text = edit.Text;
            ValidateEntry(entry);
            AutomationProperties.SetName(current.Remove, "Удалить " + entry.Text);
            UpdateSummary();
        }
        void Fill()
        {
            rebuilding = true;
            try
            {
                list.Items.Clear();
                rows.Clear();
                foreach (var entry in entries)
                {
                    var row = new Grid { ColumnSpacing = 8, Padding = new Thickness(0, 6, 0, 6) };
                    row.ColumnDefinitions.Add(new()
                    {
                        Width = new GridLength(1, GridUnitType.Star)
                    });
                    row.ColumnDefinitions.Add(new()
                    {
                        Width = GridLength.Auto
                    });
                    var edit = new TextBox { Text = entry.Text, HorizontalAlignment = HorizontalAlignment.Stretch };
                    row.Children.Add(edit);
                    AutomationProperties.SetName(edit, "Домен профиля");
                    var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
                    var indicator = new FontIcon { Glyph = "\uE946", FontSize = 15, VerticalAlignment = VerticalAlignment.Center, Foreground = root.ActualTheme == ElementTheme.Dark ? Color(255, 175, 183) : Color(155, 38, 53) };
                    actions.Children.Add(indicator);
                    var remove = new Button { Content = new FontIcon { Glyph = "\uE74D", FontSize = 14 }, Width = 36, Height = 32, Padding = new Thickness(0), BorderThickness = new Thickness(0), VerticalAlignment = VerticalAlignment.Center };
                    ToolTipService.SetToolTip(remove, "Удалить домен");
                    AutomationProperties.SetName(remove, "Удалить " + entry.Text);
                    actions.Children.Add(remove);
                    Grid.SetColumn(actions, 1);
                    row.Children.Add(actions);
                    var card = new Border { Child = row, CornerRadius = new CornerRadius(7) };
                    rows[entry] = (card, edit, indicator, remove);
                    edit.TextChanged += (_, _) => ReadEdit(entry, edit);
                    edit.LostFocus += (_, _) =>
                    {
                        if (rebuilding || closed || !rows.TryGetValue(entry, out var current) || current.Input != edit) return;
                        ReadEdit(entry, edit);
                        if (entry.Host is { } host && edit.Text != host) edit.Text = host;
                    };
                    remove.Click += (_, _) => { entries.Remove(entry); Fill(); };
                    list.Items.Add(new ListViewItem { Content = card, Padding = new Thickness(0), BorderThickness = new Thickness(0), Margin = new Thickness(0, 3, 0, 3), HorizontalContentAlignment = HorizontalAlignment.Stretch });
                }
                if (entries.Count == 0)
                    list.Items.Add(new TextBlock { Text = "Добавьте сайты, которые должны открываться через VPN.", FontSize = 13, Opacity = .7, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(12) });
            }
            finally { rebuilding = false; }
            Validate();
        }
        void AddText(string value)
        {
            if (closed)
                return;
            var parsed = DomainInput.Parse(value);
            var existing = entries.Select(entry => entry.Host).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (string line in parsed.Lines)
                if (existing.Add(line))
                {
                    entries.Add(new(line));
                }
            input.Text = "";
            Fill();
        }
        async Task Paste()
        {
            try
            {
                var clipboard = Clipboard.GetContent();
                if (clipboard.Contains(StandardDataFormats.Text))
                    AddText(await clipboard.GetTextAsync());
            }
            catch { status.Text = "Не удалось прочитать буфер обмена."; }
        }
        add.Click += (_, _) => AddText(input.Text);
        paste.Click += async (_, _) => await Paste();
        input.Paste += async (_, args) => { args.Handled = true; await Paste(); };
        input.KeyDown += (_, args) => { if (args.Key == Windows.System.VirtualKey.Enter) { AddText(input.Text); args.Handled = true; } };
        removeDuplicates.Click += (_, _) => { entries.RemoveAll(entry => entry.Match != null); Fill(); };
        bool TrySave(bool restart)
        {
            // WinUI may still have a TextChanged notification queued when the save button receives focus.
            foreach (var (entry, row) in rows) ReadEdit(entry, row.Input);
            if (input.Text.Trim().Length > 0) AddText(input.Text);
            if (invalid != 0) return false;
            if (restart && !connection.CanRestart)
            {
                saveError.Message = "Соединение изменилось. Выберите «Сохранить» в меню кнопки.";
                saveError.IsOpen = true;
                return false;
            }
            try { Store.SaveDomains(settings, profile, entries.Select(entry => entry.Host!).Distinct(StringComparer.OrdinalIgnoreCase).ToList()); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                saveError.Message = "Не удалось записать настройки. Изменения остались в редакторе. Повторите сохранение.";
                saveError.IsOpen = true;
                return false;
            }
            saved = true;
            restartAfterSave = restart;
            return true;
        }
        void SaveFromMenu(bool restart)
        {
            if (TrySave(restart)) dialog.Hide();
        }
        saveWithRestart.Click += (_, _) => SaveFromMenu(true);
        saveOption.Click += (_, _) => SaveFromMenu(false);
        cancel.Click += (_, _) => dialog.Hide();
        dialog.PrimaryButtonClick += (_, args) => args.Cancel = !TrySave(false);
        dialog.Opened += async (_, _) =>
        {
            input.Focus(FocusState.Programmatic);
            if (!loadingCoverage) return;
            var token = coverageLifetime.Token;
            try
            {
                coverage = await Task.Run(() => DomainRepository.Current(domainSelection.Categories, token), token);
                if (coverage == null) coverageStatus = " · доменная база ещё не загружена";
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception error) when (DomainRepository.CacheError(error))
            {
                coverageStatus = " · не удалось проверить совпадения с базой";
            }
            loadingCoverage = false;
            if (!closed && !token.IsCancellationRequested) Validate();
        };
        if (Entry.VisualTest)
            entries = [new("chatgpt.com"), new("sub.chatgpt.com"), new("example.com")];
        Fill();
        ReviewDialog(dialog, () =>
        {
            CheckDomainEditorLayout(panel, input, rows.Values);
            var entry = entries.First();
            var edit = rows[entry].Input;
            string original = edit.Text;
            edit.Text = "invalid..example";
            ReadEdit(entry, edit);
            if (invalid != 1 || entry.Host != null || dialog.IsPrimaryButtonEnabled || saveWithRestart.IsEnabled)
                throw new InvalidOperationException("Invalidating an edited row must disable both save actions");
            edit.Text = original;
            ReadEdit(entry, edit);
            if (invalid != 0 || entry.Host == null || !dialog.IsPrimaryButtonEnabled || !saveWithRestart.IsEnabled)
                throw new InvalidOperationException("Correcting the row must restore both save actions");
            if (splitSave)
            {
                if (saveWithRestart.ActualWidth <= 0 || cancel.ActualWidth <= 0 ||
                    saveWithRestart.Content as string != "Сохранить с перезапуском" || saveOptions.Items.Count != 1 ||
                    saveOption.Text != "Сохранить" || dialog.PrimaryButtonText.Length != 0)
                    throw new InvalidOperationException("The active profile must offer a split save action and a single save-only alternative.");
            }
            else if (saveWithRestart.Parent != null || dialog.PrimaryButtonText != "Сохранить" || dialog.CloseButtonText != "Отмена")
                throw new InvalidOperationException("An inactive profile must offer the standard save and cancel buttons.");
        });
        dialogOpen = true;
        try
        {
            await dialog.ShowAsync();
        }
        finally { closed = true; coverageLifetime.Cancel(); dialogOpen = false; }
        if (!saved || windowClosed) return;
        BindProfile();
        if (engine.Running && engine.ActiveProfileId == profile.Id) Pending();
        if (restartAfterSave)
        {
            try { await connection.Restart(); }
            catch (Exception error)
            {
                if (!windowClosed) await Message(error.Message, "Домены сохранены. Не удалось перезапустить VPN");
            }
        }
    }
}
