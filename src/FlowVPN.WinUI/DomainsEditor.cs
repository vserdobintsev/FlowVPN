using System.Collections.ObjectModel;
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

    // The editor owns changes to the original set. Only concurrent additions can be
    // merged unambiguously. A removal or replacement requires a review by the user.
    static bool TryMergeDomains(string[] original, List<string> current, IEnumerable<string> edited, out List<string> domains)
    {
        domains = [.. edited.Distinct(StringComparer.OrdinalIgnoreCase)];
        if (original.SequenceEqual(current))
            return true;

        var before = DomainInput.Parse(string.Join('\n', original));
        var now = DomainInput.Parse(string.Join('\n', current));
        if (before.InvalidLines.Count != 0 || now.InvalidLines.Count != 0)
            return false;
        var baseline = before.Domains.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!baseline.IsSubsetOf(now.Domains))
            return false;
        var saved = domains.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var host in now.Domains)
            if (!baseline.Contains(host) && saved.Add(host))
                domains.Add(host);
        return true;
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
        var originalDomains = profile.Domains.ToArray();
        var entries = new ObservableCollection<DomainEntry>(originalDomains.Select(d => new DomainEntry(d)));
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
            ItemContainerStyle = (Style)root.Resources["DomainRowContainer"],
            ItemTemplate = (DataTemplate)root.Resources["DomainRowTemplate"],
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
        var empty = new TextBlock
        {
            Text = "Добавьте сайты, которые должны открываться через VPN.",
            FontSize = 13,
            Opacity = .7,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(12)
        };
        panel.Children.Add(list);
        panel.Children.Add(empty);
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
            actions.ColumnDefinitions.Add(new()
            {
                Width = GridLength.Auto
            });
            actions.ColumnDefinitions.Add(new()
            {
                Width = new GridLength(1, GridUnitType.Star)
            });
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
        bool closed = false, refreshQueued = false;
        var changedEntries = new HashSet<DomainEntry>();
        var markedBrush = root.ActualTheme == ElementTheme.Dark ? Color(67, 42, 45) : Color(255, 235, 238);
        void Validate()
        {
            if (closed)
                return;
            invalid = duplicates = 0;
            foreach (var entry in entries)
                ValidateEntry(entry);
            foreach (var entry in rows.Keys)
                PaintEntry(entry);
            UpdateSummary();
        }
        void ValidateEntry(DomainEntry entry)
        {
            var parsed = DomainInput.Parse(entry.Text);
            string? host = entry.Host = parsed.InvalidLines.Count == 0 && parsed.Domains.Count == 1 ? parsed.Domains[0] : null;
            string? match = entry.Match = host == null ? null : coverage?.Match(host);
            if (host == null)
                invalid++;
            if (match != null)
                duplicates++;
        }
        void PaintEntry(DomainEntry entry)
        {
            if (!rows.TryGetValue(entry, out var row))
                return;
            string? match = entry.Match, host = entry.Host;
            bool marked = match != null || host == null;
            row.Card.Background = marked ? markedBrush : null;
            row.Indicator.Visibility = marked ? Visibility.Visible : Visibility.Collapsed;
            string message = host == null ? "Не удалось распознать домен. Можно вставить полный адрес сайта."
                : match != null ? $"Уже покрыт общими доменными правилами: {match}. Дополнительное правило не требуется, пока база включена." : "";
            ToolTipService.SetToolTip(row.Card, message.Length > 0 ? message : null);
            AutomationProperties.SetHelpText(row.Input, message);
            AutomationProperties.SetName(row.Remove, "Удалить " + entry.Text);
        }
        void UpdateSummary()
        {
            empty.Visibility = entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            list.Visibility = entries.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            removeDuplicates.Visibility = coverage != null && duplicates > 0 ? Visibility.Visible : Visibility.Collapsed;
            dialog.IsPrimaryButtonEnabled = invalid == 0;
            saveWithRestart.IsEnabled = invalid == 0;
            status.Text = invalid > 0 ? $"Проверьте адреса: {invalid}" : duplicates > 0 ? $"Уже в общей базе: {duplicates} · в sing-box повторно не отправляются"
                : $"Домены профиля: {entries.Count}" + (!settings.BaseRulesEnabled ? " · общая база выключена" : domainSelection.Categories.Count == 0 ? " · общие доменные категории не выбраны" :
                    loadingCoverage ? " · проверяем совпадения с базой…" : coverageStatus);
        }
        void ReadEdit(DomainEntry entry, TextBox edit)
        {
            if (closed || !rows.TryGetValue(entry, out var current) || current.Input != edit || entry.Text == edit.Text)
                return;
            if (entry.Host == null)
                invalid--;
            if (entry.Match != null)
                duplicates--;
            entry.Text = edit.Text;
            ValidateEntry(entry);
            // TextChanging is synchronous and may run during layout. Update the data now
            // so a recycled field cannot lose its edit; update XAML on the next UI turn.
            changedEntries.Add(entry);
            if (refreshQueued)
                return;
            refreshQueued = DispatcherQueue.TryEnqueue(RefreshEdits);
        }
        void RefreshEdits()
        {
            refreshQueued = false;
            if (closed)
                return;
            foreach (var entry in changedEntries)
                PaintEntry(entry);
            changedEntries.Clear();
            UpdateSummary();
        }
        void FlushEdits()
        {
            foreach (var (entry, row) in rows)
                ReadEdit(entry, row.Input);
        }
        void RemoveEntry(DomainEntry entry)
        {
            if (rows.TryGetValue(entry, out var row))
                ReadEdit(entry, row.Input);
            if (!entries.Remove(entry))
                return;
            rows.Remove(entry);
            if (entry.Host == null)
                invalid--;
            if (entry.Match != null)
                duplicates--;
            UpdateSummary();
        }
        void ReleaseRow(Microsoft.UI.Xaml.Controls.Primitives.SelectorItem container)
        {
            if (container.Tag is Border { Tag: DomainEntry entry } card)
            {
                if (rows.TryGetValue(entry, out var row) && row.Card == card)
                {
                    ReadEdit(entry, row.Input);
                    rows.Remove(entry);
                }
                card.Tag = null;
            }
            container.Tag = null;
        }
        void BindRow(ListViewBase sender, ContainerContentChangingEventArgs args)
        {
            var container = args.ItemContainer;
            var card = container.ContentTemplateRoot as Border;
            if (closed || args.InRecycleQueue)
            {
                ReleaseRow(container);
                return;
            }
            if (args.Item is not DomainEntry entry ||
                args.Phase != 0 && !ReferenceEquals(sender.ItemFromContainer(container), entry))
                return;
            if (card == null)
            {
                if (args.Phase == 0)
                    args.RegisterUpdateCallback(BindRow);
                return;
            }
            if (ReferenceEquals(card.Tag, entry) && rows.TryGetValue(entry, out var bound) && bound.Card == card)
                return;
            ReleaseRow(container);
            var edit = (TextBox)card.FindName("DomainField");
            var indicator = (FontIcon)card.FindName("Warning");
            var remove = (Button)card.FindName("RemoveDomain");
            if (edit.Tag == null)
            {
                edit.Tag = card;
                indicator.Foreground = root.ActualTheme == ElementTheme.Dark ? Color(255, 175, 183) : Color(155, 38, 53);
                edit.TextChanging += (_, _) => { if (card.Tag is DomainEntry current) ReadEdit(current, edit); };
                edit.LostFocus += (_, _) =>
                {
                    if (closed || card.Tag is not DomainEntry current)
                        return;
                    ReadEdit(current, edit);
                    if (current.Host is { } host && edit.Text != host)
                        edit.Text = host;
                };
                remove.Click += (_, _) => { if (card.Tag is DomainEntry current) RemoveEntry(current); };
            }
            card.Tag = entry;
            container.Tag = card;
            rows[entry] = (card, edit, indicator, remove);
            edit.Text = entry.Text;
            PaintEntry(entry);
        }
        list.ContainerContentChanging += BindRow;
        void AddText(string value)
        {
            if (closed)
                return;
            var parsed = DomainInput.Parse(value);
            var existing = entries.Select(entry => entry.Host).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
            var added = new List<DomainEntry>();
            foreach (string line in parsed.Lines)
            {
                if (!existing.Add(line))
                    continue;
                var entry = new DomainEntry(line);
                ValidateEntry(entry);
                added.Add(entry);
            }
            if (added.Count > 32)
            {
                FlushEdits();
                list.ItemsSource = entries = new(entries.Concat(added));
            }
            else
            {
                foreach (var entry in added)
                    entries.Add(entry);
            }
            input.Text = "";
            UpdateSummary();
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
        removeDuplicates.Click += (_, _) =>
        {
            // Batch removal and rebind once for large pasted lists. Keep the unsaved editor values.
            FlushEdits();
            var remaining = new ObservableCollection<DomainEntry>(entries.Where(entry => entry.Match == null));
            list.ItemsSource = entries = remaining;
            duplicates = 0;
            UpdateSummary();
        };
        bool TrySave(bool restart)
        {
            // Read the realized fields as well before committing the complete model.
            FlushEdits();
            if (input.Text.Trim().Length > 0)
                AddText(input.Text);
            if (invalid != 0)
                return false;
            if (restart && !connection.CanRestart)
            {
                saveError.Message = "Соединение изменилось. Выберите «Сохранить» в меню кнопки.";
                saveError.IsOpen = true;
                return false;
            }
            if (!settings.Profiles.Contains(profile) ||
                !TryMergeDomains(originalDomains, profile.Domains, entries.Select(entry => entry.Host!), out var domains))
            {
                saveError.Message = "Профиль или список сайтов изменился. Скопируйте нужные адреса и откройте редактор заново, чтобы сверить изменения.";
                saveError.IsOpen = true;
                return false;
            }
            try
            {
                Store.SaveDomains(settings, profile, domains);
            }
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
            if (TrySave(restart))
                dialog.Hide();
        }
        saveWithRestart.Click += (_, _) => SaveFromMenu(true);
        saveOption.Click += (_, _) => SaveFromMenu(false);
        cancel.Click += (_, _) => dialog.Hide();
        dialog.PrimaryButtonClick += (_, args) => args.Cancel = !TrySave(false);
        dialog.Opened += async (_, _) =>
        {
            input.Focus(FocusState.Programmatic);
            if (!loadingCoverage)
                return;
            var token = coverageLifetime.Token;
            try
            {
                coverage = await Task.Run(() => DomainRepository.Current(domainSelection.Categories, token), token);
                if (coverage == null)
                    coverageStatus = " · доменная база ещё не загружена";
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception error) when (DomainRepository.CacheError(error))
            {
                coverageStatus = " · не удалось проверить совпадения с базой";
            }
            loadingCoverage = false;
            if (!closed && !token.IsCancellationRequested)
                Validate();
        };
        bool checkVirtualization = Entry.VisualTest && visualDialogName == "domains-large";
        if (checkVirtualization)
            entries = new(Enumerable.Range(0, 6000).Select(index => new DomainEntry($"domain-{index}.example")));
        else if (Entry.VisualTest)
            entries = [new("chatgpt.com"), new("sub.chatgpt.com"), new("example.com")];
        Validate();
        list.ItemsSource = entries;
        ReviewDialog(dialog, () =>
        {
            CheckDomainEditorLayout(panel, input, rows.Values.ToArray());
            var entry = entries.First();
            var edit = rows[entry].Input;
            string original = edit.Text;
            edit.Text = "invalid..example";
            ReadEdit(entry, edit);
            RefreshEdits();
            if (invalid != 1 || entry.Host != null || dialog.IsPrimaryButtonEnabled || saveWithRestart.IsEnabled)
                throw new InvalidOperationException("Invalidating an edited row must disable both save actions");
            edit.Text = original;
            ReadEdit(entry, edit);
            RefreshEdits();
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
        }, checkVirtualization ? async () =>
        {
            var first = entries[0];
            var last = entries[^1];
            string edited = "edited.example";
            var initial = rows[first].Input;
            initial.Focus(FocusState.Programmatic);
            initial.Text = edited;
            RemoveEntry(entries[1]);
            list.UpdateLayout();
            if (initial.FocusState == FocusState.Unfocused)
                throw new InvalidOperationException("Removing a sibling must preserve focus in the domain editor");
            if (entries.Count != 5999 || rows[first].Input != initial || rows.Count >= 100)
                throw new InvalidOperationException("Removing one of 6000 domains must preserve unrelated editors and bound the realized row count");
            async Task ScrollTo(DomainEntry target)
            {
                list.ScrollIntoView(target);
                for (int i = 0; i < 40; i++)
                {
                    list.UpdateLayout();
                    if (rows.ContainsKey(target))
                        return;
                    await Task.Delay(25);
                }
                throw new InvalidOperationException("A scrolled domain row was not realized");
            }
            await ScrollTo(last);
            await ScrollTo(first);
            if (first.Text != edited || rows[first].Input.Text != edited || rows.Count >= 100)
                throw new InvalidOperationException($"Recycling domain editors: model '{first.Text}', field '{rows[first].Input.Text}', realized {rows.Count}");
            int before = entries.Count;
            AddText(string.Join('\n', Enumerable.Range(0, 3000).Select(i => $"bulk-{i}.example")));
            await ScrollTo(entries[^1]);
            if (entries.Count != before + 3000 || rows.Count >= 100 || first.Text != edited)
                throw new InvalidOperationException($"Bulk paste failed: domains {entries.Count}, editors {rows.Count}, original edit '{first.Text}'");
            File.WriteAllText(Path.Combine(Store.Root, "design-preview", "domain-virtualization-checks.json"),
                System.Text.Json.JsonSerializer.Serialize(new
                {
                    InitialDomains = 6000,
                    Pasted = 3000,
                    Domains = entries.Count,
                    RealizedAfterPaste = rows.Count,
                    EditedText = first.Text,
                    FocusPreservedOnSiblingRemoval = true
                }, Store.JsonOptions));
        }
        : null);
        dialogOpen = true;
        try
        {
            await dialog.ShowAsync();
        }
        finally { closed = true; coverageLifetime.Cancel(); dialogOpen = false; }
        if (!saved || windowClosed)
            return;
        BindProfile();
        if (engine.Running && engine.ActiveProfileId == profile.Id)
            Pending();
        if (restartAfterSave)
        {
            try
            {
                await connection.Restart();
            }
            catch (Exception error)
            {
                if (!windowClosed)
                    await Message(error.Message, "Домены сохранены. Не удалось перезапустить VPN");
            }
        }
    }
}
