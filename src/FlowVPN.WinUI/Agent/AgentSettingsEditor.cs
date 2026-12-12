using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FlowVPN;

internal sealed partial class FluentWindow
{
    sealed record AgentRouteOption(string? Id, string Name)
    {
        public override string ToString() => Name;
    }

    async Task EditAgentAccountAsync(AgentAccount? previous,
#if FLOWVPN_AGENT_DEV
        Action<ContentDialog>? onOpened = null,
#endif
        bool fromAgentChat = false)
    {
        bool fromEnvironment = previous?.FromEnvironment == true;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(windowLifetime.Token);
        CancellationToken lifetime = cts.Token;
        var catalog = AgentModels;
        bool subscriptionSelected = previous?.ProviderId == "chatgpt";
        string authGroup = "AgentAccess" + Guid.NewGuid().ToString("N");
        var withKey = new RadioButton { GroupName = authGroup, Content = "Ключ API", IsChecked = !subscriptionSelected };
        var withSubscription = new RadioButton { GroupName = authGroup, Content = "Через ChatGPT", IsChecked = subscriptionSelected };
        var authChoices = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16 };
        authChoices.Children.Add(withKey);
        authChoices.Children.Add(withSubscription);
        var auth = new StackPanel { Spacing = 4, Visibility = previous == null ? Visibility.Visible : Visibility.Collapsed };
        auth.Children.Add(AgentSettingText("Способ доступа"));
        auth.Children.Add(authChoices);
        var subscription = new AgentProvider("chatgpt", "ChatGPT", AgentAccounts.OpenAiUrl);
        var provider = new ComboBox { Header = "Провайдер", IsTextSearchEnabled = true, HorizontalAlignment = HorizontalAlignment.Stretch };
        var refresh = AgentSettingsIconButton("\uE72C", "Обновить каталог провайдеров");
        refresh.VerticalAlignment = VerticalAlignment.Bottom;
        var providerRow = new Grid { ColumnSpacing = 6 };
        providerRow.ColumnDefinitions.Add(new()
        {
            Width = new GridLength(1, GridUnitType.Star)
        });
        providerRow.ColumnDefinitions.Add(new()
        {
            Width = GridLength.Auto
        });
        Grid.SetColumn(refresh, 1);
        providerRow.Children.Add(provider);
        providerRow.Children.Add(refresh);
        var catalogStatus = AgentSettingText("", true);
        void SetCatalogStatus(string text)
        {
            catalogStatus.Text = text;
            catalogStatus.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        SetCatalogStatus("");
        var name = new TextBox { Header = "Название подключения", PlaceholderText = "Например, «Рабочее»", MaxLength = 80, Text = previous?.Name ?? "" };
        var model = new AutoSuggestBox { Header = "Модель по умолчанию", PlaceholderText = "Выберите модель или введите её ID", Text = previous?.ModelId ?? "" };
        var endpoint = new TextBox { Header = "Адрес API", PlaceholderText = "https://…/v1", MaxLength = 2048, Text = previous?.BaseUrl ?? "" };
        var password = new PasswordBox
        {
            Header = "Ключ API",
            PasswordRevealMode = PasswordRevealMode.Hidden,
            MaxLength = 8192,
            PlaceholderText = previous == null ? "Введите ключ провайдера" : "Оставьте пустым, чтобы сохранить ключ"
        };
        var source = AgentSettingText("", true);
        var loginAgain = new CheckBox { Content = "Заново войти через ChatGPT" };
        var route = new ComboBox { Header = "Маршрут запросов", HorizontalAlignment = HorizontalAlignment.Stretch };
        var routes = new List<AgentRouteOption> { new(null, "Системный маршрут") };
        var profiles = settings.Profiles.Where(p => !Entry.Preview || p.Id == previous?.VpnProfileId);
        routes.AddRange(profiles.Select(p => new AgentRouteOption(p.Id, "Через VPN · " + p.Name)));
        if (previous?.VpnProfileId is { } missing && routes.All(r => r.Id != missing))
            routes.Add(new(missing, "Недоступный профиль VPN"));
        route.ItemsSource = routes;
        route.SelectedItem = routes.First(r => r.Id == previous?.VpnProfileId);
        route.IsEnabled = routes.Count > 1;
        var routeHint = AgentSettingText("", true);
        void SetRouteHint()
        {
            bool viaProfile = route.SelectedItem is AgentRouteOption { Id: not null };
            routeHint.Text = (Entry.Preview, viaProfile) switch
            {
                (true, true) => "В предпросмотре VPN-профиль подключить нельзя. Для отправки через сеть Windows выберите «Системный маршрут».",
                (true, false) => "В предпросмотре запросы идут через текущее подключение Windows.",
                (false, true) => "Запросы отправляются только пока подключён этот профиль VPN.",
                (false, false) => "Используется текущее подключение Windows."
            };
        }
        SetRouteHint();
        route.SelectionChanged += (_, _) => SetRouteHint();
        var enabled = new ToggleSwitch
        {
            Header = "Использовать подключение",
            IsOn = previous?.Enabled ?? true,
            OnContent = "Включено",
            OffContent = "Выключено",
            Visibility = previous == null ? Visibility.Collapsed : Visibility.Visible
        };
        var error = new InfoBar { IsClosable = false, Severity = InfoBarSeverity.Error };
        var optional = new StackPanel { Spacing = 12 };
        optional.Children.Add(name);
        optional.Children.Add(model);
        var preferences = new Expander
        {
            Header = "Название и модель",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = optional
        };
        var form = new StackPanel { Spacing = 12 };
        var formHost = new ContentControl { Content = form, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        foreach (var item in new UIElement[] { auth, providerRow, catalogStatus, endpoint, password, source, loginAgain, route, routeHint, preferences, enabled, error })
            form.Children.Add(item);

        bool populating = false, busy = false, closed = false, saved = false;
        string? modelOwner = null;
        string? savedNotice = null;
        IReadOnlyList<AgentModel> availableModels = [];
        CancellationTokenSource? modelRequest = null;
        ContentDialog? active = null;
        Task? submission = null;
        bool IsPlan() => subscriptionSelected;
        AgentProvider? Current() => IsPlan() ? subscription : provider.SelectedItem as AgentProvider;
        bool NeedsLogin() => IsPlan() && (previous == null || loginAgain.IsChecked == true);
        void UpdateAction()
        {
            if (active == null)
                return;
            active.PrimaryButtonText = busy ? "Подождите…" : NeedsLogin() ? "Войти через ChatGPT" : "Сохранить";
            active.IsPrimaryButtonEnabled = !busy && !saved && Current() != null;
        }
        void UpdateProviderFields()
        {
            bool plan = IsPlan();
            providerRow.Visibility = plan ? Visibility.Collapsed : Visibility.Visible;
            refresh.Visibility = plan || previous != null ? Visibility.Collapsed : Visibility.Visible;
            endpoint.Visibility = plan ? Visibility.Collapsed : Visibility.Visible;
            endpoint.IsReadOnly = fromEnvironment;
            password.Visibility = plan || fromEnvironment ? Visibility.Collapsed : Visibility.Visible;
            source.Text = plan ? "Авторизация откроется в вашем браузере. Маршрут самого браузера задаётся отдельно."
                : fromEnvironment ? "Ключ и адрес читаются из переменных OPENAI_API_KEY и OPENAI_BASE_URL."
                : "Ключ будет использоваться для запросов по указанному адресу API.";
            loginAgain.Visibility = plan && previous?.Enabled == true && enabled.IsOn ? Visibility.Visible : Visibility.Collapsed;
            if (loginAgain.Visibility == Visibility.Collapsed)
                loginAgain.IsChecked = false;
            UpdateAction();
        }
        void UpdateSuggestions()
        {
            string term = model.Text.Trim();
            model.ItemsSource = availableModels.Where(m => term.Length == 0 || m.Id.Contains(term, StringComparison.OrdinalIgnoreCase)
                || m.Name.Contains(term, StringComparison.OrdinalIgnoreCase)).Take(80).ToArray();
        }
        model.TextChanged += (_, args) => { if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput) UpdateSuggestions(); };
        model.GotFocus += (_, _) =>
        {
            UpdateSuggestions();
            if (availableModels.Count > 0)
                model.IsSuggestionListOpen = true;
        };
        model.SuggestionChosen += (_, args) =>
        {
            if (args.SelectedItem is not AgentModel choice)
                return;
            model.Text = choice.Id;
            if (previous == null && endpoint.Text.Trim().Length == 0 && !IsPlan())
                endpoint.Text = choice.BaseUrl;
        };
        model.QuerySubmitted += (_, args) => { if (args.ChosenSuggestion is AgentModel selected) model.Text = selected.Id; };
        loginAgain.Checked += (_, _) => UpdateAction();
        loginAgain.Unchecked += (_, _) => UpdateAction();
        enabled.Toggled += (_, _) => UpdateProviderFields();

        async Task LoadModelsAsync(AgentProvider selected)
        {
            modelRequest?.Cancel();
            using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            modelRequest = request;
            modelOwner = selected.Id;
            try
            {
                var snapshot = catalog.ReadSnapshot(selected.Id);
                availableModels = snapshot.Models;
                UpdateSuggestions();
                if (selected.Id is "custom" or "chatgpt" || Entry.ReleaseUiTest || Entry.VisualTest)
                    return;
                var found = await catalog.GetModelsAsync(selected.Id, request.Token, snapshot);
                if (request.IsCancellationRequested || closed || Current()?.Id != selected.Id)
                    return;
                if (!ReferenceEquals(found, snapshot.Models))
                {
                    availableModels = found;
                    UpdateSuggestions();
                }
                if (previous == null && endpoint.Text.Trim().Length == 0 && !busy)
                {
                    var urls = found.Select(m => m.BaseUrl).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.Ordinal).Take(2).ToArray();
                    if (urls.Length == 1)
                        endpoint.Text = urls[0];
                }
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested) { }
            catch
            {
                if (!closed && !request.IsCancellationRequested && Current()?.Id == selected.Id)
                    SetCatalogStatus("Список моделей недоступен. ID модели и адрес API можно ввести вручную.");
            }
            finally { if (ReferenceEquals(modelRequest, request)) modelRequest = null; }
        }
        void SelectProvider(AgentProvider selected, bool changed)
        {
            if (changed)
            {
                model.Text = "";
                password.Password = "";
                endpoint.Text = selected.BaseUrl;
                SetCatalogStatus("");
            }
            UpdateProviderFields();
            if (selected.Id != modelOwner)
                _ = LoadModelsAsync(selected);
        }
        provider.SelectionChanged += (_, _) =>
        {
            if (!populating && Current() is { } selected)
                SelectProvider(selected, changed: previous == null);
        };
        void ChooseAuth(bool plan)
        {
            subscriptionSelected = plan;
            if (Current() is { } selected)
                SelectProvider(selected, changed: previous == null);
        }
        withKey.Checked += (_, _) => ChooseAuth(false);
        withSubscription.Checked += (_, _) => ChooseAuth(true);
        void PopulateProviders()
        {
            string wanted = (provider.SelectedItem as AgentProvider)?.Id ?? previous?.ProviderId ?? "openai";
            var known = catalog.Providers.ToList();
            if (known.All(p => p.Id != "custom"))
                known.Add(new("custom", "Свой провайдер", ""));
            if (previous != null && !IsPlan() && known.All(p => p.Id != previous.ProviderId))
                known.Add(new(previous.ProviderId, previous.ProviderId, previous.BaseUrl));
            var chosen = known.FirstOrDefault(p => p.Id == wanted) ?? known.First(p => p.Id == "custom");
            populating = true;
            try
            {
                provider.ItemsSource = known;
                provider.SelectedItem = chosen;
                provider.IsEnabled = previous == null;
                if (previous == null && modelOwner == null)
                    endpoint.Text = chosen.BaseUrl;
            }
            finally { populating = false; }
            SelectProvider(Current()!, changed: false);
        }
        async Task RefreshCatalogAsync(bool force = false)
        {
            refresh.IsEnabled = false;
            SetCatalogStatus("Обновляем каталог…");
            try
            {
                await catalog.RefreshAsync(lifetime, force);
                if (closed || lifetime.IsCancellationRequested)
                    return;
                PopulateProviders();
                SetCatalogStatus("");
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch { if (!closed) SetCatalogStatus("Каталог недоступен. Сохранённые провайдеры и ручной ввод доступны."); }
            finally { if (!closed) refresh.IsEnabled = true; }
        }
        refresh.Click += async (_, _) => await RefreshCatalogAsync(force: true);
        refresh.Visibility = previous != null ? Visibility.Collapsed : Visibility.Visible;
        PopulateProviders();

        async Task SubmitAsync()
        {
            if (busy || saved || Current() is not { } chosen || active == null)
                return;
            error.IsOpen = false;
            string url;
            string newKey = password.Password;
            try
            {
                url = AgentAccounts.NormalizeBaseUrl(IsPlan() ? AgentAccounts.OpenAiUrl : endpoint.Text);
            }
            catch (ArgumentException)
            {
                error.Message = "Введите адрес HTTPS без параметров, пароля и фрагмента.";
                error.IsOpen = true;
                return;
            }
            if (!IsPlan() && !fromEnvironment && string.IsNullOrWhiteSpace(newKey)
                && (previous == null || !string.Equals(previous.BaseUrl.TrimEnd('/'), url.TrimEnd('/'), StringComparison.Ordinal)))
            {
                error.Message = "Введите ключ для указанного адреса API.";
                error.IsOpen = true;
                return;
            }
            if (route.SelectedItem is not AgentRouteOption selectedRoute)
            {
                error.Message = "Выберите маршрут запросов.";
                error.IsOpen = true;
                return;
            }
            string? profileId = selectedRoute.Id;
            var account = new AgentAccount(previous?.Id ?? "", chosen.Id,
                name.Text.Trim(), url, enabled.IsOn, profileId, fromEnvironment, model.Text.Trim());
            bool login = NeedsLogin();
            busy = true;
            formHost.IsEnabled = false;
            UpdateAction();
            try
            {
                if (login)
                {
                    using var routeCts = CancellationTokenSource.CreateLinkedTokenSource(lifetime, AgentRouteToken(profileId));
                    using var http = CreateAgentHttpClient(profileId);
                    var oldSession = previous != null && AgentAccounts.GetOAuthCredential(previous.Id) is { } json ? ChatGptSession.Parse(json) : null;
                    var session = await ChatGptSessionClient.SignInAsync(http, GetAgentHostId(), async address =>
                    {
                        if (!await Windows.System.Launcher.LaunchUriAsync(address))
                            throw new InvalidOperationException("Browser unavailable");
                    }, routeCts.Token, oldSession);
                    try
                    {
                        routeCts.Token.ThrowIfCancellationRequested();
                        AgentAccounts.SaveOAuth(account, session.Serialize());
                    }
                    catch
                    {
                        if (oldSession == null)
                            await TryRevokeAgentSessionAsync(profileId, session.Serialize());
                        throw;
                    }
                    if (!session.CanUsePlan)
                        savedNotice = "Вход выполнен. Для этого аккаунта ChatGPT не предоставил доступ к запросам по подписке. Можно выбрать другое подключение или войти снова после изменения условий подписки.";
                    else if (previous == null)
                        savedNotice = "Подписка ChatGPT подключена. Запросы из FlowVPN расходуют её лимит. В настройках ChatGPT можно проверить расход и отозвать доступ.";
                }
                else
                    AgentAccounts.Save(account, newKey.Length > 0 ? newKey : null);
                saved = true;
                DispatcherQueue.TryEnqueue(() => { if (!closed) active.Hide(); });
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (AgentProviderException providerError)
            {
                if (!closed)
                {
                    error.Message = providerError.Message;
                    error.IsOpen = true;
                }
            }
            catch
            {
                if (closed || lifetime.IsCancellationRequested)
                    return;
                error.Message = login ? "Не удалось войти через ChatGPT. Проверьте выбранный маршрут и повторите вход."
                    : "Не удалось сохранить подключение. Проверьте адрес API, ключ и ID модели.";
                error.IsOpen = true;
            }
            finally
            {
                busy = false;
                if (!closed && !saved)
                {
                    formHost.IsEnabled = true;
                    UpdateAction();
                }
            }
        }

        try
        {
            await Dialog(previous == null ? "Новое подключение ИИ" : "Настройки подключения ИИ", AgentSettingsScroll(formHost, fromAgentChat), configure: d =>
            {
                active = d;
                UpdateAction();
                d.PrimaryButtonClick += (_, args) =>
                {
                    args.Cancel = true;
                    if (!busy)
                        submission = SubmitAsync();
                };
                d.Opened += (_, _) =>
                {
                    if (previous == null && !Entry.ReleaseUiTest && !Entry.VisualTest)
                        _ = RefreshCatalogAsync();
#if FLOWVPN_AGENT_DEV
                    onOpened?.Invoke(d);
#endif
                };
                d.Closing += (_, _) => { closed = true; cts.Cancel(); };
            }, cancellation: lifetime, fromAgentChat: fromAgentChat);
        }
        finally
        {
            closed = true;
            cts.Cancel();
            password.Password = "";
            if (submission != null)
                await submission;
            cts.Dispose();
        }
        if (savedNotice != null && !windowClosed)
            await Message(savedNotice, "Доступ по подписке", fromAgentChat: fromAgentChat);
    }

    string GetAgentHostId()
    {
        if (settings.AgentHostId.StartsWith("urn:uuid:", StringComparison.Ordinal)
            && Guid.TryParse(settings.AgentHostId[9..], out _))
            return settings.AgentHostId;
        string id = "urn:uuid:" + Guid.NewGuid().ToString("D");
        settings.AgentHostId = id;
        try
        {
            Store.Save(settings);
        }
        catch { settings.AgentHostId = ""; throw; }
        return id;
    }

    async Task<bool> TryRevokeAgentSessionAsync(string? profileId, string saved)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(windowLifetime.Token, AgentRouteToken(profileId));
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            using var http = CreateAgentHttpClient(profileId);
            await ChatGptSessionClient.RevokeAsync(http, ChatGptSession.Parse(saved), timeout.Token);
            return true;
        }
        catch { return false; }
    }
}
