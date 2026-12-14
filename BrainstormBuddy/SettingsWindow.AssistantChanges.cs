using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using BrainstormBuddy.Tools.Impl;
using CheckBox = System.Windows.Controls.CheckBox;
using ComboBox = System.Windows.Controls.ComboBox;
using TextBox = System.Windows.Controls.TextBox;

namespace BrainstormBuddy;

public partial class SettingsWindow
{
    private bool _reflectingDelegationMode;

    // The settings window is cached even while hidden. Reinitializing a tab would overwrite
    // other editors (including drafts of keys and prompts), and register event handlers twice.
    internal void RefreshAssistantSettings(IReadOnlyDictionary<string, string> changes)
    {
        foreach (var (key, value) in changes)
        {
            var spec = SelfConfigSafeSettings.SpecFor(key)!;
            var entry = SettingsCatalog.Resolve(spec.CatalogId);
            if (entry == null || FindName(entry.ControlName) is not FrameworkElement field) continue;
            DependencyProperty? property = field switch
            {
                Slider => RangeBase.ValueProperty,
                CheckBox => ToggleButton.IsCheckedProperty,
                TextBox => TextBox.TextProperty,
                ComboBox combo when BindingOperations.IsDataBound(combo, Selector.SelectedIndexProperty) => Selector.SelectedIndexProperty,
                ComboBox => Selector.SelectedValueProperty,
                _ => null,
            };
            if (property != null && BindingOperations.GetBindingExpression(field, property) is { } binding)
            {
                binding.UpdateTarget();
                if (binding.ParentBinding.Path?.Path is { } path && !path.Contains('.'))
                    _vm.NotifyExternalSettingChanged(path);
            }
            else switch (field)
            {
                case Slider slider: slider.Value = double.Parse(value, CultureInfo.InvariantCulture); break;
                case CheckBox check: check.IsChecked = value == "true"; break;
                case TextBox text: text.Text = value; break;
                case ComboBox combo when combo == VoiceTransportCombo: combo.SelectedIndex = value == "local-cascade" ? 1 : 0; break;
                case ComboBox combo when combo == VoiceListenModeCombo: combo.SelectedIndex = value == "mic_and_loopback" ? 1 : 0; break;
                case ComboBox combo when combo == VoiceDelegationModeCombo:
                    _reflectingDelegationMode = true;
                    try { SelectComboByTag(combo, value, fallback: -1); }
                    finally { _reflectingDelegationMode = false; }
                    break;
                case ComboBox combo when combo == VoiceNameCombo || combo == VoiceLocalTtsSileroSpeakerCombo: combo.Text = value; break;
                case ComboBox combo: SelectComboByTag(combo, value, fallback: -1); break;
            }
            // These are derived properties, not the edited value. Refresh only their dependents.
            if (key == "auto_calibrate_threshold") RmsSlider.GetBindingExpression(IsEnabledProperty)?.UpdateTarget();
            if (key == "audio_endpoint_mode") _vm.NotifyExternalSettingChanged(nameof(_vm.IsManualEndpoint));
        }
    }
}
