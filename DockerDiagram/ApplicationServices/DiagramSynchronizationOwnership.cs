using DockerDiagram.Models;

namespace DockerDiagram.ApplicationServices
{
    internal static class DiagramSynchronizationOwnership
    {
        private const string ExplicitPrefix = "explicit-runtime-id:";

        public static bool HasManagedIdentity(
            IDictionary<string, string>? labels,
            string sheetId,
            string bindingId) =>
            TryGetLabel(labels, "com.dockerdiagram.sheet", out string managedSheetId) &&
            TryGetLabel(labels, "com.dockerdiagram.binding", out string managedBindingId) &&
            string.Equals(managedSheetId, sheetId, StringComparison.Ordinal) &&
            string.Equals(managedBindingId, bindingId, StringComparison.Ordinal);

        private static bool TryGetLabel(
            IDictionary<string, string>? labels,
            string key,
            out string value)
        {
            if (labels != null)
            {
                if (labels.TryGetValue(key, out string? direct))
                {
                    value = direct ?? string.Empty;
                    return true;
                }
                foreach ((string candidateKey, string candidateValue) in labels)
                {
                    if (!string.Equals(candidateKey, key, StringComparison.OrdinalIgnoreCase))
                        continue;
                    value = candidateValue ?? string.Empty;
                    return true;
                }
            }

            value = string.Empty;
            return false;
        }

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
