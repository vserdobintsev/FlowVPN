#if FLOWVPN_AGENT_DEV && !FLOWVPN_PACKAGE
using Microsoft.UI.Xaml.Controls;

namespace FlowVPN;

internal sealed partial class FluentWindow
{
    async Task CheckAgentComposerKeys(Action<bool, string> check)
    {
        var composer = AgentView<TextBox>("Input");
        var previous = agentTestTransport;
        using var fixture = new AgentChatFixture { Hold = true };
        try
        {
            agentTestTransport = fixture;
            await CheckAgentImagePaste(check);
            const string message = "Проверка Enter";
            composer.Text = message;
            check(composer.AcceptsReturn && !HandleAgentComposerEnter(shift: true, composing: false, repeated: false) &&
                !HandleAgentComposerEnter(shift: false, composing: true, repeated: false) &&
                HandleAgentComposerEnter(shift: false, composing: false, repeated: true) &&
                composer.Text == message && agentQueue.Count == 0 && fixture.Requests == 0,
                "Shift+Enter and IME confirmation stay in the editor, and auto-repeat cannot send a draft");
            check(HandleAgentComposerEnter(shift: false, composing: false, repeated: false),
                "The composer consumes a fresh Enter press");
            await fixture.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            check(composer.Text.Length == 0 && agentRun != null && fixture.Requests == 1,
                "Enter clears the composer and starts one provider request");
            composer.Text = "Следующее сообщение";
            HandleAgentComposerEnter(shift: false, composing: false, repeated: false);
            HandleAgentComposerEnter(shift: false, composing: false, repeated: true);
            check(agentQueue.Count == 1 && composer.Text.Length == 0 && fixture.Requests == 1,
                "Enter queues input during a reply exactly once");
        }
        finally
        {
            agentPaused = true;
            agentRun?.Cancel();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (agentPumping)
                await Task.Delay(20, deadline.Token);
            agentTestTransport = previous;
            ClearAgentConversation();
            RenderAgentControls();
        }
    }
}
#endif
