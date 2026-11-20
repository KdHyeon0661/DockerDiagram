using System.Collections.Concurrent;
using System.ComponentModel;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using DockerDiagram.Models;

namespace DockerDiagram.Views
{
    public partial class ImageBuildProgressWindow : Window, IDisposable
    {
        private const int MaximumLogLength = 160_000;
        private const int RetainedLogLength = 120_000;
        private readonly CancellationTokenSource _cancellation = new();
        private bool _canClose;
        private bool _disposed;

        public ImageBuildProgressWindow(string imageReference)
        {
            InitializeComponent();
            TitleText.Text = imageReference;
            Closing += Window_Closing;
            Closed += Window_Closed;
        }

        public CancellationToken CancellationToken => _cancellation.Token;

        public BufferedProgressReporter CreateBufferedProgress() => new(this);

        public void Report(ImageBuildProgress progress)
        {
            StatusText.Text = progress.Message;
            BuildProgressBar.IsIndeterminate = progress.IsIndeterminate;
            if (!progress.IsIndeterminate) BuildProgressBar.Value = progress.Value;

            if (!string.IsNullOrWhiteSpace(progress.Detail))
                AppendLog(progress.Detail);

            if (progress.Phase is ImageBuildProgressPhase.Failed or ImageBuildProgressPhase.Canceled)
                CancelButton.IsEnabled = false;
        }

        public void MarkFinished()
        {
            _canClose = true;
            CancelButton.IsEnabled = false;
        }

        private void AppendLog(string line)
        {
            if (BuildLogBox.Text.Length > MaximumLogLength)
                BuildLogBox.Text = BuildLogBox.Text[^RetainedLogLength..];

            BuildLogBox.AppendText(line + Environment.NewLine);
            BuildLogBox.ScrollToEnd();
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e) => RequestCancellation();

        private void Window_Closing(object? sender, CancelEventArgs e)
        {
            if (_canClose) return;

            e.Cancel = true;
            RequestCancellation();
        }

        private void RequestCancellation()
        {
            if (_cancellation.IsCancellationRequested) return;

            _cancellation.Cancel();
            CancelButton.IsEnabled = false;
            CancelStatusText.Text = "실행 중인 Buildx 프로세스를 종료하는 중입니다...";
            StatusText.Text = "빌드 취소 중";
        }

        private void Window_Closed(object? sender, EventArgs e)
        {
            Dispose();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Closing -= Window_Closing;
            Closed -= Window_Closed;
            _cancellation.Dispose();
            GC.SuppressFinalize(this);
        }

        public sealed class BufferedProgressReporter : IProgress<ImageBuildProgress>, IDisposable
        {
            private readonly ImageBuildProgressWindow _owner;
            private readonly ConcurrentQueue<ImageBuildProgress> _pending = new();
            private int _flushScheduled;
            private bool _disposed;

            internal BufferedProgressReporter(ImageBuildProgressWindow owner) => _owner = owner;

            public void Report(ImageBuildProgress value)
            {
                if (_disposed) return;
                _pending.Enqueue(value);
                ScheduleFlush();
            }

            public void FlushPending()
            {
                if (_disposed) return;
                if (_owner.Dispatcher.CheckAccess())
                {
                    FlushCore();
                    return;
                }

                _owner.Dispatcher.Invoke(FlushCore);
            }

            private void ScheduleFlush()
            {
                if (Interlocked.CompareExchange(ref _flushScheduled, 1, 0) != 0) return;
                try
                {
                    _ = _owner.Dispatcher.BeginInvoke(
                        DispatcherPriority.Background,
                        new Action(FlushCore));
                }
                catch (InvalidOperationException)
                {
                    Interlocked.Exchange(ref _flushScheduled, 0);
                }
            }

            private void FlushCore()
            {
                if (_disposed)
                {
                    Interlocked.Exchange(ref _flushScheduled, 0);
                    return;
                }

                ImageBuildProgress? latest = null;
                var details = new StringBuilder();
                while (_pending.TryDequeue(out ImageBuildProgress? item))
                {
                    latest = item;
                    if (string.IsNullOrWhiteSpace(item.Detail)) continue;
                    if (details.Length > 0) details.AppendLine();
                    details.Append(item.Detail);
                }

                if (latest != null)
                    _owner.Report(latest with { Detail = details.ToString() });

                Interlocked.Exchange(ref _flushScheduled, 0);
                if (!_pending.IsEmpty) ScheduleFlush();
            }

            public void Dispose()
            {
                if (_disposed) return;
                FlushPending();
                _disposed = true;
            }
        }
    }
}
