using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using DockerDiagram.Contracts;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;

namespace DockerDiagram.Views
{
    public partial class SheetSettingsWindow : Window
    {
        private readonly SheetViewModel _sheet;
        private readonly IDialogService _dialogService;
        private readonly MainViewModel _mainViewModel;
        private WindowBounds? _monitorWorkArea;

        public bool SheetSizeChanged { get; private set; }

        public SheetSettingsWindow(MainViewModel mainViewModel, IDialogService dialogService)
        {
            ArgumentNullException.ThrowIfNull(mainViewModel);
            _dialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));
            _mainViewModel = mainViewModel;
            _sheet = mainViewModel.ActiveSheet ??
                     throw new InvalidOperationException("활성화된 시트가 없습니다.");

            InitializeComponent();
            DataContext = mainViewModel;

            SheetWidthTextBox.Text = (_sheet.MapWidth / SheetViewModel.MapInputScale)
                .ToString(CultureInfo.CurrentCulture);
            SheetHeightTextBox.Text = (_sheet.MapHeight / SheetViewModel.MapInputScale)
                .ToString(CultureInfo.CurrentCulture);
            HistoryOptionsCard.Visibility = _sheet.RuntimeKind == RuntimeKind.DockerEngine
                ? Visibility.Visible
                : Visibility.Collapsed;
            SynchronizationCard.Visibility = _sheet.SupportsDockerSynchronization
                ? Visibility.Visible
                : Visibility.Collapsed;
            ReviewNetworkBaselineButton.Visibility = _sheet.RuntimeKind == RuntimeKind.DockerEngine
                ? Visibility.Visible : Visibility.Collapsed;
            RefreshEditingState();
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);

            IntPtr anchor = new WindowInteropHelper(Owner ?? this).Handle;
            IntPtr monitor = MonitorFromWindow(anchor, 2); // MONITOR_DEFAULTTONEAREST
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (!GetMonitorInfo(monitor, ref info)) return;

            _monitorWorkArea = info.WorkArea;
            DpiScale dpi = VisualTreeHelper.GetDpi(this);
            double availableHeight = (info.WorkArea.Bottom - info.WorkArea.Top) / dpi.DpiScaleY;
            double availableWidth = (info.WorkArea.Right - info.WorkArea.Left) / dpi.DpiScaleX;
            MaxHeight = Math.Min(MaxHeight, availableHeight);
            MaxWidth = Math.Min(MaxWidth, availableWidth);
        }

        protected override void OnContentRendered(EventArgs e)
        {
            base.OnContentRendered(e);

            IntPtr handle = new WindowInteropHelper(this).Handle;
            if (_monitorWorkArea is not { } workArea || !GetWindowRect(handle, out WindowBounds window)) return;

            // Compare native coordinates to keep the title and footer inside the same monitor.
            int left = Math.Clamp(window.Left, workArea.Left,
                Math.Max(workArea.Left, workArea.Right - (window.Right - window.Left)));
            int top = Math.Clamp(window.Top, workArea.Top,
                Math.Max(workArea.Top, workArea.Bottom - (window.Bottom - window.Top)));
            if (left != window.Left || top != window.Top)
                SetWindowPos(handle, IntPtr.Zero, left, top, 0, 0, 0x0015); // SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE
        }

        private async void ToggleSynchronization_Click(object sender, RoutedEventArgs e)
        {
            await _mainViewModel.SheetManager.ToggleSheetSynchronizationAsync(_sheet);
            RefreshEditingState();
        }

        private async void ReviewDockerSynchronization_Click(object sender, RoutedEventArgs e)
        {
            await _mainViewModel.ReviewAndApplyDockerSynchronizationAsync(_sheet);
        }

        private void RefreshEditingState()
        {
            HistoryOptionsCard.IsEnabled = _sheet.IsDiagramEditingEnabled;
            SheetSizeCard.IsEnabled = _sheet.IsDiagramEditingEnabled;
            ApplySheetSizeButton.IsEnabled = _sheet.IsDiagramEditingEnabled;
        }

        private async void ReviewNetworkBaseline_Click(object sender, RoutedEventArgs e)
        {
            ReviewNetworkBaselineButton.IsEnabled = false;
            try { await _mainViewModel.ReviewLegacyNetworkBaselinesAsync(_sheet); }
            finally { ReviewNetworkBaselineButton.IsEnabled = true; }
        }

        private void Apply_Click(object sender, RoutedEventArgs e)
        {
            bool validWidth = double.TryParse(
                SheetWidthTextBox.Text.Trim(),
                NumberStyles.Float,
                CultureInfo.CurrentCulture,
                out double width) && double.IsFinite(width);
            bool validHeight = double.TryParse(
                SheetHeightTextBox.Text.Trim(),
                NumberStyles.Float,
                CultureInfo.CurrentCulture,
                out double height) && double.IsFinite(height);

            if (!validWidth || !validHeight)
            {
                _dialogService.ShowError("너비와 높이는 숫자로 입력해 주세요.", "시트 설정");
                return;
            }

            if (width < SheetViewModel.MinimumMapInputWidth ||
                height < SheetViewModel.MinimumMapInputHeight)
            {
                _dialogService.ShowError(
                    $"시트 크기는 너비 {SheetViewModel.MinimumMapInputWidth:0} 이상, " +
                    $"높이 {SheetViewModel.MinimumMapInputHeight:0} 이상이어야 합니다.",
                    "시트 설정");
                return;
            }

            double mapWidth = width * SheetViewModel.MapInputScale;
            double mapHeight = height * SheetViewModel.MapInputScale;
            if (!double.IsFinite(mapWidth) || !double.IsFinite(mapHeight))
            {
                _dialogService.ShowError("입력한 시트 크기가 너무 큽니다.", "시트 설정");
                return;
            }

            SheetSizeChanged = Math.Abs(_sheet.MapWidth - mapWidth) > 0.001 ||
                               Math.Abs(_sheet.MapHeight - mapHeight) > 0.001;
            if (SheetSizeChanged)
            {
                _sheet.MapWidth = mapWidth;
                _sheet.MapHeight = mapHeight;
            }

            DialogResult = true;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WindowBounds
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MonitorInfo
        {
            public int Size;
            public WindowBounds Bounds;
            public WindowBounds WorkArea;
            public uint Flags;
        }

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);

        [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

        [DllImport("user32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetWindowRect(IntPtr window, out WindowBounds bounds);

        [DllImport("user32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter,
            int x, int y, int width, int height, uint flags);
    }
}
