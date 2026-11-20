using DockerDiagram.Models;

namespace DockerDiagram.ViewModels
{
    internal static class ComposeProjectDetails
    {
        public static string GetCaption(SheetViewModel? sheet, object? selection)
        {
            if (sheet?.RuntimeKind != RuntimeKind.DockerEngine ||
                selection is not ConnectableItemViewModel item || !IsProjectResource(item))
                return string.Empty;

            string caption = GetIdentityCaption(item);
            if (caption.Length != 0)
                return caption;

            return string.IsNullOrWhiteSpace(item.ComposeProjectName)
                ? string.Empty
                : $"프로젝트 · {item.ComposeProjectName}";
        }

        private static bool IsProjectResource(ConnectableItemViewModel item) =>
            item is NodeViewModel { Type: NodeType.Container or NodeType.Volume } or
                GroupViewModel { Type: GroupType.Network };

        private static string GetIdentityCaption(ConnectableItemViewModel item)
        {
            if (string.IsNullOrWhiteSpace(item.ComposeProjectIdentity))
                return string.Empty;

            string[] parts = item.ComposeProjectIdentity.Split('\u001F', 3);
            if (parts.Length < 2 || parts[1].Length == 0)
                return string.Empty;

            string name = string.IsNullOrWhiteSpace(item.ComposeProjectName)
                ? parts[1].ToLowerInvariant()
                : item.ComposeProjectName;
            return parts[0] switch
            {
                "COMPOSE" => $"Compose 프로젝트 · {name}",
                "TEMPLATE" => $"템플릿 프로젝트 · {name}",
                _ => string.Empty
            };
        }

    }
}
