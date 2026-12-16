using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using DockerDiagram.ApplicationServices;
using DockerDiagram.Contracts;
using DockerDiagram.Diagram;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;
using Newtonsoft.Json;

namespace DockerDiagram.Views;

public partial class KubernetesDesignWindow : Window
{
    private sealed record DraftChoice(NodeViewModel Node, string Title)
    {
        public override string ToString() => Title;
    }

    private readonly MainViewModel _main;
    private readonly ConnectionWorkspaceViewModel _workspace;
    private readonly SheetViewModel _sheet;
    private readonly IDialogService _dialog;
    private readonly CancellationToken _token;
    private NodeViewModel? _selected;
    private string _original = "";
    private bool _loading;
    private bool _busy;
    private IReadOnlyList<KubernetesDesignPlanItem>? _approved;

    internal bool RefreshRequested { get; private set; }
    private bool HasPendingEdit => !string.Equals(_original, Editor.Text, StringComparison.Ordinal);

    internal KubernetesDesignWindow(MainViewModel main, ConnectionWorkspaceViewModel workspace,
        SheetViewModel sheet, IDialogService dialog, CancellationToken token)
    {
        _main = main;
        _workspace = workspace;
        _sheet = sheet;
        _dialog = dialog;
        _token = token;
        _loading = true;
        InitializeComponent();
        Kinds.ItemsSource = KubernetesDesignManifest.Kinds;
        Kinds.SelectedIndex = 0;
        ReloadDrafts(_sheet.SelectedNode ?? Drafts.FirstOrDefault());
        PlanText.Text = "캔버스에 저장한 리소스는 클러스터와 비교한 뒤 적용할 수 있습니다.";
        UpdateControls();
    }

    private IEnumerable<NodeViewModel> Drafts => _sheet.Nodes.Where(node => node.KubernetesDesignYaml.Length > 0);
    private string Namespace => _sheet.Profile.KubernetesNamespace ?? "default";

    private void UpdateControls()
    {
        bool bound = _sheet.Profile.HasKubernetesTarget && !_sheet.Profile.RequiresRuntimeAttachment;
        TargetText.Text = bound
            ? $"{_sheet.Profile.KubernetesContextName} · {_sheet.Profile.KubernetesServer}"
            : "오프라인 설계 · 연결 대상 없음";
        ConnectButton.Visibility = bound ? Visibility.Collapsed : Visibility.Visible;
        CompareButton.IsEnabled = !_busy && bound && !HasPendingEdit && Drafts.Any();
        ApplyButton.IsEnabled = !_busy && !HasPendingEdit && _approved != null;
        SaveButton.IsEnabled = !_busy && Editor.Text.Trim().Length > 0 && HasPendingEdit;
        RemoveButton.IsEnabled = !_busy && _selected != null;
        CloseButton.IsEnabled = !_busy;
    }

    private void ReloadDrafts(NodeViewModel? selected)
    {
        _loading = true;
        DraftChoice[] choices = Drafts.Select(node => new DraftChoice(node, $"{node.KubernetesKind} · {node.Name}")).ToArray();
        DraftList.ItemsSource = choices;
        DraftList.SelectedItem = choices.FirstOrDefault(choice => ReferenceEquals(choice.Node, selected));
        LoadEditor((DraftList.SelectedItem as DraftChoice)?.Node);
    }

    private void LoadEditor(NodeViewModel? node)
    {
        _loading = true;
        _selected = node;
        _original = node?.KubernetesDesignYaml ?? "";
        Editor.Text = _original;
        _loading = false;
        UpdateControls();
    }

    private bool ConfirmDiscard() => !HasPendingEdit ||
        _dialog.ShowConfirm("아직 캔버스에 저장하지 않은 YAML 변경을 버리시겠습니까?", "Kubernetes 배포 설계");

    private void DraftList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (ConfirmDiscard())
            LoadEditor((DraftList.SelectedItem as DraftChoice)?.Node);
        else
        {
            _loading = true;
            DraftList.SelectedItem = DraftList.Items.Cast<DraftChoice>()
                .FirstOrDefault(choice => ReferenceEquals(choice.Node, _selected));
            _loading = false;
        }
    }

    private void New_Click(object sender, RoutedEventArgs e)
    {
        if (Kinds.SelectedItem is not string kind || !ConfirmDiscard()) return;
        ReloadDrafts(null);
        string stem = kind switch
        {
            "Deployment" or "Pod" or "Service" or "Ingress" => "web",
            "PersistentVolumeClaim" => "storage",
            "Secret" => "credentials",
            _ => "settings"
        };
        int suffix = 1;
        string name = stem;
        while (Drafts.Any(node => node.KubernetesKind == kind && node.KubernetesNamespace == Namespace &&
            node.KubernetesResourceName == name))
            name = $"{stem}-{++suffix}";
        Editor.Text = KubernetesDesignManifest.CreateTemplate(kind, Namespace, name);
        Editor.Focus();
    }

    private void Editor_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loading) return;
        UpdateControls();
    }

    private void Save_Click(object sender, RoutedEventArgs e) => SaveDraft();

    private void SaveDraft()
    {
        try
        {
            KubernetesDesignManifest manifest = KubernetesDesignManifest.Parse(Editor.Text, Namespace);
            if (Drafts.Any(node => !ReferenceEquals(node, _selected) && Matches(node, manifest)))
                throw new InvalidOperationException("같은 종류, 이름, namespace의 리소스가 이미 설계에 있습니다.");

            NodeViewModel node = _selected ?? AddDraftNode(manifest);
            if (!Matches(node, manifest))
            {
                node.ContainerId = "";
                node.BindingState = RuntimeBindingState.Draft;
                node.ApplyRuntimeState(RuntimeConnectionState.Disconnected, RuntimeLifecycleState.Unknown);
            }

            node.Name = $"{manifest.Namespace}/{manifest.Name}";
            node.IsKubernetesPod = manifest.Kind == "Pod";
            node.KubernetesKind = manifest.Kind;
            node.KubernetesApiVersion = manifest.ApiVersion;
            node.KubernetesApiResource = manifest.Resource;
            node.KubernetesNamespace = manifest.Namespace;
            node.KubernetesDesignYaml = manifest.Yaml;
            node.KubernetesPodJsonText = manifest.Json.ToString(Formatting.None);
            node.DetailStatus = "Kubernetes 설계";
            _main.SheetManager.MarkAsModified();
            KubernetesRelationshipService.RefreshRelationships(_sheet, rebuildDesignLinks: true);
            InvalidatePlan("설계를 저장했습니다. 클러스터와 비교하세요.");
            ReloadDrafts(node);
        }
        catch (Exception ex) { _dialog.ShowError(ex.GetBaseException().Message, Title); }
    }

    private NodeViewModel AddDraftNode(KubernetesDesignManifest manifest)
    {
        int index = 0;
        double x, y;
        do
        {
            x = 120 + index % 6 * 235;
            y = 120 + index++ / 6 * 150;
        }
        while (_sheet.Nodes.Any(node => new Rect(node.X, node.Y, node.Width, node.Height)
            .IntersectsWith(new Rect(x, y, NodeViewModel.StandardWidth, NodeViewModel.StandardHeight))));

        _sheet.MapWidth = Math.Max(_sheet.MapWidth, x + 260);
        _sheet.MapHeight = Math.Max(_sheet.MapHeight, y + 190);
        NodeViewModel draft = _sheet.PlaceNodeAt(new DockerContainer
        {
            Id = "",
            Name = $"{manifest.Namespace}/{manifest.Name}",
            KubernetesKind = manifest.Kind,
            KubernetesApiVersion = manifest.ApiVersion,
            KubernetesApiResource = manifest.Resource,
            KubernetesNamespace = manifest.Namespace,
            IsKubernetesPod = manifest.Kind == "Pod"
        }, x, y);
        draft.BindingState = RuntimeBindingState.Draft;
        return draft;
    }

    private async void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is not { } node || !ConfirmDiscard() ||
            !_dialog.ShowConfirm($"'{node.Name}' 설계를 캔버스에서 제거하시겠습니까?", Title))
            return;

        await RunAsync(async () =>
        {
            await _sheet.RemoveNodeAsync(node);
            _main.SheetManager.MarkAsModified();
            KubernetesRelationshipService.RefreshRelationships(_sheet, rebuildDesignLinks: true);
            InvalidatePlan("설계를 제거했습니다.");
            ReloadDrafts(Drafts.FirstOrDefault());
        });
    }

    private async void Connect_Click(object sender, RoutedEventArgs e)
    {
        await RunAsync(async () =>
        {
            ConnectionProfile profile = await DockerApiService.ReadCurrentKubernetesProfileAsync();
            if (!_dialog.ShowConfirm(
                    $"이 워크스페이스를 다음 클러스터에 연결하시겠습니까?\n{profile.KubernetesContextName}\n{profile.KubernetesServer}",
                    Title))
                return;

            _workspace.BindKubernetesTarget(profile);
            _main.SheetManager.SetRuntimeConnectionState(_sheet.DockerService, RuntimeConnectionState.Connected,
                runtimeKind: RuntimeKind.Kubernetes);
            _main.SheetManager.MarkAsModified();
            RefreshRequested = true;
            InvalidatePlan("연결 대상을 저장했습니다.");
        });
    }

    private async void Compare_Click(object sender, RoutedEventArgs e)
    {
        if (HasPendingEdit || _sheet.DockerService is not DockerApiService service)
            return;

        await RunAsync(async () =>
        {
            InvalidatePlan("클러스터에서 검증하는 중입니다...");
            KubernetesDesignManifest[] manifests = ReadDrafts();
            _approved = await service.BuildKubernetesDesignPlanAsync(manifests, _token);
            PlanText.Text = string.Join(Environment.NewLine, _approved.Select(item =>
            {
                string action = item.Action switch
                {
                    KubernetesDesignAction.Create => "생성",
                    KubernetesDesignAction.Update => $"변경 · {string.Join(", ", item.ChangedFields)}",
                    _ => "변경 없음"
                };
                return $"{action}    {item.Manifest.DisplayName}";
            }));
        });
    }

    private async void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (HasPendingEdit || _approved is not { } approved || _sheet.DockerService is not DockerApiService service)
            return;

        await RunAsync(async () =>
        {
            KubernetesDesignManifest[] current = ReadDrafts();
            if (current.Length != approved.Count || approved.Any(item => !current.Any(
                    manifest => manifest.DisplayName == item.Manifest.DisplayName && manifest.Yaml == item.Manifest.Yaml)))
                throw new InvalidOperationException("비교 이후 설계가 바뀌었습니다. 다시 비교하세요.");

            int changed = approved.Count(item => item.Action != KubernetesDesignAction.NoChange);
            if (changed > 0 && !_dialog.ShowConfirm(
                    $"'{_sheet.Profile.KubernetesContextName}'에 리소스 {changed}개의 변경을 적용하시겠습니까?\n{_sheet.Profile.KubernetesServer}",
                    Title))
                return;

            InvalidatePlan("변경을 다시 확인하고 적용하는 중입니다...");
            KubernetesDesignApplyResult result = await service.ApplyKubernetesDesignPlanAsync(approved, _token);
            foreach (var (manifest, uid) in result.Applied)
            {
                NodeViewModel? node = Drafts.FirstOrDefault(item => Matches(item, manifest));
                if (node == null) continue;
                node.ContainerId = uid;
                node.BindingState = RuntimeBindingState.Bound;
                node.DetailStatus = "Kubernetes 적용됨";
            }

            RefreshRequested = true;
            if (result.Applied.Count > 0)
                _main.SheetManager.MarkAsModified();
            string summary = $"리소스 {result.Applied.Count}/{approved.Count}개 확인됨";
            PlanText.Text = result.Error == null ? summary : $"{summary}\n{result.Error}";
        });
    }

    private KubernetesDesignManifest[] ReadDrafts()
    {
        var manifests = Drafts.Select(node => KubernetesDesignManifest.Parse(node.KubernetesDesignYaml, Namespace)).ToArray();
        if (manifests.GroupBy(manifest => manifest.DisplayName).Any(group => group.Count() != 1))
            throw new InvalidOperationException("동일한 리소스가 중복되어 있습니다.");
        return manifests;
    }

    private static bool Matches(NodeViewModel node, KubernetesDesignManifest manifest) =>
        node.KubernetesKind == manifest.Kind && node.KubernetesNamespace == manifest.Namespace &&
        node.KubernetesResourceName == manifest.Name;

    private void InvalidatePlan(string text)
    {
        _approved = null;
        PlanText.Text = text;
    }

    private async Task RunAsync(Func<Task> operation)
    {
        if (_busy) return;
        _busy = true;
        IsEnabled = false;
        try { await operation(); }
        catch (Exception ex)
        {
            InvalidatePlan(ex.GetBaseException().Message);
        }
        finally
        {
            _busy = false;
            IsEnabled = true;
            UpdateControls();
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_Closing(object? sender, CancelEventArgs e) => e.Cancel = _busy || !ConfirmDiscard();
}
