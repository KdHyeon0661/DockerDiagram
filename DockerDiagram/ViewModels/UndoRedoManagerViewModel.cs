using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using DockerDiagram.ApplicationServices;
using DockerDiagram.Common;
using DockerDiagram.Contracts;

namespace DockerDiagram.ViewModels
{
    public interface IHistoryCommand
    {
        string Description { get; }
        bool AffectsDocker { get; }
        string? MergeKey { get; }
        Task UndoAsync();
        Task RedoAsync();
    }

    public class DelegateHistoryCommand : IHistoryCommand
    {
        private readonly Func<Task> _undo;
        private readonly Func<Task> _redo;

        public string Description { get; }
        public bool AffectsDocker { get; }
        public string? MergeKey { get; }

        public DelegateHistoryCommand(string description, bool affectsDocker, Func<Task> undo, Func<Task> redo, string? mergeKey = null)
        {
            Description = description;
            AffectsDocker = affectsDocker;
            _undo = undo;
            _redo = redo;
            MergeKey = mergeKey;
        }

        public Task UndoAsync() => _undo();
        public Task RedoAsync() => _redo();
    }

    public class UndoRedoManagerViewModel : ViewModelBase
    {
        private readonly IDialogService _dialogService;
        private readonly Dictionary<string, SheetHistory> _sheetHistories = new(StringComparer.Ordinal);
        private readonly SheetHistory _standaloneHistory = new(null);
        private SheetHistory _activeHistory;
        private SheetHistory? _replayingHistory;
        private bool _includeDockerResourceHistory;
        private bool _includeVolumeBackupForUndo;
        private string _statusText = "실행 취소 준비";

        private sealed class SheetHistory(SheetViewModel? sheet)
        {
            public SheetViewModel? Sheet { get; } = sheet;
            public List<IHistoryCommand> Undo { get; } = [];
            public List<IHistoryCommand> Redo { get; } = [];
            public int PendingOperations { get; set; }
        }

        public ICommand UndoCommand { get; }
        public ICommand RedoCommand { get; }

        public UndoRedoManagerViewModel(IDialogService dialogService)
        {
            _dialogService = dialogService;
            _activeHistory = _standaloneHistory;
            UndoCommand = new AsyncRelayCommand(UndoAsync, () => CanUndo);
            RedoCommand = new AsyncRelayCommand(RedoAsync, () => CanRedo);
        }

        public bool IncludeDockerResourceHistory
        {
            get => _includeDockerResourceHistory;
            set
            {
                if (value && !_includeDockerResourceHistory)
                {
                    bool confirm = _dialogService.ShowConfirm(
                        "Docker 작업을 실행 취소하거나 다시 실행하면 실제 Docker 리소스나 네트워크 연결이 바뀔 수 있습니다.\n\n계속하시겠습니까?",
                        "Docker 실행 취소/다시 실행");

                    if (!confirm)
                    {
                        OnPropertyChanged();
                        return;
                    }
                }

                if (SetProperty(ref _includeDockerResourceHistory, value))
                    RefreshStatus();
            }
        }

        public bool IncludeVolumeBackupForUndo
        {
            get => _includeVolumeBackupForUndo;
            set
            {
                if (value && !_includeVolumeBackupForUndo)
                {
                    bool confirm = _dialogService.ShowConfirm(
                        "Docker 볼륨을 삭제하기 전에 실행 취소용 임시 tar 백업을 만듭니다.\n\n큰 볼륨은 시간과 디스크 공간이 필요할 수 있습니다. 백업 파일은 앱 종료 시 삭제하며, 남은 파일은 다음 시작 때 정리합니다.\n\n계속하시겠습니까?",
                        "볼륨 실행 취소 백업");

                    if (!confirm)
                    {
                        OnPropertyChanged();
                        return;
                    }
                }

                if (SetProperty(ref _includeVolumeBackupForUndo, value))
                    RefreshStatus();
            }
        }

        internal void RegisterSheet(SheetViewModel sheet)
        {
            if (GetSheetHistory(sheet) == null)
                _sheetHistories.Add(sheet.SheetId, new SheetHistory(sheet));
        }

        internal void SetActiveSheet(SheetViewModel? sheet)
        {
            _activeHistory = sheet == null ? _standaloneHistory : _sheetHistories[sheet.SheetId];
            RefreshStatus();
        }

        internal void RemoveSheet(SheetViewModel sheet)
        {
            if (GetSheetHistory(sheet) == null)
                return;
            _sheetHistories.Remove(sheet.SheetId);
        }

        private SheetHistory? GetSheetHistory(SheetViewModel sheet) =>
            _sheetHistories.TryGetValue(sheet.SheetId, out SheetHistory? history) && ReferenceEquals(history.Sheet, sheet)
                ? history : null;

        internal bool IsReplayingSheet(SheetViewModel sheet) =>
            ReferenceEquals(_replayingHistory?.Sheet, sheet);

        internal bool IsSheetBusy(SheetViewModel sheet) =>
            IsReplayingSheet(sheet) || GetSheetHistory(sheet) is { PendingOperations: > 0 };

        public bool IsReplaying => _replayingHistory != null;

        public string StatusText
        {
            get => _statusText;
            private set => SetProperty(ref _statusText, value);
        }

        public bool CanUndo => CanReplay(_activeHistory.Undo);
        public bool CanRedo => CanReplay(_activeHistory.Redo);

        private bool CanReplay(List<IHistoryCommand> stack) => !IsReplaying && _activeHistory.PendingOperations == 0 && stack.Count > 0 &&
            (IncludeDockerResourceHistory || !stack[^1].AffectsDocker);
        public string DiagramStatusText => $"시트 기록만 | 실행 취소 {_activeHistory.Undo.Count} / 다시 실행 {_activeHistory.Redo.Count}";

        public void Clear()
        {
            if (_activeHistory == _replayingHistory)
                return;
            _activeHistory.Undo.Clear();
            _activeHistory.Redo.Clear();
            RefreshStatus();
        }

        public void RecordExecuted(IHistoryCommand command, SheetViewModel? sheet = null) =>
            RecordExecuted(command, sheet == null ? _activeHistory : GetSheetHistory(sheet));

        private void RecordExecuted(IHistoryCommand command, SheetHistory? history)
        {
            if (history == null || history == _replayingHistory ||
                (history.Sheet is { } sheet && GetSheetHistory(sheet) != history))
                return;

            if (command.AffectsDocker && !IncludeDockerResourceHistory)
            {
                history.Redo.Clear();
                if (history == _activeHistory)
                {
                    StatusText = "Docker 기록에서 제외됨";
                    OnPropertyChanged(nameof(DiagramStatusText));
                    RaiseCommandStates();
                }
                return;
            }

            if (!string.IsNullOrEmpty(command.MergeKey) &&
                history.Undo.LastOrDefault()?.MergeKey == command.MergeKey)
            {
                history.Undo[^1] = command;
            }
            else
            {
                history.Undo.Add(command);
            }

            history.Redo.Clear();
            TrimStack(history.Undo);
            if (history == _activeHistory)
                RefreshStatus();
        }

        public async Task ExecuteAndRecordAsync(IHistoryCommand command, SheetViewModel? sheet = null)
        {
            SheetHistory? history = sheet == null ? _activeHistory : GetSheetHistory(sheet);
            if (history == null || history == _replayingHistory)
                return;

            history.PendingOperations++;
            if (history == _activeHistory)
                RaiseCommandStates();
            try
            {
                await command.RedoAsync();
                RecordExecuted(command, history);
            }
            finally
            {
                history.PendingOperations--;
                if (history == _activeHistory)
                    RaiseCommandStates();
            }
        }

        private Task UndoAsync() => ReplayAsync(undo: true);

        private Task RedoAsync() => ReplayAsync(undo: false);

        private async Task ReplayAsync(bool undo)
        {
            SheetHistory history = _activeHistory;
            List<IHistoryCommand> source = undo ? history.Undo : history.Redo;
            List<IHistoryCommand> destination = undo ? history.Redo : history.Undo;
            if (!CanReplay(source)) return;

            IHistoryCommand command = source[^1];
            string action = undo ? "실행 취소" : "다시 실행";
            if (!ConfirmDockerHistory(command, action)) return;

            try
            {
                _replayingHistory = history;
                OnPropertyChanged(nameof(IsReplaying));
                RaiseCommandStates();
                StatusText = $"{(command.AffectsDocker ? "Docker " : string.Empty)}{action}: {command.Description}";
                await (undo ? command.UndoAsync() : command.RedoAsync());
                source.RemoveAt(source.Count - 1);
                destination.Add(command);
                TrimStack(destination);
            }
            catch (ResidualCleanupRequiredException ex) when (ex.UserNotified)
            {
                if (history == _activeHistory)
                    StatusText = $"{action} 실패 - 남은 리소스 정리 필요";
            }
            catch (OperationCanceledException)
            {
                if (history == _activeHistory)
                    StatusText = $"{action} 작업이 취소되었습니다.";
            }
            catch (Exception ex)
            {
                _dialogService.ShowError($"{action} 실패: {ex.Message}", action);
            }
            finally
            {
                _replayingHistory = null;
                OnPropertyChanged(nameof(IsReplaying));
                RefreshStatus();
            }
        }

        private bool ConfirmDockerHistory(IHistoryCommand command, string action)
        {
            if (!command.AffectsDocker) return true;
            return _dialogService.ShowConfirm(
                $"{action} 작업은 실제 Docker 리소스를 변경합니다.\n\n{command.Description}\n\n계속하시겠습니까?",
                $"Docker {action}");
        }

        private void RefreshStatus()
        {
            int dockerCount = _activeHistory.Undo.Count(c => c.AffectsDocker) + _activeHistory.Redo.Count(c => c.AffectsDocker);
            string dockerMode = IncludeDockerResourceHistory
                ? $"Docker 작업 실행 취소: 포함 ({dockerCount})"
                : "Docker 작업 실행 취소: 제외";
            if (IncludeVolumeBackupForUndo) dockerMode += " + 볼륨 백업";
            StatusText = $"{dockerMode} | 실행 취소 {_activeHistory.Undo.Count} / 다시 실행 {_activeHistory.Redo.Count}";
            OnPropertyChanged(nameof(DiagramStatusText));
            RaiseCommandStates();
        }

        private void RaiseCommandStates()
        {
            OnPropertyChanged(nameof(CanUndo));
            OnPropertyChanged(nameof(CanRedo));
            if (UndoCommand is AsyncRelayCommand undo) undo.RaiseCanExecuteChanged();
            if (RedoCommand is AsyncRelayCommand redo) redo.RaiseCanExecuteChanged();
        }

        private static void TrimStack(List<IHistoryCommand> stack)
        {
            const int maxCount = 100;
            if (stack.Count <= maxCount) return;
            stack.RemoveRange(0, stack.Count - maxCount);
        }
    }
}
