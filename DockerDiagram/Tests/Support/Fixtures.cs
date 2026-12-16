using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Threading;
using DockerDiagram.Contracts;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;
using DockerDiagram.ApplicationServices;

namespace DockerDiagram.Tests;

internal sealed class ScenarioDirectory : IDisposable
{
    public string Root { get; } = Directory.CreateTempSubdirectory("dockerdiagram-tests-").FullName;
    public string PathFor(string name) => Path.Combine(Root, name);
    public string Write(string name, string contents)
    {
        string path = PathFor(name);
        File.WriteAllText(path, contents);
        return path;
    }

    public void Dispose() => Directory.Delete(Root, recursive: true);
}

internal static class TestAccess
{
    internal static T Call<T>(Type type, string name, object? instance, params object?[] args)
    {
        var method = type.GetMethod(name, BindingFlags.Public | BindingFlags.NonPublic |
            (instance is null ? BindingFlags.Static : BindingFlags.Instance))
            ?? throw new MissingMethodException(type.FullName, name);
        try
        {
            return (T)method.Invoke(instance, args)!;
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    private static readonly Lazy<Task<Dispatcher>> WpfDispatcher = new(StartWpfDispatcher);

    private static Task<Dispatcher> StartWpfDispatcher()
    {
        var ready = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                application.Resources.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri(
                        "pack://application:,,,/DockerDiagram;component/Views/Themes/DialogTheme.xaml",
                        UriKind.Absolute)
                });
                ready.SetResult(Dispatcher.CurrentDispatcher);
                Dispatcher.Run();
            }
            catch (Exception error)
            {
                ready.TrySetException(error);
            }
        }) { IsBackground = true, Name = "DockerDiagram WPF tests" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return ready.Task;
    }

    internal static async Task OnStaAsync(Func<Task> action)
    {
        Dispatcher dispatcher = await WpfDispatcher.Value.WaitAsync(TimeSpan.FromSeconds(10));
        await dispatcher.InvokeAsync(action).Task.Unwrap().WaitAsync(TimeSpan.FromSeconds(15));
    }

    internal static Task OnStaAsync(Action action) => OnStaAsync(() =>
    {
        action();
        return Task.CompletedTask;
    });
}

internal sealed class TestSheet : IDisposable
{
    public IDockerService Engine { get; }
    public IDialogService Dialogs { get; }
    public SheetViewModel Sheet { get; }

    public TestSheet(RuntimeKind runtime = RuntimeKind.DockerEngine,
        Func<MethodInfo, object?[], object?>? engine = null,
        Func<MethodInfo, object?[], object?>? dialogs = null)
    {
        Engine = TestDouble.Create<IDockerService>(engine);
        Dialogs = TestDouble.Create<IDialogService>(dialogs);
        Sheet = new SheetViewModel("Test sheet", new ConnectionProfile { RuntimeKind = runtime }, Engine, Dialogs);
    }

    public NodeViewModel Container(string name, double x = 0, double y = 0)
    {
        var node = DiagramNodeFactory.CreateContainer(Engine, Engine, Dialogs);
        node.Name = name;
        node.X = x;
        node.Y = y;
        Sheet.Nodes.Add(node);
        return node;
    }

    public GroupViewModel Group(string name, double x = 0, double y = 0,
        double width = 400, double height = 300, GroupType kind = GroupType.General)
    {
        var group = new GroupViewModel(x, y, width, height, Engine, Dialogs, name, kind);
        Sheet.AddGroup(group);
        return group;
    }

    public void Dispose() => Sheet.Dispose();
}

internal sealed class TestProject : IDisposable
{
    private readonly DockerServiceFactory _factory;

    public TestProject(IDockerService? engine = null, IDialogService? dialogs = null,
        Func<ConnectionProfile, IDockerService>? createConnection = null)
    {
        Engine = engine ?? TestDouble.Create<IDockerService>();
        Dialogs = dialogs ?? TestDouble.Create<IDialogService>();
        _factory = new DockerServiceFactory(createConnection ?? (_ => TestDouble.Create<IDockerService>()));
        Editor = new MainViewModel(Engine, Dialogs, _factory, startRuntimeSync: false);
    }

    public IDockerService Engine { get; }
    public IDialogService Dialogs { get; }
    public MainViewModel Editor { get; }
    public SheetViewModel ActiveSheet => Assert.IsType<SheetViewModel>(Editor.ActiveSheet);
    public Task<DiagramSaveResult> SaveAsync(string path) =>
        FileService.QuickSaveWithResultAsync(Editor, path, rememberPath: false);
    public Task<bool> OpenAsync(string path) =>
        FileService.LoadDiagramFromPathAsync(Editor, path, Engine, Engine, Engine, Dialogs);

    public void Dispose()
    {
        Editor.Dispose();
        _factory.Dispose();
    }
}

public class TestDouble : DispatchProxy
{
    private Func<MethodInfo, object?[], object?>? _respond;

    internal static T Create<T>(Func<MethodInfo, object?[], object?>? respond = null) where T : class
    {
        var proxy = Create<T, TestDouble>();
        ((TestDouble)(object)proxy)._respond = respond;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var method = targetMethod ?? throw new ArgumentNullException(nameof(targetMethod));
        if (method.Name == nameof(IDisposable.Dispose)) return null;
        return _respond is { } respond
            ? respond(method, args ?? [])
            : throw new InvalidOperationException($"Unexpected call: {method.Name}");
    }
}
