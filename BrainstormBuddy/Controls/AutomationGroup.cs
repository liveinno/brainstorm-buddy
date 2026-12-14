using System.Windows.Automation.Peers;
using Border = System.Windows.Controls.Border;

namespace BrainstormBuddy.Controls;

/// <summary>Border that reports itself to UI Automation as a named Group container.</summary>
public sealed class AutomationGroup : Border
{
    protected override AutomationPeer OnCreateAutomationPeer() => new GroupPeer(this);

    private sealed class GroupPeer(AutomationGroup owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Group;

        // A collapsed ancestor may leave the child's last arranged rectangle cached.
        // Keep its user/answer group out of UIA's control and content views.
        protected override bool IsControlElementCore() => owner.IsVisible;
        protected override bool IsContentElementCore() => owner.IsVisible;
    }
}
