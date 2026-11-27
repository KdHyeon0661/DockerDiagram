using DockerDiagram.Models;
using Xunit;

namespace DockerDiagram.Tests
{
    public sealed class SwarmPlacementConstraintTests
    {
        [Fact]
        public void PlacementConstraintsAcceptDockerSyntaxAndRejectMalformedOrDuplicateValues()
        {
            string[] valid = ["node.labels.zone==seoul", "node.role==worker", "node.hostname!=worker-3", "engine.labels.storage==ssd"];
            Assert.All(valid, constraint => Options(constraint).Validate());
            Options().Validate();

            string[] invalid = ["node.labels.zone=seoul", "node.labels.zone", "==worker"];
            Assert.All(invalid, constraint => Assert.Throws<ArgumentException>(() => Options(constraint).Validate()));
            Assert.Throws<ArgumentException>(Options("node.role==worker", "node.role==worker").Validate);
        }

        private static SwarmServicePlacementUpdateOptions Options(params string[] constraints) =>
            new()
            {
                ServiceId = "service-id",
                Version = 4,
                Constraints = constraints
            };
    }
}
