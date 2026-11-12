using System.Windows.Controls;

namespace DeviceAdvisor.Controls;

/// <summary>
/// A checkbox that never clicks into the indeterminate state. It still shows indeterminate when its value is null (a
/// group or a list that is partly ticked), but a click goes indeterminate to checked, checked to unchecked and
/// unchecked to checked, the Explorer and Excel convention. A stock three-state CheckBox cycles true, null, false, so
/// from partly ticked one click cleared the whole group, and from fully ticked one click left it half done.
/// </summary>
public sealed class SelectAllCheckBox : CheckBox
{
    protected override void OnToggle() => SetCurrentValue(IsCheckedProperty, IsChecked != true);
}
