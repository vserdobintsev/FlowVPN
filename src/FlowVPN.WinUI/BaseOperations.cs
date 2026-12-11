using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FlowVPN;

internal sealed partial class FluentWindow
{
    readonly BaseRefreshSchedule baseRefresh = new();
    bool preparingConnection;

    Task<BaseRefreshResult> RunBaseOperation(BaseDomainSelection? selection, bool show, bool catalogOnly = false, bool missingOnly = false) =>
        baseRefresh.Run(selection?.Identity ?? (catalogOnly ? "catalog" : missingOnly ? "missing" : "refresh"),
            () => ExecuteBaseOperation(selection, show, catalogOnly, missingOnly));

    async Task<BaseRefreshResult> ExecuteBaseOperation(BaseDomainSelection? selection, bool show, bool catalogOnly, bool missingOnly)
    {
        if (windowClosed)
            return new(null, Canceled: true);
        bool switching = selection != null;
        bool selectionCommitted = false;
        if (switching)
            switchingCategory = true;
        else
            updating = true;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(windowLifetime.Token);
        var savedSelection = BaseDomainSelection.From(settings);
        var requested = selection ?? savedSelection;
        string? identity = switching || catalogOnly ? null : requested.RuleIdentity;
        var ticket = BeginOperation(OperationKind.BaseRules, switching ? "Подготовка доменных списков" : catalogOnly ? "Загрузка каталога категорий" :
            missingOnly ? "Подготовка базы для подключения" : "Обновление общей базы", cancellation.Cancel);
        var progress = new Progress<TransferProgress>(value => ReportOperation(ticket, value));
        C<Button>("UpdateRulesButton").IsEnabled = false;
        C<ComboBox>("DomainCategoryCombo").IsEnabled = false;
        BindBaseCategories();
        if (switching)
            C<TextBlock>("DomainCategoryHint").Text = "Проверяем сохранённые списки…";
        try
        {
            using var client = engine.Running ? engine.Client() : BoundedHttp.Client(TimeSpan.FromSeconds(45));
            bool changed = await Task.Run(async () =>
            {
                if (catalogOnly)
                {
                    await DomainCategories.Update(client, cancellation.Token, progress);
                    return false;
                }
                if (missingOnly)
                {
                    await BaseRulePreparation.EnsureMissing(client, requested.Categories, cancellation.Token, progress);
                    return true;
                }
                if (switching)
                    return await DomainRepository.Update(client, requested.Categories, cancellation.Token, progress, protectedCategories: savedSelection.Categories);
                bool updated = await RuleRepository.Update(client, cancellation.Token, progress);
                return await DomainRepository.Update(client, requested.Categories, cancellation.Token, progress, checkRevision: true) || updated;
            }, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (windowClosed)
                return new(identity, Canceled: true);
            if (switching)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                requested.ApplyTo(settings);
                try
                {
                    Store.Save(settings);
                }
                catch { savedSelection.ApplyTo(settings); throw; }
                selectionCommitted = true;
                Pending();
            }
            UpdateBase();
            CompleteOperation(ticket, switching ? "Выбор доменных списков сохранён" : catalogOnly ? "Каталог категорий обновлён" : "Общая база обновлена",
                switching ? "Новые правила применятся при следующем подключении." : catalogOnly ? "Можно выбрать дополнительные категории." :
                changed ? "Проверенные правила сохранены и применятся при следующем подключении." : "Установлена актуальная версия.",
                show ? InfoBarSeverity.Success : InfoBarSeverity.Informational);
            return new(identity, MissingOnly: missingOnly);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (!windowClosed)
            {
                UpdateBase();
                CompleteOperation(ticket, switching ? "Применение выбора отменено" : "Обновление отменено",
                    switching ? "Действующий выбор не изменился. Изменения остались на странице базы." : "Уже проверенные файлы сохранены. Можно продолжить обновление позже.",
                    InfoBarSeverity.Informational, () => RunBaseOperation(selection == null ? null : baseDraft ?? selection, show, catalogOnly, missingOnly));
            }
            return new(identity, Canceled: true, MissingOnly: missingOnly);
        }
        catch (Exception error)
        {
            string message = error is OperationCanceledException ? "Источник не ответил вовремя. Попробуйте ещё раз." : error.Message;
            if (!windowClosed)
            {
                UpdateBase();
                CompleteOperation(ticket, selectionCommitted ? "Выбор сохранён" : switching ? "Выбор не применён" : "Обновление не завершено",
                    (selectionCommitted ? "Не удалось обновить отображение. " : switching ? "Действующий выбор не изменился. " : "") + message,
                    selectionCommitted ? InfoBarSeverity.Warning : InfoBarSeverity.Error,
                    selectionCommitted || preparingConnection ? null : () => RunBaseOperation(selection == null ? null : baseDraft ?? selection, show, catalogOnly, missingOnly));
            }
            return new(identity, Error: message, MissingOnly: missingOnly);
        }
        finally
        {
            if (switching)
                switchingCategory = false;
            else
                updating = false;
            if (!windowClosed)
            {
                C<Button>("UpdateRulesButton").IsEnabled = true;
                C<ComboBox>("DomainCategoryCombo").IsEnabled = true;
                BindBaseCategories();
            }
        }
    }

    bool BaseCheckDue() => RuleRepository.Due() || DomainRepository.Due(BaseDomainSelection.From(settings).Categories);

    void UpdateBaseTiming()
    {
        C<FrameworkElement>("BaseUpdateTimingOptions").Visibility = settings.AutoUpdateRules ? Visibility.Visible : Visibility.Collapsed;
        C<TextBlock>("BaseUpdateTimingHint").Text = settings.BaseUpdateTiming switch
        {
            BaseUpdateTiming.BeforeConnection => "FlowVPN проверит базу и подключится, когда правила будут готовы.",
            BaseUpdateTiming.ApplicationStartup => "FlowVPN проверит базу при запуске. Если проверка ещё идёт, подключение дождётся её завершения. Через шесть часов база будет проверена снова перед подключением.",
            _ => "VPN подключится с сохранённой базой. FlowVPN проверяет обновления через VPN раз в шесть часов. Новые правила начнут действовать при следующем подключении."
        };
    }

    async Task<bool> PrepareConnectionRules(CancellationToken previousSession = default)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(windowLifetime.Token, previousSession);
        var token = wait.Token;
        while (!windowClosed && settings.BaseRulesEnabled)
        {
            token.ThrowIfCancellationRequested();
            var selection = BaseDomainSelection.From(settings);
            bool needsCheck = baseRefresh.NeedsCheck(settings, selection.RuleIdentity, BaseCheckDue);
            var active = baseRefresh.Active;
            bool missing = BaseRulePreparation.Missing(selection.Categories) != (false, false);
            if (!needsCheck && !missing && (active == null || (!BaseRefreshSchedule.OnStartup(settings) && !switchingCategory)))
                return true;

            // Cancel only this connection's wait. A shared transfer can still serve the settings page.
            var result = await (active ?? RunBaseOperation(null, false, missingOnly: !needsCheck)).WaitAsync(token);
            token.ThrowIfCancellationRequested();
            if (windowClosed || result.Canceled)
                return false;
            if (result.RuleIdentity != selection.RuleIdentity || selection.RuleIdentity != BaseDomainSelection.From(settings).RuleIdentity)
                continue;
            if (result.Error == null)
            {
                if (result.MissingOnly && needsCheck)
                    continue;
                return true;
            }

            bool canUseSaved = await BaseRulePreparation.ValidSavedRules(selection, token);
            token.ThrowIfCancellationRequested();
            if (windowClosed)
                return false;
            if (selection.RuleIdentity != BaseDomainSelection.From(settings).RuleIdentity)
                continue;
            Restore();
            string hint = canUseSaved ? "Проверка сохранённых файлов прошла успешно. Часть правил уже могла обновиться. Подключиться с этими правилами?" :
                "Проверенной копии для выбранных списков пока нет.";
            var choice = await Dialog("Не удалось обновить базу перед подключением", new TextBlock
            {
                Text = result.Error + "\n\n" + hint,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 440
            }, "Повторить", configure: dialog => dialog.SecondaryButtonText = canUseSaved ? "Использовать сохранённую" : "", cancellation: token);
            if (choice == ContentDialogResult.None || windowClosed || token.IsCancellationRequested)
                return false;
            if (choice == ContentDialogResult.Secondary && canUseSaved &&
                await BaseRulePreparation.ValidSavedRules(selection, token) &&
                selection.RuleIdentity == BaseDomainSelection.From(settings).RuleIdentity)
                return true;
        }
        return !windowClosed && !token.IsCancellationRequested;
    }
}
