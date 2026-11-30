using System.Windows.Automation.Peers;
using System.Windows.Threading;

namespace MeetingAudioAgent.App.Presentation;

/// <summary>
/// Keeps TabControl selection and content behavior for sidebar navigation while
/// exposing the displayed page, rather than absent tab headers, to UI Automation.
/// </summary>
public sealed class NavigationPages : System.Windows.Controls.TabControl
{
    protected override AutomationPeer OnCreateAutomationPeer() => new NavigationPagesAutomationPeer(this);

    protected override void OnSelectionChanged(System.Windows.Controls.SelectionChangedEventArgs e)
    {
        base.OnSelectionChanged(e);
        if (!ReferenceEquals(e.Source, this) || UIElementAutomationPeer.FromElement(this) is null) return;

        // The ContentPresenter updates its visual children during layout. Refresh
        // an existing automation tree only after that page has been attached.
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (UIElementAutomationPeer.FromElement(this) is not { } peer) return;
            peer.ResetChildrenCache();
            peer.InvalidatePeer();
        }));
    }

    private sealed class NavigationPagesAutomationPeer(NavigationPages owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override string GetClassNameCore() => nameof(NavigationPages);
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Group;

        // FrameworkElementAutomationPeer inherits visual-tree child enumeration.
        // Only the current page is in this control's ContentPresenter.
    }
}
