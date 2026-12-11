using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace FlowVPN;

internal sealed partial class FluentWindow
{
    ToggleSwitch? historyConfirmationToggle;

    void SetHistoryConfirmation(bool enabled)
    {
        if (settings.ConfirmAgentHistoryTransfer == enabled)
            return;
        settings.ConfirmAgentHistoryTransfer = enabled;
        try { Store.Save(settings); }
        catch { settings.ConfirmAgentHistoryTransfer = !enabled; throw; }
        if (historyConfirmationToggle is { } toggle)
            toggle.IsOn = enabled;
    }

    TextBlock AgentSettingText(string text, bool secondary = false)
    {
        var label = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        if (secondary)
            label.Style = (Style)root.Resources["Muted"];
        return label;
    }

    static Border AgentSettingsIcon(string glyph, int size)
    {
        var tile = (Border)Microsoft.UI.Xaml.Markup.XamlReader.Load("""
            <Border xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                Background="{ThemeResource SubtleFillColorSecondaryBrush}" CornerRadius="8">
                <FontIcon Foreground="{ThemeResource AccentTextFillColorPrimaryBrush}" />
            </Border>
            """);
        tile.Width = tile.Height = size;
        var icon = (FontIcon)tile.Child;
        icon.Glyph = glyph;
        icon.FontSize = size <= 32 ? 16 : 20;
        return tile;
    }

    static Button AgentSettingsIconButton(string glyph, string name)
    {
        var button = (Button)Microsoft.UI.Xaml.Markup.XamlReader.Load("""
            <Button xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                Style="{StaticResource SubtleButtonStyle}" Width="34" Height="34" Padding="0" />
            """);
        button.Content = new FontIcon { Glyph = glyph, FontSize = 16 };
        AutomationProperties.SetName(button, name);
        ToolTipService.SetToolTip(button, name);
        return button;
    }

    ScrollViewer AgentSettingsScroll(UIElement child, bool fromAgentChat) => new()
    {
        Content = child,
        MinWidth = fromAgentChat ? 0 : Math.Clamp(root.ActualWidth - 160, 160, 408),
        MaxWidth = 474,
        Padding = new Thickness(0, 0, 6, 2),
        MaxHeight = Math.Clamp(root.ActualHeight - 230, 180, 610),
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalContentAlignment = HorizontalAlignment.Stretch
    };

    FrameworkElement CreateAgentModuleCard()
    {
        var header = new Grid { ColumnSpacing = 14 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var title = AgentSettingText("ИИ-агент");
        title.FontSize = 20;
        title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        var labels = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(title);
        labels.Children.Add(AgentSettingText("Чат для диагностики VPN, анализа трафика и настройки профилей.", true));
        var toggle = new ToggleSwitch { IsOn = settings.AgentEnabled, OnContent = "", OffContent = "", MinWidth = 0 };
        AutomationProperties.SetName(toggle, "Включить ИИ-агента");
        Grid.SetColumn(labels, 1);
        Grid.SetColumn(toggle, 2);
        header.Children.Add(AgentSettingsIcon("\uE8BD", 40));
        header.Children.Add(labels);
        header.Children.Add(toggle);
        var action = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        action.Children.Add(new FontIcon { Glyph = "\uE71B", FontSize = 14 });
        action.Children.Add(new TextBlock { Text = "Подключения ИИ" });
        var manage = new Button { Content = action, HorizontalAlignment = HorizontalAlignment.Left, Visibility = toggle.IsOn ? Visibility.Visible : Visibility.Collapsed };
        AutomationProperties.SetName(manage, "Подключения ИИ");
        manage.Click += async (_, _) => await OpenAgentAccountsAsync();
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(header);
        panel.Children.Add(manage);
        var confirm = new ToggleSwitch
        {
            Header = "Подтверждать передачу истории при смене подключения",
            IsOn = settings.ConfirmAgentHistoryTransfer,
            OnContent = "Спрашивать", OffContent = "Разрешать автоматически",
            Visibility = manage.Visibility
        };
        ToolTipService.SetToolTip(confirm, "Спрашивать перед передачей сохранённых сообщений и вложений другому аккаунту, провайдеру или через другой маршрут.");
        confirm.Loaded += (_, _) => { historyConfirmationToggle = confirm; confirm.IsOn = settings.ConfirmAgentHistoryTransfer; };
        confirm.Unloaded += (_, _) => { if (historyConfirmationToggle == confirm) historyConfirmationToggle = null; };
        confirm.Toggled += async (_, _) =>
        {
            try { SetHistoryConfirmation(confirm.IsOn); }
            catch { confirm.IsOn = settings.ConfirmAgentHistoryTransfer; await Message("Не удалось сохранить настройку подтверждений."); }
        };
        panel.Children.Add(confirm);
        var frame = (Border)Microsoft.UI.Xaml.Markup.XamlReader.Load("""
            <Border xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                Background="{ThemeResource CardBackgroundFillColorDefaultBrush}"
                BorderBrush="{ThemeResource CardStrokeColorDefaultBrush}" BorderThickness="1"
                CornerRadius="12" Padding="20" />
            """);
        frame.Child = panel;
        frame.Tag = "agent-module";
        frame.SizeChanged += (_, _) => confirm.Margin = manage.Margin = new Thickness(frame.ActualWidth >= 360 ? 54 : 0, 0, 0, 0);
        toggle.Toggled += async (_, _) =>
        {
            if (toggle.IsOn == settings.AgentEnabled)
                return;
            bool previous = settings.AgentEnabled;
            settings.AgentEnabled = toggle.IsOn;
            try
            {
                Store.Save(settings);
            }
            catch
            {
                settings.AgentEnabled = previous;
                toggle.IsOn = previous;
                await Message("Не удалось сохранить настройку ИИ-агента.");
                return;
            }
            confirm.Visibility = manage.Visibility = toggle.IsOn ? Visibility.Visible : Visibility.Collapsed;
            AgentSettingsChanged();
        };
        return frame;
    }

    async Task OpenAgentAccountsAsync(bool fromAgentChat = false)
    {
        if (dialogOpen || windowClosed || !settings.AgentEnabled)
            return;
        try
        {
            while (!windowClosed && settings.AgentEnabled)
            {
                AgentAccount? edit = null, remove = null;
                bool add = false, restore = false;
                var rows = new StackPanel { Spacing = 8 };
                var accounts = AgentAccounts.List();
                if (accounts.Count == 0)
                    rows.Children.Add(AgentSettingText("Добавьте ключ провайдера или войдите через ChatGPT. Для каждого подключения можно выбрать свой маршрут.", true));
                if (AgentAccounts.CanRestoreEnvironment)
                {
                    var show = new Button { Content = "Вернуть подключение из окружения" };
                    rows.Children.Add(show);
                    show.Click += (_, _) => { restore = true; agentAccountsDialog?.Hide(); };
                }
                foreach (var account in accounts)
                {
                    var row = new Grid { ColumnSpacing = 8 };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    var content = new Grid { ColumnSpacing = 10 };
                    content.ColumnDefinitions.Add(new()
                    {
                        Width = GridLength.Auto
                    });
                    content.ColumnDefinitions.Add(new()
                    {
                        Width = new GridLength(1, GridUnitType.Star)
                    });
                    content.Children.Add(AgentSettingsIcon(account.ProviderId == "chatgpt" ? "\uE77B" : "\uE774", 32));
                    var labels = new StackPanel { Spacing = 2 };
                    Grid.SetColumn(labels, 1);
                    content.Children.Add(labels);
                    var title = AgentSettingText(account.Name);
                    title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
                    title.TextTrimming = TextTrimming.CharacterEllipsis;
                    title.MaxLines = 1;
                    labels.Children.Add(title);
                    var provider = account.ProviderId == "chatgpt" ? "Подписка ChatGPT" : Uri.TryCreate(account.BaseUrl, UriKind.Absolute, out var uri) ? uri.Host : account.ProviderId;
                    string route = account.VpnProfileId == null ? "Системный маршрут" : "VPN · " + (settings.Profiles.FirstOrDefault(p => p.Id == account.VpnProfileId)?.Name ?? "Профиль удалён");
                    var details = new List<string>();
                    if (!account.Enabled)
                        details.Add("Выключено");
                    if (account.FromEnvironment)
                        details.Add("Из окружения");
                    details.Add(provider);
                    if (account.ModelId.Length > 0)
                        details.Add(account.ModelId);
                    string description = string.Join(" · ", details);
                    foreach (string line in new[] { description, route })
                    {
                        var detail = AgentSettingText(line, true);
                        detail.MaxLines = 1;
                        detail.TextTrimming = TextTrimming.CharacterEllipsis;
                        labels.Children.Add(detail);
                    }
                    var modify = new Button { Content = content, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(12, 8, 12, 8) };
                    AutomationProperties.SetName(modify, "Изменить подключение " + account.Name + ". " + description + ". " + route);
                    ToolTipService.SetToolTip(modify, account.Name + "\n" + description + "\n" + route);
                    modify.Click += (_, _) => { edit = account; agentAccountsDialog?.Hide(); };
                    row.Children.Add(modify);
                    string label = account.FromEnvironment ? "Скрыть подключение " + account.Name : "Удалить подключение " + account.Name;
                    var forget = AgentSettingsIconButton("\uE74D", label);
                    forget.Click += (_, _) => { remove = account; agentAccountsDialog?.Hide(); };
                    Grid.SetColumn(forget, 1);
                    row.Children.Add(forget);
                    rows.Children.Add(row);
                }
                try
                {
                    var result = await Dialog("Подключения ИИ", AgentSettingsScroll(rows, fromAgentChat), "Добавить", configure: d =>
                    {
                        agentAccountsDialog = d;
                        d.CloseButtonText = "Готово";
                    }, cancellation: windowLifetime.Token, fromAgentChat: fromAgentChat);
                    add = result == ContentDialogResult.Primary;
                }
                finally { agentAccountsDialog = null; }
                if (windowClosed || !settings.AgentEnabled)
                    return;
                if (remove != null)
                    await RemoveAgentAccountAsync(remove, fromAgentChat);
                else if (restore)
                    AgentAccounts.RestoreEnvironment();
                else if (add || edit != null)
                    await EditAgentAccountAsync(edit, fromAgentChat: fromAgentChat);
                else
                    return;
            }
        }
        catch (OperationCanceledException) when (windowClosed || windowLifetime.IsCancellationRequested) { }
        catch { if (!windowClosed) await Message("Не удалось открыть или изменить список подключений. Повторите попытку.", "Подключения ИИ", fromAgentChat: fromAgentChat); }
    }

    ContentDialog? agentAccountsDialog;

    async Task RemoveAgentAccountAsync(AgentAccount account, bool fromAgentChat)
    {
        bool chatGpt = account.ProviderId == "chatgpt";
        string question = account.FromEnvironment ? "Скрыть подключение?" : "Удалить подключение?";
        string detail = account.FromEnvironment ? "Переменные Windows сохранятся. Подключение можно будет вернуть в этом списке."
            : chatGpt ? "FlowVPN выйдет из этого подключения ChatGPT и удалит сохранённый доступ с компьютера."
            : "Сохранённый ключ этого подключения будет удалён из FlowVPN.";
        if (await Dialog(question, AgentSettingText("«" + account.Name + "». " + detail), account.FromEnvironment ? "Скрыть" : "Удалить",
            cancellation: windowLifetime.Token, fromAgentChat: fromAgentChat) != ContentDialogResult.Primary || windowClosed)
            return;
        if (!chatGpt)
        {
            AgentAccounts.Delete(account.Id);
            return;
        }
        string? saved;
        await agentRefreshGate.WaitAsync(windowLifetime.Token);
        try
        {
            saved = AgentAccounts.Delete(account.Id);
        }
        finally { agentRefreshGate.Release(); }
        if (string.IsNullOrEmpty(saved))
            return;
        bool revoked = await TryRevokeAgentSessionAsync(account.VpnProfileId, saved);
        if (!revoked && !windowClosed)
            await Message("Доступ удалён с этого компьютера. Связаться с OpenAI для отзыва разрешения не удалось. Проверьте подключённые приложения в настройках ChatGPT.", "Выход из ChatGPT", fromAgentChat: fromAgentChat);
    }
}
