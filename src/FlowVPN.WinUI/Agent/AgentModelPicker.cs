using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace FlowVPN;

internal sealed partial class FluentWindow
{
    bool agentSelectionFromDefault;
    bool AgentConversationHasImages() => agentAttachments.Any(a => a.Image != null) ||
        agentQueue.Any(q => q.Files.Any(f => f.Image != null)) || agentTurns.Any(t => t.Images is { Count: > 0 });

    bool EmptyAgentEditor() => agentPane != null && agentRun == null && !agentPumping && !agentEditing &&
        activeDraft == null && agentQueue.Count == 0 && agentTurns.Count == 0 && displayRows == 0 &&
        pendingAttachments == 0 && agentAttachments.Count == 0 &&
        (chatBody == null || string.IsNullOrWhiteSpace(AgentView<TextBox>("Input").Text));

    void ApplyDefaultAgentSelection()
    {
        if (!settings.AgentEnabled || !EmptyAgentEditor() || agentContextNeedsReview)
            return;
        try
        {
            (agentAccount, agentModel) = AgentAccounts.DefaultSelection(AgentModels);
            contextAccount = agentAccount;
            agentSelectionFromDefault = true;
        }
        catch (Exception error) when (AgentConversationStore.StorageError(error))
        {
            agentAccount = contextAccount = null;
            agentModel = null;
            ReportBackgroundError("agent-default-model", error);
            agentStatus = "Не удалось прочитать настройки ИИ-подключений.";
        }
    }

    async Task ChooseAgentModel()
    {
        if (agentPumping || pendingAgentPermission != null || conversationNavigating || conversationLoader != null || agentModuleLifetime == null)
            return;
        var accounts = AgentAccounts.List(true);
        if (accounts.Count == 0)
        {
            await OpenAgentAccountsAsync(fromAgentChat: true);
            accounts = AgentAccounts.List(true);
            if (accounts.Count == 0 || windowClosed || !settings.AgentEnabled)
                return;
        }
        using var scope = CancellationTokenSource.CreateLinkedTokenSource(agentModuleLifetime.Token);
        var token = scope.Token;
        var binding = CurrentChatBinding;
        var accountBox = new ComboBox { Header = "ИИ-подключение", PlaceholderText = "Выберите подключение", ItemsSource = accounts, HorizontalAlignment = HorizontalAlignment.Stretch };
        var search = new TextBox { Header = "Модель", PlaceholderText = "Поиск или точный ID модели", MaxLength = 256 };
        var models = new ListView { MaxHeight = 188, SelectionMode = ListViewSelectionMode.Single };
        var capabilities = AgentLabel("");
        var imageRequired = AgentLabel("В этом чате есть изображение. Выберите модель с поддержкой изображений.");
        imageRequired.Visibility = Visibility.Collapsed;
        var toolSupport = new CheckBox { Content = "Модель поддерживает действия в FlowVPN" };
        var imageSupport = new CheckBox { Content = "Модель принимает изображения" };
        var endpoint = new ComboBox { Header = "Протокол", ItemsSource = new[] { "Chat Completions", "Responses" }, SelectedIndex = 0 };
        var manual = new StackPanel { Spacing = 2 };
        manual.Children.Add(endpoint);
        manual.Children.Add(toolSupport);
        manual.Children.Add(imageSupport);
        var refresh = new Button { Content = "Получить модели моего аккаунта" };
        var panel = new StackPanel { Spacing = 8, MaxWidth = 470 };
        AutomationProperties.SetAutomationId(accountBox, "AgentModelAccount");
        AutomationProperties.SetAutomationId(search, "AgentModelId");
        AutomationProperties.SetAutomationId(toolSupport, "AgentModelTools");
        AutomationProperties.SetAutomationId(imageSupport, "AgentModelImages");
        AutomationProperties.SetAutomationId(endpoint, "AgentModelProtocol");
        panel.Children.Add(accounts.Count == 1 ? AgentLabel("ИИ-подключение · " + accounts[0].Name) : accountBox);
        foreach (var element in new FrameworkElement[] { search, models, capabilities, manual, imageRequired, refresh })
            panel.Children.Add(element);
        // In single-account mode the selector is not part of the visual tree.
        // Its WinUI selection and Loaded events must not initialize or reset the visible editor.
        AgentAccount? Current() => accounts.Count == 1 ? accounts[0] : accountBox.SelectedItem as AgentAccount;
        AgentAccount? loadedAccount = null;
        AgentModel? preferred = null;
        string? editedModel = null;
        ContentDialog? picker = null;
        IReadOnlyList<AgentModel> available = [];
        HashSet<string> unspecified = new(StringComparer.Ordinal);
        // A new generation prevents late results for a previous account from replacing this list.
        int generation = 0;
        bool updatingSearch = false;
        bool fetching = false;
        CancellationTokenSource? modelQuery = null;
        void UpdateAccept()
        {
            string id = search.Text.Trim();
            var known = unspecified.Contains(id) ? null : available.FirstOrDefault(m => m.Id == id);
            if (known != null && preferred?.Id == id)
                known = preferred;
            bool incompatible = id.Length != 0 && AgentConversationHasImages() && !(known?.Images ?? imageSupport.IsChecked == true);
            imageRequired.Visibility = incompatible ? Visibility.Visible : Visibility.Collapsed;
            picker?.IsPrimaryButtonEnabled = Current() != null && id.Length != 0 && !incompatible;
        }
        imageSupport.Checked += (_, _) => UpdateAccept();
        imageSupport.Unchecked += (_, _) => UpdateAccept();
        void Filter()
        {
            if (updatingSearch)
                return;
            string id = search.Text.Trim();
            bool hasAccount = Current() != null;
            search.IsEnabled = models.IsEnabled = hasAccount;
            refresh.IsEnabled = hasAccount && !fetching;
            models.ItemsSource = available.Where(m => m.Id.Contains(id, StringComparison.OrdinalIgnoreCase) ||
                m.Name.Contains(id, StringComparison.OrdinalIgnoreCase)).DistinctBy(m => m.Id).Take(80).ToArray();
            var match = available.FirstOrDefault(m => m.Id == id);
            bool editable = match == null || unspecified.Contains(id);
            if (editable && editedModel != id)
            {
                var remembered = preferred?.Id == id ? preferred : null;
                toolSupport.IsChecked = remembered?.Tools ?? false;
                imageSupport.IsChecked = remembered?.Images ?? false;
                endpoint.SelectedIndex = Current()?.ProviderId == "chatgpt" || remembered?.Protocol == "responses" ? 1 : 0;
            }
            editedModel = id;
            if (!editable && preferred?.Id == id)
                match = preferred;
            manual.Visibility = editable && id.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            capabilities.Text = !hasAccount ? "" : match == null || editable ? "Для своего ID укажите возможности модели ниже." :
                string.Join(" · ", new[] { match.Tools ? "Действия в FlowVPN" : "Только чат", match.Images ? "Текст и изображения" : "Текст" });
            UpdateAccept();
        }
        void Adopt(IReadOnlyList<AgentModel> entries, AgentAccount selected, int rev)
        {
            if (scope.IsCancellationRequested || rev != generation || Current() != selected)
                return;
            available = entries;
            Filter();
        }
        async Task CatalogModels(AgentAccount selected, int rev, AgentCatalog.ModelSnapshot snapshot)
        {
            try
            {
                var items = await AgentModels.GetModelsAsync(selected.ProviderId, token, snapshot);
                if (!ReferenceEquals(items, snapshot.Models))
                    Adopt(items, selected, rev);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) { if (!token.IsCancellationRequested) ReportBackgroundError("agent-model-catalog", error); }
        }
        void LoadSelectedAccount()
        {
            var selected = Current();
            if (selected == loadedAccount)
                return;
            loadedAccount = selected;
            modelQuery?.Cancel();
            modelQuery = null;
            int rev = ++generation;
            if (selected == null)
            {
                Filter();
                return;
            }
            var snapshot = AgentModels.ReadSnapshot(selected.ProviderId);
            available = snapshot.Models;
            unspecified.Clear();
            preferred = (selected == agentAccount ? agentModel : null) ?? AgentAccounts.RememberedModel(selected);
            editedModel = null;
            endpoint.SelectedIndex = selected.ProviderId == "chatgpt" ? 1 : 0;
            endpoint.IsEnabled = selected.ProviderId != "chatgpt";
            toolSupport.IsChecked = false;
            imageSupport.IsChecked = false;
            refresh.IsEnabled = true;
            fetching = false;
            search.Text = preferred?.Id ?? selected.ModelId;
            Filter();
            if (!Entry.Preview && !Entry.ReleaseUiTest && selected.ProviderId is not ("custom" or "chatgpt"))
                _ = CatalogModels(selected, rev, snapshot);
        }
        if (accounts.Count > 1)
            accountBox.SelectionChanged += (_, _) => LoadSelectedAccount();
        search.TextChanged += (_, _) => Filter();
        models.SelectionChanged += (_, _) =>
        {
            if (models.SelectedItem is not AgentModel model)
                return;
            updatingSearch = true;
            search.Text = model.Id;
            updatingSearch = false;
            Filter();
            bool editable = unspecified.Contains(model.Id);
            manual.Visibility = editable ? Visibility.Visible : Visibility.Collapsed;
            capabilities.Text = editable ? "Провайдер не указал возможности этой модели." :
                (model.Tools ? "Действия в FlowVPN" : "Только чат") + (model.Images ? " · Принимает изображения" : "");
        };
        refresh.Click += async (_, _) =>
        {
            if (fetching)
                return;
            var selected = Current();
            if (selected == null)
                return;
            int rev = ++generation;
            fetching = true;
            refresh.IsEnabled = false;
            try
            {
                using var route = CancellationTokenSource.CreateLinkedTokenSource(token, AgentRouteToken(selected.VpnProfileId));
                modelQuery = route;
                using var http = CreateAgentHttpClient(selected.VpnProfileId, selected);
                string key = await AgentBearer(selected, http, route.Token);
                var ids = await AgentProviderClient.ListModelsAsync(http, new Uri(selected.BaseUrl), key, selected.ProviderId == "chatgpt", route.Token);
                var known = selected.ProviderId == "chatgpt" ? AgentModels.GetCachedModels("openai") : available;
                if (token.IsCancellationRequested || rev != generation)
                    return;
                var knownById = known.Where(m => !unspecified.Contains(m.Id)).DistinctBy(m => m.Id).ToDictionary(m => m.Id, StringComparer.Ordinal);
                unspecified = ids.Where(id => !knownById.ContainsKey(id)).ToHashSet(StringComparer.Ordinal);
                var entries = ids.Select(id => knownById.TryGetValue(id, out var found) ?
                    found with
                    {
                        Protocol = selected.ProviderId == "chatgpt" ? "responses" : found.Protocol
                    } :
                    new AgentModel(id, id, selected.BaseUrl, selected.ProviderId == "chatgpt", false, selected.ProviderId == "chatgpt" ? "responses" : "chat-completions")).ToArray();
                Adopt(entries, selected, rev);
            }
            catch (OperationCanceledException) { if (!token.IsCancellationRequested && rev == generation) capabilities.Text = "Получение моделей прервано."; }
            catch (Exception e) { if (!token.IsCancellationRequested && rev == generation) capabilities.Text = e is InvalidOperationException or AgentProviderException ? e.Message : "Не удалось получить список моделей."; }
            finally
            {
                if (rev == generation)
                    modelQuery = null;
                if (!token.IsCancellationRequested && rev == generation)
                {
                    refresh.IsEnabled = true;
                    fetching = false;
                }
            }
        };
        var suggested = agentAccount ?? AgentAccounts.DefaultSelection(AgentModels).Account;
        if (accounts.Count > 1)
            accountBox.SelectedItem = accounts.FirstOrDefault(a => a.Id == suggested?.Id);
        LoadSelectedAccount();
        Filter();
        var choice = await Dialog(accounts.Count == 1 ? "Выбор модели" : "Подключение и модель",
            new ScrollViewer { Content = panel, MaxHeight = Math.Max(280, root.ActualHeight - 240) }, "Выбрать",
            configure: d => { picker = d; d.SecondaryButtonText = "Аккаунты"; Filter(); }, cancellation: token, fromAgentChat: true);
        scope.Cancel();
        if (choice == ContentDialogResult.Secondary)
        {
            await OpenAgentAccountsAsync(fromAgentChat: true);
            return;
        }
        if (choice != ContentDialogResult.Primary || !settings.AgentEnabled || !CanDispatchChat || CurrentChatBinding != binding)
            return;
        var picked = Current();
        if (picked == null)
            return;
        if (AgentAccounts.GetAccount(picked.Id) != picked)
            throw new InvalidOperationException("Подключение изменилось.");
        string modelId = search.Text.Trim();
        if (modelId.Length == 0)
            throw new InvalidOperationException("Введите или выберите модель.");
        var knownModel = available.FirstOrDefault(m => m.Id == modelId && !unspecified.Contains(m.Id));
        if (knownModel != null && preferred?.Id == modelId)
            knownModel = preferred;
        var m = knownModel ?? new AgentModel(modelId, preferred?.Id == modelId ? preferred.Name : modelId, picked.BaseUrl,
            toolSupport.IsChecked == true, imageSupport.IsChecked == true, endpoint.SelectedIndex == 1 ? "responses" : "chat-completions");
        m = m with
        {
            BaseUrl = picked.BaseUrl,
            Protocol = picked.ProviderId == "chatgpt" ? "responses" : m.Protocol
        };
        if (!m.Images && AgentConversationHasImages())
            throw new InvalidOperationException("В истории, очереди или черновике есть изображение. Выберите модель с поддержкой изображений или начните новый чат.");
        void CommitChoice()
        {
            if (!settings.AgentEnabled || !CanDispatchChat || CurrentChatBinding != binding || agentModuleLifetime?.IsCancellationRequested != false)
                throw new OperationCanceledException();
            AgentAccounts.RememberSelection(picked, m);
        }
        if (!await ConfirmAgentDestination(picked, CommitChoice))
            return;
        agentAccount = picked;
        agentModel = m;
        agentSelectionFromDefault = false;
        agentStatus = "";
        if (agentBlockedAccount != picked.Id)
            agentRetryAt = null;
        if (agentQueue.Count == 0)
            agentPaused = false;
        SaveCurrentConversation();
        RenderAgentControls();
    }
}
