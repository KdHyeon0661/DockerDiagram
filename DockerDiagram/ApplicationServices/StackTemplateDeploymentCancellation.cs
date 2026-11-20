namespace DockerDiagram.ApplicationServices
{
    /// <summary>
    /// 진행 창의 사용자 취소 요청과 애플리케이션 수명 토큰을 하나의 배포 토큰으로 묶습니다.
    /// 배포가 취소되더라도 롤백은 이 토큰을 사용하지 않으므로 끝까지 별도로 수행할 수 있습니다.
    /// </summary>
    public sealed class StackTemplateDeploymentCancellation : IDisposable
    {
        private readonly object _gate = new();
        private readonly CancellationTokenSource _userCancellation = new();
        private readonly CancellationTokenSource _deploymentCancellation;
        private bool _disposed;
        private bool _wasCanceledByUser;

        public StackTemplateDeploymentCancellation(CancellationToken lifetimeToken = default)
        {
            _deploymentCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                _userCancellation.Token,
                lifetimeToken);
        }

        public CancellationToken Token => _deploymentCancellation.Token;

        public bool IsCancellationRequested => Token.IsCancellationRequested;

        public bool WasCanceledByUser
        {
            get
            {
                lock (_gate)
                    return _wasCanceledByUser;
            }
        }

        public bool RequestCancellation()
        {
            CancellationTokenSource cancellationSource;
            lock (_gate)
            {
                if (_disposed || _wasCanceledByUser)
                    return false;

                _wasCanceledByUser = true;
                cancellationSource = _userCancellation;
            }

            try
            {
                cancellationSource.Cancel();
            }
            catch (ObjectDisposedException)
            {
                return false;
            }

            return true;
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
            }

            _deploymentCancellation.Dispose();
            _userCancellation.Dispose();
        }
    }
}
