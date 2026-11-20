using DockerDiagram.Models;

namespace DockerDiagram.ApplicationServices
{
    internal static class DiagramSynchronizationOwnership
    {
        private const string ExplicitPrefix = "explicit-runtime-id:";

        public static string CreateExplicitClaim(string runtimeResourceId) =>
            string.IsNullOrWhiteSpace(runtimeResourceId)
                ? string.Empty
                : ExplicitPrefix + runtimeResourceId.Trim();

        public static bool IsExplicitlyClaimed(
            DiagramResourceBinding binding,
            string runtimeResourceId) =>
            IsExplicitlyClaimed(binding.OwnershipLabel, runtimeResourceId);

        public static bool IsExplicitlyClaimed(
            string ownershipMarker,
            string runtimeResourceId) =>
            !string.IsNullOrWhiteSpace(runtimeResourceId) &&
            string.Equals(
                ownershipMarker,
                CreateExplicitClaim(runtimeResourceId),
                StringComparison.OrdinalIgnoreCase);
    }
}
