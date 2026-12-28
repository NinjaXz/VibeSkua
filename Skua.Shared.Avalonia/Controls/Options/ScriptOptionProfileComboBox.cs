using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Skua.Shared.Avalonia.ViewModels;
using System;

namespace Skua.Shared.Avalonia.Controls.Options;

/// <summary>
/// Combo for a <see cref="ScriptOptionProfilePickerViewModel"/> (set it as the DataContext). Re-reads the profiles
/// before opening, so ones created in a client or elsewhere in the Manager show up.
/// </summary>
public class ScriptOptionProfileComboBox : ComboBox
{
    protected override Type StyleKeyOverride => typeof(ComboBox);

    public ScriptOptionProfileComboBox()
    {
        DisplayMemberBinding = new Binding(nameof(ScriptOptionProfilePickerViewModel.Choice.Name));
        this[!ItemsSourceProperty] = new Binding(nameof(ScriptOptionProfilePickerViewModel.Choices));
        this[!SelectedItemProperty] = new Binding(nameof(ScriptOptionProfilePickerViewModel.SelectedChoice)) { Mode = BindingMode.TwoWay };
        ToolTip.SetTip(this, "Options profile used for this script");
        AddHandler(PointerPressedEvent, (_, _) => RefreshChoices(), RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    private void RefreshChoices()
    {
        if (!IsDropDownOpen)
            (DataContext as ScriptOptionProfilePickerViewModel)?.Refresh();
    }
}
