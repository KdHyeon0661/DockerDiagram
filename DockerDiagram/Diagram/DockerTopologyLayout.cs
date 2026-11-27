using System.Windows;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;

namespace DockerDiagram.Diagram
{
    internal sealed class DockerTopologyLayout(SheetViewModel sheet)
    {
        internal const double Gap = 30;
        private const double NetworkPadding = 20;
        internal const double NetworkHeader = 40;

        internal static Rect Bounds(ConnectableItemViewModel item) =>
            new(item.X, item.Y, item.Width, item.Height);

        internal static Rect NetworkBounds(Rect node) =>
            new(node.Left - NetworkPadding, node.Top - NetworkHeader,
                node.Width + NetworkPadding * 2, node.Height + NetworkHeader + NetworkPadding);

        // The two rays form a strip. Adjacent strips share their outer corner only
        // when both sides expand. Test the footprint, including objects crossing a ray.
        internal static Vector ExpansionOffset(Rect original, Rect expanded, Rect item)
        {
            bool acrossX = item.Left < original.Right && item.Right > original.Left;
            bool acrossY = item.Top < original.Bottom && item.Bottom > original.Top;
            bool left = item.Left < original.Left && expanded.Left < original.Left;
            bool right = item.Right > original.Right && expanded.Right > original.Right;
            bool above = item.Top < original.Top && expanded.Top < original.Top;
            bool below = item.Bottom > original.Bottom && expanded.Bottom > original.Bottom;

            double x = acrossY || above || below
                ? left ? expanded.Left - original.Left : right ? expanded.Right - original.Right : 0
                : 0;
            double y = acrossX || left || right
                ? above ? expanded.Top - original.Top : below ? expanded.Bottom - original.Bottom : 0
                : 0;
            return new Vector(x, y);
        }

        internal void MakeRoomBelow(NodeViewModel node, NodeViewModel? anchor, ISet<NodeViewModel> keep)
        {
            Rect location = Bounds(node);
            if (!sheet.Nodes.Any(other => !ReferenceEquals(other, node) &&
                                          !keep.Contains(other) && Overlaps(location, Bounds(other))))
                return;

            var original = new Rect(location.Left, location.Top, location.Width, 0);
            var expanded = new Rect(location.Left, location.Top, location.Width, location.Height + Gap);
            var fixedItems = new HashSet<ConnectableItemViewModel>(keep) { node };
            if (anchor != null)
                fixedItems.Add(anchor);
            foreach (GroupViewModel group in sheet.Groups.Where(group =>
                         group.ContainedNodes.Any(fixedItems.Contains)))
                fixedItems.Add(group);

            var positions = ReadPositions();
            ApplyOffsets(positions, [(original, expanded)], fixedItems);
            ApplyPositions(positions);
        }

        internal bool ArrangeNetworkMember(NodeViewModel node, bool preferSide, Point? preferred = null,
            bool allowExpansion = true)
        {
            var groups = sheet.Groups.Where(group => group.Type == GroupType.Network).ToArray();
            var wanted = groups.Where(group => group.ContainedNodes.Contains(node)).ToHashSet();
            var positions = ReadPositions();
            var origin = Bounds(node);
            Point start = preferred ?? origin.Location;
            start = Snap(start.X, start.Y);
            if (Fits(node, new Rect(start, origin.Size), positions, groups, wanted))
            {
                node.SetPosition(start.X, start.Y);
                return true;
            }
            var candidates = CandidatePoints(node, start, positions, groups, wanted);

            foreach (Point point in candidates.OrderBy(point => Distance(point, start, preferSide)))
            {
                var target = new Rect(point, origin.Size);
                if (!Fits(node, target, positions, groups, wanted))
                    continue;

                node.SetPosition(point.X, point.Y);
                return true;
            }

            if (wanted.Count == 0 && allowExpansion)
            {
                double right = positions.Values.Max(bounds => bounds.Right);
                node.SetPosition(GridCeiling(right + Gap), Math.Max(0, start.Y));
                sheet.MapWidth = Math.Max(sheet.MapWidth, node.X + node.Width + Gap);
                sheet.MapHeight = Math.Max(sheet.MapHeight, node.Y + node.Height + Gap);
                return true;
            }
            if (!allowExpansion)
                return false;

            var fixedItems = new HashSet<ConnectableItemViewModel>(wanted) { node };
            var previouslyFitting = sheet.Nodes.Where(other => !ReferenceEquals(other, node) &&
                groups.All(group => group.ContainedNodes.Contains(other)
                    ? positions[group].Contains(positions[other])
                    : !Overlaps(positions[group], positions[other]))).ToArray();

            foreach (Point point in candidates.OrderBy(point =>
                         ExpansionCost(new Rect(point, origin.Size), positions, wanted))
                     .ThenBy(point => Distance(point, start, preferSide)))
            {
                var target = new Rect(point, origin.Size);
                var padded = NetworkBounds(target);
                var trial = new Dictionary<ConnectableItemViewModel, Rect>(positions);
                var expansions = wanted.Select(group => (positions[group], Rect.Union(positions[group], padded)))
                    .Where(pair => pair.Item1 != pair.Item2).ToArray();
                ApplyOffsets(trial, expansions, fixedItems);
                foreach (GroupViewModel group in wanted)
                    trial[group] = Rect.Union(positions[group], padded);

                if (!Fits(node, target, trial, groups, wanted) ||
                    trial.Any(pair => pair.Value.Left < Math.Min(0, positions[pair.Key].Left) ||
                                      pair.Value.Top < Math.Min(0, positions[pair.Key].Top)) ||
                    previouslyFitting.Any(other => groups.Any(group => group.ContainedNodes.Contains(other)
                        ? !trial[group].Contains(trial[other])
                        : Overlaps(trial[group], trial[other]))))
                    continue;

                trial[node] = target;
                ApplyPositions(trial);
                return true;
            }

            return false;
        }

        private static double Distance(Point point, Point origin, bool preferSide) =>
            Math.Abs(point.X - origin.X) + Math.Abs(point.Y - origin.Y) * (preferSide ? 4 : 1);

        private static double ExpansionCost(
            Rect node, Dictionary<ConnectableItemViewModel, Rect> positions, HashSet<GroupViewModel> wanted)
        {
            Rect padded = NetworkBounds(node);
            return wanted.Sum(group =>
            {
                Rect before = positions[group];
                Rect after = Rect.Union(before, padded);
                return after.Width - before.Width + after.Height - before.Height;
            });
        }

        private static Point[] CandidatePoints(
            NodeViewModel node, Point start, Dictionary<ConnectableItemViewModel, Rect> positions,
            GroupViewModel[] groups, HashSet<GroupViewModel> wanted)
        {
            var x = new HashSet<double> { start.X };
            var y = new HashSet<double> { start.Y };
            Rect nearby = new Rect(start, new Size(node.Width, node.Height));
            foreach (GroupViewModel group in wanted)
                nearby.Union(positions[group]);
            nearby.Inflate(node.Width + Gap * 2, node.Height + Gap * 2);

            foreach (var pair in positions)
            {
                if (ReferenceEquals(pair.Key, node) ||
                    (pair.Key is GroupViewModel group && !groups.Contains(group)))
                    continue;

                Rect bounds = pair.Value;
                if (!nearby.IntersectsWith(bounds) && pair.Key is NodeViewModel)
                    continue;
                x.Add(bounds.Left - node.Width - Gap);
                x.Add(bounds.Right + Gap);
                y.Add(bounds.Top - node.Height - Gap);
                y.Add(bounds.Bottom + Gap);
                if (pair.Key is GroupViewModel network && wanted.Contains(network))
                {
                    x.Add(GridCeiling(bounds.Left + NetworkPadding));
                    x.Add(GridFloor(bounds.Right - node.Width - NetworkPadding));
                    y.Add(GridCeiling(bounds.Top + NetworkHeader));
                    y.Add(GridFloor(bounds.Bottom - node.Height - NetworkPadding));
                }
            }

            return (from left in x from top in y select Snap(left, top)).Distinct().ToArray();
        }

        private static Point Snap(double x, double y) =>
            new(DiagramMetrics.SnapToGrid(x), DiagramMetrics.SnapToGrid(y));

        private static double GridCeiling(double coordinate) =>
            Math.Ceiling(coordinate / DiagramMetrics.GridSize) * DiagramMetrics.GridSize;

        private static double GridFloor(double coordinate) =>
            Math.Floor(coordinate / DiagramMetrics.GridSize) * DiagramMetrics.GridSize;

        private static bool Fits(
            NodeViewModel node, Rect target, Dictionary<ConnectableItemViewModel, Rect> positions,
            GroupViewModel[] groups, HashSet<GroupViewModel> wanted)
        {
            Rect required = NetworkBounds(target);
            return target.Left >= 0 && target.Top >= 0 &&
                   groups.All(group => wanted.Contains(group)
                       ? positions[group].Contains(required)
                       : !Overlaps(positions[group], target)) &&
                   positions.All(pair => pair.Key is not NodeViewModel || ReferenceEquals(pair.Key, node) ||
                                         !Overlaps(pair.Value, target));
        }

        private static bool Overlaps(Rect first, Rect second) =>
            first.Left < second.Right && first.Right > second.Left &&
            first.Top < second.Bottom && first.Bottom > second.Top;

        private Dictionary<ConnectableItemViewModel, Rect> ReadPositions() =>
            sheet.Nodes.Cast<ConnectableItemViewModel>().Concat(sheet.Groups).ToDictionary(item => item, Bounds);

        private static void ApplyOffsets(
            Dictionary<ConnectableItemViewModel, Rect> positions, (Rect Before, Rect After)[] expansions,
            HashSet<ConnectableItemViewModel> fixedItems)
        {
            var offsets = new Dictionary<ConnectableItemViewModel, Vector>();
            foreach (var pair in positions)
            {
                if (fixedItems.Contains(pair.Key))
                    continue;
                foreach (var (before, after) in expansions)
                    Include(pair.Key, ExpansionOffset(before, after, pair.Value));
            }

            foreach (var pair in offsets.Where(pair => pair.Key is GroupViewModel).ToArray())
            {
                foreach (NodeViewModel member in ((GroupViewModel)pair.Key).GetNodesMovedWithGroup())
                {
                    if (positions.ContainsKey(member) && !fixedItems.Contains(member))
                        Include(member, pair.Value);
                }
            }

            foreach (var pair in offsets)
            {
                Rect bounds = positions[pair.Key];
                bounds.Offset(pair.Value);
                positions[pair.Key] = bounds;
            }

            void Include(ConnectableItemViewModel item, Vector offset)
            {
                if (offset == default)
                    return;
                Vector old = offsets.GetValueOrDefault(item);
                offsets[item] = new Vector(
                    Math.Abs(old.X) >= Math.Abs(offset.X) ? old.X : offset.X,
                    Math.Abs(old.Y) >= Math.Abs(offset.Y) ? old.Y : offset.Y);
            }
        }

        private void ApplyPositions(Dictionary<ConnectableItemViewModel, Rect> positions)
        {
            foreach (var pair in positions)
            {
                Rect bounds = pair.Value;
                pair.Key.SetPosition(bounds.X, bounds.Y);
                if (pair.Key is GroupViewModel)
                {
                    pair.Key.Width = bounds.Width;
                    pair.Key.Height = bounds.Height;
                }
                if (sheet.MapWidth < bounds.Right + Gap)
                    sheet.MapWidth = bounds.Right + Gap;
                if (sheet.MapHeight < bounds.Bottom + Gap)
                    sheet.MapHeight = bounds.Bottom + Gap;
            }
        }
    }
}
