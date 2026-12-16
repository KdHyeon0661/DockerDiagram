using System.IO;
using System.Windows;
using DockerDiagram.ApplicationServices;
using DockerDiagram.Contracts;
using DockerDiagram.Models;
using Microsoft.Win32;

namespace DockerDiagram.Views
{
    public partial class SwarmStackDialog : Window
    {
        private const string SampleYaml = "services:\n  web:\n    image: nginx:alpine\n    deploy:\n      replicas: 1\n";
        private readonly IDialogService _dialogService;
        private readonly HashSet<string> _reservedStackNames;
        private readonly string? _previouslyDeployedName;

        public bool DeployRequested { get; private set; }
        public SwarmStackDeploymentOptions Options { get; private set; } = new();

        public SwarmStackDialog(
            IDialogService dialogService,
            SwarmStackSheetState state,
            IEnumerable<string>? reservedStackNames = null)
        {
            _dialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));
            ArgumentNullException.ThrowIfNull(state);
            _previouslyDeployedName = state.LastDeployedAt.HasValue ? state.RuntimeStackName : null;
            _reservedStackNames = new HashSet<string>(
                reservedStackNames ?? Array.Empty<string>(),
                StringComparer.OrdinalIgnoreCase);
            InitializeComponent();
            StackNameTextBox.Text = state.StackName;
            SourcePathTextBox.Text = state.SourcePath;
            YamlTextBox.Text = string.IsNullOrWhiteSpace(state.Yaml) ? SampleYaml : state.Yaml;
            PruneCheckBox.IsChecked = state.Prune;
            RegistryAuthCheckBox.IsChecked = state.WithRegistryAuth;
            StateText.Text = $"상태: {state.DeployState}  {state.RuntimeSummary}";
            if (_previouslyDeployedName != null)
                StateText.Text += $" · 배포된 Stack: {_previouslyDeployedName}";
            UpdatePreview();
        }

        private void Browse_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog
            {
                Title = "Swarm Stack YAML 선택",
                Filter = "YAML files (*.yml;*.yaml)|*.yml;*.yaml|All files (*.*)|*.*",
                CheckFileExists = true
            };
            if (dialog.ShowDialog(this) != true) return;

            try
            {
                SourcePathTextBox.Text = dialog.FileName;
                YamlTextBox.Text = File.ReadAllText(dialog.FileName);
            }
            catch (Exception ex)
            {
                _dialogService.ShowError(ex.GetBaseException().Message, "YAML 읽기 실패");
            }
        }

        private void Input_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) => UpdatePreview();

        private void UpdatePreview()
        {
            if (CommandPreviewText == null || StackNameTextBox == null) return;
            string name = StackNameTextBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(name))
            {
                CommandPreviewText.Text = "docker stack deploy ...";
                return;
            }

            var options = BuildOptions();
            try
            {
                CommandPreviewText.Text = SwarmStackCommandBuilder.Preview(
                    SwarmStackCommandBuilder.BuildDeployArguments(options, "<temporary-stack.yml>",
                        updatingExistingStack: string.Equals(name, _previouslyDeployedName, StringComparison.OrdinalIgnoreCase)));
            }
            catch (ArgumentException)
            {
                CommandPreviewText.Text = "Invalid stack name";
            }
        }

        private SwarmStackDeploymentOptions BuildOptions() => new()
        {
            StackName = StackNameTextBox.Text.Trim(),
            SourcePath = SourcePathTextBox.Text.Trim(),
            Yaml = YamlTextBox.Text,
            Prune = PruneCheckBox.IsChecked == true,
            WithRegistryAuth = RegistryAuthCheckBox.IsChecked == true,
            ResolveImage = "always"
        };

        private bool TryAccept(bool deploy)
        {
            SwarmStackDeploymentOptions options = BuildOptions();
            try
            {
                SwarmStackNamePolicy.Validate(options.StackName);
                if (!SwarmStackIdentityPolicy.IsUnique(options.StackName, _reservedStackNames))
                    throw new ArgumentException(SwarmStackIdentityPolicy.DuplicateMessage(options.StackName));
                if (deploy) options.Validate();
            }
            catch (ArgumentException ex)
            {
                _dialogService.ShowInfo(ex.Message, "Swarm Stack");
                return false;
            }

            Options = options;
            DeployRequested = deploy;
            DialogResult = true;
            return true;
        }

        private void Save_Click(object sender, RoutedEventArgs e) => TryAccept(deploy: false);
        private void Deploy_Click(object sender, RoutedEventArgs e) => TryAccept(deploy: true);
        private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
    }
}

