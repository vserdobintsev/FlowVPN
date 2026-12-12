using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
namespace FlowVPN;

internal sealed partial class FluentWindow
{
    readonly record struct PageInfo(int Id, string Element, bool General = false);
    static readonly PageInfo[] Pages = [new(0, "AppsPage"), new(1, "BasePage", true), new(2, "SourcesPage", true), new(3, "LogsPage"), new(4, "ProfileSettingsPage"), new(5, "UpdatesPage", true), new(6, "StartupPage", true), new(7, "AboutPage", true), new(8, "ProfileSetsPage", true), new(9, "ModulesPage", true), new(10, "TrafficPage")];
    static PageInfo Page(int id) => Pages.First(p => p.Id == id);
    bool navigating;
    readonly LogTail mainLogTail = new(160), consoleLogTail = new(30);
    string? displayedLogProfile;
    void SelectPage(int index)
    {
        if (navigating)
            return;
        navigating = true;
        try
        {
            int previousPage = page;
            if (previousPage == 0 && index != 0)
                RememberApplicationScroll();
            if (previousPage == 3 && index != 3)
                ClearDisplayedLog();
            if (previousPage != index)
                C<InfoBar>("ProfileSetupFeedback").IsOpen = false;
            page = index;
            var destination = Page(index);
            bool general = destination.General;
            bool catalog = index == 8;
            bool empty = !general && Profile == null;
            C<FrameworkElement>("ConnectionCard").Visibility = general || index == 4 || empty ? Visibility.Collapsed : Visibility.Visible;
            C<FrameworkElement>("SectionNavigation").Visibility = general || empty ? Visibility.Collapsed : Visibility.Visible;
            C<FrameworkElement>("SettingsPage").Visibility = general ? Visibility.Visible : Visibility.Collapsed;
            C<FrameworkElement>("BaseBadge").Visibility = general ? Visibility.Collapsed : Visibility.Visible;
            C<FrameworkElement>("SettingsNavigation").Visibility = catalog ? Visibility.Collapsed : Visibility.Visible;
            SetSidebarNavigationState("SettingsButton", "Настройки приложения", general && !catalog);
            SetSidebarNavigationState("ProfileSuggestionsButton", "Готовые наборы", catalog);
            bool previous = binding;
            binding = true;
            C<ListView>("ProfileList").SelectedItem = general ? null : C<ListView>("ProfileList").Items.OfType<ListViewItem>()
                .FirstOrDefault(i => ((VpnProfile)i.Tag).Id == settings.SelectedProfileId);
            binding = previous;
            if (!general)
                BindProfile();
            foreach (var item in Pages)
                C<FrameworkElement>(item.Element).Visibility = index == item.Id && !empty ? Visibility.Visible : Visibility.Collapsed;
            C<FrameworkElement>("EmptyProfileState").Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            var navigation = C<NavigationView>(general ? "SettingsNavigation" : "SectionNavigation");
            navigation.SelectedItem = catalog ? null : navigation.MenuItems.OfType<NavigationViewItem>().First(item => int.TryParse(item.Tag?.ToString(), out int tag) && tag == index);
            UpdateHeading();
            if (index == 1 && !inTray)
                UpdateBaseMetadata();
            if (index == 5)
                RefreshUpdates();
            if (index == 6)
                _ = RefreshStartup();
            if (index == 3)
                UpdateLog();
            if (catalog)
                ShowProfileSetsPage();
            if (index == 9)
                ShowModulesPage();
            UpdateTrafficPage();
            if (previousPage != index)
            {
                C<ScrollViewer>("MainScroll").ChangeView(null, 0, null, true);
                var target = C<FrameworkElement>(empty ? "EmptyProfileState" : destination.Element);
                motion.Enter(target);
            }
        }
        finally { navigating = false; }
    }
    void SetSidebarNavigationState(string name, string label, bool selected)
    {
        var button = C<Button>(name);
        button.Background = selected ? Color(0, 105, 98) : new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, label);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(button, selected ? "Выбранный раздел" : "");
    }
    string ProfileLogFolder()
    {
        string folder = Profile == null ? Path.Combine(Store.Data, "logs") : Store.ProfileLogs(Profile.Id);
        Directory.CreateDirectory(folder);
        return folder;
    }
    void ClearDisplayedLog()
    {
        displayedLogProfile = null;
        mainLogTail.Clear();
        consoleLogTail.Clear();
        C<TextBox>("LogText").Text = "";
    }

    void UpdateLog(bool force = false)
    {
        string scope = "Последние сообщения профиля «" + (Profile?.Name ?? "—") + "».";
        var heading = C<TextBlock>("LogScope");
        if (heading.Text != scope)
            heading.Text = scope;
        if (Profile == null)
        {
            ClearDisplayedLog();
            C<TextBox>("LogText").Text = "Выберите профиль.";
            return;
        }
        string folder = Store.ProfileLogs(Profile.Id);
        bool mainChanged = mainLogTail.Refresh(Path.Combine(folder, "sing-box.log"), force);
        bool consoleChanged = consoleLogTail.Refresh(Path.Combine(folder, "console.log"), force);
        bool sameProfile = displayedLogProfile == Profile.Id;
        if (sameProfile && !mainChanged && !consoleChanged)
            return;
        displayedLogProfile = Profile.Id;
        var box = C<TextBox>("LogText");
        string selected = sameProfile ? box.SelectedText : "";
        int start = box.SelectionStart;
        box.Text = mainLogTail.Exists || consoleLogTail.Exists
            ? mainLogTail.Text + "\n\nСистемные сообщения:\n" + consoleLogTail.Text
            : "У этого профиля пока нет записей. Они появятся после подключения.";
        if (selected.Length > 0)
        {
            string displayed = box.Text;
            if (start > displayed.Length || !displayed.AsSpan(start).StartsWith(selected, StringComparison.Ordinal))
                start = displayed.IndexOf(selected, StringComparison.Ordinal);
            if (start >= 0)
                box.Select(start, selected.Length);
        }
    }
}
