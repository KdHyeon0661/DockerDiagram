using DockerDiagram.ApplicationServices;
using DockerDiagram.Contracts;
using DockerDiagram.Models;

namespace DockerDiagram.ViewModels
{
    public partial class NodeViewModel
    {
        /// <summary>
        /// Applies diagram topology and bound Swarm Secret/Config references.
        /// Payload data is never read from or written to the diagram model.
        /// </summary>
        public async Task<bool> ApplySwarmDiagramTopologyWithReferencesAsync()
        {
            return await ApplySwarmDiagramTopologyAsync();
        }

        private List<(ConnectorViewModel Connector, NodeViewModel Resource)> ResolveReferencedResources(
            IEnumerable<ConnectorViewModel> connectors,
            RelationType relationType,
            RuntimeResourceKind expectedKind)
        {
            return connectors
                .Where(connector => connector.RelationType == relationType)
                .Select(connector => (
                    Connector: connector,
                    Resource: (ReferenceEquals(connector.Source, this) ? connector.Target : connector.Source) as NodeViewModel))
                .Where(reference => reference.Resource?.ResourceKind == expectedKind)
                .Select(reference => (reference.Connector, reference.Resource!))
                .ToList();
        }

        private static SwarmServiceResourceReferenceOptions ToResourceReference(
            (ConnectorViewModel Connector, NodeViewModel Resource) reference) =>
            reference.Connector.GetSwarmResourceReferenceOptions(
                reference.Resource.ContainerId,
                reference.Resource.Name);
    }
}
