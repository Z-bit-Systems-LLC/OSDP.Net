using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using ACUConsole.Configuration;
using ACUConsole.Extensions;
using ACUConsole.Model.DialogInputs;
using OSDP.Net.Messages.SecureChannel;
using Terminal.Gui.App;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;

namespace ACUConsole.Dialogs
{
    /// <summary>
    /// Dialog for collecting the settings of a device being added or edited
    /// </summary>
    public static class DeviceDialog
    {
        private static readonly byte[] DefaultOSDP3Key =
        {
            0x40, 0x41, 0x42, 0x43, 0x44, 0x45, 0x46, 0x47,
            0x48, 0x49, 0x4A, 0x4B, 0x4C, 0x4D, 0x4E, 0x4F,
            0x50, 0x51, 0x52, 0x53, 0x54, 0x55, 0x56, 0x57,
            0x58, 0x59, 0x5A, 0x5B, 0x5C, 0x5D, 0x5E, 0x5F
        };

        private static readonly string[] SecureChannelVersions = { "OSDP 2", "OSDP 3" };

        /// <summary>
        /// Shows the add device dialog and returns user input
        /// </summary>
        /// <param name="app">The application instance</param>
        /// <param name="existingDevices">List of existing devices, used to reject an address that is already taken</param>
        /// <returns>DeviceInput with user's choices</returns>
        public static DeviceInput ShowAdd(IApplication app, DeviceSetting[] existingDevices)
        {
            return Show(app, existingDevices, null);
        }

        /// <summary>
        /// Shows the edit device dialog, pre-filled with the device's current settings, and returns user input
        /// </summary>
        /// <param name="app">The application instance</param>
        /// <param name="existingDevices">List of existing devices, used to reject an address that is already taken</param>
        /// <param name="device">The device being edited</param>
        /// <returns>DeviceInput with user's choices</returns>
        public static DeviceInput ShowEdit(IApplication app, DeviceSetting[] existingDevices, DeviceSetting device)
        {
            return Show(app, existingDevices, device ?? throw new ArgumentNullException(nameof(device)));
        }

        private static DeviceInput Show(IApplication app, DeviceSetting[] existingDevices, DeviceSetting deviceToEdit)
        {
            var result = new DeviceInput { WasCancelled = true };
            bool isEdit = deviceToEdit != null;

            byte[] currentKey = deviceToEdit?.SecureChannelKey ?? DeviceSetting.DefaultKey;
            var shownVersion = deviceToEdit?.SecureChannelVersion ?? SecureChannelVersion.OSDP2;
            bool usesDefaultKey = shownVersion == SecureChannelVersion.OSDP3 ||
                                  currentKey.SequenceEqual(DeviceSetting.DefaultKey);
            var enteredKeys = new Dictionary<SecureChannelVersion, string>
            {
                [SecureChannelVersion.OSDP2] = string.Empty,
                [SecureChannelVersion.OSDP3] = Convert.ToHexString(DefaultOSDP3Key)
            };
            if (shownVersion == SecureChannelVersion.OSDP3 || !usesDefaultKey)
            {
                enteredKeys[shownVersion] = Convert.ToHexString(currentKey);
            }

            var nameTextField = new TextField { X = 15, Y = 1, Width = 35, Text = deviceToEdit?.Name ?? string.Empty };
            var addressTextField = new TextField { X = 15, Y = 3, Width = 35, Text = deviceToEdit?.Address.ToString() ?? string.Empty };
            var useCrcCheckBox = new CheckBox
            {
                X = 1, Y = 5, Text = "Use CRC",
                Value = (deviceToEdit?.UseCrc ?? true) ? CheckState.Checked : CheckState.UnChecked
            };
            var useSecureChannelCheckBox = new CheckBox
            {
                X = 1, Y = 6, Text = "Use Secure Channel",
                Value = (deviceToEdit?.UseSecureChannel ?? true) ? CheckState.Checked : CheckState.UnChecked
            };

            // Drop-down minimum width of 30 per style guide
            var scVersionComboBox = new DropDownList
            {
                X = 15,
                Y = 8,
                Width = 35,
                Height = 1,
                Source = new ListWrapper<string>(new ObservableCollection<string>(SecureChannelVersions))
            }.ConfigureForOptimalUX();
            scVersionComboBox.Text =
                SecureChannelVersions[deviceToEdit?.SecureChannelVersion == SecureChannelVersion.OSDP3 ? 1 : 0];

            var useDefaultKeyCheckBox = new CheckBox
            {
                X = 1, Y = 10, Text = "Use Default Key (Install Mode)",
                Value = usesDefaultKey ? CheckState.Checked : CheckState.UnChecked
            };
            var keyTextField = new TextField { X = 15, Y = 12, Width = 35, Enabled = false };

            SecureChannelVersion SelectedVersion() =>
                scVersionComboBox.Text == SecureChannelVersions[1]
                    ? SecureChannelVersion.OSDP3
                    : SecureChannelVersion.OSDP2;

            // The OSDP 2 default key is well known, so there is nothing to enter, and OSDP 3 has no such key. What
            // was entered is kept for when the option or the version is changed back.
            void ShowKey()
            {
                if (keyTextField.Enabled) enteredKeys[shownVersion] = keyTextField.Text;

                shownVersion = SelectedVersion();
                bool hasDefaultKey = shownVersion == SecureChannelVersion.OSDP2;
                bool useDefaultKey = hasDefaultKey && useDefaultKeyCheckBox.Value == CheckState.Checked;
                useDefaultKeyCheckBox.Visible = hasDefaultKey;
                keyTextField.Enabled = !useDefaultKey;
                keyTextField.Text = useDefaultKey
                    ? Convert.ToHexString(DeviceSetting.DefaultKey)
                    : enteredKeys[shownVersion];
            }

            ShowKey();
            useDefaultKeyCheckBox.ValueChanged += (_, _) => ShowKey();
            scVersionComboBox.TextChanged += (_, _) => ShowKey();

            void PrimaryButtonClicked()
            {
                // Validate address
                if (!byte.TryParse(addressTextField.Text, out var address) || address > 127)
                {
                    MessageBox.ErrorQuery(app, "Error", "Invalid address entered!", "OK");
                    return;
                }

                var selectedVersion = SelectedVersion();
                var expectedKeyLength = selectedVersion == SecureChannelVersion.OSDP3 ? 64 : 32;

                // Validate key length
                if (keyTextField.Text == null || keyTextField.Text.Length != expectedKeyLength)
                {
                    var expectedBytes = expectedKeyLength / 2;
                    MessageBox.ErrorQuery(app, "Error",
                        $"Key must be {expectedBytes} bytes ({expectedKeyLength} hex chars) for {scVersionComboBox.Text}!",
                        "OK");
                    return;
                }

                // Validate hex key format
                byte[] key;
                try
                {
                    key = Convert.FromHexString(keyTextField.Text!);
                }
                catch
                {
                    MessageBox.ErrorQuery(app, "Error", "Invalid hex characters!", "OK");
                    return;
                }

                // Reject an address already used by another device; the device being edited may keep its own
                var existingDevice = existingDevices.FirstOrDefault(d => d.Address == address);
                if (existingDevice != null && existingDevice != deviceToEdit)
                {
                    MessageBox.ErrorQuery(app, "Error",
                        $"Device '{existingDevice.Name}' already exists at address {address}." +
                        (isEdit ? string.Empty : "\nUse Devices > Edit to change it."), "OK");
                    return;
                }

                // All validation passed - collect the data
                result.Name = nameTextField.Text;
                result.Address = address;
                result.UseCrc = useCrcCheckBox.Value == CheckState.Checked;
                result.UseSecureChannel = useSecureChannelCheckBox.Value == CheckState.Checked;
                result.SecureChannelKey = key;
                result.SecureChannelVersion = selectedVersion;
                result.WasCancelled = false;

                app.RequestStop();
            }

            void CancelButtonClicked()
            {
                result.WasCancelled = true;
                app.RequestStop();
            }

            var primaryButton = new Button { Text = isEdit ? "Update" : "Add", IsDefault = true };
            primaryButton.Accepting += (_, e) => { PrimaryButtonClicked(); e.Handled = true; };
            var cancelButton = new Button { Text = "Cancel" };
            cancelButton.Accepting += (_, e) => { CancelButtonClicked(); e.Handled = true; };

            var dialog = new Dialog { Title = isEdit ? "Edit Device" : "Add Device", Width = 60, Height = Dim.Auto() };
            dialog.Add(new Label { X = 1, Y = 1, Text = "Name:" }, nameTextField,
                      new Label { X = 1, Y = 3, Text = "Address:" }, addressTextField,
                      useCrcCheckBox,
                      useSecureChannelCheckBox,
                      new Label { X = 1, Y = 8, Text = "SC Version:" }, scVersionComboBox,
                      useDefaultKeyCheckBox,
                      new Label { X = 1, Y = 12, Text = "Secure Key:" }, keyTextField);
            dialog.AddButton(cancelButton);
            dialog.AddButton(primaryButton);
            nameTextField.SetFocus();

            app.Run(dialog);
            dialog.Dispose();

            return result;
        }
    }
}
