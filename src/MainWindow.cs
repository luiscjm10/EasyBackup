using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;

namespace RespaldoContable
{
    public class TaskRow
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Modes { get; set; }
        public string Destination { get; set; }
        public string State { get; set; }
        public override string ToString() { return Name + ", " + State; }
    }

    public class HistoryRow
    {
        public string Date { get; set; }
        public string Task { get; set; }
        public string Reason { get; set; }
        public string Summary { get; set; }
        public List<string> Details;
        public override string ToString() { return Date + ", " + Task + ", " + Summary; }
    }

    public class MainWindow
    {
        class Card
        {
            public TextBlock Title, Status, Info, Disk, ProgressText, CurrentFile;
            public ProgressBar Bar;
            public Button Now, Pause;
            public Expander Detail;
            public ListBox Files;
            public CopyProgress Shown;
            public int LogRead;
        }

        readonly Store store;
        readonly Scheduler scheduler;
        readonly Action applyStartup;
        readonly Dictionary<string, Card> cards = new Dictionary<string, Card>();
        readonly DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        readonly DispatcherTimer progressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        Window window;
        string taskSignature = "", historySignature = "";

        public MainWindow(Store store, Scheduler scheduler, Action applyStartup)
        {
            this.store = store;
            this.scheduler = scheduler;
            this.applyStartup = applyStartup;
            timer.Tick += (s, e) => Refresh();
            progressTimer.Tick += (s, e) => RefreshProgress();
        }

        static Window Load(string name)
        {
            using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
                return (Window)XamlReader.Load(stream);
        }

        static T Get<T>(Window w, string name) where T : class
        {
            return (T)w.FindName(name);
        }

        static void Click(Window w, string name, Action action)
        {
            Get<Button>(w, name).Click += (s, e) => action();
        }

        public void Open()
        {
            if (window == null)
            {
                Build();
                window.Show();
                timer.Start();
                progressTimer.Start();
            }
            if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
            window.Activate();
            Refresh();

            // La primera vez que se abre la ventana despues de instalar.
            if (!store.Config.Settings.WelcomeShown)
            {
                lock (store.Sync)
                {
                    store.Config.Settings.WelcomeShown = true;
                    store.Save();
                }
                window.Dispatcher.BeginInvoke(new Action(ShowWelcome));
            }
        }

        static System.Windows.Media.Imaging.BitmapSource AppIcon(int size)
        {
            using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("app.ico"))
            {
                var decoder = System.Windows.Media.Imaging.BitmapDecoder.Create(stream,
                    System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
                return decoder.Frames.OrderBy(f => Math.Abs(f.PixelWidth - size)).First();
            }
        }

        void ShowWelcome()
        {
            if (window == null) return;
            Window welcome = Load("Welcome.xaml");
            welcome.Owner = window;
            welcome.Icon = AppIcon(32);
            Get<Image>(welcome, "Logo").Source = AppIcon(256);
            Click(welcome, "Start", welcome.Close);
            welcome.ShowDialog();
        }

        void Build()
        {
            window = Load("Main.xaml");
            window.Icon = AppIcon(32);
            if (Program.IsTest) window.Title = "PRUEBA (no usar) - " + window.Title;
            Get<Image>(window, "Logo").Source = AppIcon(256);
            Get<TextBlock>(window, "Version").Text = "Versión " + Assembly.GetExecutingAssembly().GetName().Version.ToString(2);
            window.AddHandler(System.Windows.Documents.Hyperlink.RequestNavigateEvent,
                new System.Windows.Navigation.RequestNavigateEventHandler((s, e) =>
                {
                    System.Diagnostics.Process.Start(e.Uri.AbsoluteUri);
                    e.Handled = true;
                }));
            Click(window, "ShowWelcome", ShowWelcome);
            cards.Clear();
            taskSignature = historySignature = "";
            // Al cerrar queda solo el icono junto al reloj.
            window.Closed += (s, e) => { window = null; timer.Stop(); progressTimer.Stop(); };

            Click(window, "NewTask", () => Edit(null));
            Click(window, "EditTask", () => { var ids = Selected(); if (ids.Count == 1) Edit(ids[0]); else Say("Seleccione una tarea."); });
            Click(window, "PauseTask", Pause);
            Click(window, "ChangeDisk", ChangeDisk);
            Click(window, "DeleteTask", Delete);
            Click(window, "SaveSettings", SaveSettings);
            Get<ListView>(window, "TaskList").MouseDoubleClick += (s, e) => { var ids = Selected(); if (ids.Count == 1) Edit(ids[0]); };
            var history = Get<ListView>(window, "HistoryList");
            history.SelectionChanged += (s, e) =>
            {
                var row = history.SelectedItem as HistoryRow;
                Get<TextBox>(window, "HistoryDetail").Text =
                    row == null || row.Details == null ? "" : string.Join(Environment.NewLine, row.Details);
            };

            Settings settings = store.Config.Settings;
            Get<CheckBox>(window, "StartWithWindows").IsChecked = settings.StartWithWindows;
            Get<CheckBox>(window, "Notifications").IsChecked = settings.Notifications;
            Get<TextBox>(window, "KeepVersions").Text = settings.KeepVersions.ToString();
            Get<TextBox>(window, "KeepDailyDays").Text = settings.KeepDailyDays.ToString();
            Get<TextBox>(window, "KeepDeletedDays").Text = settings.KeepDeletedDays.ToString();
            Get<TextBox>(window, "WarnDays").Text = settings.WarnDays.ToString();
            Get<TextBox>(window, "ReviewMinutes").Text = settings.ReviewMinutes.ToString();
        }

        // owner: la ventana que debe quedar bloqueada mientras el aviso está abierto.
        void Say(string text, Window owner = null)
        {
            MessageBox.Show(owner ?? window, text, Program.Title);
        }

        bool Ask(string text, Window owner = null)
        {
            return MessageBox.Show(owner ?? window, text, Program.Title, MessageBoxButton.YesNo) == MessageBoxResult.Yes;
        }

        List<BackupTask> Tasks()
        {
            lock (store.Sync) return Store.Clone(store.Config.Tasks);
        }

        List<string> Selected()
        {
            return Get<ListView>(window, "TaskList").SelectedItems.Cast<TaskRow>().Select(r => r.Id).ToList();
        }

        static string Modes(BackupTask t)
        {
            var modes = new List<string>();
            if (t.Auto) modes.Add("Automático");
            if (t.Scheduled)
                modes.Add(t.Daily ? "Diario " + DateTime.Today.AddHours(t.Hour).AddMinutes(t.Minute).ToString("h:mm tt", Text.Culture)
                    : "Cada " + t.IntervalHours + " h");
            return modes.Count == 0 ? "Manual" : string.Join(" + ", modes);
        }

        string State(BackupTask t)
        {
            if (scheduler.RunningTaskId == t.Id) return "Copiando";
            if (scheduler.IsQueued(t.Id)) return "En cola";
            if (t.Paused) return "Pausada";
            if (t.Pending) return "Pendiente";
            return t.LastSuccess == 0 ? "Sin copias" : "Al día";
        }

        static SolidColorBrush Brush(string color)
        {
            return (SolidColorBrush)new BrushConverter().ConvertFromString(color);
        }

        void Refresh()
        {
            if (window == null) return;
            List<BackupTask> tasks = Tasks();

            var rows = tasks.Select(t => new TaskRow
            {
                Id = t.Id,
                Name = t.Name,
                Modes = Modes(t),
                Destination = t.Dest.Describe(),
                State = State(t)
            }).ToList();
            string signature = string.Join("|", rows.Select(r => r.Id + r.Name + r.Modes + r.Destination + r.State));
            if (signature != taskSignature)
            {
                taskSignature = signature;
                var list = Get<ListView>(window, "TaskList");
                var selected = new HashSet<string>(Selected());
                list.ItemsSource = rows;
                foreach (TaskRow row in rows.Where(r => selected.Contains(r.Id))) list.SelectedItems.Add(row);
            }

            RefreshCards(tasks);
            RefreshBanner(tasks);
            RefreshHistory();
        }

        void RefreshBanner(List<BackupTask> tasks)
        {
            var banner = Get<Border>(window, "Banner");
            var text = Get<TextBlock>(window, "BannerText");
            var active = tasks.Where(t => !t.Paused).ToList();
            string message, color;
            if (tasks.Count == 0) { message = "Cree la primera tarea en la pestaña Tareas."; color = "#E3E8F0"; }
            else if (scheduler.RunningTaskId != null) { message = "Copiando…"; color = "#D6E6FB"; }
            else if (active.Any(t => t.Pending)) { message = "Hay copias pendientes."; color = "#FCEBC0"; }
            else if (active.Any(t => t.LastSuccess == 0)) { message = "Hay tareas que todavía no tienen copia."; color = "#FCEBC0"; }
            else if (active.Count == 0) { message = "Todas las tareas están pausadas."; color = "#E3E8F0"; }
            else { message = "Todo al día."; color = "#D5EFD8"; }
            text.Text = message;
            banner.Background = Brush(color);
        }

        void RefreshCards(List<BackupTask> tasks)
        {
            var panel = Get<StackPanel>(window, "Cards");
            if (!tasks.Select(t => t.Id).SequenceEqual(cards.Keys))
            {
                panel.Children.Clear();
                cards.Clear();
                foreach (BackupTask task in tasks) panel.Children.Add(NewCard(task.Id));
            }

            foreach (BackupTask task in tasks)
            {
                Card card = cards[task.Id];
                card.Title.Text = task.Name;
                card.Pause.Content = task.Paused ? "Reanudar" : "Pausar";
                string state = State(task);
                card.Status.Text = state;
                card.Status.Foreground = Brush(state == "Al día" ? "#1B7F35" : state == "Pendiente" ? "#A15C00" : "#1D5FB8");

                string info = "Última copia completa: " + Text.When(task.LastSuccess);
                string next = Schedule.Next(task, DateTime.Now);
                if (next != null && !task.Paused) info += "   ·   Próxima: " + next;
                if (task.Pending && !string.IsNullOrEmpty(task.LastMessage)) info += "\n" + task.LastMessage;
                card.Info.Text = info;

                string path = Volumes.Resolve(task.Dest);
                VolumeInfo volume = Volumes.Of(path);
                card.Disk.Text = path == null ? "Disco no conectado: " + task.Dest.Describe()
                    : path + (volume == null ? "" : "   ·   " + Text.Size(volume.Free) + " libres");
            }
        }

        static string Remaining(ProgressSnapshot p)
        {
            if (p.Elapsed.TotalSeconds < 4 || p.Fraction <= 0.01 || p.Fraction >= 1) return "";
            double seconds = p.Elapsed.TotalSeconds * (1 - p.Fraction) / p.Fraction;
            if (seconds < 60) return "   ·   falta menos de un minuto";
            return "   ·   faltan unos " + Math.Ceiling(seconds / 60) + " min";
        }

        void RefreshProgress()
        {
            if (window == null) return;
            string running = scheduler.RunningTaskId;
            foreach (var pair in cards)
            {
                Card card = pair.Value;
                CopyProgress progress = scheduler.ProgressOf(pair.Key);
                bool active = running == pair.Key && progress != null;
                if (progress != card.Shown)
                {
                    card.Shown = progress;
                    card.LogRead = 0;
                    card.Files.Items.Clear();
                }

                card.Bar.Visibility = card.ProgressText.Visibility = card.CurrentFile.Visibility =
                    active ? Visibility.Visible : Visibility.Collapsed;
                if (progress == null)
                {
                    card.Detail.Visibility = Visibility.Collapsed;
                    continue;
                }

                ProgressSnapshot p = progress.Read(card.LogRead);
                card.LogRead = p.LogTotal;
                foreach (string line in p.Log) card.Files.Items.Add(line);
                while (card.Files.Items.Count > 1000) card.Files.Items.RemoveAt(0);
                if (p.Log.Count > 0 && card.Detail.IsExpanded) card.Files.ScrollIntoView(card.Files.Items[card.Files.Items.Count - 1]);

                card.Detail.Visibility = active || p.LogTotal > 0 ? Visibility.Visible : Visibility.Collapsed;
                card.Detail.Header = (active ? "Detalle de archivos" : "Detalle de la última copia") + " (" + p.LogTotal + ")";
                if (!active) continue;

                card.Bar.IsIndeterminate = p.Scanning;
                card.Bar.Value = p.Fraction * 100;
                card.ProgressText.Text = p.Scanning
                    ? "Revisando qué cambió… " + p.Scanned + " archivos vistos"
                    : Math.Floor(p.Fraction * 100) + " %   ·   " + p.DoneFiles + " de " + p.TotalFiles + " archivos   ·   "
                        + Text.Size(p.DoneBytes) + " de " + Text.Size(p.TotalBytes) + Remaining(p);
                card.CurrentFile.Text = p.Current == null ? "" : "Copiando: " + p.Current;
                Get<TextBlock>(window, "BannerText").Text =
                    p.Scanning ? "Revisando archivos…" : "Copiando… " + Math.Floor(p.Fraction * 100) + " %";
            }
        }

        UIElement NewCard(string id)
        {
            var card = new Card
            {
                Title = new TextBlock { FontSize = 16, FontWeight = FontWeights.SemiBold },
                Status = new TextBlock { FontWeight = FontWeights.SemiBold, Margin = new Thickness(12, 2, 0, 0) },
                Info = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) },
                Disk = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Brush("#666666") },
                Bar = new ProgressBar { Height = 14, Maximum = 100, Margin = new Thickness(0, 10, 0, 4), Visibility = Visibility.Collapsed },
                ProgressText = new TextBlock { Visibility = Visibility.Collapsed },
                CurrentFile = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Brush("#666666"), Visibility = Visibility.Collapsed },
                Files = new ListBox { Height = 180, Margin = new Thickness(0, 6, 0, 0), FontSize = 13 },
                Detail = new Expander { Margin = new Thickness(0, 10, 0, 0), Visibility = Visibility.Collapsed }
            };
            card.Detail.Content = card.Files;
            card.Detail.Expanded += (s, e) =>
            {
                if (card.Files.Items.Count > 0) card.Files.ScrollIntoView(card.Files.Items[card.Files.Items.Count - 1]);
            };
            cards[id] = card;

            var head = new StackPanel { Orientation = Orientation.Horizontal };
            head.Children.Add(card.Title);
            head.Children.Add(card.Status);

            var buttons = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
            var now = new Button { Content = "Copiar ahora" };
            now.Click += (s, e) => AskCopy(id, null, now);
            var pause = new Button { Content = "Pausar" };
            pause.Click += (s, e) => TogglePause(new List<string> { id });
            card.Now = now;
            card.Pause = pause;
            var other = new Button { Content = "Copiar ahora en otro disco…" };
            other.Click += (s, e) => CopyToOther(id);
            var open = new Button { Content = "Abrir copias" };
            open.Click += (s, e) => OpenCopies(id);
            buttons.Children.Add(now);
            buttons.Children.Add(pause);
            buttons.Children.Add(other);
            buttons.Children.Add(open);

            var body = new StackPanel();
            body.Children.Add(head);
            body.Children.Add(card.Info);
            body.Children.Add(card.Disk);
            body.Children.Add(card.Bar);
            body.Children.Add(card.ProgressText);
            body.Children.Add(card.CurrentFile);
            body.Children.Add(buttons);
            body.Children.Add(card.Detail);
            return new Border
            {
                Child = body,
                Background = Brushes.White,
                BorderBrush = Brush("#D8DCE3"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(16, 12, 16, 12),
                Margin = new Thickness(0, 0, 0, 10)
            };
        }

        void RefreshHistory()
        {
            List<HistoryEntry> entries = store.ReadHistory(200);
            string signature = entries.Count == 0 ? "" : entries.Count + "-" + entries[0].Time;
            if (signature == historySignature) return;
            historySignature = signature;
            Get<ListView>(window, "HistoryList").ItemsSource = entries.Select(h => new HistoryRow
            {
                Date = Text.When(h.Time),
                Task = h.Task,
                Reason = h.Reason,
                Summary = h.Summary,
                Details = h.Details
            }).ToList();
        }

        // Devuelve null si el usuario cancela o el destino no sirve.
        string PickDestination(Window owner, IEnumerable<string> sources)
        {
            string folder = FolderPicker.Pick(owner, "Elija la carpeta de destino en el disco externo");
            if (folder == null) return null;
            foreach (string source in sources)
            {
                if (BackupEngine.IsInside(folder, source) || BackupEngine.IsInside(source, folder))
                {
                    Say("El destino no puede estar dentro de una carpeta que se copia, ni contenerla:\n" + source, owner);
                    return null;
                }
            }
            if (sources.Any(s => string.Equals(Path.GetPathRoot(s), Path.GetPathRoot(folder), StringComparison.OrdinalIgnoreCase))
                && !Ask("El destino está en el mismo disco que los archivos originales. Si ese disco falla se pierden ambos.\n\n¿Usarlo de todas formas?", owner))
                return null;
            return folder;
        }

        void Edit(string id)
        {
            BackupTask existing = id == null ? null : Tasks().FirstOrDefault(t => t.Id == id);
            BackupTask task = existing == null ? new BackupTask { Auto = true } : Store.Clone(existing);

            Window dialog = Load("TaskEditor.xaml");
            dialog.Owner = window;
            dialog.Icon = AppIcon(32);
            var name = Get<TextBox>(dialog, "TaskName");
            var sources = new FolderTree(Get<TreeView>(dialog, "Sources"));
            var destPath = Get<TextBox>(dialog, "DestPath");
            var auto = Get<CheckBox>(dialog, "Auto");
            var scheduled = Get<CheckBox>(dialog, "Scheduled");
            var panel = Get<StackPanel>(dialog, "SchedulePanel");
            var byInterval = Get<RadioButton>(dialog, "ByInterval");
            var byTime = Get<RadioButton>(dialog, "ByTime");
            var interval = Get<TextBox>(dialog, "Interval");
            var time = Get<TextBox>(dialog, "Time");
            var daysPanel = Get<WrapPanel>(dialog, "DaysPanel");
            var days = Enumerable.Range(0, 7).Select(i => Get<CheckBox>(dialog, "Day" + i)).ToArray();

            name.Text = task.Name;
            foreach (SourceFolder s in task.Sources) sources.Add(Store.Clone(s));
            Destination dest = task.Dest;
            if (existing != null) destPath.Text = dest.Describe();
            auto.IsChecked = task.Auto;
            scheduled.IsChecked = task.Scheduled;
            byInterval.IsChecked = !task.Daily;
            byTime.IsChecked = task.Daily;
            interval.Text = task.IntervalHours.ToString();
            time.Text = task.Hour + ":" + task.Minute.ToString("00");
            for (int i = 0; i < 7; i++) days[i].IsChecked = task.Days.Contains(i);

            Action enable = () =>
            {
                panel.IsEnabled = scheduled.IsChecked == true;
                interval.IsEnabled = byInterval.IsChecked == true;
                time.IsEnabled = daysPanel.IsEnabled = byTime.IsChecked == true;
            };
            scheduled.Click += (s, e) => enable();
            byInterval.Checked += (s, e) => enable();
            byTime.Checked += (s, e) => enable();
            enable();

            Click(dialog, "AddSource", () =>
            {
                string folder = FolderPicker.Pick(dialog, "Elija una carpeta para copiar");
                if (folder == null) return;
                if (sources.Sources.Any(s => BackupEngine.IsInside(folder, s.Path) || BackupEngine.IsInside(s.Path, folder)))
                    MessageBox.Show(dialog, "Esa carpeta ya está incluida o contiene a otra de la lista.", Program.Title);
                else sources.Add(new SourceFolder { Path = folder });
            });
            Click(dialog, "RemoveSource", sources.RemoveSelected);
            Click(dialog, "ChooseDest", () =>
            {
                string folder = PickDestination(dialog, sources.Sources.Select(s => s.Path).ToList());
                if (folder == null) return;
                dest = Volumes.Describe(folder);
                destPath.Text = dest.Describe();
            });

            Click(dialog, "Save", () =>
            {
                var paths = sources.Sources.Select(s => s.Path).ToList();
                string error = null;
                int hours = 0;
                TimeSpan at = TimeSpan.Zero;
                if (name.Text.Trim().Length == 0) error = "Escriba un nombre para la tarea.";
                else if (paths.Count == 0) error = "Agregue al menos una carpeta.";
                else if (string.IsNullOrEmpty(dest.LastPath)) error = "Elija el destino.";
                else if (paths.Any(p => BackupEngine.IsInside(dest.LastPath, p) || BackupEngine.IsInside(p, dest.LastPath)))
                    error = "El destino no puede estar dentro de una carpeta que se copia, ni contenerla.";
                else if (scheduled.IsChecked == true && byInterval.IsChecked == true
                    && (!int.TryParse(interval.Text, out hours) || hours < 1 || hours > 720))
                    error = "Las horas deben ser un número entre 1 y 720.";
                else if (scheduled.IsChecked == true && byTime.IsChecked == true
                    && (!TimeSpan.TryParseExact(time.Text.Trim(), new[] { @"h\:mm", @"hh\:mm" }, null, out at) || at.TotalHours >= 24))
                    error = "Escriba la hora así: 17:30";
                else if (scheduled.IsChecked == true && byTime.IsChecked == true && days.All(d => d.IsChecked != true))
                    error = "Marque al menos un día.";
                if (error != null) { MessageBox.Show(dialog, error, Program.Title); return; }

                lock (store.Sync)
                {
                    BackupTask live = existing == null ? null : store.Find(existing.Id);
                    BackupTask target = live ?? task;
                    bool newDest = live != null && live.Dest.Describe() != dest.Describe();
                    bool newSchedule = live == null
                        || live.Scheduled != (scheduled.IsChecked == true) || live.Daily != (byTime.IsChecked == true);

                    target.Name = name.Text.Trim();
                    if (live == null)
                        target.Folder = Store.SafeName(target.Name, store.Config.Tasks.Select(t => t.Folder));

                    var folders = new List<SourceFolder>();
                    foreach (string path in paths)
                    {
                        SourceFolder old = target.Sources.FirstOrDefault(s => string.Equals(s.Path, path, StringComparison.OrdinalIgnoreCase));
                        if (old != null) folders.Add(old);
                    }
                    foreach (string path in paths.Where(p => !folders.Any(f => string.Equals(f.Path, p, StringComparison.OrdinalIgnoreCase))))
                    {
                        string leaf = Path.GetFileName(path.TrimEnd('\\'));
                        if (leaf.Length == 0) leaf = "Disco " + path.Substring(0, 1);
                        folders.Add(new SourceFolder { Path = path, Folder = Store.SafeName(leaf, target.Sources.Concat(folders).Select(f => f.Folder)) });
                    }
                    foreach (SourceFolder folder in folders)
                        folder.Excluded = sources.Sources.First(s => string.Equals(s.Path, folder.Path, StringComparison.OrdinalIgnoreCase)).Excluded;
                    target.Sources = folders;

                    target.Dest = dest;
                    target.Auto = auto.IsChecked == true;
                    target.Scheduled = scheduled.IsChecked == true;
                    target.Daily = byTime.IsChecked == true;
                    if (hours > 0) target.IntervalHours = hours;
                    if (target.Scheduled && target.Daily) { target.Hour = at.Hours; target.Minute = at.Minutes; }
                    target.Days = Enumerable.Range(0, 7).Where(i => days[i].IsChecked == true).ToList();
                    if (newSchedule) target.ScheduleMark = DateTime.UtcNow.Ticks;
                    if (newDest) ResetState(target);
                    if (live == null) store.Config.Tasks.Add(target);
                    store.Save();
                }
                scheduler.Forget(task.Id);
                dialog.DialogResult = true;
            });

            dialog.Closed += (s, e) => sources.Close();
            if (dialog.ShowDialog() == true)
            {
                if (existing == null && Ask("Tarea creada. ¿Hacer la primera copia ahora?")) AskCopy(task.Id, null, null);
                Refresh();
            }
        }

        static void ResetState(BackupTask task)
        {
            task.LastSuccess = 0;
            task.Since = DateTime.UtcNow.Ticks;
            task.Pending = true;
            task.LastMessage = null;
        }

        void Pause()
        {
            var ids = Selected();
            if (ids.Count == 0) { Say("Seleccione una tarea de la lista para pausarla o reanudarla."); return; }
            TogglePause(ids);
        }

        void TogglePause(List<string> ids)
        {
            var paused = new List<string>();
            lock (store.Sync)
            {
                foreach (string id in ids)
                {
                    BackupTask task = store.Find(id);
                    if (task == null) continue;
                    task.Paused = !task.Paused;
                    if (task.Paused) paused.Add(id);
                }
                store.Save();
            }
            foreach (string id in paused) scheduler.Stop(id);
            foreach (string id in ids) scheduler.Forget(id);
            Refresh();
        }

        // Calcula lo que se va a copiar y pide confirmacion. otherFolder: copia unica a otro disco.
        void AskCopy(string id, string otherFolder, Button button)
        {
            BackupTask task = Tasks().FirstOrDefault(t => t.Id == id);
            if (task == null) return;
            string path = otherFolder ?? Volumes.Resolve(task.Dest);
            if (path == null)
            {
                if (Ask("El disco no está conectado.\n\n¿Dejar la copia pendiente para cuando se conecte?")) scheduler.CopyNow(id);
                return;
            }

            object label = button == null ? null : button.Content;
            if (button != null) { button.IsEnabled = false; button.Content = "Calculando…"; }
            int keepDeleted;
            lock (store.Sync) keepDeleted = store.Config.Settings.KeepDeletedDays;
            System.Threading.ThreadPool.QueueUserWorkItem(state =>
            {
                RunResult scan = null;
                long free = -1;
                string error = null;
                try
                {
                    scan = new BackupEngine { ScanOnly = true, KeepDeletedDays = keepDeleted }.Run(task, path);
                    VolumeInfo volume = Volumes.Of(path);
                    if (volume != null) free = volume.Free;
                }
                catch (Exception ex) { error = ex.Message; }

                Application.Current.Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (button != null) { button.IsEnabled = true; button.Content = label; }
                    if (window == null) return;
                    if (error != null || scan.Status == RunStatus.Error)
                    {
                        Say("No se pudo calcular la copia:\n" + (error ?? string.Join("\n", scan.Problems)));
                        return;
                    }
                    string total = "Carpetas elegidas: " + scan.Found + " archivos (" + Text.Size(scan.FoundBytes) + ")";
                    if (free >= 0) total += "\nLibre en el disco: " + Text.Size(free);
                    if (scan.Problems.Count > 0) total += "\nAtención: " + scan.Problems[0];
                    if (scan.Changes == 0)
                    {
                        Say(task.Name + "\n\nTodo está al día, no hay nada que copiar.\n" + total);
                        return;
                    }
                    string warning = free >= 0 && scan.Bytes > free ? "\n\nNo hay espacio suficiente: no se copiará todo." : "";
                    string moved = scan.Moved == 0 ? "" : "\n" + scan.Moved + " archivos cambiaron de nombre o de lugar: se reubican en el disco sin copiarlos.";
                    if (scan.Deleted > 0) moved += "\n" + scan.Deleted + " archivos ya no están en el PC: su copia pasa a _Borrados.";
                    if (scan.Purged > 0) moved += "\n" + scan.Purged + " archivos de _Borrados superaron el plazo: se eliminarán definitivamente.";
                    if (!Ask(task.Name + "\n\nSe van a copiar " + scan.Copied + " archivos (" + Text.Size(scan.Bytes) + ")." + moved + "\n" + total + warning + "\n\n¿Copiar ahora?")) return;
                    if (otherFolder == null) scheduler.CopyNow(id);
                    else scheduler.CopyToOther(id, otherFolder);
                    Refresh();
                }));
            });
        }

        void Delete()
        {
            var ids = Selected();
            if (ids.Count == 0) { Say("Seleccione una tarea."); return; }
            if (!Ask("¿Eliminar " + ids.Count + " tarea(s)? Las copias que ya están en el disco no se borran.")) return;
            lock (store.Sync)
            {
                store.Config.Tasks.RemoveAll(t => ids.Contains(t.Id));
                store.Save();
            }
            foreach (string id in ids) { scheduler.Stop(id); scheduler.Forget(id); }
            Refresh();
        }

        void ChangeDisk()
        {
            var ids = Selected();
            if (ids.Count == 0) { Say("Seleccione una o varias tareas."); return; }
            var chosen = Tasks().Where(t => ids.Contains(t.Id)).ToList();
            string folder = PickDestination(window, chosen.SelectMany(t => t.Sources.Select(s => s.Path)).ToList());
            if (folder == null) return;
            Destination dest = Volumes.Describe(folder);
            if (!Ask("Estas tareas copiarán desde ahora en:\n" + dest.Describe() + "\n\n• " + string.Join("\n• ", chosen.Select(t => t.Name))
                + "\n\nLa primera copia al disco nuevo será completa. Las copias del disco anterior no se tocan.")) return;
            lock (store.Sync)
            {
                foreach (string id in ids)
                {
                    BackupTask task = store.Find(id);
                    if (task == null) continue;
                    task.Dest = Store.Clone(dest);
                    ResetState(task);
                }
                store.Save();
            }
            foreach (string id in ids) scheduler.Forget(id);
            Refresh();
        }

        void CopyToOther(string id)
        {
            BackupTask task = Tasks().FirstOrDefault(t => t.Id == id);
            if (task == null) return;
            string folder = PickDestination(window, task.Sources.Select(s => s.Path).ToList());
            if (folder == null) return;
            AskCopy(id, folder, null);
        }

        void OpenCopies(string id)
        {
            BackupTask task = Tasks().FirstOrDefault(t => t.Id == id);
            if (task == null) return;
            string path = Volumes.Resolve(task.Dest);
            if (path == null) { Say("El disco no está conectado."); return; }
            string folder = Path.Combine(path, task.Folder);
            if (!Directory.Exists(folder)) { Say("Todavía no hay copias de esta tarea."); return; }
            System.Diagnostics.Process.Start("explorer.exe", "\"" + folder + "\"");
        }

        void SaveSettings()
        {
            int versions, daily, deleted, warn, review;
            if (!int.TryParse(Get<TextBox>(window, "KeepVersions").Text, out versions) || versions < 1
                || !int.TryParse(Get<TextBox>(window, "KeepDailyDays").Text, out daily) || daily < 0
                || !int.TryParse(Get<TextBox>(window, "KeepDeletedDays").Text, out deleted) || deleted < 0 || deleted > 36500
                || !int.TryParse(Get<TextBox>(window, "WarnDays").Text, out warn) || warn < 1
                || !int.TryParse(Get<TextBox>(window, "ReviewMinutes").Text, out review) || review < 1)
            {
                Say("Revise los números: deben ser enteros positivos (los días de versiones y de _Borrados pueden ser 0).");
                return;
            }
            lock (store.Sync)
            {
                Settings s = store.Config.Settings;
                s.StartWithWindows = Get<CheckBox>(window, "StartWithWindows").IsChecked == true;
                s.Notifications = Get<CheckBox>(window, "Notifications").IsChecked == true;
                s.KeepVersions = versions;
                s.KeepDailyDays = daily;
                s.KeepDeletedDays = deleted;
                s.WarnDays = warn;
                s.ReviewMinutes = review;
                store.Save();
            }
            applyStartup();
            Say("Ajustes guardados.");
        }
    }

    // Selector de carpetas moderno de Windows (permite pegar la ruta).
    static class FolderPicker
    {
        [ComImport, Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7")]
        class FileOpenDialog { }

        [ComImport, Guid("42f85136-db7e-439c-85f1-e4075d135fc8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IFileDialog
        {
            [PreserveSig] int Show(IntPtr owner);
            void SetFileTypes(uint count, IntPtr types);
            void SetFileTypeIndex(uint index);
            void GetFileTypeIndex(out uint index);
            void Advise(IntPtr events, out uint cookie);
            void Unadvise(uint cookie);
            void SetOptions(uint options);
            void GetOptions(out uint options);
            void SetDefaultFolder(IShellItem item);
            void SetFolder(IShellItem item);
            void GetFolder(out IShellItem item);
            void GetCurrentSelection(out IShellItem item);
            void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
            void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string name);
            void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
            void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
            void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
            void GetResult(out IShellItem item);
        }

        [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItem
        {
            void BindToHandler(IntPtr context, ref Guid handler, ref Guid iid, out IntPtr result);
            void GetParent(out IShellItem parent);
            void GetDisplayName(uint form, [MarshalAs(UnmanagedType.LPWStr)] out string name);
        }

        public static string Pick(Window owner, string title)
        {
            var dialog = (IFileDialog)new FileOpenDialog();
            uint options;
            dialog.GetOptions(out options);
            dialog.SetOptions(options | 0x20 | 0x40);   // solo carpetas del sistema de archivos
            dialog.SetTitle(title);
            if (dialog.Show(new WindowInteropHelper(owner).Handle) != 0) return null;
            IShellItem item;
            dialog.GetResult(out item);
            string path;
            item.GetDisplayName(0x80058000, out path);
            return path;
        }
    }
}
