using System.Windows;

namespace Nox.Desktop.Controls;

/// <summary>Native Button state selection; only the transition policy is customized.</summary>
public sealed class MotionVisualStateManager : VisualStateManager
{
    protected override bool GoToStateCore(FrameworkElement control, FrameworkElement stateGroupsRoot,
        string stateName, VisualStateGroup group, VisualState state, bool useTransitions) =>
        group is not null && state is not null &&
        base.GoToStateCore(control, stateGroupsRoot, stateName, group, state,
            useTransitions && stateName != "Disabled" && control.IsLoaded &&
            control.IsVisible && Motion.Allowed(control));
}
