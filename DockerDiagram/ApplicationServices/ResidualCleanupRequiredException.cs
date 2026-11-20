using DockerDiagram.Models;

namespace DockerDiagram.ApplicationServices
{
    /// <summary>
    /// 원래 작업의 실패에 더해 자동 정리하지 못한 Docker 리소스가 있음을 전달합니다.
    /// </summary>
    public sealed class ResidualCleanupRequiredException : Exception
    {
        public ResidualCleanupRequiredException(
            string message,
            ResidualCleanupOperation cleanupOperation,
            Exception? innerException = null)
            : base(message, innerException)
        {
            CleanupOperation = cleanupOperation ??
                throw new ArgumentNullException(nameof(cleanupOperation));
        }

        public ResidualCleanupOperation CleanupOperation { get; }

        public bool UserNotified { get; set; }
    }
}
