using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using DockerDiagram.Contracts;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;

namespace DockerDiagram.Views
{
    public partial class ResidualCleanupCenterDialog : Window
    {
        private readonly MainViewModel _mainViewModel;
        private readonly IDialogService _dialogService;

        public ResidualCleanupCenterDialog(
            MainViewModel mainViewModel,
            IDialogService dialogService)
        {
            _mainViewModel = mainViewModel ?? throw new ArgumentNullException(nameof(mainViewModel));
            _dialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));
            InitializeComponent();
            DataContext = this;
            _mainViewModel.ResidualCleanup.Changed += ResidualCleanup_Changed;
            Closed += Dialog_Closed;
            RefreshOperations();
        }

        public ObservableCollection<ResidualCleanupOperation> Operations { get; } = [];

        private void RefreshOperations()
        {
            string? selectedId = (OperationGrid.SelectedItem as ResidualCleanupOperation)?.OperationId;
            Operations.Clear();
            foreach (ResidualCleanupOperation operation in _mainViewModel.ResidualCleanup.GetOperations()
                         .Where(operation => !operation.IsResolved))
            {
                Operations.Add(operation);
            }

            OperationGrid.SelectedItem = Operations.FirstOrDefault(operation =>
                operation.OperationId.Equals(selectedId, StringComparison.Ordinal));
            if (OperationGrid.SelectedItem == null && Operations.Count > 0)
                OperationGrid.SelectedIndex = 0;
            StatusText.Text = _mainViewModel.ResidualCleanup.StorageError ??
                (Operations.Count == 0
                    ? "정리가 필요한 작업이 없습니다."
                    : $"정리 작업 {Operations.Count}개 · 잔여 리소스 {Operations.Sum(item => item.UnresolvedCount)}개");
        }

        private void OpenSelectedButton_Click(object sender, RoutedEventArgs e) => OpenSelected();

        private void OperationGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e) => OpenSelected();

        private void OpenSelected()
        {
            if (OperationGrid.SelectedItem is not ResidualCleanupOperation operation)
            {
                StatusText.Text = _mainViewModel.ResidualCleanup.StorageError ?? "열어 볼 정리 작업을 선택하세요.";
                return;
            }

            SheetViewModel? sheet = _mainViewModel.AllSheets.FirstOrDefault(candidate =>
                candidate.RuntimeKind == operation.RuntimeKind &&
                ResidualCleanupConnectionIdentity.Matches(operation, candidate.Profile))
                ?? _mainViewModel.AllSheets.FirstOrDefault(candidate =>
                    ResidualCleanupConnectionIdentity.Matches(operation, candidate.Profile));
            if (sheet == null)
            {
                _dialogService.ShowInfo(
                    $"'{operation.ConnectionName}' 연결이 현재 열려 있지 않습니다. " +
                    "해당 연결의 시트를 연 뒤 다시 시도하세요.",
                    "잔여 리소스 정리");
                return;
            }

            _dialogService.ShowResidualCleanupDialog(
                operation,
                sheet.Profile,
                sheet.DockerService,
                _mainViewModel.ResidualCleanup);
            RefreshOperations();
        }

        private void ResidualCleanup_Changed(object? sender, EventArgs e)
        {
            if (Dispatcher.CheckAccess()) RefreshOperations();
            else Dispatcher.BeginInvoke(RefreshOperations);
        }

        private void Dialog_Closed(object? sender, EventArgs e)
        {
            _mainViewModel.ResidualCleanup.Changed -= ResidualCleanup_Changed;
            Closed -= Dialog_Closed;
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
    }
}
