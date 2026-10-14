using Jarvis.Infrastructure.Apps;
using Jarvis.Infrastructure.Computer;
using Jarvis.Infrastructure.Control;
using Jarvis.Infrastructure.Desktop;
using Jarvis.Infrastructure.SystemControl;

namespace Jarvis.Infrastructure.Runtime;

public sealed record ActionDecision(ActionClass Class, string Reason);

/// <summary>
/// The one place that decides how a capability invocation is authorized: low-risk by standing policy, the owner's approval, or never.
/// It looks at the live catalog and desktop, not at anything the model said, and it is asked again at every stage (the tool, the
/// bridge, Policy and the runtime) so a window or control that changed since the request can only make the answer stricter or deny it.
/// </summary>
public sealed class ActionClassifier(IApplicationCatalog catalog, DesktopControl desktop, ComputerControl? computer = null, ControlSuite? control = null)
{
    public ActionDecision Classify(LocalCapabilityInvocation invocation)
    {
        switch (invocation.Kind)
        {
            case LocalCapabilityKind.OpenInstalledApplication:
                return catalog.ById(invocation.Name) is { Restricted: false }
                    ? new ActionDecision(ActionClass.LowRisk, "Opening an installed application.")
                    : new ActionDecision(ActionClass.Deny, "That application cannot be opened.");
            case LocalCapabilityKind.TerminateProcess:
                return new ActionDecision(ActionClass.ApprovalRequired, "Force-closing needs your approval.");
            case LocalCapabilityKind.FocusWindow:
            case LocalCapabilityKind.MinimizeWindow:
            case LocalCapabilityKind.MaximizeWindow:
            case LocalCapabilityKind.RestoreWindow:
                return desktop.WindowById(invocation.Name) is not null
                    ? new ActionDecision(ActionClass.LowRisk, "A window arrangement.")
                    : new ActionDecision(ActionClass.Deny, "I couldn't find that window.");
            case LocalCapabilityKind.CloseWindow:
                return desktop.WindowById(invocation.Name) is not null
                    ? new ActionDecision(ActionClass.ApprovalRequired, "Closing needs your approval.")
                    : new ActionDecision(ActionClass.Deny, "I couldn't find that window.");
            case LocalCapabilityKind.CloseAllWindows:
                return invocation.ApplicationAndCount is { } all && desktop.WindowsOfApplication(all.Application).Count == all.Count
                    ? new ActionDecision(ActionClass.ApprovalRequired, "Closing needs your approval.")
                    : new ActionDecision(ActionClass.Deny, "The windows changed; ask again.");
            case LocalCapabilityKind.InvokeUiElement:
                return desktop.ResolveElement(invocation.Name) is ElementResolution.Found invoke && invoke.Element.PrimaryOperation is { } operation
                    ? ToDecision(UiRiskPolicy.ClassifyInvoke(invoke.Element, operation))
                    : new ActionDecision(ActionClass.Deny, "That control isn't available right now.");
            case LocalCapabilityKind.SetUiText:
                return desktop.ResolveElement(invocation.ElementPart) is ElementResolution.Found text
                    ? ToDecision(UiRiskPolicy.ClassifyText(text.Element))
                    : new ActionDecision(ActionClass.Deny, "That field isn't available right now.");
            case LocalCapabilityKind.ScrollUi:
                {
                    var into = invocation.TextPart == "into-view";
                    var needed = into ? UiPatterns.ScrollItem
                        : invocation.TextPart.StartsWith("left", StringComparison.Ordinal) || invocation.TextPart.StartsWith("right", StringComparison.Ordinal)
                            ? UiPatterns.Scroll | UiPatterns.ScrollHorizontal
                            : UiPatterns.Scroll | UiPatterns.ScrollVertical;
                    return desktop.ResolveElement(invocation.ElementPart) is ElementResolution.Found view && view.Element.Patterns.HasFlag(needed)
                        ? ToDecision(UiRiskPolicy.ClassifyScroll(view.Element))
                        : new ActionDecision(ActionClass.Deny, "That view can't be scrolled that way right now.");
                }

            case LocalCapabilityKind.SetUiRange:
                return desktop.ResolveElement(invocation.ElementPart) is ElementResolution.Found slider && slider.Element.Patterns.HasFlag(UiPatterns.RangeValue)
                    ? ToDecision(UiRiskPolicy.ClassifyRange(slider.Element))
                    : new ActionDecision(ActionClass.Deny, "That slider isn't available right now.");
            case LocalCapabilityKind.SystemControl:
                // A closed set of typed actions: the risk comes from the action itself, never from anything the model said.
                return SystemAction.TryParse(invocation.Name) is { } system
                    ? system.Risk == SystemRisk.LowRisk
                        ? new ActionDecision(ActionClass.LowRisk, "A routine system setting.")
                        : new ActionDecision(ActionClass.ApprovalRequired, "This changes the system, so it needs your approval.")
                    : new ActionDecision(ActionClass.Deny, "That is not a supported system action.");
            case LocalCapabilityKind.ComputerControl:
                {
                    // Concrete paths and item states, decided by code: a protected or sensitive place, a program to run, or an unknown
                    // shape is denied; deleting, replacing and emptying always need the owner; the rest is routine owner-data work.
                    if (ComputerAction.TryParse(invocation.Name) is not { } action)
                    {
                        return new ActionDecision(ActionClass.Deny, "That is not a supported computer action.");
                    }

                    if ((computer ?? ComputerControl.Default).DenyReason(action) is { } reason)
                    {
                        return new ActionDecision(ActionClass.Deny, reason);
                    }

                    return action.Risk == ComputerRisk.LowRisk
                        ? new ActionDecision(ActionClass.LowRisk, "A routine action on the owner's own files.")
                        : new ActionDecision(ActionClass.ApprovalRequired, "This changes or deletes files, so it needs your approval.");
                }

            case LocalCapabilityKind.ControlExpansion:
                {
                    // A closed set of typed actions classified from the action and its live target (a page element, a package, a window).
                    if (ControlAction.TryParse(invocation.Name) is not { } expanded || control is null)
                    {
                        return new ActionDecision(ActionClass.Deny, "That is not a supported control action.");
                    }

                    var decision = control.Classify(expanded);
                    return decision.Risk switch
                    {
                        ControlRisk.LowRisk => new ActionDecision(ActionClass.LowRisk, decision.Reason),
                        ControlRisk.ApprovalRequired => new ActionDecision(ActionClass.ApprovalRequired, decision.Reason),
                        _ => new ActionDecision(ActionClass.Deny, decision.Reason),
                    };
                }

            default:
                return new ActionDecision(ActionClass.Deny, "Unsupported action.");
        }
    }

    private static ActionDecision ToDecision(UiDecision decision) => new(decision.Class, decision.Reason);
}
