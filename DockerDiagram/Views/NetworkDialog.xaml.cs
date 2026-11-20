using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using DockerDiagram.ApplicationServices;
using DockerDiagram.Common;
using DockerDiagram.Contracts;
using DockerDiagram.Models;

namespace DockerDiagram.Views
{
    public enum NetworkDialogMode
    {
        DockerNetwork,
        SwarmOverlay
    }

    public partial class NetworkDialog : Window
    {
        private readonly IDialogService _dialogService;
        private readonly NetworkDialogMode _mode;
        private NetworkCreateOptions? _createOptions;

        public string NetworkName => txtName.Text.Trim();

        public string Driver => (cmbDriver.SelectedItem as ComboBoxItem)?.Content.ToString() ?? "bridge";

        public NetworkCreateOptions CreateOptions => _createOptions ??
            throw new InvalidOperationException("네트워크 입력이 아직 검증되지 않았습니다.");

        public NetworkDialog(
            IDialogService dialogService,
            NetworkDialogMode mode = NetworkDialogMode.DockerNetwork,
            NetworkCreateOptions? initialOptions = null)
        {
            InitializeComponent();
            _dialogService = dialogService;
            _mode = mode;

            if (_mode == NetworkDialogMode.SwarmOverlay)
            {
                Title = "Swarm 오버레이 네트워크 설계";
                overlayDriverItem.Visibility = Visibility.Visible;
                SelectDriver("overlay");
                cmbDriver.IsEnabled = false;
                chkAttachable.IsChecked = true;
                btnCreate.Content = "시트에 추가";
                btnCreate.Width = 110;
                txtComposeName.ToolTip = "외부 네트워크이면 기존 Docker 오버레이 네트워크 이름을 입력하세요.";
            }

            if (initialOptions != null)
            {
                Title = _mode == NetworkDialogMode.SwarmOverlay
                    ? "Swarm 오버레이 네트워크 설계 편집"
                    : "네트워크 설계 편집";
                btnCreate.Content = "적용";
                txtName.Text = initialOptions.Name;
                SelectDriver(initialOptions.Driver);
                txtSubnet.Text = initialOptions.Subnet;
                txtGateway.Text = initialOptions.Gateway;
                txtIpRange.Text = initialOptions.IpRange;
                chkInternal.IsChecked = initialOptions.Internal;
                chkAttachable.IsChecked = initialOptions.Attachable;
                chkEnableIPv6.IsChecked = initialOptions.EnableIPv6;
                chkExternal.IsChecked = initialOptions.External;
                txtComposeName.Text = initialOptions.ComposeNetworkName;
                txtLabels.Text = FormatKeyValueLines(initialOptions.Labels);
                txtDriverOptions.Text = FormatKeyValueLines(initialOptions.DriverOptions);
                txtAuxAddresses.Text = FormatKeyValueLines(initialOptions.AuxAddresses);
                if (initialOptions.DriverOptions.TryGetValue("parent", out string? parent))
                    txtParentInterface.Text = parent;
                if (initialOptions.DriverOptions.TryGetValue("macvlan_mode", out string? macvlanMode))
                    SelectComboValue(cmbMacvlanMode, macvlanMode);
                if (initialOptions.DriverOptions.TryGetValue("ipvlan_mode", out string? ipvlanMode))
                    SelectComboValue(cmbIpvlanMode, ipvlanMode);
            }

            UpdateDriverSpecificOptions();
            txtName.Focus();
        }

        private void SelectDriver(string driver)
        {
            ComboBoxItem? item = cmbDriver.Items
                .OfType<ComboBoxItem>()
                .FirstOrDefault(candidate => string.Equals(
                    candidate.Content?.ToString(),
                    driver,
                    System.StringComparison.OrdinalIgnoreCase));
            if (item != null) cmbDriver.SelectedItem = item;
        }

        private void Driver_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (spDriverSpecificOptions != null)
                UpdateDriverSpecificOptions();
        }

        private void BtnOk_Click(object sender, RoutedEventArgs e)
        {
            var input = new NetworkCreateFormInput(
                NetworkName,
                Driver,
                txtSubnet.Text,
                txtGateway.Text,
                txtIpRange.Text,
                chkInternal.IsChecked == true,
                chkAttachable.IsChecked == true,
                chkEnableIPv6.IsChecked == true,
                chkExternal.IsChecked == true,
                txtComposeName.Text,
                txtLabels.Text,
                txtDriverOptions.Text,
                txtAuxAddresses.Text,
                txtParentInterface.Text,
                IsMacvlanOrIpvlan()
                    ? GetComboBoxContent(Driver.Equals("macvlan", System.StringComparison.OrdinalIgnoreCase)
                        ? cmbMacvlanMode
                        : cmbIpvlanMode)
                    : string.Empty);
            FormParseResult<NetworkCreateOptions> result = NetworkCreateFormValidator.Parse(
                input,
                _mode == NetworkDialogMode.SwarmOverlay);
            if (!result.IsValid)
            {
                _dialogService.ShowError(result.Message, "Input Error");
                return;
            }
            _createOptions = result.Value!;

            if (chkExternal.IsChecked == true && HasCreateOnlyOptions())
            {
                _dialogService.ShowInfo(
                    "External networks reference an existing Docker network.\n" +
                    "Creation-only options are stored for Compose export, but Docker network create will not be called.",
                    "External Network");
            }

            DialogResult = true;
        }

        private void UpdateDriverSpecificOptions()
        {
            bool isMacvlan = string.Equals(Driver, "macvlan", System.StringComparison.OrdinalIgnoreCase);
            bool isIpvlan = string.Equals(Driver, "ipvlan", System.StringComparison.OrdinalIgnoreCase);

            spDriverSpecificOptions.Visibility = isMacvlan || isIpvlan ? Visibility.Visible : Visibility.Collapsed;
            gridMacvlanMode.Visibility = isMacvlan ? Visibility.Visible : Visibility.Collapsed;
            gridIpvlanMode.Visibility = isIpvlan ? Visibility.Visible : Visibility.Collapsed;
        }

        private bool IsMacvlanOrIpvlan()
        {
            return string.Equals(Driver, "macvlan", System.StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(Driver, "ipvlan", System.StringComparison.OrdinalIgnoreCase);
        }

        private bool HasCreateOnlyOptions()
        {
            return !string.IsNullOrWhiteSpace(txtSubnet.Text) ||
                   !string.IsNullOrWhiteSpace(txtGateway.Text) ||
                   !string.IsNullOrWhiteSpace(txtIpRange.Text) ||
                   !string.IsNullOrWhiteSpace(txtParentInterface.Text) ||
                   chkInternal.IsChecked == true ||
                   chkAttachable.IsChecked == true ||
                   chkEnableIPv6.IsChecked == true ||
                   KeyValueTextParser.ReadEntries(txtAuxAddresses.Text).Count > 0 ||
                   KeyValueTextParser.ReadEntries(txtLabels.Text).Count > 0 ||
                   KeyValueTextParser.ReadEntries(txtDriverOptions.Text).Count > 0;
        }

        private static string GetComboBoxContent(ComboBox comboBox)
        {
            return (comboBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "";
        }

        private static string FormatKeyValueLines(IReadOnlyDictionary<string, string> values) =>
            string.Join(Environment.NewLine, values.Select(pair => $"{pair.Key}={pair.Value}"));

        private static void SelectComboValue(ComboBox comboBox, string value)
        {
            ComboBoxItem? item = comboBox.Items.OfType<ComboBoxItem>().FirstOrDefault(candidate =>
                string.Equals(candidate.Content?.ToString(), value, System.StringComparison.OrdinalIgnoreCase));
            if (item != null)
                comboBox.SelectedItem = item;
        }
    }
}
