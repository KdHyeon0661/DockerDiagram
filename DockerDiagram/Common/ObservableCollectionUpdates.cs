using System.Collections.ObjectModel;

namespace DockerDiagram.Common
{
    internal static class ObservableCollectionUpdates
    {
        public static bool Update<T>(
            ObservableCollection<T> current,
            IReadOnlyList<T> desired,
            Func<T, T, bool>? equals = null)
        {
            equals ??= EqualityComparer<T>.Default.Equals;
            int prefix = 0;
            int sharedCount = Math.Min(current.Count, desired.Count);
            while (prefix < sharedCount && equals(current[prefix], desired[prefix]))
                prefix++;
            if (prefix == current.Count && prefix == desired.Count) return false;

            int oldEnd = current.Count;
            int newEnd = desired.Count;
            while (oldEnd > prefix && newEnd > prefix && equals(current[oldEnd - 1], desired[newEnd - 1]))
            {
                oldEnd--;
                newEnd--;
            }

            int overlap = Math.Min(oldEnd, newEnd);
            for (int index = prefix; index < overlap; index++)
                if (!equals(current[index], desired[index])) current[index] = desired[index];
            for (int index = oldEnd - 1; index >= newEnd; index--)
                current.RemoveAt(index);
            for (int index = oldEnd; index < newEnd; index++)
                current.Insert(index, desired[index]);

            return true;
        }
    }
}
