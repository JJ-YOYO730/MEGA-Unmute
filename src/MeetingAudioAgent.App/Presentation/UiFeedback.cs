using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Runtime.CompilerServices;
using System.Windows.Threading;

namespace MeetingAudioAgent.App.Presentation;

internal static class UiFeedback
{
    private static readonly ConditionalWeakTable<TextBlock, DispatcherTimer> Expirations = new();

    // Tone is supplied by the completed operation, never inferred from its text.
    public static void Show(TextBlock target, string text, StatusTone tone = StatusTone.Info, bool announce = true)
    {
        if (Expirations.TryGetValue(target, out var previous)) previous.Stop();
        target.Text = text;
        target.SetResourceReference(TextBlock.ForegroundProperty, tone switch
        {
            StatusTone.Success => "Brush.Success.Foreground",
            StatusTone.Warning => "Brush.Warning.Foreground",
            StatusTone.Error => "Brush.Danger.Foreground",
            _ => "Brush.Text.Secondary"
        });
        if (announce) UIElementAutomationPeer.FromElement(target)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        if (tone == StatusTone.Success)
        {
            var timer = Expirations.GetValue(target, static block =>
            {
                var expiration = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
                expiration.Tick += (_, _) =>
                {
                    expiration.Stop();
                    block.Text = "";
                };
                return expiration;
            });
            timer.Start();
        }
    }
}
