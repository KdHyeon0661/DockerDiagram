using DockerDiagram.Infrastructure;

namespace DockerDiagram.Tests;

public sealed class DockerContextServiceTests
{
    [Fact]
    public void ParseContextInspectMapsTlsContextAndKeepsPlainLocalContextUnencrypted()
    {
        const string tlsJson = """
            [
              {
                "Name": "production",
                "Endpoints": {
                  "docker": {
                    "Host": "tcp://docker.example.test:2376",
                    "SkipTLSVerify": false
                  }
                },
                "TLSMaterial": {
                  "docker": ["ca.pem", "cert.pem", "key.pem"]
                },
                "Storage": {
                  "TLSPath": "C:\\docker-contexts\\production"
                }
              }
            ]
            """;
        const string localJson = """
            [{"Name":"default","Endpoints":{"docker":{"Host":"npipe:////./pipe/docker_engine","SkipTLSVerify":false}},"TLSMaterial":{},"Storage":{}}]
            """;

        var tls = DockerContextService.ParseContextInspect(tlsJson);
        var local = DockerContextService.ParseContextInspect(localJson);

        Assert.Equal("production", tls.Name);
        Assert.Equal("tcp://docker.example.test:2376", tls.DockerEndpoint);
        Assert.True(tls.TlsEnabled);
        Assert.False(tls.TlsSkipVerify);
        Assert.Equal(3, tls.TlsFiles.Count);
        Assert.Equal("C:\\docker-contexts\\production", tls.TlsPath);
        Assert.False(local.TlsEnabled);
        Assert.Empty(local.TlsFiles);
    }
}
