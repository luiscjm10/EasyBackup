using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;
using Wpf = System.Windows;

[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.6.2")]
[assembly: AssemblyTitle("EasyBackup")]
[assembly: AssemblyProduct("EasyBackup")]
[assembly: AssemblyCompany("luiscjm10")]
[assembly: AssemblyCopyright("Desarrollado por luiscjm10 - github.com/luiscjm10")]
[assembly: AssemblyVersion("1.0.0.0")]

namespace RespaldoContable
{
    public class Program
    {
        public const string Title = "EasyBackup";
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        static bool portableData;   // --datos: datos aparte, sin tocar el inicio de Windows
        public static bool IsTest { get { return portableData; } }
        static Forms.NotifyIcon tray;
        static Store store;
        static Scheduler scheduler;
        static MainWindow window;
        static Wpf.Application app;

        [STAThread]
        static void Main(string[] args)
        {
            bool background = args.Contains("--segundo-plano");
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "EasyBackup");
            int at = Array.IndexOf(args, "--datos");
            if (at >= 0 && at + 1 < args.Length) { dir = Path.GetFullPath(args[at + 1]); portableData = true; }
            // Nombres anteriores, del mas reciente al mas antiguo: se conservan sus tareas.
            else foreach (string old in new[] { "RespaldoFacil", "RespaldoContable" })
                Store.Migrate(Path.Combine(Path.GetDirectoryName(dir), old), dir);

            string key = "EasyBackup-" + dir.ToLowerInvariant().GetHashCode().ToString("X8");
            bool first;
            using (var mutex = new Mutex(true, key, out first))
            using (var show = new EventWaitHandle(false, EventResetMode.AutoReset, key + "-mostrar"))
            {
                // Solo una instancia: la segunda pide a la primera que muestre la ventana.
                if (!first) { if (!background) show.Set(); return; }
                Run(dir, background, show);
                GC.KeepAlive(mutex);
            }
        }

        static void Run(string dir, bool background, EventWaitHandle show)
        {
            app = new Wpf.Application { ShutdownMode = Wpf.ShutdownMode.OnExplicitShutdown };
            app.DispatcherUnhandledException += (s, e) =>
            {
                e.Handled = true;
                Wpf.MessageBox.Show("Ocurrió un error:\n" + e.Exception.Message, Title);
            };

            store = new Store(dir);
            store.Save();
            ApplyStartup();
            scheduler = new Scheduler(store);
            window = new MainWindow(store, scheduler, ApplyStartup);
            CreateTray();
            scheduler.Notify += (title, message) =>
                app.Dispatcher.BeginInvoke(new Action(() => tray.ShowBalloonTip(8000, title, message, Forms.ToolTipIcon.Info)));
            scheduler.Start();
            AnimateTray();

            ThreadPool.RegisterWaitForSingleObject(show,
                (s, timedOut) => app.Dispatcher.BeginInvoke(new Action(window.Open)), null, -1, false);
            app.SessionEnding += (s, e) => Stop();

            if (!background) window.Open();
            if (store.LoadWarning != null) Wpf.MessageBox.Show(store.LoadWarning, Title);
            app.Run();
        }

        static bool stopped;

        static void Stop()
        {
            if (stopped) return;
            stopped = true;
            tray.Visible = false;
            tray.Dispose();
            scheduler.Dispose();
        }

        static void Exit()
        {
            if (scheduler.RunningTaskId != null && Wpf.MessageBox.Show(
                    "Hay una copia en curso. ¿Salir de todas formas?", Title,
                    Wpf.MessageBoxButton.YesNo) != Wpf.MessageBoxResult.Yes) return;
            Stop();
            app.Shutdown();
        }

        public static void ApplyStartup()
        {
            if (portableData) return;
            try
            {
                using (RegistryKey run = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (store.Config.Settings.StartWithWindows)
                        run.SetValue("EasyBackup", "\"" + Assembly.GetExecutingAssembly().Location + "\" --segundo-plano");
                    else run.DeleteValue("EasyBackup", false);
                    run.DeleteValue("RespaldoContable", false);  // nombres anteriores
                    run.DeleteValue("RespaldoFacil", false);
                }
            }
            catch (Exception ex) { Wpf.MessageBox.Show("No se pudo configurar el inicio con Windows: " + ex.Message, Title); }
        }

        static void CreateTray()
        {
            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add("Abrir", null, (s, e) => window.Open());
            var copy = new Forms.ToolStripMenuItem("Copiar ahora");
            menu.Items.Add(copy);
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add("Salir", null, (s, e) => Exit());
            copy.DropDownItems.Add("-");
            menu.Opening += (s, e) =>
            {
                copy.DropDownItems.Clear();
                System.Collections.Generic.List<BackupTask> tasks;
                lock (store.Sync) tasks = store.Config.Tasks.ToList();
                copy.Enabled = tasks.Count > 0;
                if (tasks.Count > 1)
                    copy.DropDownItems.Add("Todas las tareas", null, (a, b) => { foreach (var t in tasks) scheduler.CopyNow(t.Id); });
                foreach (BackupTask task in tasks)
                {
                    string id = task.Id;
                    copy.DropDownItems.Add(task.Name.Replace("&", "&&"), null, (a, b) => scheduler.CopyNow(id));
                }
            };
            tray = new Forms.NotifyIcon { Icon = TrayIcon(), Text = Title, ContextMenuStrip = menu, Visible = true };
            tray.DoubleClick += (s, e) => window.Open();
            tray.BalloonTipClicked += (s, e) => window.Open();
        }

        // Mientras copia, el icono lleva un distintivo con flechas que giran.
        static void AnimateTray()
        {
            Icon idle = tray.Icon;
            Icon[] frames = SyncFrames(idle);
            DateTime until = DateTime.MinValue;
            int frame = 0;
            string copying = null;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            timer.Tick += (s, e) =>
            {
                if (stopped) { timer.Stop(); return; }
                string id = scheduler.RunningTaskId;
                if (id != null)
                {
                    // Las copias muy cortas tambien se alcanzan a ver.
                    until = DateTime.UtcNow.AddSeconds(2);
                    BackupTask task;
                    lock (store.Sync) task = store.Config.Tasks.FirstOrDefault(t => t.Id == id);
                    if (task != null) copying = task.Name;
                }
                if (DateTime.UtcNow < until)
                {
                    tray.Icon = frames[frame++ % frames.Length];
                    string text = Title + " - Copiando " + copying;
                    text = text.Length > 63 ? text.Substring(0, 60) + "..." : text;  // limite de Windows
                    if (tray.Text != text) tray.Text = text;
                }
                else if (tray.Icon != idle)
                {
                    tray.Icon = idle;
                    tray.Text = Title;
                }
            };
            timer.Start();
        }

        public static Icon[] SyncFrames(Icon idle)
        {
            var frames = new Icon[8];
            using (Bitmap background = idle.ToBitmap())
                for (int i = 0; i < frames.Length; i++)
                    using (var image = new Bitmap(background.Width, background.Height))
                    {
                        using (Graphics g = Graphics.FromImage(image))
                        {
                            g.DrawImage(background, 0, 0, image.Width, image.Height);
                            DrawBadge(g, image.Width, i * 180f / frames.Length);
                        }
                        frames[i] = Icon.FromHandle(image.GetHicon());  // se crean una sola vez
                    }
            return frames;
        }

        static void DrawBadge(Graphics g, int size, float angle)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float d = size * 0.75f, corner = size - d;
            using (var fill = new SolidBrush(Color.FromArgb(22, 150, 70)))
                g.FillEllipse(fill, corner, corner, d - 0.5f, d - 0.5f);

            float center = corner + (d - 0.5f) / 2, radius = d * 0.27f;
            using (var pen = new Pen(Color.White, Math.Max(1.3f, size * 0.09f)))
                for (int half = 0; half < 2; half++)
                {
                    float start = angle + half * 180;
                    g.DrawArc(pen, center - radius, center - radius, radius * 2, radius * 2, start, 115);
                    // punta de flecha al final de cada arco
                    double end = (start + 115) * Math.PI / 180;
                    float x = center + radius * (float)Math.Cos(end), y = center + radius * (float)Math.Sin(end);
                    float tx = -(float)Math.Sin(end), ty = (float)Math.Cos(end), h = d * 0.17f;
                    g.FillPolygon(Brushes.White, new[] {
                        new PointF(x + tx * h, y + ty * h),
                        new PointF(x - ty * h * 0.8f, y + tx * h * 0.8f),
                        new PointF(x + ty * h * 0.8f, y - tx * h * 0.8f) });
                }
        }

        static Icon TrayIcon()
        {
            using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("app.ico"))
                return new Icon(stream, Forms.SystemInformation.SmallIconSize);
        }
    }
}
