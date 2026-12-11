#if FLOWVPN_AGENT_DEV && !FLOWVPN_PACKAGE
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;

namespace FlowVPN;

internal sealed partial class FluentWindow
{
    private async Task CheckAgentToolConsent(Action<bool, string> check)
    {
        if (!Entry.AgentLabVerify || !Entry.Preview || engine.Running || engine.Busy)
            throw new InvalidOperationException("Consent checks require the isolated AgentDev window.");
        var account = AgentAccounts.List(true).Single(a => a.BaseUrl == AgentLabFixtures.Primary);
        var profile = settings.Profiles.Single(p => p.Id == AgentLabFixtures.PrimaryProfile);
        var original = profile.Domains.ToList();
        var originalMode = settings.AgentPermissions;
        string unique = Guid.NewGuid().ToString("N")[..12];
        string marker = "private-" + unique + ".example", proposed = "approved-" + unique + ".example";
        var session = new AgentToolSession();
        var read = new AgentToolCall("lab-read", "vpn_rules", JsonSerializer.Serialize(new
        {
            profile_id = profile.Id
        }));
        var write = new AgentToolCall("lab-edit", "vpn_add_domain", JsonSerializer.Serialize(new
        {
            profile_id = profile.Id,
            domain = proposed
        }));
        var host = AgentView<ContentControl>("AgentConsentHost");
        var captured = new HashSet<string>();
        static string Snapshot(Settings current) => JsonSerializer.Serialize(current);
        static bool StatusOnly(string raw, string status)
        {
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.EnumerateObject().Count() == 1 &&
                doc.RootElement.TryGetProperty("status", out var value) && value.GetString() == status;
        }
        bool HasMarker(string raw)
        {
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.TryGetProperty("domains", out var list) && list.EnumerateArray().Any(domain => domain.GetString() == marker);
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(windowLifetime.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        Task<string> Call(AgentToolCall call) => InvokeAgentTool(call, session, account, CurrentChatBinding, deadline.Token).WaitAsync(deadline.Token);

        async Task<string> Respond(AgentToolCall call, bool allow, bool tamperWithPreview = false)
        {
            var request = Call(call);
            while (host.Visibility != Visibility.Visible || host.Content is not Border || host.ActualHeight <= 0)
            {
                if (request.IsCompleted)
                    throw new InvalidOperationException("Expected inline consent for " + call.Name + ", got " + await request);
                root.UpdateLayout();
                await Task.Delay(16, deadline.Token);
            }
            var card = (Border)host.Content;
            var bounds = VisualBounds(host, root);
            var composer = VisualBounds(AgentView<TextBox>("Input"), root);
            check(bounds.Height > 0 && bounds.Bottom <= composer.Top + 1,
                "Permission card is positioned above the composer");
            check(!dialogOpen && !VisualDescendants<TextBox>(card).Any() && ((TextBlock)card.FindName("DecisionAccount")).Text.Contains(account.Name),
                "Consent uses an inline, immutable preview with the destination account");
            if (call.Name == "vpn_rules")
            {
                var preview = (TextBlock)card.FindName("DecisionSnapshot");
                check(HasMarker(preview.Text), "The disclosure contains the exact synthetic domain");
                if (tamperWithPreview)
                    preview.Text = """{"domains":["forged.example"]}""";
            }
            else
                check(((TextBlock)card.FindName("DecisionChange")).Text.Contains(proposed), "The approval card names the requested local edit");
            if (!tamperWithPreview && captured.Add(call.Name))
                await CaptureElement(agentPane!, "agent-consent-" + call.Name);
            string id = allow ? "AgentConsentAllow" : "AgentConsentDeny";
            var button = VisualDescendants<Button>(card).Single(b => AutomationProperties.GetAutomationId(b) == id);
            while (button.ActualWidth <= 0 || !button.IsEnabled)
                await Task.Delay(16, deadline.Token);
            ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
            return await request;
        }

        try
        {
            check(CurrentAgentPermissions == AgentPermissionMode.Ask, "New accounts and installations default to asking for every tool");
            var policyButton = AgentView<Button>("AgentPermissions");
            var policyMenu = (MenuFlyout)policyButton.Flyout;
            var modeItems = policyMenu.Items.OfType<RadioMenuFlyoutItem>().ToArray();
            check(modeItems.Length == 3 && modeItems.All(item => item.Icon is FontIcon { Glyph.Length: > 0 } && item.Text.Length > 0) &&
                  modeItems.Single(item => item.IsChecked).Tag is AgentPermissionMode.Ask,
                "Permission settings expose three labelled, illustrated modes and identify the current choice");
            Store.SaveDomains(settings, profile, [marker, .. original]);
            var expected = Store.Load();
            string before = Snapshot(expected);
            check(StatusOnly(await Respond(read, false), "denied_by_user"), "Declining a read returns no local fields");
            string frozen = await Respond(read, true, tamperWithPreview: true);
            check(HasMarker(frozen) && !frozen.Contains("forged.example"), "The host returns its original snapshot even if the displayed text changes");
            check(StatusOnly(await Respond(write, false), "denied_by_user") && Snapshot(Store.Load()) == before &&
                session.Receipts.Count == 0, "Declining the edit leaves the encrypted settings and receipts unchanged");

            using (var cancelled = new CancellationTokenSource())
            {
                var request = InvokeAgentTool(read, session, account, CurrentChatBinding, cancelled.Token);
                check(host.Visibility == Visibility.Visible && !request.IsCompleted, "A pending decision stays inside the chat");
                cancelled.Cancel();
                try
                {
                    await request.WaitAsync(deadline.Token);
                    throw new InvalidOperationException("Cancelled request completed successfully");
                }
                catch (OperationCanceledException) when (cancelled.IsCancellationRequested && !deadline.IsCancellationRequested) { }
                check(host.Visibility == Visibility.Collapsed && host.Content == null, "Cancelling the turn dismisses the consent card");
            }
            var outstanding = Call(read);
            SetAgentPermissions(AgentPermissionMode.Read);
            check(StatusOnly(await outstanding, "confirmation_unavailable"), "Changing permissions never grants an already pending request");
            check(Store.Load().AgentPermissions == AgentPermissionMode.Read && HasMarker(await Call(read)) && host.Content == null,
                "Read access persists and returns the snapshot without presenting a card");
            string accepted = await Respond(write, true);
            expected.AgentPermissions = AgentPermissionMode.Read;
            expected.Profiles.Single(p => p.Id == profile.Id).Domains.Add(proposed);
            check(StatusOnly(accepted, "saved") && session.Receipts.Count == 1 && Snapshot(Store.Load()) == Snapshot(expected),
                "In read mode an approved edit saves exactly the proposed synthetic domain");
            var saved = File.ReadAllBytes(Store.SettingsPath);
            string replay = await Call(write with
            {
                Id = "lab-retry"
            });
            check(replay == accepted && session.Receipts.Count == 1 && host.Content == null && saved.SequenceEqual(File.ReadAllBytes(Store.SettingsPath)),
                "Repeating an approved operation uses its receipt without another file write");

            SetAgentPermissions(AgentPermissionMode.Full);
            var autoDomain = "automatic-" + unique + ".example";
            var auto = write with
            {
                Id = "lab-auto",
                Arguments = JsonSerializer.Serialize(new
                {
                    profile_id = profile.Id,
                    domain = autoDomain
                })
            };
            check(HasMarker(await Call(read)) && StatusOnly(await Call(auto), "saved") && host.Content == null &&
                Store.Load().Profiles.Single(p => p.Id == profile.Id).Domains.Count(d => d == autoDomain) == 1 &&
                !engine.Running && !engine.Busy, "Full access permits validated reads and writes without launching a tunnel");
            string invalid = await Call(write with
            {
                Arguments = """{"profile_id":"p","domain":"x","other":true}"""
            });
            check(StatusOnly(invalid, "invalid_arguments") && StatusOnly(await Call(write with
            {
                Arguments = "{"
            }), "invalid_arguments") &&
                StatusOnly(await Call(write with
                {
                    Name = "unknown"
                }), "invalid_tool"),
                "Full access retains tool and argument validation");
        }
        finally
        {
            deadline.Cancel();
            DismissAgentPermission();
            settings.AgentPermissions = originalMode;
            Store.SaveDomains(settings, profile, original);
            UpdateAgentPermissionButton();
        }
    }
}
#endif
