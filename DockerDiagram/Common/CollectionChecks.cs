namespace DockerDiagram.Common
{
    internal static class CollectionChecks
    {
        public static bool HasDuplicates<T>(IEnumerable<T> values, IEqualityComparer<T>? comparer = null)
        {
            var seen = new HashSet<T>(comparer);
            foreach (T value in values)
                if (!seen.Add(value)) return true;

            return false;
        }
    }
}
