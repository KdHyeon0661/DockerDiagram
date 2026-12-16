using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using DockerDiagram.Common;
using DockerDiagram.Contracts;
using DockerDiagram.Models;

namespace DockerDiagram.Infrastructure
{
    public static partial class SshTunnelManager
    {
        public const string DefaultRemoteDockerSocketPath = ConnectionProfile.DefaultRemoteDockerSocketPath;
        private static readonly ConcurrentDictionary<ConnectionKey, TunnelSlot> ActiveTunnels = new();
        private static readonly CancellationTokenSource Shutdown = new();
        private static readonly object PortLock = new();
        private static readonly HashSet<int> AssignedPorts = [];
        private static readonly string TrustedHostDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DockerDiagram", "ssh-known-hosts");
        private static int _closing;

        static SshTunnelManager()
        {
            AppDomain.CurrentDomain.ProcessExit += (_, _) => CloseAllTunnels();
        }

        internal sealed class TunnelLease : IDisposable
        {
            private Action? _release;
            private readonly Tunnel _tunnel;

            internal TunnelLease(Tunnel tunnel, Action release)
            {
                _tunnel = tunnel;
                _release = release;
            }

            internal int LocalPort => _tunnel.LocalPort;
            internal bool IsAlive => Volatile.Read(ref _release) != null && IsProcessAlive(_tunnel.Process);
            internal string RecentError => _tunnel.RecentError;

            public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
        }

        internal sealed class Tunnel(Process process, int localPort)
        {
            internal Process Process { get; } = process;
            internal int LocalPort { get; } = localPort;
            internal int ReferenceCount { get; set; }
            internal volatile string RecentError = string.Empty;
        }

        private readonly record struct ConnectionKey(string Host, int Port, string User, string KeyPath,
            string SocketPath, string? ConfigPath, string TrustDirectory);

        private sealed class UnknownHostKeyException(string fingerprint) : Exception
        {
            internal string Fingerprint { get; } = fingerprint;
        }

        private sealed class TunnelSlot
        {
            internal SemaphoreSlim Gate { get; } = new(1, 1);
            internal Tunnel? Current { get; set; }
        }

        internal static async Task<TunnelLease> GetOrStartTunnelAsync(
            string host, int port, string user, string keyPath, string? remoteSocketPath,
            IDialogService dialogs, CancellationToken cancellationToken = default, string? sshConfigFile = null,
            string? trustedHostDirectory = null)
        {
            keyPath = ConnectionProfile.NormalizeSshKeyPath(keyPath);
            ValidateDestination(host, port, user);
            if (!File.Exists(keyPath))
                throw new ArgumentException("SSH 개인 키 파일을 찾을 수 없습니다.", nameof(keyPath));
            ArgumentNullException.ThrowIfNull(dialogs);

            string socketPath = NormalizeRemoteDockerSocketPath(remoteSocketPath);
            string trustDirectory = Path.GetFullPath(trustedHostDirectory ?? TrustedHostDirectory);
            var key = new ConnectionKey(host.ToUpperInvariant(), port, user, keyPath.ToUpperInvariant(), socketPath,
                sshConfigFile == null ? null : Path.GetFullPath(sshConfigFile).ToUpperInvariant(),
                trustDirectory.ToUpperInvariant());
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Shutdown.Token);
            CancellationToken token = linked.Token;

            while (true)
            {
                token.ThrowIfCancellationRequested();
                TunnelSlot slot = ActiveTunnels.GetOrAdd(key, _ => new TunnelSlot());
                await slot.Gate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    if (!ActiveTunnels.TryGetValue(key, out TunnelSlot? currentSlot) || !ReferenceEquals(slot, currentSlot))
                        continue;

                    token.ThrowIfCancellationRequested();
                    if (slot.Current is { } previous && !IsProcessAlive(previous.Process))
                    {
                        slot.Current = null;
                        StopAndDispose(previous.Process);
                    }

                    slot.Current ??= await StartTunnelAsync(host, port, user, keyPath, socketPath, dialogs,
                        sshConfigFile, trustDirectory, token).ConfigureAwait(false);
                    Tunnel tunnel = slot.Current;
                    if (token.IsCancellationRequested)
                    {
                        if (tunnel.ReferenceCount == 0)
                        {
                            slot.Current = null;
                            StopAndDispose(tunnel.Process);
                        }
                        token.ThrowIfCancellationRequested();
                    }

                    tunnel.ReferenceCount++;
                    return new TunnelLease(tunnel, () => _ = ReleaseAsync(key, slot, tunnel));
                }
                catch
                {
                    if (slot.Current == null)
                        ActiveTunnels.TryRemove(new KeyValuePair<ConnectionKey, TunnelSlot>(key, slot));
                    throw;
                }
                finally
                {
                    slot.Gate.Release();
                }
            }
        }

        private static async Task ReleaseAsync(ConnectionKey key, TunnelSlot slot, Tunnel tunnel)
        {
            await slot.Gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!ReferenceEquals(slot.Current, tunnel) || --tunnel.ReferenceCount > 0)
                    return;

                slot.Current = null;
                ActiveTunnels.TryRemove(new KeyValuePair<ConnectionKey, TunnelSlot>(key, slot));
                StopAndDispose(tunnel.Process);
            }
            finally
            {
                slot.Gate.Release();
            }
        }

        public static void CloseAllTunnels()
        {
            if (Interlocked.Exchange(ref _closing, 1) != 0)
                return;

            Shutdown.Cancel();
            foreach ((ConnectionKey key, TunnelSlot slot) in ActiveTunnels.ToArray())
            {
                slot.Gate.Wait();
                try
                {
                    ActiveTunnels.TryRemove(new KeyValuePair<ConnectionKey, TunnelSlot>(key, slot));
                    if (slot.Current is { } tunnel)
                    {
                        slot.Current = null;
                        StopAndDispose(tunnel.Process);
                    }
                }
                finally
                {
                    slot.Gate.Release();
                }
            }
        }

        internal static async Task<(string Host, int Port, string User)> ResolveContextTargetAsync(
            Uri endpoint, CancellationToken cancellationToken, string? sshConfigFile = null)
        {
            string host = endpoint.IdnHost;
            string? user = string.IsNullOrEmpty(endpoint.UserInfo) ? null : Uri.UnescapeDataString(endpoint.UserInfo);
            int? port = endpoint.Port == -1 ? null : endpoint.Port;
            ValidateDestination(host, port, user);
            if (port is int explicitPort && user != null)
                return (host, explicitPort, user);

            ProcessStartInfo startInfo = CreateStartInfo(sshConfigFile);
            startInfo.RedirectStandardOutput = true;
            startInfo.ArgumentList.Add("-G");
            AddDestination(startInfo.ArgumentList, host, port, user);

            using Process process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("OpenSSH 설정을 조회할 수 없습니다.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                Task<string> output = process.StandardOutput.ReadToEndAsync(timeout.Token);
                Task<string> errors = process.StandardError.ReadToEndAsync(timeout.Token);
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                string configuration = await output.ConfigureAwait(false);
                string detail = await errors.ConfigureAwait(false);
                if (process.ExitCode != 0)
                    throw new InvalidOperationException($"OpenSSH 설정을 조회할 수 없습니다.\n{detail.Trim()}");

                foreach (string entry in configuration.Split('\n', StringSplitOptions.TrimEntries))
                {
                    if (user == null && entry.StartsWith("user ", StringComparison.Ordinal))
                        user = entry[5..];
                    if (port == null && entry.StartsWith("port ", StringComparison.Ordinal) &&
                        int.TryParse(entry.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out int configuredPort))
                        port = configuredPort;
                }
                if (user == null || port == null)
                    throw new InvalidOperationException("OpenSSH 설정에서 사용자 또는 포트를 확인할 수 없습니다.");
                ValidateDestination(host, port, user);
                return (host, port.Value, user);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("OpenSSH 설정 조회 시간이 초과되었습니다.");
            }
            finally
            {
                StopProcess(process);
            }
        }

        public static string NormalizeRemoteDockerSocketPath(string? remoteDockerSocketPath)
        {
            string socketPath = string.IsNullOrWhiteSpace(remoteDockerSocketPath)
                ? DefaultRemoteDockerSocketPath
                : remoteDockerSocketPath.Trim();

            if (!socketPath.StartsWith('/'))
                throw new ArgumentException("원격 Docker 소켓 경로는 /로 시작하는 절대 경로여야 합니다.");
            if (socketPath.IndexOfAny(['\r', '\n', '\0', ':']) >= 0)
                throw new ArgumentException("원격 Docker 소켓 경로에 사용할 수 없는 문자가 포함되어 있습니다.");

            return socketPath;
        }

        internal static IReadOnlyList<string> BuildOpenSshArguments(
            string host, int port, string user, string keyPath, string socketPath, int localPort)
        {
            List<string> arguments =
            [
                "-i", keyPath,
                "-N", "-T",
                "-o", "LogLevel=DEBUG1",
                "-o", "FingerprintHash=sha256",
                "-o", "BatchMode=yes",
                "-o", "StrictHostKeyChecking=yes",
                "-o", "IdentitiesOnly=yes",
                "-o", "PreferredAuthentications=publickey",
                "-o", "ControlPath=none",
                "-o", "ForkAfterAuthentication=no",
                "-o", "PermitLocalCommand=no",
                "-o", "GatewayPorts=no",
                "-o", "ExitOnForwardFailure=yes",
                "-o", "ConnectTimeout=10",
                "-o", "ServerAliveInterval=15",
                "-o", "ServerAliveCountMax=2",
                "-L", $"127.0.0.1:{localPort}:{socketPath}"
            ];
            AddDestination(arguments, host, port, user);
            return arguments;
        }

        private static void AddDestination(IList<string> arguments, string host, int? port, string? user)
        {
            if (port is int value)
            {
                arguments.Add("-p");
                arguments.Add(value.ToString(CultureInfo.InvariantCulture));
            }
            if (user != null)
            {
                arguments.Add("-l");
                arguments.Add(user);
            }
            arguments.Add("--");
            arguments.Add(host);
        }

        private static async Task<Tunnel> StartTunnelAsync(string host, int port, string user, string keyPath,
            string socketPath, IDialogService dialogs, string? config, string trustedHostDirectory,
            CancellationToken cancellationToken)
        {
            try
            {
                return await OpenTunnelAsync(host, port, user, keyPath, socketPath, config, null, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (UnknownHostKeyException unknown)
            {
                string hostId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{host.ToUpperInvariant()}:{port}")));
                string trustedHostFile = Path.Combine(trustedHostDirectory, hostId);
                if (!File.Exists(trustedHostFile))
                {
                    await TrustHostAsync(host, port, user, config, unknown.Fingerprint, trustedHostFile,
                        dialogs, cancellationToken).ConfigureAwait(false);
                }

                try
                {
                    return await OpenTunnelAsync(host, port, user, keyPath, socketPath, config, trustedHostFile, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (UnknownHostKeyException)
                {
                    throw new InvalidOperationException("저장된 호스트 키와 접속 대상이 일치하지 않습니다. SSH 설정을 확인해 주세요.");
                }
            }
        }

        private static async Task TrustHostAsync(string host, int port, string user, string? config,
            string fingerprint, string trustedHostFile, IDialogService dialogs, CancellationToken cancellationToken)
        {
            string candidateFile = Path.GetTempFileName();
            try
            {
                // 개인 키 인증 전에 OpenSSH가 실제로 받은 공개 호스트 키를 임시 파일에서 확인합니다.
                ProcessStartInfo startInfo = CreateStartInfo(config);
                string[] probeOptions =
                [
                    "-N", "-T",
                    "-o", "BatchMode=yes",
                    "-o", "PreferredAuthentications=none",
                    "-o", "PubkeyAuthentication=no",
                    "-o", "ControlPath=none",
                    "-o", "ClearAllForwardings=yes",
                    "-o", "StrictHostKeyChecking=accept-new",
                    "-o", "UpdateHostKeys=no",
                    "-o", "CheckHostIP=no",
                    "-o", "ConnectTimeout=10",
                    "-o", KnownHostsOption(candidateFile)
                ];
                foreach (string option in probeOptions)
                    startInfo.ArgumentList.Add(option);
                AddDestination(startInfo.ArgumentList, host, port, user);

                using Process probe = Process.Start(startInfo)
                    ?? throw new InvalidOperationException("OpenSSH 호스트 키를 확인할 수 없습니다.");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(12));
                try
                {
                    var diagnostics = probe.StandardError.ReadToEndAsync(timeout.Token);
                    await probe.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                    await diagnostics.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException("SSH 호스트 키 확인 시간이 초과되었습니다.");
                }
                finally
                {
                    StopProcess(probe);
                }

                string entry = (await File.ReadAllTextAsync(candidateFile, cancellationToken).ConfigureAwait(false)).Trim();
                string[] parts = entry.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (entry.IndexOfAny(['\r', '\n']) >= 0 || parts.Length != 3 ||
                    !MatchesFingerprint(parts[2], fingerprint))
                {
                    throw new InvalidOperationException("SSH 호스트 키를 확인하지 못했거나 확인 중 키가 바뀌었습니다.");
                }

                bool trusted = await dialogs.InvokeOnUiThreadAsync(() =>
                    dialogs.ShowHostKeyConfirm($"{host}:{port}", $"{parts[1]} {fingerprint}"))
                    .WaitAsync(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (!trusted)
                    throw new InvalidOperationException("사용자가 SSH 호스트 키를 신뢰하지 않았습니다.");

                Directory.CreateDirectory(Path.GetDirectoryName(trustedHostFile)!);
                string newEntry = $"{trustedHostFile}.{Guid.NewGuid():N}.tmp";
                try
                {
                    await File.WriteAllTextAsync(newEntry, entry + "\n", cancellationToken).ConfigureAwait(false);
                    File.Move(newEntry, trustedHostFile);
                }
                catch (IOException) when (File.Exists(trustedHostFile))
                {
                    // 다른 연결이 먼저 저장했으면 이번 연결도 OpenSSH의 엄격한 키 확인을 거칩니다.
                }
                finally
                {
                    File.Delete(newEntry);
                }
            }
            finally
            {
                File.Delete(candidateFile);
            }
        }

        private static bool MatchesFingerprint(string key, string fingerprint)
        {
            try
            {
                string hash = Convert.ToBase64String(SHA256.HashData(Convert.FromBase64String(key))).TrimEnd('=');
                return string.Equals($"SHA256:{hash}", fingerprint, StringComparison.Ordinal);
            }
            catch (FormatException)
            {
                return false;
            }
        }

        private static string KnownHostsOption(string path) => $"UserKnownHostsFile=\"{path.Replace('\\', '/')}\"";

        private static async Task<Tunnel> OpenTunnelAsync(string host, int port, string user, string keyPath,
            string socketPath, string? config, string? trustedHostFile, CancellationToken cancellationToken)
        {
            int localPort = GetUnusedPort();
            ProcessStartInfo startInfo = CreateStartInfo(config);
            if (trustedHostFile != null)
            {
                startInfo.ArgumentList.Add("-o");
                startInfo.ArgumentList.Add(KnownHostsOption(trustedHostFile));
                startInfo.ArgumentList.Add("-o");
                startInfo.ArgumentList.Add("UpdateHostKeys=no");
            }
            foreach (string argument in BuildOpenSshArguments(host, port, user, keyPath, socketPath, localPort))
                startInfo.ArgumentList.Add(argument);

            Process process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("SSH 프로세스를 시작할 수 없습니다.");
            var tunnel = new Tunnel(process, localPort);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(25));
            _ = MonitorSshAsync(tunnel, ready, keyPath);
            try
            {
                await ready.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
                if (!IsProcessAlive(process))
                    throw new InvalidOperationException(BuildSshFailureMessage(tunnel.RecentError));
                return tunnel;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                StopAndDispose(process);
                throw new TimeoutException($"SSH 인증 및 포트 연결 시간이 초과되었습니다.\n{tunnel.RecentError}");
            }
            catch
            {
                StopAndDispose(process);
                throw;
            }
        }

        private static async Task MonitorSshAsync(Tunnel tunnel, TaskCompletionSource ready, string keyPath)
        {
            bool selectedKeyAccepted = false;
            bool authenticated = false;
            string? hostFingerprint = null;
            try
            {
                while (await tunnel.Process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
                {
                    if (!line.StartsWith("debug", StringComparison.Ordinal))
                    {
                        string recent = $"{tunnel.RecentError}\n{line}".Trim();
                        tunnel.RecentError = recent.Length > 4096 ? recent[^4096..] : recent;
                    }

                    if (ready.Task.IsCompleted)
                        continue;

                    Match accepted = AcceptedKeyPattern().Match(line);
                    if (accepted.Success)
                    {
                        string acceptedPath = accepted.Groups["path"].Value;
                        selectedKeyAccepted =
                            string.Equals(ConnectionProfile.NormalizeSshKeyPath(acceptedPath), keyPath, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(ConnectionProfile.NormalizeSshKeyPath(acceptedPath), keyPath + "-cert.pub", StringComparison.OrdinalIgnoreCase);
                    }
                    else if ((line.StartsWith("Authenticated to ", StringComparison.Ordinal) &&
                        line.EndsWith("using \"publickey\".", StringComparison.Ordinal)) ||
                        line == "debug1: Authentication succeeded (publickey).")
                    {
                        authenticated = true;
                    }
                    else if (line == "debug1: Entering interactive session." && authenticated)
                    {
                        if (selectedKeyAccepted)
                            ready.TrySetResult();
                        else
                            ready.TrySetException(new InvalidOperationException(
                                "SSH 서버가 선택한 키를 사용해 인증하지 않았습니다. 선택한 개인 키와 서버의 등록된 공개 키를 확인해 주세요."));
                    }
                    else if (line.StartsWith("debug1: Server host key: ", StringComparison.Ordinal))
                    {
                        int fingerprintStart = line.LastIndexOf(" SHA256:", StringComparison.Ordinal);
                        if (fingerprintStart >= 0)
                            hostFingerprint = line[(fingerprintStart + 1)..];
                    }
                    else if (hostFingerprint != null && line.StartsWith("No ", StringComparison.Ordinal) &&
                        line.EndsWith("and you have requested strict checking.", StringComparison.Ordinal))
                    {
                        ready.TrySetException(new UnknownHostKeyException(hostFingerprint));
                    }
                }

                ready.TrySetException(new InvalidOperationException(BuildSshFailureMessage(tunnel.RecentError)));
            }
            catch (Exception ex)
            {
                if (!ready.TrySetException(ex) && IsProcessAlive(tunnel.Process))
                    AppLog.Warning("실행 중인 SSH 터널의 오류 스트림 감시가 중단되었습니다.", ex);
            }
        }

        [GeneratedRegex(@"^debug1: Server accepts key: (?<path>.+) [^ ]+ SHA256:[^ ]+(?: .*)?$", RegexOptions.CultureInvariant)]
        private static partial Regex AcceptedKeyPattern();

        private static ProcessStartInfo CreateStartInfo(string? config)
        {
            var startInfo = new ProcessStartInfo("ssh")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardError = true
            };
            if (config != null)
            {
                startInfo.ArgumentList.Add("-F");
                startInfo.ArgumentList.Add(config);
            }
            return startInfo;
        }

        private static bool IsProcessAlive(Process process)
        {
            try { return !process.HasExited; }
            catch (InvalidOperationException) { return false; }
        }

        private static void StopAndDispose(Process process)
        {
            try { StopProcess(process); }
            catch (Exception ex) { AppLog.Warning("SSH 프로세스 종료 실패", ex); }
            finally { process.Dispose(); }
        }

        private static void StopProcess(Process process)
        {
            if (!IsProcessAlive(process)) return;
            try
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(2000);
            }
            catch (InvalidOperationException) when (!IsProcessAlive(process)) { }
        }

        private static void ValidateDestination(string host, int? port, string? user)
        {
            if (!IsValidDestinationPart(host) && !IPAddress.TryParse(host, out _))
                throw new ArgumentException("SSH 호스트 형식이 올바르지 않습니다.", nameof(host));
            if (port is < 1 or > 65535)
                throw new ArgumentOutOfRangeException(nameof(port), "SSH 포트는 1~65535 사이여야 합니다.");
            if (user != null && !IsValidDestinationPart(user))
                throw new ArgumentException("SSH 사용자 이름 형식이 올바르지 않습니다.", nameof(user));
        }

        private static bool IsValidDestinationPart(string value) =>
            !string.IsNullOrWhiteSpace(value) && !value.StartsWith('-') && !value.Any(char.IsWhiteSpace) &&
            value.IndexOfAny(['\0', '@', '/', '\\', ':']) < 0;

        private static int GetUnusedPort()
        {
            lock (PortLock)
            {
                // 이전 Docker 클라이언트가 살아 있어도 다른 터널로 요청이 가지 않게 합니다.
                for (int port = 23750; port <= 65535; port++)
                {
                    if (AssignedPorts.Contains(port))
                        continue;
                    try
                    {
                        using var listener = new TcpListener(IPAddress.Loopback, port);
                        listener.Server.ExclusiveAddressUse = true;
                        listener.Start();
                        AssignedPorts.Add(port);
                        return port;
                    }
                    catch (SocketException) { }
                }
            }

            throw new InvalidOperationException("SSH 터널에 사용할 수 있는 로컬 포트가 없습니다.");
        }

        private static string BuildSshFailureMessage(string detail) =>
            string.IsNullOrWhiteSpace(detail)
                ? "SSH 연결이 종료되었습니다. 호스트, 포트 및 키 파일을 확인해 주세요."
                : $"SSH 연결을 시작할 수 없습니다.\n{detail}";
    }
}
