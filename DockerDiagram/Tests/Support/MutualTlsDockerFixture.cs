using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using DockerDiagram.Models;

namespace DockerDiagram.Tests;

internal sealed class MutualTlsDockerFixture : IAsyncDisposable
{
    private readonly ScenarioDirectory _files;
    private readonly X509Certificate2 _serverCertificate;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

    public ConnectionProfile Profile { get; }
    public Task ObservedPing { get; }

    public MutualTlsDockerFixture()
    {
        _files = new ScenarioDirectory();
        try
        {
            using var caKey = RSA.Create(2048);
            var caRequest = new CertificateRequest("CN=DockerDiagram Test CA", caKey,
                HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            caRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            caRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
            caRequest.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(caRequest.PublicKey, false));
            var now = DateTimeOffset.UtcNow;
            using var ca = caRequest.CreateSelfSigned(now.AddDays(-2), now.AddDays(2));

            using var serverKey = RSA.Create(2048);
            using var serverPublic = Issue(ca, serverKey, now, server: true);
            using var serverWithKey = serverPublic.CopyWithPrivateKey(serverKey);
            byte[] pfx = serverWithKey.Export(X509ContentType.Pkcs12);
            try
            {
                _serverCertificate = X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.UserKeySet);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(pfx);
            }

            using var clientKey = RSA.Create(2048);
            using var client = Issue(ca, clientKey, now, server: false);
            string clientHash = client.GetCertHashString(HashAlgorithmName.SHA256);
            string caPath = _files.Write("ca.pem", ca.ExportCertificatePem());
            string certPath = _files.Write("client.pem", client.ExportCertificatePem());
            string keyPath = _files.Write("client-key.pem", clientKey.ExportPkcs8PrivateKeyPem());
            _listener.Start();
            int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            Profile = new ConnectionProfile
            {
                Type = EndpointType.DockerContext,
                DockerEndpoint = $"tcp://127.0.0.1:{port}",
                DockerTlsEnabled = true,
                DockerTlsCaPath = caPath,
                DockerTlsCertPath = certPath,
                DockerTlsKeyPath = keyPath
            };
            ObservedPing = AcceptPingAsync(clientHash, _shutdown.Token);
        }
        catch
        {
            _listener.Stop();
            _serverCertificate?.Dispose();
            _shutdown.Dispose();
            _files.Dispose();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _shutdown.Cancel();
        try { await ObservedPing; }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
        finally
        {
            _listener.Stop();
            _shutdown.Dispose();
            _serverCertificate.Dispose();
            _files.Dispose();
        }
    }

    private async Task AcceptPingAsync(string clientHash, CancellationToken cancellationToken)
    {
        using var socket = await _listener.AcceptTcpClientAsync(cancellationToken);
        using var stream = new SslStream(socket.GetStream(),
            leaveInnerStreamOpen: false,
            (_, certificate, _, _) => certificate?.GetCertHashString(HashAlgorithmName.SHA256) == clientHash);
        await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificate = _serverCertificate,
            ClientCertificateRequired = true
        }, cancellationToken);
        Assert.True(stream.IsMutuallyAuthenticated);

        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        string[] request = (await reader.ReadLineAsync(cancellationToken) ?? "").Split(' ');
        Assert.Equal(3, request.Length);
        Assert.Contains(request[0], new[] { "GET", "HEAD" });
        Assert.EndsWith("/_ping", request[1], StringComparison.Ordinal);
        while (await reader.ReadLineAsync(cancellationToken) is { Length: > 0 }) { }

        const string headers = "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nContent-Type: text/plain\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request[0] == "GET" ? headers + "OK" : headers), cancellationToken);
    }

    private static X509Certificate2 Issue(X509Certificate2 ca, RSA key, DateTimeOffset now, bool server)
    {
        var request = new CertificateRequest(server ? "CN=127.0.0.1" : "CN=DockerDiagram Test Client",
            key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection
        {
            new Oid(server ? "1.3.6.1.5.5.7.3.1" : "1.3.6.1.5.5.7.3.2")
        }, false));
        if (server)
        {
            var san = new SubjectAlternativeNameBuilder();
            san.AddIpAddress(IPAddress.Loopback);
            request.CertificateExtensions.Add(san.Build());
        }
        return request.Create(ca, now.AddDays(-1), now.AddDays(1), RandomNumberGenerator.GetBytes(16));
    }
}
