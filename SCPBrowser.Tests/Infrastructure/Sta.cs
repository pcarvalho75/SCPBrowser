using System.Collections.Concurrent;
using System.Reflection;
using System.Windows;
using System.Windows.Threading;

namespace SCPBrowser.Tests.Infrastructure;

/// <summary>
/// Runs test code on one shared STA thread that owns a WPF dispatcher and the SCPBrowser application object, so that
/// tests can create and lay out the app's windows and controls. WPF objects belong to the thread that created them, and
/// there is one <see cref="Application"/> per process, so every test that touches WPF goes through this class:
/// <code>
/// var count = Sta.Run(() => { var control = new SomeControl(); ...; return control.Items.Count; });
/// await Sta.RunAsync(async () => { await control.LoadAsync(); });
/// </code>
/// The application is created once, with the resources of App.xaml (styles, brushes), and opens no main window. Its
/// crash dialogs are detached: in a test run nobody can close a message box, so an exception that escapes to the
/// dispatcher is recorded instead and fails the next call of <see cref="Run(Action)"/>, <see cref="WaitForIdle"/> or
/// <see cref="RunAsync(Func{Task})"/>.
/// </summary>
public static class Sta
{
    private static readonly Lazy<Dispatcher> SharedDispatcher = new(Start, LazyThreadSafetyMode.ExecutionAndPublication);
    private static readonly ConcurrentQueue<Exception> EscapedExceptions = new();

    /// <summary>The dispatcher of the shared STA thread.</summary>
    public static Dispatcher Dispatcher => SharedDispatcher.Value;

    /// <summary>Runs <paramref name="action"/> on the STA thread and waits for it; its exception reaches the caller.</summary>
    public static void Run(Action action)
    {
        Dispatcher.Invoke(action);
        ThrowEscapedExceptions();
    }

    /// <summary>Runs <paramref name="func"/> on the STA thread and returns its result; its exception reaches the caller.</summary>
    public static T Run<T>(Func<T> func)
    {
        T result = Dispatcher.Invoke(func);
        ThrowEscapedExceptions();
        return result;
    }

    /// <summary>
    /// Runs an asynchronous body on the STA thread. Its awaits resume on that thread, as they do in the app.
    /// </summary>
    public static async Task RunAsync(Func<Task> func)
    {
        await Dispatcher.InvokeAsync(func).Task.Unwrap().ConfigureAwait(false);
        ThrowEscapedExceptions();
    }

    /// <summary>Asynchronous form of <see cref="Run{T}(Func{T})"/>.</summary>
    public static async Task<T> RunAsync<T>(Func<Task<T>> func)
    {
        T result = await Dispatcher.InvokeAsync(func).Task.Unwrap().ConfigureAwait(false);
        ThrowEscapedExceptions();
        return result;
    }

    /// <summary>
    /// Waits until the dispatcher has processed everything queued at a higher priority than idle (bindings, layout,
    /// render, posted callbacks). Call it from the test thread, not from inside <see cref="Run(Action)"/>.
    /// </summary>
    public static void WaitForIdle()
    {
        Dispatcher.Invoke(static () => { }, DispatcherPriority.ApplicationIdle);
        ThrowEscapedExceptions();
    }

    private static void ThrowEscapedExceptions()
    {
        var escaped = new List<Exception>();
        while (EscapedExceptions.TryDequeue(out Exception? ex)) escaped.Add(ex);
        if (escaped.Count > 0)
        {
            throw new AggregateException(
                "An exception escaped to the WPF dispatcher (it may come from work an earlier test left queued).", escaped);
        }
    }

    private static Dispatcher Start()
    {
        var ready = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            Dispatcher dispatcher;
            try
            {
                dispatcher = Dispatcher.CurrentDispatcher;
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
                CreateApplication();
            }
            catch (Exception ex)
            {
                ready.SetException(ex);
                return;
            }

            ready.SetResult(dispatcher);
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Name = "SCPBrowser.Tests STA thread";
        thread.Start();
        return ready.Task.GetAwaiter().GetResult();
    }

    private static void CreateApplication()
    {
        if (Application.Current != null)
            throw new InvalidOperationException("A WPF Application already exists in the test process; create WPF objects through Sta only.");

        // The constructor initialises SQLite, attaches the crash dialogs and queues the start-up of the application on
        // this dispatcher. That start-up opens the window named by StartupUri, so it is run here, before
        // InitializeComponent sets StartupUri while loading the resources of App.xaml: no window opens.
        var app = new App();
        DetachCrashDialogs(app);
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        Dispatcher.CurrentDispatcher.Invoke(static () => { }, DispatcherPriority.Background);
        app.InitializeComponent();
        app.DispatcherUnhandledException += (_, e) =>
        {
            EscapedExceptions.Enqueue(e.Exception);
            e.Handled = true;
        };
    }

    /// <summary>
    /// The application answers an unhandled exception with a message box. Nobody is there to close it in a test run,
    /// so the run would hang; both handlers are removed here and the exception is reported to the test instead.
    /// </summary>
    private static void DetachCrashDialogs(App app)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        Type type = typeof(App);

        MethodInfo onDispatcher = type.GetMethod("OnDispatcherUnhandledException", flags)
            ?? throw new InvalidOperationException("App.OnDispatcherUnhandledException not found; update Sta.DetachCrashDialogs.");
        app.DispatcherUnhandledException -= (DispatcherUnhandledExceptionEventHandler)Delegate.CreateDelegate(
            typeof(DispatcherUnhandledExceptionEventHandler), app, onDispatcher);

        MethodInfo onDomain = type.GetMethod("OnAppDomainUnhandledException", flags)
            ?? throw new InvalidOperationException("App.OnAppDomainUnhandledException not found; update Sta.DetachCrashDialogs.");
        AppDomain.CurrentDomain.UnhandledException -= (UnhandledExceptionEventHandler)Delegate.CreateDelegate(
            typeof(UnhandledExceptionEventHandler), app, onDomain);
    }
}
