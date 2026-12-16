using System.Diagnostics;
using System.Text;
using DockerDiagram.Common;
using DockerDiagram.Models;
using Newtonsoft.Json.Linq;

namespace DockerDiagram.Infrastructure;

public partial class DockerApiService
{
    private sealed record KubernetesTarget(string Context, string Server, string Namespace);

    private readonly SemaphoreSlim _kubernetesTargetGate = new(1, 1);
    private KubernetesTarget? _verifiedKubernetesTarget;

    internal static async Task<ConnectionProfile> ReadCurrentKubernetesProfileAsync()
    {
        KubernetesTarget target = await ReadConfiguredKubernetesTargetAsync(null, CancellationToken.None);
        return new ConnectionProfile
        {
            Name = $"Kubernetes · {target.Context}",
            RuntimeKind = RuntimeKind.Kubernetes,
            KubernetesContextName = target.Context,
            KubernetesServer = target.Server,
            KubernetesNamespace = target.Namespace
        };
    }

    private static async Task<KubernetesTarget> ReadConfiguredKubernetesTargetAsync(
        string? context, CancellationToken cancellationToken)
    {
        string[] args = ["config", "view", "--minify", "-o", "json"];
        if (context != null)
            args = [$"--context={context}", .. args];
        JObject config = JObject.Parse(await RunKubectlProcessAsync(args, null, cancellationToken));
        string contextName = config["current-context"]?.Value<string>() ?? "";
        string server = config["clusters"]?.First?["cluster"]?["server"]?.Value<string>() ?? "";
        string ns = config["contexts"]?.First?["context"]?["namespace"]?.Value<string>() ?? "default";
        if (string.IsNullOrWhiteSpace(contextName) || !IsKubernetesIdentifier(ns) ||
            !Uri.TryCreate(server, UriKind.Absolute, out Uri? uri) ||
            uri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new InvalidOperationException("kubectl 컨텍스트 또는 API 서버 정보가 올바르지 않습니다.");
        }

        return new KubernetesTarget(contextName, uri.AbsoluteUri.TrimEnd('/'), ns);
    }

    private KubernetesTarget GetKubernetesTarget()
    {
        if (CurrentProfile.RequiresRuntimeAttachment || !CurrentProfile.HasKubernetesTarget)
            throw new InvalidOperationException("이 Kubernetes 워크스페이스에 연결할 컨텍스트를 먼저 선택하세요.");

        return new KubernetesTarget(CurrentProfile.KubernetesContextName!, CurrentProfile.KubernetesServer!,
            CurrentProfile.KubernetesNamespace ?? "default");
    }

    private async Task<KubernetesTarget> VerifyKubernetesTargetAsync(CancellationToken token, bool recheck = false)
    {
        KubernetesTarget target = GetKubernetesTarget();
        if (!recheck && _verifiedKubernetesTarget == target)
            return target;

        await _kubernetesTargetGate.WaitAsync(token);
        try
        {
            if (recheck || _verifiedKubernetesTarget != target)
            {
                KubernetesTarget configured = await ReadConfiguredKubernetesTargetAsync(target.Context, token);
                if (configured != target)
                {
                    _verifiedKubernetesTarget = null;
                    throw new InvalidOperationException($"'{target.Context}'의 API 서버 또는 namespace가 변경되었습니다. 현재 컨텍스트를 새 워크스페이스에서 여세요.");
                }

                _verifiedKubernetesTarget = target;
            }
            return target;
        }
        finally { _kubernetesTargetGate.Release(); }
    }

    private static string[] TargetArguments(KubernetesTarget target, string[] args) =>
        [$"--context={target.Context}", $"--server={target.Server}", .. args];

    private void OpenKubectlConsole(params string[] args)
    {
        KubernetesTarget target = GetKubernetesTarget();
        if (_verifiedKubernetesTarget != target)
            throw new InvalidOperationException("Kubernetes 연결을 먼저 새로 고치세요.");

        using var process = Process.Start(CreateKubectlStartInfo(TargetArguments(target, args), redirect: false))
            ?? throw new InvalidOperationException("kubectl 프로세스를 시작할 수 없습니다.");
    }

    private Task<string> RunKubectlAsync(params string[] args) => RunKubectlAsync(CancellationToken.None, args);

    private async Task<string> RunKubectlAsync(CancellationToken token, params string[] args)
    {
        bool writesCluster = args[0] is "apply" or "delete" or "scale" or "rollout" or "patch";
        KubernetesTarget target = await VerifyKubernetesTargetAsync(token, recheck: writesCluster);
        return await RunKubectlProcessAsync(TargetArguments(target, args), null, token);
    }

    private static ProcessStartInfo CreateKubectlStartInfo(string[] args, bool redirect)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "kubectl",
            RedirectStandardOutput = redirect,
            RedirectStandardError = redirect,
            UseShellExecute = false,
            CreateNoWindow = redirect
        };
        foreach (string arg in args)
            startInfo.ArgumentList.Add(arg);
        return startInfo;
    }

    private static async Task<string> RunKubectlProcessAsync(string[] args, string? input, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(SwarmOperationTiming.RuntimeQueryTimeout);
        var startInfo = CreateKubectlStartInfo(args, redirect: true);
        startInfo.RedirectStandardInput = input != null;
        if (input != null)
            startInfo.StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        startInfo.StandardOutputEncoding = Encoding.UTF8;
        startInfo.StandardErrorEncoding = Encoding.UTF8;
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("kubectl 프로세스를 시작할 수 없습니다.");
        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
        Task<string> stderrTask = process.StandardError.ReadToEndAsync(timeout.Token);

        try
        {
            if (input != null)
            {
                try { await process.StandardInput.WriteAsync(input.AsMemory(), timeout.Token); }
                catch (System.IO.IOException) when (process.HasExited) { }
                finally { process.StandardInput.Close(); }
            }
            await process.WaitForExitAsync(timeout.Token);
            await Task.WhenAll(stdoutTask, stderrTask);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) { AppLog.Warning("취소된 kubectl 프로세스 종료 실패", ex); }

            token.ThrowIfCancellationRequested();
            throw new TimeoutException("kubectl 명령이 60초 안에 완료되지 않아 중단했습니다.");
        }

        if (process.ExitCode != 0)
        {
            string stderr = await stderrTask;
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(stderr)
                ? $"kubectl failed with exit code {process.ExitCode}."
                : stderr.Trim());
        }

        return await stdoutTask;
    }
}
