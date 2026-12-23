using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace RespaldoContable
{
    public class Job
    {
        public string TaskId;
        public string Reason;
        public string OtherFolder;   // copia unica a otro disco; no cambia el estado de la tarea
    }

    public static class Schedule
    {
        public static bool IsDue(BackupTask task, DateTime nowLocal)
        {
            if (!task.Scheduled) return false;
            DateTime mark = new DateTime(task.ScheduleMark, DateTimeKind.Utc);
            if (!task.Daily)
                return nowLocal.ToUniversalTime() - mark >= TimeSpan.FromHours(Math.Max(1, task.IntervalHours));

            DateTime last;
            if (!Occurrence(task, nowLocal, -1, out last)) return false;
            return last.ToUniversalTime() > mark;
        }

        public static string Next(BackupTask task, DateTime nowLocal)
        {
            if (!task.Scheduled) return null;
            DateTime next;
            if (!task.Daily)
                next = new DateTime(task.ScheduleMark, DateTimeKind.Utc).ToLocalTime().AddHours(Math.Max(1, task.IntervalHours));
            else if (!Occurrence(task, nowLocal, 1, out next)) return null;
            return next <= nowLocal ? "ahora" : next.ToString("ddd d MMM, h:mm tt", Text.Culture);
        }

        // direction -1: la ultima hora programada ya pasada; 1: la siguiente.
        static bool Occurrence(BackupTask task, DateTime now, int direction, out DateTime when)
        {
            for (int i = 0; i <= 7; i++)
            {
                DateTime candidate = now.Date.AddDays(i * direction).AddHours(task.Hour).AddMinutes(task.Minute);
                if (!task.Days.Contains((int)candidate.DayOfWeek)) continue;
                if (direction < 0 ? candidate <= now : candidate > now) { when = candidate; return true; }
            }
            when = now;
            return false;
        }
    }

    public static class Text
    {
        public static readonly System.Globalization.CultureInfo Culture = System.Globalization.CultureInfo.GetCultureInfo("es-CO");

        public static string When(long utcTicks)
        {
            if (utcTicks == 0) return "nunca";
            DateTime local = new DateTime(utcTicks, DateTimeKind.Utc).ToLocalTime();
            string hour = local.ToString("h:mm tt", Culture);
            if (local.Date == DateTime.Today) return "hoy, " + hour;
            if (local.Date == DateTime.Today.AddDays(-1)) return "ayer, " + hour;
            return local.ToString("d MMM yyyy", Culture) + ", " + hour;
        }

        public static string Size(long bytes)
        {
            if (bytes >= 1L << 30) return (bytes / (double)(1L << 30)).ToString("0.0", Culture) + " GB";
            if (bytes >= 1L << 20) return (bytes / (double)(1L << 20)).ToString("0.0", Culture) + " MB";
            return Math.Ceiling(bytes / 1024.0).ToString("0", Culture) + " KB";
        }
    }

    public class Scheduler : IDisposable
    {
        class Watch
        {
            public List<FileSystemWatcher> Watchers = new List<FileSystemWatcher>();
            public HashSet<string> Paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public DateTime? Changed;
            public DateTime NextReview = DateTime.UtcNow;
        }

        class Retry
        {
            public DateTime After;
            public int Failures;
        }

        readonly Store store;
        readonly object sync = new object();
        readonly List<Job> queue = new List<Job>();
        readonly Dictionary<string, Watch> watches = new Dictionary<string, Watch>();
        readonly Dictionary<string, Retry> retries = new Dictionary<string, Retry>();
        readonly Dictionary<string, DateTime> notified = new Dictionary<string, DateTime>();
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        Thread worker;
        Timer timer;
        volatile bool stopping;
        Job running;
        volatile bool stopRunning;

        readonly Dictionary<string, CopyProgress> progress = new Dictionary<string, CopyProgress>();
        string runningProgressId;
        CopyProgress runningProgress;

        // El avance de la copia en curso de una tarea, o el de su ultima copia con archivos.
        public CopyProgress ProgressOf(string taskId)
        {
            lock (sync)
            {
                if (runningProgressId == taskId) return runningProgress;
                CopyProgress last;
                return progress.TryGetValue(taskId, out last) ? last : null;
            }
        }
        public event Action Changed = delegate { };
        public event Action<string, string> Notify = delegate { };

        public Scheduler(Store store) { this.store = store; }

        public void Start()
        {
            worker = new Thread(Work) { IsBackground = true, Priority = ThreadPriority.BelowNormal };
            worker.Start();
            timer = new Timer(s => Tick(), null, 1000, 3000);
        }

        public string RunningTaskId
        {
            get { lock (sync) return running == null ? null : running.TaskId; }
        }

        public bool IsQueued(string taskId)
        {
            lock (sync) return queue.Any(j => j.TaskId == taskId);
        }

        public void CopyNow(string taskId)
        {
            Enqueue(new Job { TaskId = taskId, Reason = "Manual" });
        }

        public void CopyToOther(string taskId, string folder)
        {
            Enqueue(new Job { TaskId = taskId, Reason = "Copia en otro disco", OtherFolder = folder });
        }

        // Detiene la copia en curso o en cola de una tarea (al pausar o eliminar).
        public void Stop(string taskId)
        {
            lock (sync)
            {
                queue.RemoveAll(j => j.TaskId == taskId);
                if (running != null && running.TaskId == taskId) stopRunning = true;
            }
            Changed();
        }

        // Se llama despues de editar, pausar o eliminar tareas.
        public void Forget(string taskId)
        {
            lock (sync)
            {
                retries.Remove(taskId);
                queue.RemoveAll(j => j.TaskId == taskId);
                Watch watch;
                if (watches.TryGetValue(taskId, out watch))
                {
                    Close(watch);
                    watches.Remove(taskId);
                }
            }
        }

        void Enqueue(Job job)
        {
            lock (sync)
            {
                if (queue.Any(j => j.TaskId == job.TaskId && j.OtherFolder == job.OtherFolder)) return;
                queue.Add(job);
            }
            wake.Set();
            Changed();
        }

        static void Close(Watch watch)
        {
            foreach (FileSystemWatcher w in watch.Watchers) w.Dispose();
            watch.Watchers.Clear();
            watch.Paths.Clear();
        }

        void UpdateWatchers(BackupTask task, Watch watch)
        {
            foreach (SourceFolder source in task.Sources)
            {
                if (watch.Paths.Contains(source.Path) || !Directory.Exists(source.Path)) continue;
                try
                {
                    var w = new FileSystemWatcher(source.Path)
                    {
                        IncludeSubdirectories = true,
                        InternalBufferSize = 64 * 1024,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
                    };
                    FileSystemEventHandler changed = (s, e) => watch.Changed = DateTime.UtcNow;
                    w.Changed += changed;
                    w.Created += changed;
                    w.Deleted += changed;
                    w.Renamed += (s, e) => watch.Changed = DateTime.UtcNow;
                    string path = source.Path;
                    w.Error += (s, e) =>
                    {
                        // Se perdieron avisos: revisar todo y volver a crear el vigilante.
                        watch.Changed = DateTime.UtcNow;
                        lock (sync) { watch.Paths.Remove(path); watch.Watchers.Remove((FileSystemWatcher)s); }
                        ((FileSystemWatcher)s).Dispose();
                    };
                    w.EnableRaisingEvents = true;
                    watch.Watchers.Add(w);
                    watch.Paths.Add(source.Path);
                }
                catch (Exception) { }  // la revision periodica cubre esta carpeta
            }
        }

        void Tick()
        {
            if (stopping || !Monitor.TryEnter(timer)) return;
            try
            {
                List<BackupTask> tasks;
                Settings settings;
                lock (store.Sync)
                {
                    tasks = Store.Clone(store.Config.Tasks);
                    settings = Store.Clone(store.Config.Settings);
                }
                DateTime now = DateTime.UtcNow;
                bool dirty = false;

                foreach (BackupTask task in tasks)
                {
                    if (task.Paused) continue;  // Forget() ya se llamo al pausar

                    if (Schedule.IsDue(task, DateTime.Now))
                    {
                        lock (store.Sync)
                        {
                            BackupTask live = store.Find(task.Id);
                            if (live != null) { live.ScheduleMark = now.Ticks; live.Pending = true; dirty = true; }
                        }
                        lock (sync) retries.Remove(task.Id);
                        Enqueue(new Job { TaskId = task.Id, Reason = "Programada" });
                    }

                    if (task.Auto)
                    {
                        string reason = null;
                        lock (sync)
                        {
                            Watch watch;
                            if (!watches.TryGetValue(task.Id, out watch)) watches[task.Id] = watch = new Watch();
                            UpdateWatchers(task, watch);
                            if (watch.Changed != null && now - watch.Changed.Value >= TimeSpan.FromSeconds(settings.QuietSeconds))
                            {
                                watch.Changed = null;
                                reason = "Cambio detectado";
                            }
                            else if (now >= watch.NextReview) reason = "Revisión automática";
                            if (reason != null) watch.NextReview = now.AddMinutes(Math.Max(1, settings.ReviewMinutes));
                        }
                        if (reason != null) Enqueue(new Job { TaskId = task.Id, Reason = reason });
                    }

                    // Pendientes: se hacen cuando el disco vuelve o pasa el tiempo de reintento.
                    if (task.Pending && RunningTaskId != task.Id && !IsQueued(task.Id))
                    {
                        bool ready;
                        lock (sync)
                        {
                            Retry retry;
                            ready = !retries.TryGetValue(task.Id, out retry) || now >= retry.After;
                        }
                        if (ready && Volumes.Resolve(task.Dest) != null)
                            Enqueue(new Job { TaskId = task.Id, Reason = "Pendiente" });
                    }

                    long reference = task.LastSuccess != 0 ? task.LastSuccess : task.Since;
                    if (settings.WarnDays > 0 && now - new DateTime(reference, DateTimeKind.Utc) > TimeSpan.FromDays(settings.WarnDays))
                        Warn(task.Id + "-atraso", settings, task.Name,
                            "Hace más de " + settings.WarnDays + " días que no hay una copia completa.");
                }
                if (dirty) store.Save();
            }
            catch (Exception ex) { Log("Error interno", ex.Message); }
            finally { Monitor.Exit(timer); }
        }

        void Warn(string key, Settings settings, string title, string message)
        {
            if (!settings.Notifications) return;
            lock (sync)
            {
                DateTime last;
                if (notified.TryGetValue(key, out last) && DateTime.UtcNow - last < TimeSpan.FromHours(20)) return;
                notified[key] = DateTime.UtcNow;
            }
            Notify(title, message);
        }

        void Log(string task, string summary)
        {
            store.AddHistory(new HistoryEntry { Time = DateTime.UtcNow.Ticks, Task = task, Reason = "", Summary = summary });
        }

        void Work()
        {
            while (!stopping)
            {
                Job job = null;
                lock (sync)
                {
                    if (queue.Count > 0) { job = queue[0]; queue.RemoveAt(0); running = job; stopRunning = false; }
                }
                if (job == null) { wake.WaitOne(); continue; }

                try { Execute(job); }
                catch (Exception ex) { Log("Error interno", ex.Message); }
                finally
                {
                    lock (sync) running = null;
                    Changed();
                }
            }
        }

        public RunResult Execute(Job job)
        {
            BackupTask task;
            Settings settings;
            lock (store.Sync)
            {
                BackupTask live = store.Find(job.TaskId);
                if (live == null) return null;
                // Una tarea pausada solo copia si se pide a mano.
                if (live.Paused && job.Reason != "Manual" && job.OtherFolder == null) return null;
                task = Store.Clone(live);
                settings = Store.Clone(store.Config.Settings);
            }

            bool other = job.OtherFolder != null;
            string dest = other
                ? (Directory.Exists(job.OtherFolder) ? job.OtherFolder : null)
                : Volumes.Resolve(task.Dest);

            var engine = new BackupEngine
            {
                KeepVersions = settings.KeepVersions,
                KeepDailyDays = settings.KeepDailyDays,
                KeepDeletedDays = settings.KeepDeletedDays,
                Cancelled = () => stopping || stopRunning
            };
            // Se anota antes de copiar: si se va la luz o se reinicia el PC, se reanuda al encender.
            if (!other && dest != null)
                lock (store.Sync)
                {
                    BackupTask live = store.Find(job.TaskId);
                    if (live != null) { live.Pending = true; store.Save(); }
                }
            lock (sync) { runningProgressId = task.Id; runningProgress = engine.Status; }
            Changed();
            RunResult result;
            try { result = engine.Run(task, dest); }
            finally
            {
                // Una revision sin novedades no borra el detalle de la copia anterior.
                lock (sync)
                {
                    if (engine.Status.HasLog) progress[task.Id] = engine.Status;
                    runningProgressId = null;
                    runningProgress = null;
                }
            }

            bool repeatedProblem = false;
            if (!other)
            {
                lock (store.Sync)
                {
                    BackupTask live = store.Find(job.TaskId);
                    // Si entretanto cambiaron el disco, este resultado ya no describe a la tarea.
                    if (live != null && live.Dest.Describe() == task.Dest.Describe())
                    {
                        repeatedProblem = result.Changes == 0 && live.LastMessage == result.Summary();
                        live.LastMessage = result.Summary();
                        live.Pending = result.Status != RunStatus.Ok;
                        if (result.Status == RunStatus.Ok) live.LastSuccess = DateTime.UtcNow.Ticks;
                        if (result.Status != RunStatus.NoDisk && !string.IsNullOrEmpty(dest)) live.Dest.LastPath = dest;
                        store.Save();
                    }
                }
                lock (sync)
                {
                    if (result.Status == RunStatus.Ok || result.Status == RunStatus.NoDisk || result.Status == RunStatus.Cancelled)
                        retries.Remove(job.TaskId);
                    else
                    {
                        Retry retry;
                        if (!retries.TryGetValue(job.TaskId, out retry)) retries[job.TaskId] = retry = new Retry();
                        retry.Failures++;
                        retry.After = DateTime.UtcNow.AddMinutes(Math.Min(30, 1 << Math.Min(5, retry.Failures - 1)));
                    }
                }
            }

            // Las revisiones sin novedad no llenan el historial.
            bool manual = other || job.Reason == "Manual";
            if (manual || result.Changes > 0 || (result.Status != RunStatus.Ok && !repeatedProblem))
            {
                var details = result.Problems.Take(50).Concat(result.CopiedFiles).ToList();
                if (other) details.Insert(0, "Destino: " + job.OtherFolder);
                string summary = result.Summary() + (result.Bytes > 0 ? " (" + Text.Size(result.Bytes) + ")" : "");
                store.AddHistory(new HistoryEntry { Time = DateTime.UtcNow.Ticks, Task = task.Name, Reason = job.Reason, Summary = summary, Details = details });
            }

            if (result.Status == RunStatus.DiskFull)
                Warn(task.Id + "-lleno", settings, task.Name, "El disco de destino está lleno.");
            else if (result.Status == RunStatus.Error)
                Warn(task.Id + "-error", settings, task.Name, result.Summary() + ". Revise el historial.");
            else if (manual && settings.Notifications && result.Status != RunStatus.Cancelled)
                Notify(task.Name, result.Summary());
            return result;
        }

        public void Dispose()
        {
            stopping = true;
            if (timer != null) timer.Dispose();
            wake.Set();
            // La copia en curso se cancela y borra su temporal antes de salir.
            if (worker != null) worker.Join(10000);
            lock (sync) foreach (Watch w in watches.Values) Close(w);
        }
    }
}
