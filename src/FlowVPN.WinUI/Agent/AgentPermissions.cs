using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;

namespace FlowVPN;

internal sealed partial class FluentWindow
{
    static readonly (AgentPermissionMode Mode, string Title, string Glyph, string Hint)[] AgentPermissionChoices =
    [
        (AgentPermissionMode.Ask, "Спрашивать каждый раз", "\uE8D7", "Показывать запрос перед передачей данных провайдеру и изменением профиля."),
        (AgentPermissionMode.Read, "Разрешать чтение", "\uE890", "Автоматически передавать результаты проверок. Для изменения профиля спрашивать разрешение."),
        (AgentPermissionMode.Full, "Полный доступ", "\uE785", "Автоматически передавать результаты проверок и сохранять изменения профилей.")
    ];

    enum AgentConsent
    {
        Unavailable, Deny, Allow, Apply
    }
    TaskCompletionSource<AgentConsent>? pendingAgentPermission;

    AgentPermissionMode CurrentAgentPermissions => settings.AgentPermissions switch
    {
        AgentPermissionMode.Read => AgentPermissionMode.Read,
        AgentPermissionMode.Full => AgentPermissionMode.Full,
        _ => AgentPermissionMode.Ask
    };

    void HookAgentPermissions()
    {
        var button = AgentView<Button>("AgentPermissions");
        var menu = new MenuFlyout();
        foreach (var choice in AgentPermissionChoices)
        {
            var item = new RadioMenuFlyoutItem
            {
                Text = choice.Title,
                GroupName = "FlowVPNAgentPermissions",
                Tag = choice.Mode,
                Icon = new FontIcon { Glyph = choice.Glyph },
                IsChecked = CurrentAgentPermissions == choice.Mode
            };
            AutomationProperties.SetHelpText(item, choice.Hint);
            ToolTipService.SetToolTip(item, choice.Hint);
            item.Click += async (_, _) => await AgentUi(() =>
            {
                SetAgentPermissions(choice.Mode);
                return Task.CompletedTask;
            });
            menu.Items.Add(item);
        }
        button.Flyout = menu;
        UpdateAgentPermissionButton();
    }

    void SetAgentPermissions(AgentPermissionMode mode)
    {
        if (CurrentAgentPermissions == mode)
            return;
        var previous = settings.AgentPermissions;
        settings.AgentPermissions = mode;
        try
        {
            Store.Save(settings);
        }
        catch { settings.AgentPermissions = previous; UpdateAgentPermissionButton(); throw; }
        DismissAgentPermission();
        UpdateAgentPermissionButton();
    }

    void UpdateAgentPermissionButton()
    {
        if (agentPane == null)
            return;
        var button = AgentView<Button>("AgentPermissions");
        var choice = AgentPermissionChoices.First(entry => entry.Mode == CurrentAgentPermissions);
        string name = "Разрешения агента · " + choice.Title;
        button.Content = new FontIcon { FontSize = 16, Glyph = choice.Glyph };
        AutomationProperties.SetName(button, name);
        AutomationProperties.SetHelpText(button, choice.Hint);
        ToolTipService.SetToolTip(button, name);
        if (button.Flyout is MenuFlyout menu)
            foreach (var item in menu.Items.OfType<RadioMenuFlyoutItem>())
                item.IsChecked = Equals(item.Tag, choice.Mode);
    }

    void DismissAgentPermission() => pendingAgentPermission?.TrySetResult(AgentConsent.Unavailable);

    async Task<AgentConsent> AskAgentPermission(string title, AgentAccount account, string description,
        string? snapshot, string allow, bool reconnect, CancellationToken token, bool historyTransfer = false)
    {
        token.ThrowIfCancellationRequested();
        if (inTray || windowClosed || !AgentChatIsVisible || pendingAgentPermission != null)
            return AgentConsent.Unavailable;
        var host = AgentView<ContentControl>("AgentConsentHost");
        var card = (Border)XamlReader.Load("""
            <Border xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                    Padding="11,9" CornerRadius="10" BorderThickness="1"
                    Background="{ThemeResource CardBackgroundFillColorDefaultBrush}" BorderBrush="{ThemeResource CardStrokeColorDefaultBrush}">
              <StackPanel Spacing="6">
                <Grid ColumnSpacing="8">
                  <Grid.ColumnDefinitions><ColumnDefinition Width="Auto"/><ColumnDefinition Width="*"/></Grid.ColumnDefinitions>
                  <FontIcon Glyph="&#xEA18;" FontSize="16" VerticalAlignment="Top" Margin="0,2,0,0" Foreground="{ThemeResource AccentTextFillColorPrimaryBrush}"/>
                  <StackPanel Grid.Column="1" Spacing="2">
                    <TextBlock x:Name="DecisionTitle" FontSize="14" FontWeight="SemiBold" TextWrapping="Wrap" AutomationProperties.LiveSetting="Polite"/>
                    <TextBlock x:Name="DecisionAccount" FontSize="12" Foreground="{ThemeResource TextFillColorSecondaryBrush}" TextWrapping="Wrap"/>
                  </StackPanel>
                </Grid>
                <TextBlock x:Name="DecisionChange" FontSize="13" TextWrapping="Wrap" IsTextSelectionEnabled="True" Visibility="Collapsed"/>
                <Expander x:Name="DecisionDetails" Header="Посмотреть данные" HorizontalAlignment="Stretch" HorizontalContentAlignment="Stretch" Visibility="Collapsed">
                  <ScrollViewer MaxHeight="108" VerticalScrollBarVisibility="Auto">
                    <TextBlock x:Name="DecisionSnapshot" IsTextSelectionEnabled="True" FontFamily="Consolas" FontSize="12" TextWrapping="Wrap"/>
                  </ScrollViewer>
                </Expander>
                <CheckBox x:Name="SkipHistoryConfirmation" Content="Больше не спрашивать" Visibility="Collapsed"/>
                <StackPanel x:Name="DecisionActions" Orientation="Horizontal" Spacing="6"/>
              </StackPanel>
            </Border>
            """);
        ((TextBlock)card.FindName("DecisionTitle")).Text = title;
        ((TextBlock)card.FindName("DecisionAccount")).Text = account.Name + " · " + new Uri(account.BaseUrl).Host;
        if (description.Length != 0)
        {
            var detail = (TextBlock)card.FindName("DecisionChange");
            detail.Text = description;
            detail.Visibility = Visibility.Visible;
        }
        if (snapshot != null)
        {
            ((TextBlock)card.FindName("DecisionSnapshot")).Text = snapshot;
            ((Expander)card.FindName("DecisionDetails")).Visibility = Visibility.Visible;
        }
        var pending = new TaskCompletionSource<AgentConsent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var skip = (CheckBox)card.FindName("SkipHistoryConfirmation");
        if (historyTransfer)
            skip.Visibility = Visibility.Visible;
        var actions = (StackPanel)card.FindName("DecisionActions");
        if (reconnect)
        {
            var apply = new SplitButton { Content = "Переподключить", Padding = new Thickness(11, 4, 11, 4) };
            var menu = new MenuFlyout();
            var save = new MenuFlyoutItem { Text = "Только сохранить", Icon = new FontIcon { Glyph = "\uE74E" } };
            save.Click += (_, _) => pending.TrySetResult(AgentConsent.Allow);
            menu.Items.Add(save);
            apply.Flyout = menu;
            apply.Click += (_, _) => pending.TrySetResult(AgentConsent.Apply);
            ToolTipService.SetToolTip(apply, "Сохранить и переподключить профиль");
            AutomationProperties.SetName(apply, "Сохранить и переподключить профиль");
            actions.Children.Add(apply);
        }
        else
        {
            var approve = new Button { Content = allow, Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
            AutomationProperties.SetAutomationId(approve, "AgentConsentAllow");
            approve.Click += (_, _) => pending.TrySetResult(AgentConsent.Allow);
            actions.Children.Add(approve);
        }
        var deny = new Button { Content = "Отклонить" };
        AutomationProperties.SetAutomationId(deny, "AgentConsentDeny");
        deny.Click += (_, _) => pending.TrySetResult(AgentConsent.Deny);
        actions.Children.Add(deny);
        pendingAgentPermission = pending;
        try
        {
            host.Content = card;
            host.Visibility = Visibility.Visible;
            AgentView<Border>("Feedback").Visibility = Visibility.Collapsed;
            var decision = await pending.Task.WaitAsync(token);
            if (historyTransfer && decision == AgentConsent.Allow && skip.IsChecked == true)
                SetHistoryConfirmation(false);
            return decision;
        }
        finally
        {
            pendingAgentPermission = null;
            host.Content = null;
            host.Visibility = Visibility.Collapsed;
            RenderAgentControls();
        }
    }
}
