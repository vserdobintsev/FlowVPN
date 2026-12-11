#if !FLOWVPN_PACKAGE
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;

namespace FlowVPN;

internal sealed partial class FluentWindow
{
    async Task CheckAgentSettingsDialogs(Action<bool, string> check)
    {
        const string address = "https://agent-settings.invalid/v1";
        const string key = "public-settings-fixture";
        var created = new HashSet<string>(StringComparer.Ordinal);
        var originalTheme = root.RequestedTheme;
        int originalPage = page;
        string lastChanged = "";
        void Track(string id)
        {
            lastChanged = id;
            created.Add(id);
        }

        async Task Visit(AgentAccount? account, Func<ContentDialog, StackPanel, Task> inspect, bool submit = false)
        {
            var opened = new TaskCompletionSource<ContentDialog>(TaskCreationOptions.RunContinuationsAsynchronously);
            var showing = EditAgentAccountAsync(account, dialog => opened.TrySetResult(dialog));
            var dialog = await opened.Task.WaitAsync(TimeSpan.FromSeconds(6));
            try
            {
                var host = (ContentControl)((ScrollViewer)dialog.Content).Content;
                await inspect(dialog, (StackPanel)host.Content);
                if (submit)
                    await showing.WaitAsync(TimeSpan.FromSeconds(6));
            }
            finally
            {
                if (!showing.IsCompleted)
                    dialog.Hide();
                await showing.WaitAsync(TimeSpan.FromSeconds(6));
            }
        }

        static T Field<T>(StackPanel form, string header) where T : Control => VisualDescendants<T>(form).Single(control =>
            (control switch
            {
                TextBox t => t.Header,
                ComboBox c => c.Header,
                AutoSuggestBox a => a.Header,
                ToggleSwitch t => t.Header,
                _ => null
            }) as string == header);

        async Task Submit(ContentDialog dialog)
        {
            dialog.ApplyTemplate();
            dialog.UpdateLayout();
            var button = VisualDescendants<Button>(dialog).First(b => b.Name == "PrimaryButton");
            var peer = new ButtonAutomationPeer(button);
            ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
            // UI Automation dispatches invocation to the view. Let it run before observing the store.
            for (int i = 0; lastChanged.Length == 0 && i < 100; i++)
                await Task.Delay(20);
            check(lastChanged.Length > 0, "The connection editor commits through its primary action");
        }

        AgentAccounts.Changed += Track;
        try
        {
            Directory.CreateDirectory(Path.Combine(Store.Root, "design-preview"));
            SelectPage(9);
            for (int i = 0; i < 2; i++)
            {
                string themeName = i == 0 ? "light" : "dark";
                root.RequestedTheme = i == 0 ? ElementTheme.Light : ElementTheme.Dark;
                var card = C<StackPanel>("ModulesBody").Children.OfType<Border>().Single(b => b.Tag as string == "agent-module");
                card.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
                await Task.Delay(160);
                root.UpdateLayout();
                // The card fill is translucent in both themes. Include its actual page background.
                await CaptureElement(root, "agent-module-" + themeName);
                lastChanged = "";
                await Visit(null, async (dialog, form) =>
                {
                    var route = Field<ComboBox>(form, "Маршрут запросов");
                    check(route.SelectedItem is AgentRouteOption { Id: null },
                        "A new AI connection starts with the Windows network route");
                    if (Entry.Preview)
                        check(!route.IsEnabled && route.Items.Count == 1,
                            "A preview cannot accidentally bind a new AI connection to an unavailable VPN");
                    var providers = Field<ComboBox>(form, "Провайдер");
                    var items = providers.Items.OfType<AgentProvider>().ToArray();
                    var methods = VisualDescendants<RadioButton>(form).ToArray();
                    methods.Single(b => b.Content as string == "Через ChatGPT").IsChecked = true;
                    var password = form.Children.OfType<PasswordBox>().Single();
                    for (int step = 0; step < 30 && (password.Visibility != Visibility.Collapsed || dialog.PrimaryButtonText != "Войти через ChatGPT"); step++)
                        await Task.Delay(10);
                    check(password.Visibility == Visibility.Collapsed && dialog.PrimaryButtonText == "Войти через ChatGPT",
                        "ChatGPT sign-in is a distinct action without a key field (" + dialog.PrimaryButtonText + ", " + password.Visibility + ")");
                    methods.Single(b => b.Content as string == "Ключ API").IsChecked = true;
                    providers.SelectedItem = items.Single(p => p.Id == "custom");
                    Field<TextBox>(form, "Адрес API").Text = address;
                    dialog.UpdateLayout();
                    await CaptureElement(dialog, "agent-connection-" + themeName);
                    form.Children.OfType<Expander>().Single().IsExpanded = true;
                    form.UpdateLayout();
                    Field<TextBox>(form, "Название подключения").Text = "Проверка редактора";
                    Field<AutoSuggestBox>(form, "Модель по умолчанию").Text = "fixture-1";
                    form.Children.OfType<PasswordBox>().Single().Password = key;
                    await Submit(dialog);
                }, submit: true);
            }
            check(created.Count == 2, "Two accounts for the same provider can use the same optional label");
            var fixture = AgentAccounts.GetAccount(lastChanged);
            check(fixture.BaseUrl == address && fixture.ModelId == "fixture-1" && fixture.VpnProfileId == null && AgentAccounts.GetKey(fixture) == key,
                "The editor persists the explicit endpoint, model, system route and test credential together");
            if (Entry.Preview)
            {
                string id = settings.Profiles.FirstOrDefault()?.Id ?? "saved-test-profile";
                fixture = AgentAccounts.Save(fixture with
                {
                    VpnProfileId = id
                }, null);
                await Visit(fixture, (_, form) =>
                {
                    var route = Field<ComboBox>(form, "Маршрут запросов");
                    check(route.IsEnabled && route.Items.Count == 2 && route.SelectedItem is AgentRouteOption choice && choice.Id == id,
                        "The editor preserves a pinned VPN route in preview and offers an explicit system-route choice");
                    route.SelectedItem = route.Items.OfType<AgentRouteOption>().Single(option => option.Id == null);
                    return Task.CompletedTask;
                });
                check(AgentAccounts.GetAccount(fixture.Id).VpnProfileId == id,
                    "Dismissing the route editor never changes a saved VPN-only connection");
                lastChanged = "";
                await Visit(fixture, async (dialog, form) =>
                {
                    var route = Field<ComboBox>(form, "Маршрут запросов");
                    route.SelectedItem = route.Items.OfType<AgentRouteOption>().Single(option => option.Id == null);
                    await Submit(dialog);
                }, submit: true);
                fixture = AgentAccounts.GetAccount(fixture.Id);
                check(fixture.VpnProfileId == null && AgentAccounts.GetKey(fixture) == key,
                    "Saving an explicitly selected system route changes only routing and retains the stored test key");
            }
            lastChanged = "";
            await Visit(fixture, async (dialog, form) =>
            {
                var secret = form.Children.OfType<PasswordBox>().Single();
                check(secret.Password.Length == 0 && secret.PasswordRevealMode == PasswordRevealMode.Hidden,
                    "Editing an API connection never populates the secret field from storage");
                Field<ToggleSwitch>(form, "Использовать подключение").IsOn = false;
                await Submit(dialog);
            }, submit: true);
            bool disabled = false;
            try
            {
                _ = AgentAccounts.GetKey(fixture);
            }
            catch (InvalidOperationException) { disabled = true; }
            check(disabled, "Disabling an account in the editor prevents secret access");
            var env = new AgentAccount("env-openai", "custom", "Окружение", address, false, "deleted-profile", true);
            lastChanged = "";
            await Visit(env, (_, form) =>
            {
                check(Field<TextBox>(form, "Адрес API").IsReadOnly && form.Children.OfType<PasswordBox>().Single().Visibility == Visibility.Collapsed,
                    "An environment connection cannot redirect or copy its inherited key in the editor");
                check((Field<ComboBox>(form, "Маршрут запросов").SelectedItem as AgentRouteOption)?.Id == env.VpnProfileId,
                    "A missing VPN profile stays selected until the user chooses another route");
                return Task.CompletedTask;
            });
            check(lastChanged.Length == 0, "Canceling the environment editor leaves storage untouched");
        }
        finally
        {
            AgentAccounts.Changed -= Track;
            foreach (var id in created)
                AgentAccounts.Delete(id);
            root.RequestedTheme = originalTheme;
            SelectPage(originalPage);
        }
    }
}
#endif
