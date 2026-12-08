using System.Diagnostics;
using System.Net.Sockets;

namespace StreamerHub;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Any(a => a.Equals("--apply-update", StringComparison.OrdinalIgnoreCase)))
            return UpdateService.RunApplyUpdate(args);

        Log.Init(AppPaths.BaseDir);
        var restarting = args.Any(a => a.Equals("--restart", StringComparison.OrdinalIgnoreCase));
        var port = ResolvePortHint(args);
        using var single = AcquireSingleInstance(@"Global\StreamerHub.Desktop", port, restarting);
        if (single == null)
        {
            MessageBox.Show("StreamerHub is already running.", "StreamerHub", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }

        ApplicationConfiguration.Initialize();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => Log.Error("ui: " + e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Error("crash: " + e.ExceptionObject);

        try
        {
            var host = new BackendHost();
            host.StartAsync(args).GetAwaiter().GetResult();

            using var form = new MainForm(host.Url);

            // Quit/restart requests arrive on Kestrel or worker threads.
            // Application.Exit must run on the thread that owns the form,
            // otherwise the message loop never sees it and the process hangs.
            void RequestUiExit()
            {
                try
                {
                    if (form.IsHandleCreated && !form.IsDisposed)
                        form.BeginInvoke(new Action(() => Application.Exit()));
                    else
                        Application.Exit();
                }
                catch
                {
                    try { Application.Exit(); } catch { try { Environment.Exit(0); } catch { } }
                }
            }

            void RestartAndExit()
            {
                try
                {
                    var exe = Environment.ProcessPath;
                    if (string.IsNullOrEmpty(exe))
                    {
                        Log.Warn("restart: cannot locate own exe");
                        RequestUiExit();
                        return;
                    }
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = exe,
                        Arguments = "--restart",
                        UseShellExecute = true,
                        WorkingDirectory = AppPaths.BaseDir,
                    });
                }
                catch (Exception ex)
                {
                    Log.Warn("restart launch failed: " + ex.Message);
                }
                _ = Task.Run(async () =>
                {
                    await Task.Delay(300);
                    RequestUiExit();
                });
            }

            host.QuitRequested += RequestUiExit;
            host.RestartRequested += RestartAndExit;

            Application.Run(form);
            host.StopAsync().GetAwaiter().GetResult();
            host.DisposeAsync().AsTask().GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception ex)
        {
            Log.Error("startup: " + ex);
            MessageBox.Show(
                "StreamerHub failed to start.\n\n" + ex.Message,
                "StreamerHub",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            return 1;
        }
    }

    static int ResolvePortHint(string[] args)
    {
        var portArg = args.FirstOrDefault(a => a.StartsWith("--port=", StringComparison.OrdinalIgnoreCase));
        if (portArg != null && int.TryParse(portArg.Split('=')[1], out var parsedPort)) return Math.Clamp(parsedPort, 1024, 65535);
        try
        {
            var cfg = AppConfig.Load();
            return Math.Clamp(cfg.Port, 1024, 65535);
        }
        catch
        {
            return 51324;
        }
    }

    static Mutex? AcquireSingleInstance(string name, int port, bool forceTakeover)
    {
        var m = new Mutex(true, name, out var createdNew);
        if (createdNew) return m;
        m.Dispose();
        if (PortAlive(port) && !forceTakeover)
        {
            Log.Info("another StreamerHub instance is already running; exiting this instance");
            return null;
        }
        Log.Info("old StreamerHub instance not responding; waiting for it to exit...");
        try { using var ex = Mutex.OpenExisting(name); ex.WaitOne(TimeSpan.FromSeconds(15)); }
        catch { }
        var m2 = new Mutex(true, name, out var created2);
        if (created2) return m2;
        m2.Dispose();
        Log.Warn("old StreamerHub instance stuck; stopping it and taking over");
        foreach (var p in Process.GetProcessesByName("StreamerHub"))
        {
            if (p.Id == Environment.ProcessId) continue;
            bool sameDir;
            try
            {
                var file = p.MainModule?.FileName;
                sameDir = file != null && SameDir(Path.GetDirectoryName(file));
            }
            catch
            {
                // Cannot read the module path: leave this process alone.
                sameDir = false;
            }
            if (!sameDir)
            {
                try { p.Dispose(); } catch { }
                continue;
            }
            try { if (!p.WaitForExit(2000)) p.Kill(); } catch { }
            try { p.Dispose(); } catch { }
        }
        var m3 = new Mutex(true, name, out var created3);
        if (created3) return m3;
        m3.Dispose();
        return null;
    }

    static bool SameDir(string? dir)
    {
        if (string.IsNullOrEmpty(dir)) return false;
        try
        {
            var a = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
            var b = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppPaths.BaseDir));
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    static bool PortAlive(int port)
    {
        try
        {
            using var c = new TcpClient();
            var t = c.ConnectAsync("127.0.0.1", port);
            if (!t.Wait(TimeSpan.FromMilliseconds(600))) return false;
            return c.Connected;
        }
        catch { return false; }
    }
}
